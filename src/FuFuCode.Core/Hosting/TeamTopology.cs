namespace FuFuCode.Core.Hosting;

/// <summary>Logical grid coordinates; each client chooses its own pixel or cell metrics.</summary>
public sealed record TeamTopologyNode(TeamMember Member, int Column, int Row, int Descendants,
    int ActiveDescendants, int AttentionDescendants, bool Collapsed, string Symbol, bool NeedsAttention);

/// <summary>A display projection, never a routing or authorization table. Fold only the operator
/// tree. A link crossing a collapsed subtree still appears at its visible representative.</summary>
public sealed record TeamTopology(TeamTopologyNode[] Nodes, TeamEdge[] Edges)
{
    public static TeamTopology Project(TeamSnapshot team, IReadOnlySet<string>? expanded = null,
        string? focusId = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var children = team.Members.ToLookup(m => m.OperatorId);
        var reveal = new HashSet<string>(StringComparer.Ordinal);
        while (focusId != null && members.TryGetValue(focusId, out var focus) &&
               focus.OperatorId is { } parent && reveal.Add(parent)) focusId = parent;

        var attention = new HashSet<string>(StringComparer.Ordinal);
        foreach (var notice in team.Inbox)
        {
            if (notice.To == "human" && notice.Delivery is "approval" or "ask") attention.Add(notice.From);
            if (notice.From != "host") continue;
            if (notice.Delivery == "deadlock") attention.Add(notice.To);
            if (notice.Delivery is "conflict" or "conflict_interrupted" && notice.Refs is { } refs)
                attention.UnionWith(refs.Skip(1)); // first reference is the affected path
            if (notice.Delivery == "publish_check" && notice.Refs is [_, _, _, var target]) attention.Add(target);
        }

        // No fixed maximum nesting depth. Iterative pre/post order also copes with children
        // preceding their operator and disconnected components in historical snapshots.
        var visible = new Dictionary<string, string>(StringComparer.Ordinal);
        var nodes = new List<TeamTopologyNode>();
        var pending = new Stack<(TeamMember Member, int Column, string? Proxy, int Exit)>();
        int row = 0, active = 0, alert = 0;
        foreach (var root in team.Members.Where(m => m.OperatorId == null || !members.ContainsKey(m.OperatorId)).Concat(team.Members))
        {
            if (visible.ContainsKey(root.Id)) continue;
            pending.Push((root, 0, null, -1));
            while (pending.TryPop(out var frame))
            {
                var (member, column, proxy, index) = frame;
                if (index >= 0)
                {
                    var start = nodes[index];
                    if (row == start.Row) ++row;
                    nodes[index] = start with
                    {
                        Row = start.Row + (row - 1 - start.Row) / 2,
                        Descendants = visible.Count - start.Descendants,
                        ActiveDescendants = active - start.ActiveDescendants,
                        AttentionDescendants = alert - start.AttentionDescendants,
                    };
                    continue;
                }
                if (!visible.TryAdd(member.Id, proxy ?? member.Id)) continue;
                if (member.State == "running") ++active;
                var needsAttention = member.State is "failed" or "error" || member.WaitingFor == "human" || attention.Contains(member.Id);
                if (needsAttention) ++alert;
                if (proxy == null)
                {
                    var collapsed = column > 0 && children.Contains(member.Id) &&
                        expanded?.Contains(member.Id) != true && !reveal.Contains(member.Id);
                    pending.Push((member, column, null, nodes.Count));
                    nodes.Add(new(member, column, row, visible.Count, active, alert, collapsed, Symbol(member.State), needsAttention));
                    if (collapsed) proxy = member.Id;
                }
                foreach (var child in children[member.Id].Reverse()) pending.Push((child, column + 1, proxy, -1));
            }
        }

        var edges = new List<TeamEdge>();
        var seen = new HashSet<(string From, string To, string Kind)>();
        void Link(string from, string to, string kind, DateTimeOffset? expires = null)
        {
            if (expires <= now || !visible.TryGetValue(from, out var a) || !visible.TryGetValue(to, out var b) || a == b) return;
            if (seen.Add((a, b, kind))) edges.Add(new(a, b, kind, expires));
        }
        foreach (var edge in team.Edges) Link(edge.From, edge.To, edge.Kind == "summon" ? "operator" : edge.Kind, edge.Expires);
        foreach (var m in team.Members)
        {
            if (m.OperatorId != null) Link(m.OperatorId, m.Id, "operator");
            if (m.WaitingFor != null) Link(m.Id, m.WaitingFor, "wait");
            else if (m.WaitCall != null)
                foreach (var child in children[m.Id])
                    if (child.State is "running" or "waiting" or "suspended") Link(m.Id, child.Id, "wait");
        }
        return new([.. nodes], [.. edges]);
    }

    private static string Symbol(string state) => state switch
    {
        "running" => "●", "failed" or "error" => "✕", "suspended" or "waiting" => "◌",
        "cancelled" or "canceled" => "×", "completed" or "ended" => "✓", _ => "○"
    };
}
