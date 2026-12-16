using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Timers are hints only. The journal owns the absolute deadline and the wait -> reply
    // transition. No task, turn slot, session pin or tool cancellation token survives a wait.
    private readonly Dictionary<string, Timer> _waitTimers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pausedWaitTeams = new(StringComparer.Ordinal);

    private void StopWaitTimers()
    {
        lock (_gate)
        {
            foreach (var timer in _waitTimers.Values) timer.Dispose();
            _waitTimers.Clear();
        }
    }

    private void DisarmWaitLocked(string memberId)
    {
        if (_waitTimers.Remove(memberId, out var timer)) timer.Dispose();
    }

    private void ArmWaitLocked(string teamId, TeamMember member)
    {
        if (member is not { State: "suspended", WaitCall: not null, WaitDeadline: { } deadline } ||
            _shutdown.IsCancellationRequested || _pausedWaitTeams.Contains(teamId)) return;
        var id = member.Id;
        if (!_waitTimers.TryGetValue(id, out var timer))
        {
            // Don't retain an invocation's AsyncLocals until an arbitrarily distant deadline.
            using var flow = ExecutionContext.SuppressFlow();
            _waitTimers[id] = timer = new Timer(_ => CheckWaitDeadline(teamId, id), null, Timeout.Infinite, Timeout.Infinite);
        }
        // timeoutSeconds is an Int32 count of seconds, not milliseconds. Re-arm long waits
        // in representable pieces and round up so the timer cannot report an early timeout.
        var milliseconds = Math.Ceiling((deadline - DateTimeOffset.UtcNow).TotalMilliseconds);
        timer.Change((int)Math.Clamp(milliseconds, 0, int.MaxValue), Timeout.Infinite);
    }

    private void CheckWaitDeadline(string teamId, string id)
    {
        try
        {
            TeamNotice? reply;
            lock (_gate)
            {
                // Dispose does not retract an already queued callback. Re-read the current
                // call even when this member or provider has reused an earlier call ID.
                if (_shutdown.IsCancellationRequested || !_waitTimers.ContainsKey(id)) return;
                var team = Get(teamId);
                var member = Member(team, id);
                if (member is not { State: "suspended", WaitCall: not null, WaitDeadline: { } deadline })
                {
                    DisarmWaitLocked(id);
                    return;
                }
                if (deadline > DateTimeOffset.UtcNow)
                {
                    ArmWaitLocked(teamId, member);
                    return;
                }
                CompleteWaitLocked(team, member, null, false, out reply);
            }
            if (reply != null) Dispatch(teamId, reply);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { _services.Log.Write($"Labmen wait deadline {id}: {ex.Message}"); }
    }

    // Only team wait reaches this path. Blocking asks use their inbox entry, never a clock.
    // If the target is already settled when we acquire the journal lock, its result wins.
    private TeamSnapshot CompleteWaitLocked(TeamSnapshot team, TeamMember waiter, string? sourceId,
        bool deferAdmission, out TeamNotice? dispatch)
    {
        dispatch = null;
        var targets = WaitTargets(team, waiter.Id, waiter.WaitingFor);
        var now = DateTimeOffset.UtcNow;
        var pending = targets.Any(Unsettled);
        if (pending && (waiter.WaitDeadline == null || waiter.WaitDeadline > now)) return team;
        var body = pending
            ? $"等待 {waiter.WaitingFor ?? "所有下属"} 超时 (timeout)，未取消目标成员。"
            : string.Join("\n", targets.Select(m => CanRoute(team, waiter, m)
                ? $"{m.Name} ({m.Id}) · {m.State}：{m.Result}" : $"{m.Id}：连接已失效。"));
        var from = pending ? "host" : sourceId ?? waiter.WaitingFor ?? "host";
        var reply = new TeamNotice(Key(), from, waiter.Id, body, "reply", now, waiter.WaitCall);
        deferAdmission |= _pausedWaitTeams.Contains(team.Id);
        var resolved = waiter with { State = deferAdmission ? "suspended" : "running",
            WaitingFor = null, WaitCall = null, WaitDeadline = null };
        var updated = Replace(team, resolved);
        if (!pending)
            (updated, _) = MarkResultsSeen(updated, waiter.Id, targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
        team = Save(updated, "intent", reply);
        DisarmWaitLocked(waiter.Id);
        if (!deferAdmission) dispatch = reply;
        return team;
    }
}
