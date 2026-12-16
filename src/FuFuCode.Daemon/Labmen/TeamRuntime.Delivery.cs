using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Serialize the short receiver handoff with cancellation, never session loading or waiting for K1.
    private readonly SemaphoreSlim _handoff = new(1, 1);

    internal void Recover()
    {
        _shutdown.Token.Register(StopWaitTimers);
        var teams = List();
        lock (_gate)
        {
            // Restart never grants a closed team permission to wake the model. Its original
            // absolute deadlines are reconciled on the next interactive resume instead.
            foreach (var team in teams)
                if (!team.RunsWithoutWindow && team.Members.Any(m => m.State == "suspended"))
                    _pausedWaitTeams.Add(team.Id);
        }
        foreach (var team in teams) _ = RecoverAsync(team);
    }

    private async Task RecoverAsync(TeamSnapshot team)
    {
        try
        {
            // Never let a replayed intent jump the lifetime barrier or precede the unknown-effect check.
            if (team.RunsWithoutWindow) await SetLifetimeAsync(team.Id, "resume").ConfigureAwait(false);
            foreach (var notice in _store.Pending(team.Id))
            {
                // For a human the intent already committed the inbox entry.
                if (notice.To == "human")
                {
                    lock (_gate) Save(Get(team.Id), "delivered", notice);
                }
                else if (IsPassiveDelivery(notice.Delivery) || Member(Get(team.Id), notice.To).State != "suspended")
                    Dispatch(team.Id, notice);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { _services.Log.Write($"Recover {team.Id}: {ex.Message}"); }
    }

    private void Dispatch(string teamId, TeamNotice notice)
    {
        _ = Task.Run(async () =>
        {
            try { await DeliverAsync(teamId, notice, _shutdown.Token).ConfigureAwait(false); }
            catch (Exception) when (_shutdown.IsCancellationRequested) { }
            catch (Exception ex) { _services.Log.Write($"Labmen delivery {notice.Id}: {ex.Message}"); }
        });
    }

    private async Task<bool> AwaitSuspensionAsync(string teamId, HubSession session, KernelEventLog log,
        TeamNotice notice, CancellationToken token)
    {
        var call = Require(notice.InReplyTo);
        var history = log.Read();
        bool Ready() => log.PendingSuspensions.Any(e => e.Call?.Id == call);
        if (Ready() || history.Any(e => e.Inbound?.Id == notice.DeliveryId)) return true;
        // A different batch can reuse the same call ID. Only the receipt of THIS reply is evidence
        // of prior delivery. Subscribe after the watermark and relinquish the pin on stop/settle.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var stream = log.Subscribe(history.LastOrDefault()?.Sequence ?? 0, cancel.Token).GetAsyncEnumerator();
        var next = stream.MoveNextAsync().AsTask();
        try
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (!_store.IsPending(teamId, notice.DeliveryId)) return false;
                    changed = _changed.Task;
                }
                if (Ready()) return true;
                if (!session.State.Busy && !next.IsCompleted)
                    throw new InvalidOperationException("未找到等待该答复的工具调用，已停止自动恢复。");
                if (await Task.WhenAny(next, changed).ConfigureAwait(false) != next) continue;
                if (!await next.ConfigureAwait(false)) return false;
                var entry = stream.Current;
                if (entry.Inbound?.Id == notice.DeliveryId || entry.Kind == "suspended" && entry.Call?.Id == call) return true;
                next = stream.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            cancel.Cancel();
            try { await next.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    // Until a running tool writes its receipt, the same event prefix can also describe a crashed
    // worker. A live turn can accept a reply without recovery. Detached workers own only their IDs.
    private static bool HasUnownedEffects(HubSession session, NativeCSharpChatSession native)
    {
        var state = session.State; // HubSession.Busy also includes our own pin.
        if (state.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle) return false;
        var facts = native.TerminalFacts;
        return facts.Unknown.Any(id => !state.BackgroundCommands.Any(command => command.Id == id)) ||
            facts.ProcessesWithoutObservedExit.Count != 0 && state.BackgroundCommands.Count == 0;
    }

    private async Task DeliverAsync(string teamId, TeamNotice notice, CancellationToken token)
    {
        try
        {
            var snapshot = Get(teamId);
            var target = Member(snapshot, notice.To);
            if (CannotAct(target)) return;
            var authority = notice.From switch
            {
                "human" => InboundAuthority.Human,
                "host" => InboundAuthority.Host,
                _ when notice.From == target.OperatorId || target.Identity?.OperatorChain.Contains(notice.From) == true => InboundAuthority.Operator,
                _ => InboundAuthority.Agent
            };
            var delivery = notice.Delivery switch
            {
                "wake" => InboundDelivery.Wake,
                "reply" => InboundDelivery.Reply,
                "passive" or "passive_in_turn" => InboundDelivery.Passive,
                "send" or "followup" => InboundDelivery.Followup,
                "steer" or "ask" => InboundDelivery.Steer,
                _ => throw new InvalidOperationException("未知投递方式。")
            };
            var isUpwardSend = notice.Delivery == "send" && authority == InboundAuthority.Agent &&
                snapshot.Members.FirstOrDefault(m => m.Id == notice.From)?.OperatorId == target.Id;
            var safePoint = notice.Delivery == "passive_in_turn" ||
                isUpwardSend && CurrentReportSettings().EffectiveBusyOperatorSend == FuFuCode.Core.TeamReportSettings.SendInTurn;
            var (session, lease) = await _hub.AcquireAsync(target.Id, token).ConfigureAwait(false);
            using var pin = lease;
            if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log } native)
                throw new NotSupportedException("当前会话不支持团队投递。");
            if (delivery == InboundDelivery.Reply)
            {
                if (!await AwaitSuspensionAsync(teamId, session, log, notice, token).ConfigureAwait(false)) return;
                if (HasUnownedEffects(session, native))
                    throw new InvalidOperationException("存在未知外部效应，停止自动唤醒。");
            }

            await _handoff.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (CannotAct(Member(Get(teamId), target.Id)) ||
                    !_store.IsPending(teamId, notice.DeliveryId)) return;
                // A window may have closed after the intent was committed but before the K1
                // handoff. Keep the same pending delivery ID for resume, without touching asks.
                if (delivery == InboundDelivery.Reply && log.PendingSuspensions.Any(e =>
                    e.Call?.Id == notice.InReplyTo && e.Call?.Name == CapabilityNames.Team))
                {
                    lock (_gate)
                        if (_pausedWaitTeams.Contains(teamId)) return;
                }
                if (delivery != InboundDelivery.Passive) PrepareTurn(session);
                await session.DeliverAsync(new KernelInbound(notice.DeliveryId, notice.From, notice.Body, authority,
                    delivery, notice.InReplyTo, notice.Refs,
                    External: IsPassiveDelivery(notice.Delivery) && authority != InboundAuthority.Agent)
                {
                    SafePoint = safePoint
                }).ConfigureAwait(false);
                lock (_gate)
                {
                    var team = Get(teamId);
                    var member = Member(team, target.Id);
                    // The intent already retired its wait. A new model batch may have started
                    // immediately on receipt and reused the provider call ID; never clear it here.
                    if (delivery != InboundDelivery.Passive && member.WaitingFor == null && member.WaitCall == null &&
                        member.State is "idle" or "suspended" or "running")
                    {
                        if (log.IsBlocked) member = member with { State = "suspended" };
                        else if (session.State.Busy) member = member with { State = "running" };
                    }
                    Save(Replace(team, member), "delivered", notice);
                }
            }
            finally { _handoff.Release(); }
        }
        catch (Exception) when (token.IsCancellationRequested || _shutdown.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _services.Log.Write($"Labmen delivery {notice.Id}: {ex.Message}");
            var wakeups = new List<TeamNotice>();
            lock (_gate)
            {
                if (_store.Get(teamId) is not { } team) return;
                var member = Member(team, notice.To);
                if (IsTerminated(member) || !_store.IsPending(teamId, notice.DeliveryId)) return;
                var nextRevision = member.OperatorId != null && !member.IsScribe
                    ? member.ResultRevision + 1 : member.ResultRevision;
                team = Save(Replace(team, member with { State = "failed", Result = ex.Message,
                    ResultRevision = nextRevision, WaitingFor = null, WaitCall = null, WaitDeadline = null }), "failed", notice);
                DisarmWaitLocked(member.Id);
                WakeWaitersLocked(team, wakeups, member.Id);
            }
            foreach (var wake in wakeups) Dispatch(teamId, wake);
        }
    }

    private async Task<TeamResult> StopAsync(string teamId, string id, string? actor, CancellationToken token)
    {
        var subtree = new HashSet<string>(StringComparer.Ordinal) { id };
        var suspendedWaitersToUnblock = new List<string>();
        var wakeups = new List<TeamNotice>();
        await _creation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _handoff.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    var team = Get(teamId);
                    var target = Member(team, id);
                    if (actor != null && (!Allowed(Member(team, actor), AgentGrants.StopDescendants) ||
                        target.OperatorId == null || target.OperatorId != actor && target.Identity?.OperatorChain.Contains(actor) != true))
                        throw new UnauthorizedAccessException("只能停止已获授权的下属子树。");

                    var children = team.Members.ToLookup(m => m.OperatorId);
                    var queue = new Queue<string>();
                    queue.Enqueue(id);
                    while (queue.TryDequeue(out var parent))
                        foreach (var child in children[parent])
                            if (subtree.Add(child.Id)) queue.Enqueue(child.Id);
                    // A reply intent clears WaitCall before delivery. Cancellation can still
                    // win this handoff, even if the receiver was evicted in the meantime.
                    var pendingReplies = _store.Pending(teamId).Where(n => n.Delivery == "reply").Select(n => n.To).ToHashSet();
                    foreach (var m in team.Members)
                        if (subtree.Contains(m.Id) && (m.WaitCall != null || pendingReplies.Contains(m.Id)))
                            suspendedWaitersToUnblock.Add(m.Id);
                    var stoppedRoot = IsRoot(target);
                    team = team with
                    {
                        Inbox = team.Inbox.Where(n => !(n.Delivery is "ask" or "approval" && subtree.Contains(n.From))).ToArray(),
                        Members = team.Members.Select(m => !subtree.Contains(m.Id) ? m
                            : IsRoot(m) ? (m.State == "ended" ? m : m with { State = "idle", WaitingFor = null, WaitCall = null, WaitDeadline = null })
                            : m.State is not ("ended" or "failed")
                                ? m with { State = "canceled", WaitingFor = null, WaitCall = null, WaitDeadline = null } : m).ToArray(),
                    };
                    team = Save(team, stoppedRoot ? "root-stopped" : "canceled");
                    foreach (var canceled in subtree) DisarmWaitLocked(canceled);
                    WakeWaitersLocked(team, wakeups, id);
                }
            }
            finally { _handoff.Release(); }
        }
        finally { _creation.Release(); }

        // Once cancellation is durable, a disconnect must not leave half the subtree running.
        await Task.WhenAll(subtree.Select(memberId => _hub.FindLive(memberId)?.StopAsync() ?? Task.CompletedTask))
            .ConfigureAwait(false);
        foreach (var memberId in subtree)
        {
            var live = _hub.FindLive(memberId);
            if (live is null && suspendedWaitersToUnblock.Contains(memberId))
            {
                try
                {
                    var (acquired, pin) = await _hub.AcquireAsync(memberId, _shutdown.Token).ConfigureAwait(false);
                    using (pin) ClearNonLifetimeSuspensions(acquired, teamId);
                }
                catch (Exception ex) { _services.Log.Write($"Cancel wait {memberId}: {ex.Message}"); }
                continue;
            }
            if (live is not null) ClearNonLifetimeSuspensions(live, teamId);
        }
        foreach (var wake in wakeups) Dispatch(teamId, wake);
        return new([View(Get(teamId), actor)]);
    }

    private void ClearNonLifetimeSuspensions(HubSession session, string teamId)
    {
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log }) return;
        // Concurrent subtree stops can overlap after the durable cancellation. Serialize the
        // final read-and-close so both cannot append a receipt for the same suspended batch.
        lock (_gate)
        {
            foreach (var pending in log.PendingSuspensions)
            {
                if (pending.Call is not { Id: { Length: > 0 } callId } || pending.Call.Name == LifetimeWait) continue;
                log.Append(new("resumed", Call: pending.Call, Detail: teamId, Result: new(callId, false, "等待已停止。"))
                    { BatchId = pending.BatchId });
            }
        }
    }
}
