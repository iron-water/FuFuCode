using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private readonly Dictionary<(string Team, string Sender, string Receiver), Queue<long>> _routeTimes = [];

    private Task<TeamResult> RouteAsync(string teamId, TeamCommand command, string? actor, CancellationToken token, bool external = false)
    {
        var body = Require(command.Body);
        var ask = command.Action == "ask";
        TeamSnapshot team;
        TeamNotice notice;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            team = Get(teamId);
            var sender = actor == null ? null : Member(team, actor);
            var from = external ? "mcp" : sender?.Id ?? "human";
            TeamNotice? question = null;
            if (command.Action == "reply")
            {
                var callId = Require(command.InReplyTo);
                var matches = team.Inbox.Where(n => n.Delivery == "ask" && (n.Id == callId || n.ReceiptId == callId) &&
                    (command.MemberId == null || n.From == command.MemberId)).Take(2).ToArray();
                if (matches.Length != 1) throw new InvalidOperationException(matches.Length == 0 ? "问题不存在或已答复。" : "调用编号不唯一，请指定问题的 receiptId。");
                question = matches[0];
                if (actor != null && actor != question.To || command.MemberId != null && command.MemberId != question.From)
                    throw new UnauthorizedAccessException("答复与原问题的收发方不符。");
            }
            else if (command.InReplyTo != null) throw new ArgumentException("只有 reply 可以指定 inReplyTo。");

            var to = question?.From ?? Require(command.MemberId);
            if (to == "human" && sender?.OperatorId is { } upstream && !Allowed(sender, AgentGrants.Escalate))
                to = upstream;
            var target = to == "human" ? null : Member(team, to);
            if (from == to) throw new InvalidOperationException("不能向自己发送消息。");
            if (sender != null && CannotAct(sender) || target != null && CannotAct(target))
                throw new InvalidOperationException("成员已结束。");
            if (sender != null && !CanRoute(team, sender, target))
                throw new UnauthorizedAccessException("没有有效的通讯连接。");

            if (ask && sender != null && target != null && !CanRoute(team, target, sender))
                throw new UnauthorizedAccessException("对方没有可用的答复连接。");
            if (external && (command.Action is not ("send" or "steer") || sender is not { OperatorId: null } ||
                target?.OperatorId != sender.Id || sender.Identity?.Permissions.Dispatch is not { Enabled: true, AllowAttach: true }))
                throw new UnauthorizedAccessException("外部操作者未获当前团队或目标的授权。");
            var delivery = command.Action;
            var passiveSend = false;
            if (command.Action == "send" && sender != null && target != null && sender.OperatorId == target.Id && IsRoot(target))
            {
                var reports = CurrentReportSettings();
                if (reports.EffectiveIdleRootSend == FuFuCode.Core.TeamReportSettings.IdleRootPassive)
                {
                    passiveSend = true;
                    delivery = reports.EffectiveBusyOperatorSend == FuFuCode.Core.TeamReportSettings.SendInTurn
                        ? "passive_in_turn" : "passive";
                }
            }
            var id = ask ? Require(command.Id) : Key();
            notice = new(id, from, to, body, delivery, DateTimeOffset.UtcNow, question?.Id, command.Refs, ReceiptId: ask ? Key() : null)
            {
                ExternalOperatorRoot = external ? sender!.Id : null
            };
            if (ask)
            {
                if (sender == null) throw new ArgumentException("ask 需要成员的内核调用。");
                if (team.Inbox.Any(n => n.Delivery == "ask" && n.Id == id && n.From == from)) throw new InvalidOperationException("问题编号重复。");
                // Both kinds suspend a kernel call, but only a blocking ask creates a wait edge.
                if (command.Blocking)
                {
                    if (sender.WaitCall != null || sender.WaitingFor != null)
                        throw new InvalidOperationException("成员已有阻塞等待。");
                    if (WouldDeadlock(team, from, [to])) throw Deadlock(teamId, from, to);
                    team = Replace(team, sender with { State = "suspended", WaitCall = id, WaitingFor = to, WaitDeadline = null });
                }
            }
            if (question != null)
            {
                team = team with { Inbox = team.Inbox.Where(n => n.DeliveryId != question.DeliveryId).ToArray() };
                if (target != null && target.WaitCall == question.Id)
                    target = target with { WaitCall = null, WaitingFor = null, WaitDeadline = null };
            }
            if (ask || target == null) team = team with { Inbox = [.. team.Inbox, notice] };
            if (target != null && target.WaitCall == null && !passiveSend)
                team = Replace(team, target with { State = _pausedWaitTeams.Contains(teamId) ? "suspended" : "running" });

            var route = (teamId, from, to);
            if (!_routeTimes.TryGetValue(route, out var times)) _routeTimes[route] = times = new();
            var now = TimeProvider.System.GetTimestamp();
            while (times.TryPeek(out var first) && TimeProvider.System.GetElapsedTime(first, now) >= TimeSpan.FromMinutes(1))
                times.Dequeue();
            if (times.Count >= 30) throw new InvalidOperationException("消息过于频繁，请稍后重试。");
            team = Save(team, "intent", notice);
            times.Enqueue(now);
            // For a human the durable inbox itself is the receiver; no session can acknowledge it.
            if (target == null) team = Save(team, "delivered", notice);
        }
        if (notice.To != "human") Dispatch(teamId, notice);
        return Task.FromResult(new TeamResult([View(team, actor)], ask ? "suspended" : notice.Id));
    }

    private static bool CanRoute(TeamSnapshot team, TeamMember sender, TeamMember? target)
    {
        var edges = sender.Identity?.Permissions.Edges ?? AgentEdges.None;
        if (target == null) return edges.HasFlag(AgentEdges.Host);
        return ReplyRouteUntil(team, sender, target.Id, DateTimeOffset.UtcNow) != DateTimeOffset.MinValue;
    }

    // A permanent route wins over temporary grants. On overlap the last usable edge determines
    // when the host must check again. Never invent a time limit for the question itself.
    private static DateTimeOffset ReplyRouteUntil(TeamSnapshot team, TeamMember sender, string target, DateTimeOffset now)
    {
        var edges = sender.Identity?.Permissions.Edges ?? AgentEdges.None;
        var until = DateTimeOffset.MinValue;
        foreach (var edge in team.Edges)
        {
            if (!Joins(edge, sender.Id, target, now) || !edges.HasFlag(edge.Kind switch
            {
                "operator" => AgentEdges.Operator,
                "peer" => AgentEdges.Peer,
                _ => AgentEdges.Introduction
            })) continue;
            if (edge.Expires == null) return DateTimeOffset.MaxValue;
            if (edge.Expires > until) until = edge.Expires.Value;
        }
        return until;
    }
}
