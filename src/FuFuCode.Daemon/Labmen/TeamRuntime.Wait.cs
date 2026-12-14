using System.Diagnostics;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static bool Unsettled(TeamMember member) => member.State is "running" or "suspended" or "waiting";

    private static TeamMember[] WaitTargets(TeamSnapshot team, string? actor, string? target) =>
        target != null ? [Member(team, target)] : team.Members.Where(m =>
            actor == null ? m.OperatorId != null : m.OperatorId == actor).ToArray();

    private async Task<TeamResult> WaitAsync(string id, TeamCommand command, string? actor, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                var team = Get(id);
                var targets = WaitTargets(team, actor, command.MemberId);
                var waiter = actor == null ? null : Member(team, actor);
                if (waiter != null && targets.Any(m => !CanRoute(team, waiter, m)))
                    throw new UnauthorizedAccessException("只能等待已连接的成员。");
                if (!targets.Any(Unsettled)) return new([View(team, actor)]);
                if (waiter != null)
                {
                    if (waiter.WaitCall != null || waiter.WaitingFor != null || waiter.State is "ended" or "canceled")
                        throw new InvalidOperationException("成员已结束或已有等待中的调用。");
                    foreach (var target in targets.Where(Unsettled))
                    {
                        var seen = new HashSet<string> { waiter.Id };
                        for (string? next = target.Id; next != null && next != "human"; next = Member(team, next).WaitingFor)
                            if (!seen.Add(next)) throw new InvalidOperationException("成员之间不能循环等待。");
                    }
                    // K1 records the suspension after this tool returns. Delivery waits for that record.
                    Save(Replace(team, waiter with { State = "suspended", WaitCall = Require(command.Id),
                        WaitingFor = command.MemberId }), "wait");
                    return new([], "suspended");
                }
                changed = _changed.Task;
            }
            if (command.TimeoutSeconds is not { } seconds) await changed.WaitAsync(token).ConfigureAwait(false);
            else
            {
                var remaining = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("等待团队超时。");
                await changed.WaitAsync(remaining, token).ConfigureAwait(false);
            }
        }
    }

    internal void Settled(HubSession session)
    {
        if (_shutdown.IsCancellationRequested) return;
        var id = session.Info.Id;
        var snapshot = List().FirstOrDefault(t => t.Members.Any(m => m.Id == id));
        if (snapshot == null) return;
        var member = Member(snapshot, id);
        var state = session.State;
        if (state.Busy || member.State == "ended") return;
        var blocked = session.Session.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog { IsBlocked: true } };
        var result = blocked ? null : session.RunSummary().LastAssistantText;
        var status = state.LastOutcome switch
        {
            SessionOutcome.Completed => "idle",
            SessionOutcome.Interrupted => "canceled",
            _ => "failed"
        };
        if (!blocked && member.State != "canceled")
        {
            try { Checkpoint(member); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                status = "failed";
                result = $"工作区检查点失败：{ex.Message}\n{result}";
            }
        }

        var notices = new List<TeamNotice>();
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || session.State.Busy) return;
            var team = Get(snapshot.Id);
            member = Member(team, id);
            if (member.State == "ended") return;
            member = member with { Tokens = state.Usage?.TotalTokens.KnownSubtotal ?? member.Tokens };
            if (member.State == "canceled") status = "canceled";
            else if (blocked)
            {
                team = Save(Replace(team, member with { State = "suspended" }), "suspended");
                // The last child can finish between the tool returning and the K1 event being committed.
                // Recheck under the same journal lock used by the child completion path.
                if (member.WaitCall is { } waiting && !team.Inbox.Any(n => n.From == id && n.Delivery == "ask" && n.Id == waiting))
                {
                    var completed = WaitTargets(team, id, member.WaitingFor);
                    if (!completed.Any(Unsettled))
                    {
                        var body = string.Join("\n", completed.Select(m => CanRoute(team, member, m)
                            ? $"{m.Name} ({m.Id}) · {m.State}：{m.Result}" : $"{m.Id}：连接已失效。"));
                        var notice = new TeamNotice(Key(), "host", id, body, "reply", DateTimeOffset.UtcNow, waiting);
                        Save(Replace(team, member with { State = "running", WaitingFor = null, WaitCall = null }), "intent", notice);
                        Dispatch(team.Id, notice);
                    }
                }
                return;
            }

            member = member with { State = status, Result = result, WaitingFor = null, WaitCall = null };
            team = Replace(team, member);
            if (member.OperatorId is { } parent)
            {
                var report = new TeamNotice(Key(), id, parent, string.IsNullOrWhiteSpace(result) ? status : result,
                    "result", DateTimeOffset.UtcNow);
                team = team with { Inbox = [.. team.Inbox, report] };
                var owner = Member(team, parent);
                // A passive report is available on the next turn without starting a model request.
                if (owner.State is not ("canceled" or "ended" or "failed") && owner.WaitCall == null)
                    notices.Add(report with { Delivery = "passive" });
            }
            team = Save(team, "settled");
            foreach (var report in notices) team = Save(team, "intent", report);
            foreach (var waiter in team.Members)
            {
                if (waiter.State != "suspended" || waiter.WaitCall is not { } call) continue;
                if (waiter.WaitingFor != id && !(waiter.WaitingFor == null && waiter.Id == member.OperatorId)) continue;
                // An ask is only satisfied by an explicit answer, not by the recipient ending a turn.
                if (team.Inbox.Any(n => n.From == waiter.Id && n.Delivery == "ask" && n.Id == call)) continue;
                var targets = WaitTargets(team, waiter.Id, waiter.WaitingFor);
                if (targets.Any(Unsettled)) continue;
                var body = string.Join("\n", targets.Select(m => CanRoute(team, waiter, m)
                    ? $"{m.Name} ({m.Id}) · {m.State}：{m.Result}" : $"{m.Id}：连接已失效。"));
                var notice = new TeamNotice(Key(), id, waiter.Id, body, "reply", DateTimeOffset.UtcNow, call);
                team = Save(Replace(team, waiter with { State = "running", WaitingFor = null, WaitCall = null }), "intent", notice);
                notices.Add(notice);
            }
        }
        foreach (var notice in notices) Dispatch(snapshot.Id, notice);
    }
}
