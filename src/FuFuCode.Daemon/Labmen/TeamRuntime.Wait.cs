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
        var status = blocked ? "suspended" : state.LastOutcome switch
        {
            SessionOutcome.Completed => "idle",
            SessionOutcome.Suspended => "suspended",
            SessionOutcome.Interrupted => "canceled",
            _ => "failed"
        };
        var canCheckpoint = !blocked && member.State != "canceled" && member.ForkKey != null;
        if (canCheckpoint)
        {
            lock (_gate)
            {
                var current = Get(snapshot.Id);
                canCheckpoint = !current.Members.Any(m => m.Id != id && m.ForkKey == member.ForkKey && m.State == "running");
            }
        }
        if (canCheckpoint)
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
            team = WakeWaitersLocked(team, notices, id);
        }
        foreach (var notice in notices) Dispatch(snapshot.Id, notice);
    }

    /// <summary>在持锁条件下唤醒 wait 等待者与目标已终态化的 ask 提问者。</summary>
    private TeamSnapshot WakeWaitersLocked(TeamSnapshot team, List<TeamNotice> notices, string? sourceId = null)
    {
        foreach (var waiter in team.Members.ToArray())
        {
            var latestWaiter = team.Members.FirstOrDefault(m => m.Id == waiter.Id);
            if (latestWaiter is not { State: "suspended", WaitCall: { } call }) continue;
            if (team.Inbox.FirstOrDefault(n => n.From == latestWaiter.Id && n.Delivery == "ask" && n.Id == call) is { } question)
            {
                if (question.To == "human") continue;
                var target = team.Members.FirstOrDefault(m => m.Id == question.To);
                if (target != null && target.State is not ("failed" or "canceled" or "ended")) continue;
                var reason = target == null
                    ? $"提问目标 {question.To} 已不在团队内。"
                    : $"提问目标 {target.Name} ({target.Id}) 已进入 {target.State} 状态（{(string.IsNullOrWhiteSpace(target.Result) ? "未返回结果" : target.Result)}），无法继续答复。";
                var reply = new TeamNotice(Key(), "host", latestWaiter.Id, reason, "reply", DateTimeOffset.UtcNow, call);
                team = Save(Replace(team with { Inbox = team.Inbox.Where(n => n.Id != question.Id).ToArray() },
                    latestWaiter with { State = "running", WaitingFor = null, WaitCall = null }), "intent", reply);
                notices.Add(reply);
                continue;
            }
            var targets = WaitTargets(team, latestWaiter.Id, latestWaiter.WaitingFor);
            if (targets.Any(Unsettled)) continue;
            var body = string.Join("\n", targets.Select(m => CanRoute(team, latestWaiter, m)
                ? $"{m.Name} ({m.Id}) · {m.State}：{m.Result}" : $"{m.Id}：连接已失效。"));
            var from = sourceId ?? latestWaiter.WaitingFor ?? "host";
            var notice = new TeamNotice(Key(), from, latestWaiter.Id, body, "reply", DateTimeOffset.UtcNow, call);
            team = Save(Replace(team, latestWaiter with { State = "running", WaitingFor = null, WaitCall = null }), "intent", notice);
            notices.Add(notice);
        }
        return team;
    }
}
