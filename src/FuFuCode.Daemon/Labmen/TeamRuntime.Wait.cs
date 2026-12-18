using System.Diagnostics;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Pending answers still block a wait, but only an active turn consumes dispatch quota.
    internal static bool OccupiesSlot(TeamMember member) => member.State == "running";
    private static bool Unsettled(TeamMember member) => member.State is "running" or "suspended" or "waiting";

    private InvalidOperationException Deadlock(string id, string from, string target)
    {
        var notice = new TeamNotice(Key(), "host", from, $"等待 {target} 会形成循环，已拒绝。", "deadlock", DateTimeOffset.UtcNow);
        var current = Get(id);
        Save(current with { Inbox = [.. current.Inbox, notice] }, "deadlock", notice);
        return new InvalidOperationException(notice.Body);
    }

    private static TeamMember[] WaitTargets(TeamSnapshot team, string? actor, string? target) =>
        target != null ? [Member(team, target)] : team.Members.Where(m =>
            actor == null ? m.OperatorId != null : m.OperatorId == actor).ToArray();

    // A wait without memberId depends on every unsettled direct child. Treat those implicit edges
    // exactly like an ask, but do not mistake a diamond in the dependency graph for a cycle.
    internal static bool WouldDeadlock(TeamSnapshot team, string waiter, IEnumerable<string> targets)
    {
        var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var children = team.Members.Where(Unsettled).ToLookup(m => m.OperatorId);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(targets);
        while (pending.TryPop(out var id))
        {
            if (id == waiter) return true;
            if (!visited.Add(id) || !members.TryGetValue(id, out var next)) continue;
            if (next.WaitingFor != null) pending.Push(next.WaitingFor);
            else if (next.WaitCall != null)
                foreach (var child in children[id]) pending.Push(child.Id);
        }
        return false;
    }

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
                if (!targets.Any(Unsettled))
                {
                    if (actor != null)
                    {
                        var (marked, seenChanged) = MarkResultsSeen(team, actor,
                            targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
                        if (seenChanged) team = Save(marked, "result-cursor");
                    }
                    return new([View(team, actor)]);
                }
                if (waiter != null)
                {
                    if (waiter.WaitCall != null || waiter.WaitingFor != null || IsTerminated(waiter))
                        throw new InvalidOperationException("成员已结束或已有等待中的调用。");
                    if (WouldDeadlock(team, waiter.Id, targets.Where(Unsettled).Select(t => t.Id)))
                        throw Deadlock(team.Id, waiter.Id, command.MemberId ?? "所有下属");
                    // K1 records the suspension after this tool returns. Delivery waits for that record.
                    waiter = waiter with { State = "suspended", WaitCall = Require(command.Id),
                        WaitingFor = command.MemberId, WaitDeadline = command.TimeoutSeconds is { } timeout
                            ? DateTimeOffset.UtcNow.AddSeconds(timeout) : null };
                    Save(Replace(team, waiter), "wait");
                    ArmWaitLocked(id, waiter);
                    return new([], "suspended");
                }
                changed = _changed.Task;
            }
            if (command.TimeoutSeconds is not { } seconds) await changed.WaitAsync(token).ConfigureAwait(false);
            else
            {
                var remaining = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("等待团队超时。");
                // WaitAsync's timer takes milliseconds. A large explicit duration is not an early timeout.
                var slice = TimeSpan.FromMilliseconds(int.MaxValue);
                try { await changed.WaitAsync(remaining > slice ? slice : remaining, token).ConfigureAwait(false); }
                catch (TimeoutException) when (remaining > slice) { }
            }
        }
    }

    internal Task SettledAsync(HubSession session) => SettleTurnAsync(session, null, 0);

    private async Task SettleTurnAsync(HubSession session, SessionOutcome? recovered, long terminalSequence)
    {
        if (_shutdown.IsCancellationRequested) return;
        var id = session.Info.Id;
        var snapshot = _store.ForMember(id);
        if (snapshot == null) return;
        var member = Member(snapshot, id);
        var state = session.State;
        if (state.Busy || member.State == "ended") return;
        var log = (session.Session.Chat as NativeCSharpChatSession)?.KernelEvents as KernelEventLog;
        var blocked = log?.IsBlocked == true;
        var recent = log?.Read(member.SettledThrough);
        if (recovered == null) terminalSequence = recent?.LastOrDefault(e => e.Kind == "settled")?.Sequence ?? 0;
        if (log != null && terminalSequence <= member.SettledThrough) return;
        var start = recent?.LastOrDefault(e => e.Kind == "turn-started")?.Sequence ?? 0;
        var result = blocked ? null : recent == null ? session.RunSummary().LastAssistantText :
            recent.LastOrDefault(e => e.Sequence > start && e.Sequence <= terminalSequence &&
                e.Message?.Role == PureAgentRole.Assistant)?.Message?.Content ?? "";
        var status = blocked ? "suspended" : (recovered ?? state.LastOutcome) switch
        {
            SessionOutcome.Completed => "idle",
            SessionOutcome.Suspended => "suspended",
            SessionOutcome.Interrupted => IsRoot(member) ? "idle" : "canceled",
            _ => "failed"
        };
        var canCheckpoint = !blocked && !IsTerminated(member) && member.ForkKey != null;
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

        var outputWarning = status == "idle" ? TeamOutput.Validate(result, member.OutputSchema, member.SchemaMode) : null;
        if (outputWarning != null && member.SchemaMode == MemberSchemaMode.Strict) status = "failed";
        var notices = new List<TeamNotice>();
        TeamSnapshot settled;
        var reportSettings = CurrentReportSettings();
        var hasWakeScript = _services.Manager.Settings.Current.TeamSchedule?.WakeSource != null;
        var wake = !blocked && !IsTerminated(member) && hasWakeScript &&
            await RequestWakeAsync(snapshot, ChargeUsage(member, recent, terminalSequence) with
                { State = status, Result = result, OutputWarning = outputWarning }).ConfigureAwait(false);
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || session.State.Busy) return;
            var team = Get(snapshot.Id);
            member = Member(team, id);
            if (member.State == "ended" || log != null && terminalSequence <= member.SettledThrough) return;
            if (recovered != null && (member.State != "suspended" || log!.IsBlocked ||
                log.Read(terminalSequence).Any(IsNewWork))) return;
            member = ChargeUsage(member, recent, terminalSequence) with { SettledThrough = terminalSequence };
            var wasCanceled = !IsRoot(member) && member.State == "canceled";
            if (wasCanceled) status = "canceled";
            else if (blocked)
            {
                // A reply may already have unblocked the batch while we were reading the log.
                if (log?.IsBlocked != true) return;
                team = Save(Replace(team, member with { State = "suspended" }), "suspended");
                // The last child or the deadline may have won before K1 committed this suspension.
                if (member.WaitCall is { } waiting && !team.Inbox.Any(n => n.From == id && n.Delivery == "ask" && n.Id == waiting))
                {
                    CompleteWaitLocked(team, member, "host", false, out var notice);
                    if (notice != null) Dispatch(team.Id, notice);
                }
                return;
            }

            var nextRevision = member.OperatorId != null && !member.IsScribe && !wasCanceled
                ? member.ResultRevision + 1 : member.ResultRevision;
            member = member with { State = status, Result = result, OutputWarning = outputWarning,
                ResultRevision = nextRevision, WaitingFor = null, WaitCall = null, WaitDeadline = null };
            team = Replace(team, member);
            if (member.OperatorId is { } parent)
            {
                var summary = string.IsNullOrWhiteSpace(result) ? status : result;
                if (outputWarning != null) summary = $"{outputWarning}\n{summary}";
                var report = new TeamNotice(Key(), id, parent, summary,
                    "result", DateTimeOffset.UtcNow);
                team = team with { Inbox = [.. team.Inbox, report] };
                var owner = Member(team, parent);
                if (!CannotAct(owner) && owner.WaitCall == null && !wasCanceled && !member.IsScribe)
                {
                    var deliveryMode = reportSettings.EffectiveCompletionDelivery;
                    var wantFollowup = hasWakeScript ? wake : deliveryMode == FuFuCode.Core.TeamReportSettings.DeliveryFollowup;
                    var followup = wantFollowup && MayWake(team, member, owner);
                    if (followup)
                    {
                        member = member with { ResultSeenRevision = nextRevision };
                        team = Replace(Replace(team, member), owner with { State = "running" });
                        notices.Add(report with { Delivery = "followup" });
                    }
                    else if (deliveryMode == FuFuCode.Core.TeamReportSettings.DeliveryPassive)
                    {
                        member = member with { ResultSeenRevision = nextRevision };
                        team = Replace(team, member);
                        notices.Add(report with { Delivery = "passive" });
                    }
                }
            }
            team = Save(team, "settled", intents: notices.Count == 0 ? null : notices.ToArray());
            DisarmWaitLocked(id);
            settled = WakeWaitersLocked(team, notices, id);
        }
        foreach (var notice in notices) Dispatch(snapshot.Id, notice);
        await ReviewSettlementAsync(settled).ConfigureAwait(false);
    }

    /// <summary>在持锁条件下唤醒 wait 等待者与目标已终态化的 ask 提问者。</summary>
    private TeamSnapshot WakeWaitersLocked(TeamSnapshot team, List<TeamNotice> notices, string? sourceId = null,
        bool deferAdmission = false)
    {
        deferAdmission |= _pausedWaitTeams.Contains(team.Id);
        team = SettleQuestionsLocked(team, notices, deferAdmission);
        foreach (var waiter in team.Members)
        {
            if (waiter is not { State: "suspended", WaitCall: { } call } ||
                team.Inbox.Any(n => n.From == waiter.Id && n.Delivery == "ask" && n.Id == call)) continue;
            team = CompleteWaitLocked(team, waiter, sourceId, deferAdmission, out var notice);
            if (notice != null) notices.Add(notice);
        }
        return team;
    }

    private TeamSnapshot SettleQuestionsLocked(TeamSnapshot team, List<TeamNotice> notices, bool deferAdmission)
    {
        // The inbox, not WaitCall, owns questions: a non-blocking ask can outlive its turn
        // and even coexist with a different blocking wait. Never clear that other wait.
        foreach (var question in team.Inbox.Where(n => n.Delivery == "ask" && n.To != "human"))
        {
            var target = team.Members.FirstOrDefault(m => m.Id == question.To);
            var asker = Member(team, question.From);
            var active = target != null && target.State is not ("failed" or "canceled" or "ended");
            if (active && !CannotAct(asker) && CanRoute(team, target!, asker)) continue;
            team = team with { Inbox = team.Inbox.Where(n => n.DeliveryId != question.DeliveryId).ToArray() };
            if (CannotAct(asker))
            {
                team = Save(team, "interaction-closed");
                continue;
            }
            var reason = target == null ? $"提问目标 {question.To} 已不在团队内。"
                : active ? $"提问目标 {target.Id} 的答复连接已失效，无法继续答复。"
                : $"提问目标 {target.Id} 已进入 {target.State} 状态，无法继续答复。";
            var reply = new TeamNotice(Key(), "host", asker.Id, reason, "reply", DateTimeOffset.UtcNow, question.Id);
            if (asker.WaitCall == question.Id)
                asker = asker with { WaitingFor = null, WaitCall = null, WaitDeadline = null };
            if (asker.WaitCall == null) asker = asker with { State = deferAdmission ? "suspended" : "running" };
            team = Save(Replace(team, asker), "intent", reply);
            if (!deferAdmission) notices.Add(reply);
        }
        return team;
    }
}
