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
                if (!team.RunsWithoutWindow && TeamHooks.HasPendingWork(team))
                    _pausedWaitTeams.Add(team.Id);
            _routesReady = true;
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
        return facts.UnownedUnknown.Any(id => !state.BackgroundCommands.Any(command => command.Id == id)) ||
            facts.ProcessesWithoutObservedExit.Count != 0 && state.BackgroundCommands.Count == 0;
    }

    private static bool IsBlockingLabmenSuspension(KernelEvent entry) =>
        entry.Call is { Id.Length: > 0, Name: CapabilityNames.Team or CapabilityNames.Msg } &&
        entry.Result?.Suspension is { Blocking: true, BeforeApproval: false };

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
                "mcp" when notice is { ExternalOperatorRoot: { } root, Delivery: "send" or "steer" } &&
                    root == target.OperatorId => InboundAuthority.Operator,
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
                // A lifetime pause applies to *all* active deliveries, not only team(wait).
                // The intent retains its ID and is drained when the window barrier is lifted.
                if (delivery != InboundDelivery.Passive && HasWindowBarrier(teamId)) return;
                if (delivery != InboundDelivery.Passive && (!log.IsBlocked || delivery == InboundDelivery.Reply))
                    PrepareTurn(session);
                await session.DeliverAsync(new KernelInbound(notice.DeliveryId, notice.From, notice.Body, authority,
                    delivery, notice.InReplyTo, notice.Refs,
                    External: IsPassiveDelivery(notice.Delivery) && authority != InboundAuthority.Agent)
                {
                    SafePoint = safePoint,
                    ReplyRequested = notice.Delivery == "ask",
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
            var recordedFailure = false;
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
                recordedFailure = true;
            }
            if (recordedFailure)
            {
                if (notice.Delivery == "reply" && notice.InReplyTo is { Length: > 0 } replyCallId)
                    await ClearFailedReplySuspensionAsync(teamId, notice.To, replyCallId, ex.Message).ConfigureAwait(false);
                else if (_hub.FindLive(notice.To) is { } live)
                    live.EmitNotice("error", $"团队协作投递失败：{ex.Message}");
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
                    var openQuestions = team.Inbox.Where(n => n.Delivery is "ask" or "approval").Select(n => n.From).ToHashSet();
                    foreach (var m in team.Members)
                        if (subtree.Contains(m.Id) && (m.WaitCall != null || pendingReplies.Contains(m.Id) || openQuestions.Contains(m.Id)))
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

    private async Task ClearFailedReplySuspensionAsync(string teamId, string memberId, string callId, string reason)
    {
        if (_shutdown.IsCancellationRequested) return;
        try
        {
            var live = _hub.FindLive(memberId);
            IDisposable? pin = null;
            if (live is null)
                (live, pin) = await _hub.AcquireAsync(memberId, _shutdown.Token).ConfigureAwait(false);
            using (pin)
            {
                var cleared = false;
                if (live.Session.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog log })
                {
                    lock (_gate)
                    {
                        foreach (var pending in log.PendingSuspensions)
                        {
                            if (pending.Call is not { Id: var pendingId } || pendingId != callId ||
                                pending.Call.Name == LifetimeWait) continue;
                            log.Append(new("resumed", Call: pending.Call, Detail: teamId,
                                Result: new(callId, false, $"协作唤醒失败：{reason}"))
                            { BatchId = pending.BatchId });
                            cleared = true;
                        }
                    }
                }
                live.EmitNotice("error", $"团队协作唤醒失败：{reason}");
                if (cleared) live.RefreshState();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { _services.Log.Write($"Clear failed reply {memberId}/{callId}: {ex.Message}"); }
    }

    /// <summary>
    /// 解除已与 Labmen 脱节的历史悬空 team/msg 阻塞挂起（如旧版本投递失败仅标 failed 未清内核 PendingSuspensions）。
    /// 仅在会话空闲且既无 WaitCall、无未答 ask、无待投 reply 意图时生效，绝不打断有效等待。
    /// </summary>
    internal bool ReconcileOrphanSuspensions(HubSession session)
    {
        if (_shutdown.IsCancellationRequested) return false;
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log } || !log.IsBlocked)
            return false;
        if (session.Session.Chat.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle || session.State?.Busy == true)
            return false;
        var memberId = session.Info.Id;
        var reconciled = false;
        string? notice = null;
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested ||
                session.Session.Chat.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle ||
                session.State?.Busy == true)
                return false;
            var blocking = log.PendingSuspensions.Where(IsBlockingLabmenSuspension).ToArray();
            if (blocking.Length == 0) return false;
            var team = _store.ForMember(memberId);
            var member = team?.Members.FirstOrDefault(m => m.Id == memberId);
            var pending = team == null ? [] : _store.Pending(team.Id);
            foreach (var entry in blocking)
            {
                var callId = entry.Call!.Id;
                var stillOwned = member?.WaitCall == callId ||
                    team?.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId && n.Id == callId) == true ||
                    pending.Any(n => n.To == memberId && n.Delivery == "reply" && n.InReplyTo == callId);
                if (stillOwned) continue;
                var reason = member is { State: "failed", Result.Length: > 0 }
                    ? $"协作等待已结束（先前投递失败：{member.Result}）。请使用 team status / read_result 查看成员最新结果。"
                    : "协作等待已失效（无对应待答复记录），已自动解除阻塞。";
                log.Append(new("resumed", Call: entry.Call, Detail: team?.Id ?? "orphan-reconcile",
                    Result: new(callId, false, reason))
                { BatchId = entry.BatchId });
                reconciled = true;
                notice ??= reason;
            }
            if (reconciled && team != null && member != null && IsRoot(member) &&
                member.State is "failed" or "suspended" && member.WaitCall == null && !log.IsBlocked)
            {
                Save(Replace(team, member with { State = "idle", WaitingFor = null, WaitCall = null, WaitDeadline = null }),
                    "root-restored");
            }
        }
        if (reconciled)
        {
            _services.Log.Write($"Labmen orphan wait reconciled for {memberId}: {notice}");
            session.EmitNotice("info", notice!);
        }
        return reconciled;
    }

    /// <summary>用户主动对当前会话执行停止时，同步解除该会话自身的阻塞 team/msg 等待，不强杀子成员。</summary>
    internal async Task CancelMemberWaitAsync(HubSession session)
    {
        if (_shutdown.IsCancellationRequested) return;
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log }) return;
        var memberId = session.Info.Id;
        var hasWork = log.PendingSuspensions.Any(IsBlockingLabmenSuspension);
        if (!hasWork)
        {
            var probe = _store.ForMember(memberId);
            if (probe == null) return;
            var probed = probe.Members.FirstOrDefault(m => m.Id == memberId);
            if (probed == null || probed.WaitCall == null &&
                !probe.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId) &&
                !_store.Pending(probe.Id).Any(n => n.To == memberId && n.Delivery == "reply"))
                return;
        }
        var wakeups = new List<TeamNotice>();
        string? wakeupTeamId = null;
        await _handoff.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                var team = _store.ForMember(memberId);
                if (team != null && team.Members.FirstOrDefault(m => m.Id == memberId) is { } member)
                {
                    wakeupTeamId = team.Id;
                    var hasTeamWait = member.WaitCall != null ||
                        team.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId) ||
                        _store.Pending(team.Id).Any(n => n.To == memberId && n.Delivery == "reply") ||
                        log.PendingSuspensions.Any(IsBlockingLabmenSuspension);
                    if (hasTeamWait)
                    {
                        DisarmWaitLocked(memberId);
                        var nextState = member.State switch
                        {
                            "suspended" => IsRoot(member) ? "idle" : "canceled",
                            "failed" when IsRoot(member) => "idle",
                            _ => member.State
                        };
                        var updatedMember = member with
                        {
                            State = nextState,
                            WaitingFor = null,
                            WaitCall = null,
                            WaitDeadline = null
                        };
                        var updatedTeam = Replace(team with
                        {
                            Inbox = team.Inbox.Where(n => !(n.Delivery == "ask" && n.From == memberId)).ToArray()
                        }, updatedMember);
                        var cancelNotice = new TeamNotice(Key(), "host", memberId, "用户已停止等待。", "wait-canceled", DateTimeOffset.UtcNow);
                        updatedTeam = Save(updatedTeam, "wait-canceled", cancelNotice);
                        if (!IsRoot(updatedMember) && updatedMember.State == "canceled")
                            WakeWaitersLocked(updatedTeam, wakeups, memberId);
                    }
                }
                foreach (var pending in log.PendingSuspensions)
                {
                    if (!IsBlockingLabmenSuspension(pending)) continue;
                    log.Append(new("resumed", Call: pending.Call, Detail: wakeupTeamId ?? "stop",
                        Result: new(pending.Call!.Id, false, "等待已停止。"))
                    { BatchId = pending.BatchId });
                }
            }
        }
        finally { _handoff.Release(); }
        if (wakeupTeamId != null)
            foreach (var wake in wakeups) Dispatch(wakeupTeamId, wake);
    }
}
