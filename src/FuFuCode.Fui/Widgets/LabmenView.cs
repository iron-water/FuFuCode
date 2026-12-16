using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal readonly record struct LabmenHit(int Row, int Start, int End, string Action, TeamCommand? Confirmation = null);

internal sealed partial record LabmenView(TeamSnapshot[] Teams, string? TeamId = null, string? MemberId = null,
    string? NoticeId = null, bool Inbox = false, bool ConfirmStop = false, string? Message = null,
    int DetailOffset = 0)
{
    internal TeamSnapshot? Team => Teams.FirstOrDefault(x => x.Id == TeamId) ?? Teams.FirstOrDefault();
    internal TeamMember? Member => Team?.Members.FirstOrDefault(x => x.Id == MemberId) ??
        Team?.Members.FirstOrDefault(x => x.OperatorId == null) ?? Team?.Members.FirstOrDefault();
    private IEnumerable<TeamNotice> InboxItems => Team?.Inbox.Where(TeamPresentation.InInbox) ?? [];
    internal TeamNotice? Notice => NoticeId == null ? InboxItems.FirstOrDefault() :
        InboxItems.FirstOrDefault(x => x.DeliveryId == NoticeId) ?? InboxItems.FirstOrDefault();
    internal IReadOnlySet<string>? Expanded { get; init; }
    internal string? PreviewId { get; init; }
    internal bool BillOpen { get; init; }
    internal int BillOffset { get; init; }
    internal TeamCommand? Pending { get; private init; }
    internal int? LifetimeIndex { get; private init; }
    internal bool EditingLifetime => LifetimeIndex != null || Pending?.Action == "lifetime";
    private static readonly string[] Lifetimes = ["auto", "finish", "suspend", "cancel"];

    internal TeamTopology Topology => Team is { } team
        ? TeamTopology.Project(team, Expanded, Member?.Id) : new([], []);

    internal TeamCommand? ReplyCommand => Notice is { Delivery: "ask", To: "human" } question && Team is { } team
        ? new("reply", team.Id, question.From, InReplyTo: question.DeliveryId) : null;

    internal TeamCommand? InboxAction => Team?.PublicationConfirmation(Notice) ?? Team?.ConflictResolution(Notice);

    // Seed the history silently. Pending decisions still need attention on a fresh connection.
    internal static bool UpdateNotices(TeamSnapshot[] teams, ref HashSet<(string Team, string Id)>? previous)
    {
        var keys = NoticeKeys(teams);
        var notify = previous == null
            ? teams.Any(t => t.Inbox.Any(TeamPresentation.NeedsAction))
            : !keys.IsSubsetOf(previous);
        previous = keys;
        return notify;
    }

    internal static HashSet<(string Team, string Id)> NoticeKeys(IEnumerable<TeamSnapshot> teams) =>
        teams.SelectMany(t => t.Inbox.Where(TeamPresentation.InInbox)
            .Select(n => (t.Id, n.DeliveryId))).ToHashSet();

    internal static TeamSnapshot[] MergeTeams(TeamSnapshot[] current, TeamSnapshot[] changes) =>
        changes.Concat(current).GroupBy(t => t.Id).Select(group => group.MaxBy(t => t.Updated)!).ToArray();

    // A push or list replaces the catalogue; a command normally returns a single team. Delete returns none.
    internal static TeamSnapshot[] AfterCommand(TeamSnapshot[] current, TeamCommand command, TeamResult result) =>
        command.Action switch
        {
            "list" => result.Teams,
            "delete" => current.Where(t => t.Id != command.TeamId).ToArray(),
            _ => MergeTeams(current, result.Teams)
        };

    internal LabmenView Refresh(TeamSnapshot[] teams, string? focus)
    {
        var sorted = teams.OrderByDescending(t => t.Updated).ToArray();
        var previous = Team;
        var next = new LabmenView(sorted, focus ?? previous?.Id);
        if (previous == null || next.Team is not { } team || team.Id != previous.Id) return next;
        next = this with { Teams = sorted, TeamId = team.Id, MemberId = Member?.Id, NoticeId = Notice?.DeliveryId };
        var sameMember = next.Member?.Id == Member?.Id;
        // Progress updates are harmless; a changed policy, origin or target needs a new review.
        var rosterChanged = (EditingLifetime || Pending?.Action == "delete") && !team.Members.Select(m => m.Id)
            .ToHashSet(StringComparer.Ordinal).SetEquals(previous.Members.Select(m => m.Id));
        if (EditingLifetime && (rosterChanged || team.KeepAlive != previous.KeepAlive ||
            team.Headless != previous.Headless || team.Goal != previous.Goal))
            next = next.ClearConfirmation() with { Message = "团队或存活策略已变更，未执行。按 L 重新选择。" };
        return next with
        {
            MemberId = next.Member?.Id,
            NoticeId = next.Notice?.DeliveryId,
            ConfirmStop = sameMember && ConfirmStop,
            Pending = rosterChanged ? null : next.ConfirmedAction(Pending?.MemberId),
            PreviewId = team.Members.Any(m => m.Id == PreviewId) ? PreviewId : null,
            DetailOffset = sameMember && next.Notice?.DeliveryId == Notice?.DeliveryId ? DetailOffset : 0
        };
    }

    internal LabmenView ClearConfirmation() => this with { Pending = null, LifetimeIndex = null, ConfirmStop = false, PreviewId = null };

    internal LabmenView PickLifetime(ConsoleKey key)
    {
        if (LifetimeIndex is not { } index || Team is not { } team) return this;
        if (key == ConsoleKey.Escape) return ClearConfirmation();
        if (key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
            return this with { LifetimeIndex = Math.Clamp(index + (key == ConsoleKey.UpArrow ? -1 : 1), 0, Lifetimes.Length - 1) };
        var choice = key switch
        {
            ConsoleKey.Enter => index,
            ConsoleKey.D1 or ConsoleKey.NumPad1 => 0,
            ConsoleKey.D2 or ConsoleKey.NumPad2 => 1,
            ConsoleKey.D3 or ConsoleKey.NumPad3 => 2,
            ConsoleKey.D4 or ConsoleKey.NumPad4 => 3,
            _ => -1
        };
        if (choice < 0) return this;
        if (Lifetimes[choice] == team.KeepAlive) return this with { LifetimeIndex = choice };
        return ClearConfirmation() with { Pending = new("lifetime", team.Id, Body: Lifetimes[choice]) };
    }

    // Keep the actual command, not an index. A second, distinct key must confirm the same origin and operator.
    internal LabmenView PrepareAction(ConsoleKey key, string? conversationId)
    {
        var view = ClearConfirmation();
        if (Team is not { } team || BillOpen) return view;
        if (key == ConsoleKey.L)
            return view with { LifetimeIndex = Math.Max(0, Array.IndexOf(Lifetimes, team.KeepAlive)), Message = null };
        if (Inbox) return key == ConsoleKey.Enter ? view with { Pending = InboxAction } : view;
        if (key == ConsoleKey.D) return view with { Pending = new("delete", team.Id) };
        if (key != ConsoleKey.A || Member is not { } owner) return view;
        if (string.IsNullOrWhiteSpace(conversationId) || Teams.Any(t => t.Members.Any(m => m.Id == conversationId)))
            return view with { Message = "接入需要当前对话是尚未加入团队的普通会话。" };
        if (owner.ForkKey != null || owner.Workspace == "fork" || owner.Policy?.AllowAttach == false || owner.State == "ended" || owner.OperatorId != null && owner.State == "canceled")
            return view with { Message = "所选成员不能接入新会话，请选择其他操作者。" };
        return view with { Pending = new("attach", team.Id, MemberId: conversationId, OtherId: owner.Id) };
    }

    internal TeamCommand? ConfirmedAction(string? conversationId)
    {
        if (Pending is not { } pending || Team is not { } team || team.Id != pending.TeamId) return null;
        if (pending.Action == "lifetime")
            return pending.Body is { } mode && mode != team.KeepAlive && Lifetimes.Contains(mode) ? pending : null;
        if (pending.Action is "publish" or "resolve_conflict") return Inbox && InboxAction == pending ? pending : null;
        var key = pending.Action == "attach" ? ConsoleKey.A : ConsoleKey.D;
        return PrepareAction(key, conversationId).Pending == pending ? pending : null;
    }

    internal LabmenView Move(int delta, bool teams = false)
    {
        static string? Next(IEnumerable<string> values, string? value, int delta)
        {
            var ids = values.ToArray();
            return ids.Length == 0 ? null : ids[Math.Clamp(Array.IndexOf(ids, value) + delta, 0, ids.Length - 1)];
        }
        if (teams) return new(Teams, Next(Teams.Select(x => x.Id), Team?.Id, delta));
        if (Team == null) return this;
        var view = ClearConfirmation() with { DetailOffset = 0 };
        if (Inbox) return view with { NoticeId = Next(InboxItems.Select(x => x.DeliveryId), Notice?.DeliveryId, delta) };
        var topology = Topology;
        return view.SelectMember(topology, Next(topology.Nodes.Select(n => n.Member.Id), Member?.Id, delta));
    }

    // Retain ancestors revealed by focusId when navigation leaves a deep selection. Never mutate a prior frame.
    private LabmenView SelectMember(TeamTopology topology, string? id, bool toggle = false)
    {
        var node = topology.Nodes.FirstOrDefault(n => n.Member.Id == id);
        if (node == null) return this;
        var expanded = new HashSet<string>(Expanded ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        foreach (var parent in topology.Nodes.Where(n => n is { Column: > 0, Descendants: > 0, Collapsed: false }))
            expanded.Add(parent.Member.Id);
        if (toggle && node is { Column: > 0, Descendants: > 0 })
        {
            if (node.Collapsed) expanded.Add(node.Member.Id);
            else expanded.Remove(node.Member.Id);
        }
        return ClearConfirmation() with { MemberId = node.Member.Id, Expanded = expanded, Inbox = false, DetailOffset = 0 };
    }

    internal LabmenView Click(string action)
    {
        if (Pending != null || LifetimeIndex != null || BillOpen) return this;
        if (action is "inbox" or "graph")
            return ClearConfirmation() with { Inbox = action == "inbox", DetailOffset = 0 };
        var split = action.IndexOf(':');
        if (split < 0) return this;
        var id = action[(split + 1)..];
        return action[..split] switch
        {
            "member" or "map" => SelectMember(Topology, id),
            "fold" => SelectMember(Topology, id, toggle: true),
            "notice" when InboxItems.Any(n => n.DeliveryId == id) =>
                ClearConfirmation() with { NoticeId = id, Inbox = true, DetailOffset = 0 },
            _ => this
        };
    }
}
