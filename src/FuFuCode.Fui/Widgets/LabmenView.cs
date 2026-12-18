using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal enum LabmenCommandBarPlacement { Top, Bottom }

internal readonly record struct LabmenCommandBarSettings(LabmenCommandBarPlacement Placement, bool IsHidden)
{
    internal static readonly LabmenCommandBarSettings Default = new(LabmenCommandBarPlacement.Top, false);

    internal string Serialize() =>
        (Placement == LabmenCommandBarPlacement.Bottom ? "bottom" : "top") + (IsHidden ? "-hidden" : "");

    internal static LabmenCommandBarSettings Parse(string? value) => new(
        value?.StartsWith("bottom", StringComparison.OrdinalIgnoreCase) == true
            ? LabmenCommandBarPlacement.Bottom
            : LabmenCommandBarPlacement.Top,
        value?.EndsWith("-hidden", StringComparison.OrdinalIgnoreCase) == true);

    internal static string Normalize(string? value) => Parse(value).Serialize();
}

internal sealed record LabmenBranchState(
    IReadOnlySet<string> Expanded,
    string? SelectedId,
    bool InspectorOpen);

internal readonly record struct LabmenHit(int Row, int Start, int End, string Action, TeamCommand? Confirmation = null);

internal sealed partial record LabmenView(
    TeamSnapshot[] Teams,
    string? TeamId = null,
    string? MemberId = null,
    bool ConfirmStop = false,
    string? Message = null)
{
    private static readonly int[] ZoomLevels = [50, 75, 100, 125, 150];
    private static readonly string[] Lifetimes = ["auto", "finish", "suspend", "cancel"];

    internal TeamSnapshot? Team => Teams.FirstOrDefault(x => x.Id == TeamId) ?? Teams.FirstOrDefault();
    internal TeamMember? Member => Team?.Members.FirstOrDefault(x => x.Id == MemberId) ??
        Team?.Members.FirstOrDefault(x => x.OperatorId == null) ?? Team?.Members.FirstOrDefault();

    internal IReadOnlySet<string>? Expanded { get; init; }
    internal IReadOnlyDictionary<string, LabmenBranchState>? Branches { get; init; }
    internal bool InspectorOpen { get; init; }
    internal int InspectorScroll { get; init; }
    internal string? PreviewId { get; init; }
    internal bool BillOpen { get; init; }
    internal int BillOffset { get; init; }
    internal int ZoomPercent { get; init; } = 100;
    internal int PanX { get; init; }
    internal int PanY { get; init; }
    internal LabmenCommandBarPlacement BarPlacement { get; init; } = LabmenCommandBarPlacement.Top;
    internal bool BarHidden { get; init; }
    internal string? OpenMenu { get; init; }
    internal TeamCommand? Pending { get; private init; }
    internal int? LifetimeIndex { get; private init; }
    internal bool EditingLifetime => LifetimeIndex != null || Pending?.Action == "lifetime";
    private bool SuppressFocusExpansion { get; init; }

    internal TeamTopology Topology => Team is { } team
        ? TeamTopology.Project(team, Expanded, SuppressFocusExpansion ? null : Member?.Id)
        : new([], []);

    internal bool HasCollapsibleSubteams => Team is { } team &&
        team.Members.Any(m => m.OperatorId is not null && team.Members.Any(c => c.OperatorId == m.Id));

    internal int PendingInboxCount => CountPendingInbox(Teams);

    internal static bool IsPendingNotice(TeamSnapshot team, TeamNotice notice) =>
        notice.To == "human" && (notice.Delivery is "ask" or "approval" || team.PublicationConfirmation(notice) is not null);

    internal static int CountPendingInbox(IEnumerable<TeamSnapshot> teams) =>
        teams.Sum(CountPendingForTeam);

    internal static int CountPendingForTeam(TeamSnapshot team) =>
        team.Inbox.Count(n => IsPendingNotice(team, n));

    internal static int CountPendingForMember(TeamSnapshot team, string memberId) =>
        team.Inbox.Count(n => IsPendingNotice(team, n) &&
            (n.From == memberId || team.PublicationConfirmation(n)?.MemberId == memberId));

    internal static TeamMember? InboxTarget(TeamSnapshot team, TeamNotice notice)
    {
        if (notice.From != "host") return team.Members.FirstOrDefault(m => m.Id == notice.From);
        if (team.Members.FirstOrDefault(m => m.Id == notice.To) is { } recipient) return recipient;
        if (team.PublicationConfirmation(notice) is { } check) return team.Members.FirstOrDefault(m => m.Id == check.MemberId);
        if (notice.Delivery is "conflict" or "conflict_interrupted" && notice.Refs is { } refs)
        {
            foreach (var id in refs.Skip(1))
                if (team.Members.FirstOrDefault(m => m.Id == id) is { } participant) return participant;
        }
        return team.Members.FirstOrDefault(m => m.OperatorId is null) ?? team.Members.FirstOrDefault();
    }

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

    internal static string? AttachProblem(TeamSnapshot[] teams, string? conversationId, TeamMember? owner)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || teams.Any(t => t.Members.Any(m => m.Id == conversationId)))
            return "接入需要当前对话是尚未加入团队的普通会话。";
        if (owner is null)
            return "请先选中要担任操作者的成员。";
        if (owner.ForkKey != null || owner.Workspace == "fork" || owner.Policy?.AllowAttach == false ||
            owner.State == "ended" || (owner.OperatorId != null && owner.State == "canceled"))
            return "所选成员不能接入新会话，请选择其他操作者。";
        return null;
    }

    internal bool CanAttach(string? conversationId) =>
        Team is not null && AttachProblem(Teams, conversationId, Member) is null;

    internal LabmenView WithCommandBar(LabmenCommandBarSettings settings) =>
        this with { BarPlacement = settings.Placement, BarHidden = settings.IsHidden, OpenMenu = null };

    internal LabmenCommandBarSettings CommandBarSettings => new(BarPlacement, BarHidden);

    internal LabmenView Refresh(TeamSnapshot[] teams, string? focus)
    {
        var sorted = teams.OrderByDescending(t => t.Updated).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
        var previous = Team;
        var prunedBranches = PruneBranches(sorted, SaveCurrentBranch());
        var targetId = focus ?? previous?.Id;
        var target = sorted.FirstOrDefault(x => x.Id == targetId) ?? sorted.FirstOrDefault();

        if (previous == null || target is null || target.Id != previous.Id)
        {
            var restored = target is not null && prunedBranches.TryGetValue(target.Id, out var saved) ? saved : null;
            return new LabmenView(sorted, target?.Id, restored?.SelectedId)
            {
                Expanded = restored?.Expanded,
                Branches = prunedBranches,
                InspectorOpen = restored?.InspectorOpen ?? false,
                ZoomPercent = ZoomPercent,
                BarPlacement = BarPlacement,
                BarHidden = BarHidden
            };
        }

        var next = this with
        {
            Teams = sorted,
            TeamId = target.Id,
            MemberId = Member?.Id,
            Branches = prunedBranches
        };
        var sameMember = next.Member?.Id == Member?.Id;
        // Progress updates are harmless; a changed policy, origin or target needs a new review.
        var rosterChanged = (EditingLifetime || Pending?.Action == "delete") && !target.Members.Select(m => m.Id)
            .ToHashSet(StringComparer.Ordinal).SetEquals(previous.Members.Select(m => m.Id));
        if (EditingLifetime && (rosterChanged || target.KeepAlive != previous.KeepAlive ||
            target.Headless != previous.Headless || target.Goal != previous.Goal))
        {
            next = next.ClearConfirmation() with { Message = "团队或存活策略已变更，未执行。按 L 重新选择。" };
        }
        var nextMemberId = next.Member?.Id;
        var keptExpanded = Expanded is null
            ? null
            : Expanded.Where(id => target.Members.Any(m => m.Id == id)).ToHashSet(StringComparer.Ordinal);
        return next with
        {
            MemberId = nextMemberId,
            Expanded = keptExpanded,
            ConfirmStop = sameMember && ConfirmStop,
            Pending = rosterChanged ? null : next.ConfirmedAction(Pending?.MemberId),
            PreviewId = target.Members.Any(m => m.Id == PreviewId) ? PreviewId : null,
            InspectorOpen = nextMemberId is not null && InspectorOpen,
            InspectorScroll = sameMember ? InspectorScroll : 0
        };
    }

    internal LabmenView ClearConfirmation() =>
        this with { Pending = null, LifetimeIndex = null, ConfirmStop = false, PreviewId = null, OpenMenu = null };

    internal LabmenView DismissTopOverlay(out bool closed)
    {
        if (Pending != null || LifetimeIndex != null)
        {
            closed = true;
            return ClearConfirmation();
        }
        if (OpenMenu != null)
        {
            closed = true;
            return this with { OpenMenu = null };
        }
        if (BillOpen)
        {
            closed = true;
            return this with { BillOpen = false, BillOffset = 0 };
        }
        if (InspectorOpen)
        {
            closed = true;
            return CloseInspector();
        }
        closed = false;
        return this;
    }

    internal LabmenView OpenInspector()
    {
        if (Member is null) return this;
        var next = ClearConfirmation() with { InspectorOpen = true, BillOpen = false, BillOffset = 0 };
        return next.WithSavedBranch();
    }

    internal LabmenView CloseInspector()
    {
        if (!InspectorOpen) return this;
        var next = this with { InspectorOpen = false, InspectorScroll = 0, ConfirmStop = false };
        return next.WithSavedBranch();
    }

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
        if (Team is not { } team) return view;
        if (key == ConsoleKey.L)
            return view with { BillOpen = false, BillOffset = 0, LifetimeIndex = Math.Max(0, Array.IndexOf(Lifetimes, team.KeepAlive)), Message = null };
        if (key == ConsoleKey.D)
            return view with { BillOpen = false, BillOffset = 0, Pending = new("delete", team.Id), Message = null };
        if (key != ConsoleKey.A) return view;
        if (AttachProblem(Teams, conversationId, Member) is { } reason)
            return view with { Message = reason };
        return view with { BillOpen = false, BillOffset = 0, Pending = new("attach", team.Id, MemberId: conversationId, OtherId: Member!.Id), Message = null };
    }

    internal TeamCommand? ConfirmedAction(string? conversationId)
    {
        if (Pending is not { } pending || Team is not { } team || team.Id != pending.TeamId) return null;
        if (pending.Action == "lifetime")
            return pending.Body is { } mode && mode != team.KeepAlive && Lifetimes.Contains(mode) ? pending : null;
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
        if (teams)
        {
            var nextTeam = Next(Teams.Select(x => x.Id), Team?.Id, delta);
            return nextTeam is null || nextTeam == Team?.Id ? ClearConfirmation() : SwitchTeam(nextTeam);
        }
        if (Team == null) return this;
        var view = ClearConfirmation() with { InspectorScroll = 0, PanX = 0, PanY = 0, SuppressFocusExpansion = false };
        var topology = view.Topology;
        return view.SelectMember(topology, Next(topology.Nodes.Select(n => n.Member.Id), Member?.Id, delta), openInspector: null);
    }

    internal LabmenView MoveSpatial(int dx, int dy, bool expandOnRight = false)
    {
        if (Team == null || (dx == 0 && dy == 0)) return this;
        var view = ClearConfirmation() with { InspectorScroll = 0, PanX = 0, PanY = 0, SuppressFocusExpansion = false };
        var topology = view.Topology;
        if (topology.Nodes.Length == 0) return view;
        var current = topology.Nodes.FirstOrDefault(n => n.Member.Id == Member?.Id) ?? topology.Nodes[0];

        if (dx != 0)
        {
            if (dx < 0)
            {
                if (current.Member.OperatorId is { } opId &&
                    topology.Nodes.FirstOrDefault(n => n.Member.Id == opId && n.Column < current.Column) is { } parent)
                    return view.SelectMember(topology, parent.Member.Id, openInspector: null);

                var leftTarget = topology.Nodes
                    .Where(n => n.Column < current.Column)
                    .OrderBy(n => current.Column - n.Column)
                    .ThenBy(n => Math.Abs(n.Row - current.Row))
                    .ThenBy(n => n.Row)
                    .FirstOrDefault();
                return leftTarget is null ? view : view.SelectMember(topology, leftTarget.Member.Id, openInspector: null);
            }

            var directChild = topology.Nodes
                .Where(n => n.Member.OperatorId == current.Member.Id && n.Column > current.Column)
                .OrderBy(n => Math.Abs(n.Row - current.Row))
                .ThenBy(n => n.Row)
                .FirstOrDefault();
            if (directChild is not null)
                return view.SelectMember(topology, directChild.Member.Id, openInspector: null);

            if (expandOnRight && current is { Column: > 0, Descendants: > 0, Collapsed: true })
            {
                var opened = view.SelectMember(topology, current.Member.Id, toggle: true, openInspector: null);
                var expandedTopology = opened.Topology;
                var firstChild = expandedTopology.Nodes
                    .Where(n => n.Member.OperatorId == current.Member.Id && n.Column > current.Column)
                    .OrderBy(n => Math.Abs(n.Row - current.Row))
                    .ThenBy(n => n.Row)
                    .FirstOrDefault();
                return firstChild is null ? opened : opened.SelectMember(expandedTopology, firstChild.Member.Id, openInspector: null);
            }

            var rightTarget = topology.Nodes
                .Where(n => n.Column > current.Column)
                .OrderBy(n => n.Column - current.Column)
                .ThenBy(n => Math.Abs(n.Row - current.Row))
                .ThenBy(n => n.Row)
                .FirstOrDefault();
            return rightTarget is null ? view : view.SelectMember(topology, rightTarget.Member.Id, openInspector: null);
        }

        // Vertical 2D movement: prefer same column first, then nearest row across other columns;
        // fall back to linear order on single-row graphs so ↑/↓ never feels stuck on flat teams.
        var maxRow = topology.Nodes.Max(n => n.Row);
        if (maxRow == 0)
            return Move(dy);

        var sameCol = topology.Nodes
            .Where(n => n.Column == current.Column && (dy < 0 ? n.Row < current.Row : n.Row > current.Row))
            .OrderBy(n => Math.Abs(n.Row - current.Row))
            .FirstOrDefault();
        if (sameCol is not null)
            return view.SelectMember(topology, sameCol.Member.Id, openInspector: null);

        var anyCol = topology.Nodes
            .Where(n => dy < 0 ? n.Row < current.Row : n.Row > current.Row)
            .OrderBy(n => Math.Abs(n.Row - current.Row))
            .ThenBy(n => Math.Abs(n.Column - current.Column))
            .ThenBy(n => n.Column)
            .FirstOrDefault();
        return anyCol is null ? view : view.SelectMember(topology, anyCol.Member.Id, openInspector: null);
    }

    internal LabmenView Pan(int dx, int dy, int canvasCols, int canvasRows)
    {
        if (Team == null || (dx == 0 && dy == 0)) return this;
        var (worldW, worldH, baseLeft, baseFirst) =
            LabmenCanvas.MeasureViewport(Topology, Member?.Id, canvasCols, canvasRows, ZoomPercent);
        var nextX = worldW <= canvasCols
            ? 0
            : Math.Clamp(PanX + dx, -baseLeft, Math.Max(0, worldW - canvasCols) - baseLeft);
        var nextY = worldH <= canvasRows
            ? 0
            : Math.Clamp(PanY + dy, -baseFirst, Math.Max(0, worldH - canvasRows) - baseFirst);
        if (nextX == PanX && nextY == PanY) return this;
        return this with { PanX = nextX, PanY = nextY, OpenMenu = null };
    }

    internal LabmenView SwitchTeam(string teamId)
    {
        var target = Teams.FirstOrDefault(t => t.Id == teamId);
        if (target is null) return this;
        var savedBranches = SaveCurrentBranch();
        var restored = savedBranches.TryGetValue(target.Id, out var state) ? state : null;
        return new LabmenView(Teams, target.Id, restored?.SelectedId)
        {
            Expanded = restored?.Expanded,
            Branches = savedBranches,
            InspectorOpen = restored?.InspectorOpen ?? false,
            ZoomPercent = ZoomPercent,
            BarPlacement = BarPlacement,
            BarHidden = BarHidden
        };
    }

    internal LabmenView FocusMember(string teamId, string memberId, bool openInspector = true)
    {
        var targetTeam = Teams.FirstOrDefault(t => t.Id == teamId);
        if (targetTeam is null) return this with { Message = "目标团队已不可用，请刷新侧栏收件箱。" };
        var switched = Team?.Id == targetTeam.Id ? ClearConfirmation() : SwitchTeam(targetTeam.Id);
        var byId = targetTeam.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        if (!byId.ContainsKey(memberId))
            return switched with { BillOpen = false, BillOffset = 0, OpenMenu = null };

        var expanded = new HashSet<string>(switched.Expanded ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        var cur = byId[memberId].OperatorId;
        var guard = targetTeam.Members.Length + 1;
        while (cur is not null && byId.TryGetValue(cur, out var parent) && guard-- > 0)
        {
            if (parent.OperatorId is not null) expanded.Add(parent.Id);
            cur = parent.OperatorId;
        }
        return (switched with
        {
            MemberId = memberId,
            Expanded = expanded,
            InspectorOpen = openInspector,
            InspectorScroll = 0,
            BillOpen = false,
            BillOffset = 0,
            PanX = 0,
            PanY = 0,
            OpenMenu = null,
            SuppressFocusExpansion = false,
            Message = null
        }).WithSavedBranch();
    }

    internal LabmenView ExpandAllSubteams()
    {
        if (Team is not { } team) return this;
        var operators = team.Members.Where(m => m.OperatorId is not null).Select(m => m.OperatorId!).ToHashSet(StringComparer.Ordinal);
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in team.Members)
            if (member.OperatorId is not null && operators.Contains(member.Id))
                expanded.Add(member.Id);
        return (ClearConfirmation() with { Expanded = expanded, PanX = 0, PanY = 0, SuppressFocusExpansion = false }).WithSavedBranch();
    }

    internal LabmenView CollapseAllSubteams()
    {
        if (Team is not { } team) return this;
        var byId = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var anchor = Member?.Id;
        while (anchor is not null && byId.TryGetValue(anchor, out var current) && current.OperatorId is { } parentId &&
               byId.TryGetValue(parentId, out var parent) && parent.OperatorId is not null)
        {
            anchor = parentId;
        }
        return (ClearConfirmation() with
        {
            Expanded = new HashSet<string>(StringComparer.Ordinal),
            MemberId = anchor ?? Member?.Id,
            InspectorScroll = anchor == Member?.Id ? InspectorScroll : 0,
            PanX = 0,
            PanY = 0,
            SuppressFocusExpansion = true
        }).WithSavedBranch();
    }

    internal LabmenView ZoomBy(int step)
    {
        var idx = Array.IndexOf(ZoomLevels, ZoomPercent);
        if (idx < 0) idx = 2; // 100%
        var next = ZoomLevels[Math.Clamp(idx + step, 0, ZoomLevels.Length - 1)];
        return this with { ZoomPercent = next, PanX = 0, PanY = 0, OpenMenu = null };
    }

    internal LabmenView FitZoom(int canvasCols, int canvasRows)
    {
        if (Team is null) return this with { ZoomPercent = 100, PanX = 0, PanY = 0, OpenMenu = null };
        var graph = Topology;
        // Try largest zoom <= 100% that fits cleanly inside the canvas; fall back to 50%.
        foreach (var candidate in new[] { 100, 75, 50 })
        {
            if (LabmenCanvas.FitsInViewport(graph, canvasCols, canvasRows, candidate))
                return this with { ZoomPercent = candidate, PanX = 0, PanY = 0, OpenMenu = null };
        }
        return this with { ZoomPercent = 50, PanX = 0, PanY = 0, OpenMenu = null };
    }

    // Retain ancestors revealed by focusId when navigation leaves a deep selection. Never mutate a prior frame.
    private LabmenView SelectMember(TeamTopology topology, string? id, bool toggle = false, bool? openInspector = null)
    {
        var node = topology.Nodes.FirstOrDefault(n => n.Member.Id == id);
        if (node == null) return this;
        var expanded = new HashSet<string>(Expanded ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        foreach (var parent in topology.Nodes.Where(n => n is { Column: > 0, Descendants: > 0, Collapsed: false }))
            expanded.Add(parent.Member.Id);
        var collapsing = false;
        if (toggle && node is { Column: > 0, Descendants: > 0 })
        {
            if (node.Collapsed) expanded.Add(node.Member.Id);
            else
            {
                expanded.Remove(node.Member.Id);
                collapsing = true;
            }
        }
        var nextInspector = openInspector ?? InspectorOpen;
        var sameMember = node.Member.Id == Member?.Id;
        var next = ClearConfirmation() with
        {
            MemberId = node.Member.Id,
            Expanded = expanded,
            InspectorOpen = nextInspector,
            InspectorScroll = sameMember ? InspectorScroll : 0,
            PanX = 0,
            PanY = 0,
            SuppressFocusExpansion = collapsing
        };
        return next.WithSavedBranch();
    }

    internal LabmenView Click(string action)
    {
        if (Pending != null || LifetimeIndex != null) return this;
        if (action == "canvas-blank")
            return (this with { OpenMenu = null, BillOpen = false, BillOffset = 0, InspectorOpen = false, InspectorScroll = 0 }).WithSavedBranch();
        if (action == "inspector:close")
            return CloseInspector();
        if (action == "bill:close")
            return this with { BillOpen = false, BillOffset = 0 };
        if (action == "menu:close")
            return this with { OpenMenu = null };
        if (action.StartsWith("menu:", StringComparison.Ordinal))
        {
            var menuId = action["menu:".Length..];
            return this with { OpenMenu = string.Equals(OpenMenu, menuId, StringComparison.Ordinal) ? null : menuId };
        }
        if (action == "team:prev")
            return Move(-1, teams: true);
        if (action == "team:next")
            return Move(1, teams: true);
        if (action.StartsWith("team:", StringComparison.Ordinal))
            return SwitchTeam(action["team:".Length..]);

        var split = action.IndexOf(':');
        if (split < 0) return this;
        var id = action[(split + 1)..];
        return action[..split] switch
        {
            "member" => SelectMember(Topology, id, openInspector: true),
            "map" => SelectMember(Topology, id, openInspector: null),
            "fold" => SelectMember(Topology, id, toggle: true, openInspector: null),
            _ => this
        };
    }

    private Dictionary<string, LabmenBranchState> SaveCurrentBranch()
    {
        var dict = Branches is null
            ? new Dictionary<string, LabmenBranchState>(StringComparer.Ordinal)
            : new Dictionary<string, LabmenBranchState>(Branches, StringComparer.Ordinal);
        if (Team is { } team)
        {
            var expanded = Expanded is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(Expanded, StringComparer.Ordinal);
            dict[team.Id] = new(expanded, Member?.Id, InspectorOpen);
        }
        return dict;
    }

    private LabmenView WithSavedBranch() => this with { Branches = SaveCurrentBranch() };

    private static Dictionary<string, LabmenBranchState> PruneBranches(
        TeamSnapshot[] teams,
        Dictionary<string, LabmenBranchState> source)
    {
        var result = new Dictionary<string, LabmenBranchState>(StringComparer.Ordinal);
        foreach (var team in teams)
        {
            if (!source.TryGetValue(team.Id, out var state)) continue;
            var memberIds = team.Members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var keptExpanded = state.Expanded.Where(memberIds.Contains).ToHashSet(StringComparer.Ordinal);
            var keptSel = state.SelectedId is not null && memberIds.Contains(state.SelectedId) ? state.SelectedId : null;
            result[team.Id] = new(keptExpanded, keptSel, keptSel is not null && state.InspectorOpen);
        }
        return result;
    }
}
