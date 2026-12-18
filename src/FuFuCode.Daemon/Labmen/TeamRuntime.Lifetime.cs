using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // This wait belongs to the host. It has no model tool batch and never answers a member's K1 call.
    private const string LifetimeWait = "host.window";

    internal bool HasWindowBarrier(string teamId)
    {
        lock (_gate) return _pausedWaitTeams.Contains(teamId);
    }

    internal async Task SetLifetimeAsync(string teamId, string action)
    {
        var token = _shutdown.Token;
        token.ThrowIfCancellationRequested();
        var team = Get(teamId);
        switch (action)
        {
            case "cancel":
                var root = team.Members.Single(m => m.OperatorId == null);
                foreach (var child in team.Members.Where(m => m.OperatorId == root.Id))
                    await StopAsync(teamId, child.Id, null, token).ConfigureAwait(false);
                return;
            case "suspend":
            case "resume":
                break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }

        // Establish the window barrier before loading any sessions. A queued callback or K1
        // handoff can only win before this point, never halfway through suspending the team.
        await _handoff.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                team = Get(teamId);
                if (action == "suspend")
                {
                    _pausedWaitTeams.Add(teamId);
                    DisarmRoutesLocked(teamId);
                    foreach (var member in team.Members) DisarmWaitLocked(member.Id);
                }
                else
                {
                    _pausedWaitTeams.Remove(teamId);
                    // Recover missed completions and expired deadlines as durable intents first.
                    // An unanswered wait retains its original UTC deadline, never a fresh budget.
                    team = WakeWaitersLocked(team, [], deferAdmission: true);
                    ArmRoutesLocked(team);
                    foreach (var member in team.Members) ArmWaitLocked(teamId, member);
                }
            }
        }
        finally { _handoff.Release(); }
        foreach (var candidate in team.Members)
        {
            if (action == "suspend" ? candidate.State != "running" : candidate.State != "suspended") continue;
            var (session, pin) = await _hub.AcquireAsync(candidate.Id, token).ConfigureAwait(false);
            using (pin)
            {
                if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log } native) continue;
                var unowned = action == "resume" && HasUnownedEffects(session, native);
                if (action == "resume" && !unowned &&
                    await TryReconcileSettlementAsync(teamId, candidate, session, log).ConfigureAwait(false)) continue;
                if (action == "resume" && !unowned && log.IsBlocked)
                {
                    // A blocked receiver still owns a durable inbox. A crash could have left an
                    // intent before its kernel append, or just before the team's receipt. Drain
                    // those IDs *before* the unblocking reply. ReceiveInbound queues without a
                    // slot while blocked. Keep the actual wake for the lifetime handoff below.
                    var blocked = log.PendingSuspensions.Where(e => e.Result?.Suspension?.Blocking == true)
                        .Select(e => e.Call?.Id).ToHashSet(StringComparer.Ordinal);
                    if (!log.PendingSuspensions.Any(e => e.Call?.Name == LifetimeWait))
                        foreach (var input in _store.Pending(teamId).Where(n => n.To == candidate.Id &&
                            (n.Delivery != "reply" || !blocked.Contains(n.InReplyTo))))
                            await DeliverAsync(teamId, input, token).ConfigureAwait(false);
                }
                TeamNotice? wake = null;
                var wakeups = new List<TeamNotice>();
                string? unownedNotice = null;
                lock (_gate)
                {
                    var current = Get(teamId);
                    var member = Member(current, candidate.Id);
                    var marker = log.PendingSuspensions.FirstOrDefault(e => e.Detail == teamId && e.Call?.Name == LifetimeWait);
                    if (action == "suspend")
                    {
                        if (member.State != "running" || member.WaitCall != null || member.WaitingFor != null) continue;
                        if (log.IsBlocked)
                        {
                            // The reply intent may have changed the member to running just before
                            // the window closed. Its existing K1 is the barrier until resume.
                            Save(Replace(current, member with { State = "suspended" }), "suspended");
                            continue;
                        }
                        // The loop checks IsBlocked only after the complete tool batch and checkpoint. No cancellation
                        // token is signalled, so a tool already dispatched can still record its actual result.
                        Save(Replace(current, member with { State = "suspended" }), "suspended");
                        var call = new PureToolCall(Key(), LifetimeWait, "{}");
                        log.Append(new("suspended", Call: call, Detail: teamId,
                            Result: new(call.Id, true, "等待窗口重开") { Suspension = new(LifetimeWait) }));
                        continue;
                    }

                    // A queued steer cannot get in front of the reply which releases a blocking K1.
                    var waiting = _store.Pending(teamId).Where(n => n.To == member.Id && !IsPassiveDelivery(n.Delivery)).ToArray();
                    if (waiting.Length != 0 && !session.State.Busy)
                    {
                        // An unfinished turn may have consumed its wake before the host persisted the
                        // receipt. It needs a continuation, not a duplicate input which cannot wake it.
                        var consumed = log.Read().Select(e => e.ConsumedInboundId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                        foreach (var input in waiting.Where(n => consumed.Contains(n.DeliveryId)))
                            current = Save(current, "delivered", input);
                        waiting = waiting.Where(n => !consumed.Contains(n.DeliveryId)).ToArray();
                    }
                    var pending = waiting.OrderByDescending(n => n.Delivery == "reply" &&
                        log.PendingSuspensions.Any(e => e.Call?.Id == n.InReplyTo)).FirstOrDefault();
                    if (action == "resume" && member.State == "suspended" && member.WaitCall == null &&
                        member.WaitingFor == null && !session.State.Busy &&
                        (!log.IsBlocked || marker != null || pending?.Delivery == "reply") && unowned)
                    {
                        const string unownedMessage = "存在结果未知的外部命令，未自动恢复；请检查后手动处理。";
                        if (marker?.Call is { } blockedWait)
                            log.Append(new("resumed", Call: blockedWait, Detail: teamId, Result: new(blockedWait.Id, false, "unknown_terminal_facts")));
                        if (pending?.Delivery == "reply" && pending.InReplyTo is { Length: > 0 } replyCallId)
                        {
                            foreach (var replyWait in log.PendingSuspensions)
                            {
                                if (replyWait.Call?.Id != replyCallId || replyWait.Call.Name == LifetimeWait) continue;
                                log.Append(new("resumed", Call: replyWait.Call, Detail: teamId,
                                    Result: new(replyCallId, false, unownedMessage))
                                { BatchId = replyWait.BatchId });
                            }
                        }
                        var nextRevision = member.OperatorId != null && !member.IsScribe
                            ? member.ResultRevision + 1 : member.ResultRevision;
                        var failed = Save(Replace(current, member with { State = "failed",
                            Result = unownedMessage, ResultRevision = nextRevision }), "failed", pending);
                        WakeWaitersLocked(failed, wakeups, member.Id);
                        unownedNotice = unownedMessage;
                    }
                    else
                    {
                        if (marker?.Call is { } wait)
                            log.Append(new("resumed", Call: wait, Detail: teamId, Result: new(wait.Id, true, action)));
                        if (member.State != "suspended" || member.WaitCall != null || member.WaitingFor != null ||
                            log.IsBlocked && pending?.Delivery != "reply") continue;

                        // A quick reopen merely disarms the barrier. The current turn will keep its original slot.
                        if (session.State.Busy && marker != null && pending == null)
                        {
                            Save(Replace(current, member with { State = "running" }), "resumed");
                            continue;
                        }
                        if (unowned) continue;
                        // A restart may leave an intent between the journal append and the receiver's durable receipt.
                        // Reuse the original ID in that case. Never submit the old task or repeat a tool call.
                        wake = pending;
                        if (wake == null)
                        {
                            wake = new(Key(), "host", member.Id, "会话已恢复。请从已记录的进度继续，不要重复已完成的操作。",
                                "wake", DateTimeOffset.UtcNow);
                            Save(current, "intent", wake);
                        }
                    }
                }
                if (unownedNotice != null)
                {
                    session.EmitNotice("error", unownedNotice);
                    session.RefreshState();
                }
                foreach (var w in wakeups) Dispatch(teamId, w);
                if (wake != null)
                {
                    await DeliverAsync(teamId, wake, token).ConfigureAwait(false);
                    foreach (var remaining in _store.Pending(teamId).Where(n => n.To == candidate.Id && n.DeliveryId != wake.DeliveryId))
                        await DeliverAsync(teamId, remaining, token).ConfigureAwait(false);
                }
            }
        }
    }
}
