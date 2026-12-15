using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Serialize the short receiver handoff with cancellation, never session loading or waiting for K1.
    private readonly SemaphoreSlim _handoff = new(1, 1);

    internal void Recover()
    {
        foreach (var team in List())
            foreach (var notice in _store.Pending(team.Id))
            {
                // For a human the intent already committed the inbox entry.
                if (notice.To == "human")
                {
                    lock (_gate) Save(Get(team.Id), "delivered", notice);
                }
                else Dispatch(team.Id, notice);
            }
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

    private static async Task AwaitSuspensionAsync(KernelEventLog log, TeamNotice notice, CancellationToken token)
    {
        // The reply may race the asking tool batch. On replay this reply may already have resumed it.
        var call = Require(notice.InReplyTo);
        if (log.PendingSuspensions.Any(e => e.Call?.Id == call) ||
            log.Read().Any(e => e.Kind == "resumed" && e.Call?.Id == call)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await foreach (var entry in log.Subscribe(token: deadline.Token).ConfigureAwait(false))
            if (entry.Inbound?.Id == notice.Id || entry.Kind is "suspended" or "resumed" && entry.Call?.Id == call) return;
    }

    private async Task DeliverAsync(string teamId, TeamNotice notice, CancellationToken token)
    {
        try
        {
            var target = Member(Get(teamId), notice.To);
            if (target.State is "canceled" or "ended" or "failed") return;
            var authority = notice.From switch
            {
                "human" => InboundAuthority.Human,
                "host" => InboundAuthority.Host,
                _ when notice.From == target.OperatorId => InboundAuthority.Operator,
                _ => InboundAuthority.Agent
            };
            var delivery = notice.Delivery switch
            {
                "wake" => InboundDelivery.Wake,
                "reply" => InboundDelivery.Reply,
                "passive" => InboundDelivery.Passive,
                "send" or "followup" => InboundDelivery.Followup,
                "steer" or "ask" => InboundDelivery.Steer,
                _ => throw new InvalidOperationException("未知投递方式。")
            };
            var (session, lease) = await _hub.AcquireAsync(target.Id, token).ConfigureAwait(false);
            using var pin = lease;
            if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log })
                throw new NotSupportedException("当前会话不支持团队投递。");
            if (delivery == InboundDelivery.Reply)
                await AwaitSuspensionAsync(log, notice, token).ConfigureAwait(false);

            await _handoff.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Member(Get(teamId), target.Id).State is "canceled" or "ended" or "failed" ||
                    !_store.Pending(teamId).Any(n => n.Id == notice.Id)) return;
                await session.DeliverAsync(new KernelInbound(notice.Id, notice.From, notice.Body, authority,
                    delivery, notice.InReplyTo, notice.Refs, External: notice.Delivery == "passive")).ConfigureAwait(false);
                lock (_gate)
                {
                    var team = Get(teamId);
                    var member = Member(team, target.Id);
                    if (delivery == InboundDelivery.Reply && member.WaitCall == notice.InReplyTo)
                        member = member with { WaitingFor = null, WaitCall = null };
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
                var team = Get(teamId);
                var member = Member(team, notice.To);
                if (member.State is "canceled" or "ended" || !_store.Pending(teamId).Any(n => n.Id == notice.Id)) return;
                team = Save(Replace(team, member with { State = "failed", Result = ex.Message, WaitingFor = null, WaitCall = null }),
                    "failed", notice);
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
                    foreach (var m in team.Members)
                        if (subtree.Contains(m.Id) && m.State == "suspended" && m.WaitCall != null)
                            suspendedWaitersToUnblock.Add(m.Id);
                    team = team with
                    {
                        Inbox = team.Inbox.Where(n => !(n.Delivery == "ask" && subtree.Contains(n.From))).ToArray(),
                        Members = team.Members.Select(m => subtree.Contains(m.Id) && m.State is not ("ended" or "failed")
                            ? m with { State = "canceled", WaitingFor = null, WaitCall = null } : m).ToArray(),
                    };
                    team = Save(team, "canceled");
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
                    var (acquired, pin) = await _hub.AcquireAsync(memberId, token).ConfigureAwait(false);
                    using (pin) ClearNonLifetimeSuspensions(acquired, teamId);
                }
                catch { }
                continue;
            }
            if (live is not null) ClearNonLifetimeSuspensions(live, teamId);
        }
        foreach (var wake in wakeups) Dispatch(teamId, wake);
        return new([View(Get(teamId), actor)]);
    }

    private static void ClearNonLifetimeSuspensions(HubSession session, string teamId)
    {
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log }) return;
        foreach (var pending in log.PendingSuspensions)
        {
            if (pending.Call is not { Id: { Length: > 0 } callId } || pending.Call.Name == LifetimeWait) continue;
            log.Append(new("resumed", Call: pending.Call, Detail: teamId, Result: new(callId, false, "等待已停止。")));
        }
    }
}
