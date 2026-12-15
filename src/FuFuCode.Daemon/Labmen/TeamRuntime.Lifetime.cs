using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // This wait belongs to the host. It has no model tool batch and never answers a member's K1 call.
    private const string LifetimeWait = "host.window";

    internal async Task SetLifetimeAsync(string teamId, string action)
    {
        var token = _shutdown.Token;
        token.ThrowIfCancellationRequested();
        var team = Get(teamId);
        switch (action)
        {
            case "cancel":
                await StopAsync(teamId, team.Members.Single(m => m.OperatorId == null).Id, null, token).ConfigureAwait(false);
                break;
            case "suspend":
            case "resume":
                break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }

        foreach (var candidate in team.Members)
        {
            if (action == "suspend" ? candidate.State != "running" : candidate.State != "suspended") continue;
            var (session, pin) = await _hub.AcquireAsync(candidate.Id, token).ConfigureAwait(false);
            using (pin)
            {
                if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log } native) continue;
                TeamNotice? wake = null;
                var wakeups = new List<TeamNotice>();
                lock (_gate)
                {
                    var current = Get(teamId);
                    var member = Member(current, candidate.Id);
                    var marker = log.PendingSuspensions.FirstOrDefault(e => e.Detail == teamId && e.Call?.Name == LifetimeWait);
                    if (action == "suspend")
                    {
                        if (member.State != "running" || member.WaitCall != null || member.WaitingFor != null || log.IsBlocked) continue;
                        // The loop checks IsBlocked only after the complete tool batch and checkpoint. No cancellation
                        // token is signalled, so a tool already dispatched can still record its actual result.
                        Save(Replace(current, member with { State = "suspended" }), "suspended");
                        var call = new PureToolCall(Key(), LifetimeWait, "{}");
                        log.Append(new("suspended", Call: call, Detail: teamId,
                            Result: new(call.Id, true, "等待窗口重开") { Suspension = new(LifetimeWait) }));
                        continue;
                    }

                    if (action == "resume" && member.State == "suspended" && member.WaitCall == null &&
                        member.WaitingFor == null && !session.State.Busy && !log.PendingSuspensions.Any(e => e.Call?.Name != LifetimeWait) &&
                        native.TerminalFacts.Unknown.Count != 0)
                    {
                        if (marker?.Call is { } blockedWait)
                            log.Append(new("resumed", Call: blockedWait, Detail: teamId, Result: new(blockedWait.Id, false, "unknown_terminal_facts")));
                        var failed = Save(Replace(current, member with { State = "failed", Result = "存在结果未知的外部命令，未自动恢复；请检查后手动处理。" }), "failed");
                        WakeWaitersLocked(failed, wakeups, member.Id);
                    }
                    else
                    {
                        if (marker?.Call is { } wait)
                            log.Append(new("resumed", Call: wait, Detail: teamId, Result: new(wait.Id, true, action)));
                        if (action == "cancel" || member.State != "suspended" || member.WaitCall != null ||
                            member.WaitingFor != null || log.IsBlocked) continue;

                        // A quick reopen merely disarms the barrier. The current turn will keep its original slot.
                        if (session.State.Busy && marker != null)
                        {
                            Save(Replace(current, member with { State = "running" }), "resumed");
                            continue;
                        }
                        if (native.TerminalFacts.Unknown.Count != 0) continue;
                        // A restart may leave an intent between the journal append and the receiver's durable receipt.
                        // Reuse the original ID in that case. Never submit the old task or repeat a tool call.
                        wake = _store.Pending(teamId).FirstOrDefault(n => n.To == member.Id && n.Delivery == "wake" && n.From == "host");
                        if (wake == null)
                        {
                            wake = new(Key(), "host", member.Id, "窗口已重开。请从已记录的进度继续，不要重复已完成的操作。",
                                "wake", DateTimeOffset.UtcNow);
                            Save(current, "intent", wake);
                        }
                    }
                }
                foreach (var w in wakeups) Dispatch(teamId, w);
                if (wake != null) await DeliverAsync(teamId, wake, token).ConfigureAwait(false);
            }
        }
    }
}
