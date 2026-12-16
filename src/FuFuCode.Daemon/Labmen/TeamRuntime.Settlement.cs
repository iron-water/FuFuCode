using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // The membership watermark excludes the operator's existing session and every historical
    // conversation attached later. A generation view may repeat a message; only its original
    // assistant event is billable. Record the watermark in the same append as the subtotal.
    internal static TeamMember ChargeUsage(TeamMember member, IReadOnlyList<KernelEvent>? events, long through)
    {
        if (events == null) return member;
        long lower = Math.Max(member.UsageThrough, member.SettledThrough);
        if (through <= lower) return member;
        long tokens = member.Tokens;
        var unknown = member.UnknownTokenMessages;
        foreach (var entry in events)
        {
            if (entry.Sequence <= lower || entry.Sequence > through) continue;
            if (!(entry.Kind == "message" && entry.Message?.Role == PureAgentRole.Assistant) &&
                !(entry.Kind == "request-failed" && entry.Usage != null)) continue;
            if ((entry.Usage ?? entry.Message?.Usage)?.TotalTokens is >= 0 and long total) tokens += total;
            else ++unknown;
        }
        return member with { Tokens = tokens, UnknownTokenMessages = unknown, UsageThrough = through };
    }

    // Optional local scripts run outside the journal lock. Their only choice here is whether
    // an already authorized, passive report should wake its immediate operator. A block, a
    // pending reply, cancellation, or an already active turn always wins over the suggestion.
    private async Task<bool> RequestWakeAsync(TeamSnapshot snapshot, TeamMember member)
    {
        var policy = _services.Manager.Settings.Current.TeamSchedule;
        if (policy?.WakeSource == null || member.OperatorId == null || member.IsScribe || member.State != "idle") return false;
        try
        {
            return await TeamSchedule.WakeAsync(policy, Replace(snapshot, member), member, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_shutdown.IsCancellationRequested) _services.Log.Write($"Labmen wake policy {snapshot.Id}: {ex.Message}");
            return false;
        }
    }

    private bool MayWake(TeamSnapshot team, TeamMember member, TeamMember owner) =>
        !_pausedWaitTeams.Contains(team.Id) && TeamSchedule.CanWake(team, member, owner) && CanRoute(team, member, owner) &&
        (team.RunsWithoutWindow || team.Members.Any(m => Hooks.HasInteractiveSubscriber(m.Id)));

    // Completion is an observation, not an approval or another turn. Ignore a stale review
    // if a new task arrived or another member finished while the script was running.
    private async Task ReviewSettlementAsync(TeamSnapshot snapshot)
    {
        var policy = _services.Manager.Settings.Current.TeamSchedule;
        if (policy?.CompletionSource == null || snapshot.Members.Any(Unsettled)) return;
        try
        {
            var review = await TeamSchedule.ReviewAsync(policy, snapshot, _shutdown.Token).ConfigureAwait(false);
            if (review == null) return;
            lock (_gate)
            {
                if (_shutdown.IsCancellationRequested || _store.Get(snapshot.Id) is not { } current ||
                    !SameSettlement(snapshot, current)) return;
                var summary = review.Done ? "完成策略：符合条件" : "完成策略：仍需复核";
                if (!string.IsNullOrWhiteSpace(review.Reason)) summary += " · " + review.Reason;
                var notice = new TeamNotice(Key(), "host", "human", summary, "review", DateTimeOffset.UtcNow);
                Save(current with { Inbox = [.. current.Inbox, notice] }, review.Done ? "review_done" : "review_pending", notice);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_shutdown.IsCancellationRequested) _services.Log.Write($"Labmen completion policy {snapshot.Id}: {ex.Message}");
        }
    }

    internal static bool SameSettlement(TeamSnapshot then, TeamSnapshot current) =>
        then.Id == current.Id && then.DoneWhen == current.DoneWhen && then.Bill.Publications == current.Bill.Publications &&
        then.Board.Length == current.Board.Length && then.Bill.Conflicts == current.Bill.Conflicts &&
        then.Bill.Failures == current.Bill.Failures && then.Bill.Cancellations == current.Bill.Cancellations &&
        then.Members.Length == current.Members.Length && then.Members.Zip(current.Members).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.SettledThrough == pair.Second.SettledThrough &&
            pair.First.State == pair.Second.State && !Unsettled(pair.Second) &&
            pair.First.Tokens == pair.Second.Tokens && pair.First.IsScribe == pair.Second.IsScribe &&
            pair.First.OperatorId == pair.Second.OperatorId && pair.First.Result == pair.Second.Result &&
            pair.First.OutputWarning == pair.Second.OutputWarning);
}
