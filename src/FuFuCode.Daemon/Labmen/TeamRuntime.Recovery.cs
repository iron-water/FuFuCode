using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // The member's durable terminal event may precede the team journal append by an arbitrary
    // interval. Recover from that fact, not wall-clock ordering or text in the assistant response.
    private async Task<bool> TryReconcileSettlementAsync(string teamId, TeamMember candidate, HubSession session, KernelEventLog log)
    {
        if (candidate.WaitCall != null || candidate.WaitingFor != null || session.State.Busy || log.IsBlocked) return false;
        var history = log.Read();
        var pending = _store.Pending(teamId).Where(n => n.To == candidate.Id && !IsPassiveDelivery(n.Delivery)).ToArray();
        if (RecoverableOutcome(teamId, candidate, history, pending) is not { } outcome) return false;
        var terminal = history.Last(e => e.Kind == "settled");
        lock (_gate)
        {
            var team = Get(teamId);
            var member = Member(team, candidate.Id);
            if (member.State != "suspended" || member.WaitCall != null || member.WaitingFor != null ||
                member.SettledThrough >= terminal.Sequence || session.State.Busy || log.IsBlocked ||
                log.Read(terminal.Sequence).Any(IsNewWork)) return false;
            // A crash can also lose the sender's receipt. Only acknowledge inputs actually consumed
            // by this member. Replaying them would neither start a turn nor repair the team state.
            foreach (var receipt in pending)
                if (_store.IsPending(teamId, receipt.DeliveryId)) team = Save(team, "delivered", receipt);
        }
        // Checkpoint, output validation and waiter notification are identical to live settlement.
        // In particular, no filesystem operation or model admission happens under the journal lock.
        await SettleTurnAsync(session, outcome, terminal.Sequence).ConfigureAwait(false);
        return true;
    }

    private static bool IsNewWork(KernelEvent e) => e.Kind is "turn-started" or "dispatched" or "suspended" ||
        e.ConsumedInboundId != null || e.Inbound is { Delivery: not InboundDelivery.Passive };

    internal static SessionOutcome? RecoverableOutcome(string teamId, TeamMember member,
        IReadOnlyList<KernelEvent> history, IReadOnlyList<TeamNotice> pending)
    {
        var terminal = history.LastOrDefault(e => e.Kind == "settled");
        var start = history.LastOrDefault(e => e.Kind == "turn-started");
        if (terminal?.Detail is not { } detail || start == null || start.Sequence <= member.SettledThrough ||
            start.Sequence >= terminal.Sequence || history.Any(e => e.Sequence > terminal.Sequence && IsNewWork(e))) return null;
        // Ignore an unrelated turn from before this ordinary session was attached to the team.
        if (member.SettledThrough == 0 && !history.Any(e => e.Sequence <= terminal.Sequence &&
            e.Agent?.TeamId == teamId && e.Agent.MemberId == member.Id)) return null;
        var consumed = history.Select(e => e.ConsumedInboundId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (pending.Any(n => !consumed.Contains(n.DeliveryId)) || history.Any(e =>
            e.Inbound is { Delivery: not InboundDelivery.Passive } input && !consumed.Contains(input.Id))) return null;
        var separator = detail.IndexOf(':');
        return separator > 0 && Enum.TryParse<SessionOutcome>(detail.AsSpan(0, separator), out var outcome) &&
            Enum.IsDefined(outcome) && outcome != SessionOutcome.Suspended ? outcome : null;
    }
}
