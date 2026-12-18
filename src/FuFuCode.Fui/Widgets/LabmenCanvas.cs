using System.Text;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>
/// One viewport-sized raster for the Labmen topology page. Paint and hit testing share the same cells,
/// supporting floating overlay cards with clean occlusion, zoom levels, and workspace shell offsets.
/// </summary>
internal sealed class LabmenCanvas(int columns, int height, int rowOffset = 0, int colOffset = 0)
{
    private struct Cell
    {
        public string? Glyph, Action;
        public Ink Ink;
        public int Mask, Priority;
        public bool Dashed, Heavy;
    }

    private readonly Cell[,] _cells = new Cell[Math.Max(1, height), Math.Max(0, columns)];
    // Rounded corners for smooth App-like orthogonal links (mask bits: 1=R, 2=L, 4=D, 8=U).
    private static readonly string[] ThinLines = [" ", "─", "─", "─", "│", "╭", "╮", "┬", "│", "╰", "╯", "┴", "│", "├", "┤", "┼"];
    private static readonly string[] DashedLines = [" ", "┄", "┄", "┄", "┆", "╭", "╮", "┬", "┆", "╰", "╯", "┴", "┆", "├", "┤", "┼"];
    private static readonly string[] HeavyLines = [" ", "━", "━", "━", "┃", "┏", "┓", "┳", "┃", "┗", "┛", "┻", "┃", "┣", "┫", "╋"];

    internal int Columns => columns;
    internal int Height => height;

    internal void Draw(int row, int x, int size, string text, Ink ink, string? action = null, int? right = null)
    {
        var end = Math.Min(right ?? columns, columns);
        if (row < 0 || row >= height || x >= end || size <= 0 || x + size <= 0) return;
        var value = TerminalText.Clip(TerminalText.SingleLine(text), size);
        for (var i = 0; i < value.Length && x < end;)
        {
            var length = TerminalText.NextGlyph(value.AsSpan(i), out var cells);
            if (cells > 0 && x >= 0 && x + cells <= end)
            {
                if (_cells[row, x].Glyph == "" && x > 0) _cells[row, x - 1] = default;
                if (x + cells < columns && _cells[row, x + cells].Glyph == "") _cells[row, x + cells] = default;
                _cells[row, x] = new() { Glyph = value.Substring(i, length), Ink = ink, Action = action };
                if (cells == 2) _cells[row, x + 1] = new() { Glyph = "", Ink = ink, Action = action };
            }
            i += length;
            x += cells;
        }
    }

    internal void ClearBox(int top, int left, int w, int h, string? blockAction = null)
    {
        var r0 = Math.Max(0, top);
        var r1 = Math.Min(height - 1, top + h - 1);
        var c0 = Math.Max(0, left);
        var c1 = Math.Min(columns - 1, left + w - 1);
        for (var r = r0; r <= r1; r++)
        {
            if (c0 > 0 && _cells[r, c0].Glyph == "") _cells[r, c0 - 1] = default;
            if (c1 + 1 < columns && _cells[r, c1 + 1].Glyph == "") _cells[r, c1 + 1] = default;
            for (var c = c0; c <= c1; c++)
                _cells[r, c] = new() { Glyph = " ", Ink = Ink.Plain, Action = blockAction };
        }
    }

    internal void DrawCardFrame(int top, int left, int w, int h, string title, Ink borderInk,
        string? closeAction = null, string? blockAction = "card-bg")
    {
        if (w < 4 || h < 2) return;
        ClearBox(top, left, w, h, blockAction);
        var inner = w - 2;
        var closeText = closeAction is not null && w >= 12 ? " [×] " : "";
        var closeW = TerminalText.Width(closeText);
        var titleText = string.IsNullOrEmpty(title) ? "" : " " + TerminalText.Clip(TerminalText.SingleLine(title), Math.Max(1, inner - closeW - 2)) + " ";
        var titleW = TerminalText.Width(titleText);
        var rightRule = Math.Max(0, inner - 1 - titleW - closeW);

        Draw(top, left, 1, "╭", borderInk, blockAction);
        Draw(top, left + 1, 1, "─", borderInk, blockAction);
        var cx = left + 2;
        if (titleW > 0)
        {
            Draw(top, cx, titleW, titleText, Ink.Header, blockAction);
            cx += titleW;
        }
        if (rightRule > 0)
        {
            Draw(top, cx, rightRule, new string('─', rightRule), borderInk, blockAction);
            cx += rightRule;
        }
        if (closeW > 0)
        {
            Draw(top, cx, closeW, closeText, Ink.Info, closeAction);
            cx += closeW;
        }
        if (cx < left + w - 1)
            Draw(top, cx, left + w - 1 - cx, new string('─', left + w - 1 - cx), borderInk, blockAction);
        Draw(top, left + w - 1, 1, "╮", borderInk, blockAction);

        for (var r = top + 1; r < top + h - 1; r++)
        {
            Draw(r, left, 1, "│", borderInk, blockAction);
            Draw(r, left + w - 1, 1, "│", borderInk, blockAction);
        }
        Draw(top + h - 1, left, w, "╰" + new string('─', inner) + "╯", borderInk, blockAction);
    }

    internal void DrawCardDivider(int row, int left, int w, Ink borderInk, string? blockAction = "card-bg")
    {
        if (w < 4 || row < 0 || row >= height) return;
        Draw(row, left, w, "├" + new string('─', w - 2) + "┤", borderInk, blockAction);
    }

    internal void SuppressHitsExcept(Func<string, bool> keep)
    {
        for (var r = 0; r < height; r++)
        for (var c = 0; c < columns; c++)
        {
            if (_cells[r, c].Action is { } act && !keep(act))
                _cells[r, c].Action = null;
        }
    }

    internal void Bar(int row, params (string Text, string Key)[] items)
    {
        var x = 0;
        foreach (var (text, key) in items)
        {
            var size = TerminalText.Width(text);
            if (size == 0 || size + x > columns) continue;
            Draw(row, x, size, text, Ink.Info, key);
            x += size + 1;
        }
    }

    internal (ScreenRow[] Rows, LabmenHit[] Hits) BuildRows(TeamCommand? confirmation = null)
    {
        var rows = new ScreenRow[height];
        var hits = new List<LabmenHit>();
        var buffer = new StringBuilder();
        var spans = new List<StyledSpan>();
        for (var y = 0; y < height; ++y)
        {
            spans.Clear();
            var last = columns - 1;
            while (last >= 0 && _cells[y, last] is { Glyph: null, Mask: 0 }) --last;
            for (var x = 0; x <= last;)
            {
                var start = x;
                var first = _cells[y, x];
                buffer.Clear();
                do
                {
                    ref var cell = ref _cells[y, x++];
                    if (cell.Glyph is not null)
                        buffer.Append(cell.Glyph);
                    else
                    {
                        var table = cell.Heavy ? HeavyLines : cell.Dashed ? DashedLines : ThinLines;
                        buffer.Append(table[cell.Mask & 15]);
                    }
                } while (x <= last && _cells[y, x].Ink == first.Ink && _cells[y, x].Action == first.Action);
                spans.Add(new(buffer.ToString(), first.Ink));
                if (first.Action is { Length: > 0 } act && act != "card-bg")
                {
                    hits.Add(new(y + rowOffset, start + colOffset, x + colOffset, act,
                        act == "Y" ? confirmation : null));
                }
            }
            var line = StyledSpanList.From(spans);
            rows[y] = new(line.Text, Spans: line);
        }
        return (rows, [.. hits]);
    }

    internal TerminalFrame Frame(TeamCommand? confirmation = null)
    {
        var (rows, hits) = BuildRows(confirmation);
        return new(columns + 1, rows, -1, 0, height, 0, Mouse: new(LabmenHits: hits));
    }

    private readonly record struct Point(int X, int Y);

    private static (int BoxWidth, int CardHeight, int GapX, int PitchY) MetricsForZoom(int cols, int graphColumns, int zoomPercent)
    {
        if (zoomPercent <= 50)
        {
            var box = Math.Clamp(Math.Min(15, cols - 2), Math.Min(cols, 8), 15);
            return (box, 1, 5, 3);
        }
        if (zoomPercent <= 75)
        {
            var fit = Math.Min(Math.Max(1, graphColumns), 4);
            var box = Math.Clamp((cols - 6 - 6 * (fit - 1)) / fit, Math.Clamp(cols, 8, 12), 19);
            return (box, 3, 6, 6);
        }
        var targetMax = zoomPercent >= 150 ? 30 : zoomPercent >= 125 ? 26 : 22;
        var targetFit = zoomPercent >= 125 ? Math.Min(Math.Max(1, graphColumns), 2) : Math.Min(Math.Max(1, graphColumns), 3);
        var gap = zoomPercent >= 125 ? 8 : 7;
        var width = Math.Clamp((cols - 6 - gap * (targetFit - 1)) / targetFit, Math.Clamp(cols, 8, 14), targetMax);
        return (width, 4, gap, 7);
    }

    internal static (int WorldW, int WorldH, int BaseLeft, int BaseFirst) MeasureViewport(
        TeamTopology graph,
        string? selected,
        int cols,
        int rows,
        int zoomPercent)
    {
        if (graph.Nodes.Length == 0 || cols <= 0 || rows <= 0) return (0, 0, 0, 0);
        var graphColumns = graph.Nodes.Max(n => n.Column) + 1;
        var (box, cardH, gap, pitchY) = MetricsForZoom(cols, graphColumns, zoomPercent);
        var pitchX = box + gap;
        var worldW = (graphColumns - 1) * pitchX + box + 8;
        var worldH = (graph.Nodes.Max(n => n.Row) + 1) * pitchY + 2;
        var focus = graph.Nodes.FirstOrDefault(n => n.Member.Id == selected) ?? graph.Nodes[0];
        var topAnchor = cardH >= 4 ? 2 : 1;
        var fx = 3 + focus.Column * pitchX;
        var fy = topAnchor + focus.Row * pitchY;
        static int Start(int center, int size, int world) => world <= size ? (world - size) / 2 :
            Math.Clamp(center - size / 2, 0, world - size);
        return (worldW, worldH, Start(fx + box / 2, cols, worldW), Start(fy + cardH / 2, rows, worldH));
    }

    internal static bool FitsInViewport(TeamTopology graph, int cols, int rows, int zoomPercent)
    {
        if (graph.Nodes.Length == 0 || cols <= 0 || rows <= 0) return true;
        var (worldW, worldH, _, _) = MeasureViewport(graph, null, cols, rows, zoomPercent);
        return worldW <= cols && worldH <= rows;
    }

    internal void Graph(
        TeamSnapshot team,
        TeamTopology graph,
        string? selected,
        string? preview,
        int top,
        int cols,
        int rows,
        int zoomPercent,
        bool avoidRightForMinimap,
        int panX = 0,
        int panY = 0)
    {
        cols = Math.Min(cols, columns);
        rows = Math.Min(rows, Math.Max(0, height - top));
        if (graph.Nodes.Length == 0 || cols <= 0 || rows <= 0 || top < 0) return;
        var graphColumns = graph.Nodes.Max(n => n.Column) + 1;
        var (box, cardH, gap, pitchY) = MetricsForZoom(cols, graphColumns, zoomPercent);
        var pitchX = box + gap;
        var worldW = (graphColumns - 1) * pitchX + box + 8;
        var worldH = (graph.Nodes.Max(n => n.Row) + 1) * pitchY + 2;
        var focus = graph.Nodes.FirstOrDefault(n => n.Member.Id == selected) ?? graph.Nodes[0];

        var topAnchor = cardH >= 4 ? 2 : 1;
        Point World(TeamTopologyNode n) => new(3 + n.Column * pitchX, topAnchor + n.Row * pitchY);
        static int Start(int center, int size, int world) => world <= size ? (world - size) / 2 :
            Math.Clamp(center - size / 2, 0, world - size);

        var baseLeft = Start(World(focus).X + box / 2, cols, worldW);
        var baseFirst = Start(World(focus).Y + cardH / 2, rows, worldH);
        var left = worldW <= cols ? baseLeft : Math.Clamp(baseLeft + panX, 0, worldW - cols);
        var first = worldH <= rows ? baseFirst : Math.Clamp(baseFirst + panY, 0, worldH - rows);
        Point Screen(TeamTopologyNode n) => new(World(n).X - left, World(n).Y - first);
        var positions = graph.Nodes.ToDictionary(n => n.Member.Id, Screen, StringComparer.Ordinal);
        var anchorYOffset = cardH == 1 ? 0 : 1; // vertical center of the node box

        void Segment(int x, int y, int endX, int endY, Ink ink, int priority, bool dashed = false, bool heavy = false)
        {
            var x0 = Math.Min(x, endX);
            var y0 = Math.Min(y, endY);
            var x1 = Math.Max(x, endX);
            var y1 = Math.Max(y, endY);
            if (x1 < 0 || y1 < 0 || x0 >= cols || y0 >= rows) return;
            for (var sy = Math.Max(0, y0); sy <= Math.Min(rows - 1, y1); ++sy)
            for (var sx = Math.Max(0, x0); sx <= Math.Min(cols - 1, x1); ++sx)
            {
                ref var cell = ref _cells[top + sy, sx];
                cell.Mask |= (sx < x1 ? 1 : 0) | (sx > x0 ? 2 : 0) | (sy < y1 ? 4 : 0) | (sy > y0 ? 8 : 0);
                if (priority >= cell.Priority)
                {
                    cell.Ink = ink;
                    cell.Priority = priority;
                    cell.Dashed = dashed;
                    cell.Heavy = heavy;
                }
            }
        }
        void Mark(int x, int y, string glyph, Ink ink, int priority)
        {
            if (x < 0 || y < 0 || x >= cols || y >= rows) return;
            ref var cell = ref _cells[top + y, x];
            if (cell.Priority > priority) return;
            cell.Glyph = glyph;
            cell.Ink = ink;
            cell.Priority = priority;
        }

        // Draw normal edges first, then wait & conflict edges on top (App §4.3 Z-order).
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in graph.Edges.OrderBy(e => e.Kind is "wait" or "conflict" ? 1 : 0))
        {
            if (!positions.TryGetValue(edge.From, out var a) || !positions.TryGetValue(edge.To, out var b)) continue;
            var ayCenter = a.Y + anchorYOffset;
            var byCenter = b.Y + anchorYOffset;
            var related = edge.From == selected || edge.To == selected;
            if (edge.Kind == "operator" && b.X == a.X + pitchX)
            {
                var lane = a.X + box + gap / 2;
                var color = related ? Ink.Info : Ink.ToolBorder;
                var srcX = a.X + box;
                Segment(srcX, ayCenter, lane, ayCenter, color, related ? 2 : 1);
                Segment(lane, ayCenter, lane, byCenter, color, related ? 2 : 1);
                Segment(lane, byCenter, b.X - 1, byCenter, color, related ? 2 : 1);
                Mark(b.X - 1, byCenter, "▶", color, 10);
                continue;
            }
            var (tag, ink, rank, dashed, heavy) = edge.Kind switch
            {
                "wait" => ("W", Ink.Approval, 5, true, false),
                "conflict" => ("!", Ink.Error, 6, false, true),
                "introduction" => ("I", Ink.SyntaxType, 3, false, false),
                "peer" => ("P", Ink.Link, 2, false, false),
                _ => ("·", Ink.Info, 1, false, false)
            };
            if (edge.Kind == "conflict") { conflicts.Add(edge.From); conflicts.Add(edge.To); }
            var below = edge.Kind is "wait" or "peer";
            var belowOffset = cardH >= 3 ? cardH + 1 : cardH;
            var ay = below ? a.Y + belowOffset : a.Y - 1;
            var by = below ? b.Y + belowOffset : b.Y - 1;
            var port = Math.Clamp(box / 2 + (edge.Kind is "wait" or "conflict" ? -2 : 1), 1, Math.Max(1, box - 2));
            var ax = a.X + port;
            var bx = b.X + Math.Min(box - 1, port + 1);
            var via = (a.X < b.X || (a.X == b.X && below)) ? b.X - 2 : b.X + box + 2;
            Segment(ax, ay, via, ay, ink, rank, dashed, heavy);
            Segment(via, ay, via, by, ink, rank, dashed, heavy);
            Segment(via, by, bx, by, ink, rank, dashed, heavy);
            Mark(ax, ay, tag, ink, 20 + rank);
            Mark(bx, by, below ? "▲" : "▼", ink, 10 + rank);
        }

        // Draw nodes (App anatomy: semantic symbol + name + optional amber pending dot + activity line + external toggle + subteam summary).
        foreach (var node in graph.Nodes)
        {
            var m = node.Member;
            var (x, y) = positions[m.Id];
            if (x + box <= 0 || x >= cols || y + cardH < 0 || y >= rows) continue;
            var chosen = selected == m.Id;
            var pendingForMember = LabmenView.CountPendingForMember(team, m.Id);
            var error = m.State is "failed" or "error" || conflicts.Contains(m.Id);
            var attention = node.NeedsAttention || (node.Collapsed && node.AttentionDescendants > 0) || pendingForMember > 0;
            var border = chosen ? Ink.BorderActive
                : error ? Ink.Error
                : attention ? Ink.Error
                : preview == m.Id ? Ink.Info
                : Ink.ToolBorder;
            var symbolInk = StateInk(m.State);
            var action = "member:" + m.Id;
            var foldable = node is { Column: > 0, Descendants: > 0 };

            void At(int relRow, int relX, int size, string text, Ink ink, string hit)
            {
                if (relRow >= 0 && relRow < rows) Draw(top + relRow, relX, size, text, ink, hit, cols);
            }

            if (cardH == 1)
            {
                var dot = pendingForMember > 0 ? "•" : "";
                var innerW = Math.Max(1, box - 2);
                var nameW = Math.Max(1, innerW - 2 - (dot.Length > 0 ? 1 : 0));
                At(y, x, 1, chosen ? "«" : "[", border, action);
                At(y, x + 1, 1, node.Symbol, symbolInk, action);
                At(y, x + 2, 1, " ", Ink.Plain, action);
                At(y, x + 3, nameW, TerminalText.Clip(m.Name, nameW), chosen ? Ink.Header : Ink.Plain, action);
                if (dot.Length > 0) At(y, x + box - 2, 1, dot, Ink.Approval, action);
                At(y, x + box - 1, 1, chosen ? "»" : "]", border, action);
            }
            else
            {
                var hRule = new string(chosen ? '━' : '─', Math.Max(0, box - 2));
                var vBar = chosen ? "┃" : "│";
                var tl = chosen ? "┏" : "╭";
                var tr = chosen ? "┓" : "╮";
                var bl = chosen ? "┗" : "╰";
                var br = chosen ? "┛" : "╯";
                At(y, x, box, tl + hRule + tr, border, action);
                At(y + cardH - 1, x, box, bl + hRule + br, border, action);

                // Row 1 inside card: Symbol + Name + optional amber pending dot
                var innerW = Math.Max(1, box - 2);
                At(y + 1, x, box, vBar + new string(' ', innerW) + vBar, border, action);
                var dotReserve = pendingForMember > 0 ? 2 : 0;
                var nameBudget = Math.Max(1, innerW - 3 - dotReserve);
                At(y + 1, x + 2, 2, node.Symbol + " ", symbolInk, action);
                var nameInk = chosen ? Ink.Header : error ? Ink.Error : Ink.Plain;
                At(y + 1, x + 4, nameBudget, TerminalText.Clip(TerminalText.SingleLine(m.Name), nameBudget), nameInk, action);
                if (pendingForMember > 0 && box >= 8)
                    At(y + 1, x + box - 3, 1, "●", Ink.Approval, action);

                // Row 2 inside card (100%+ zoom): live Activity line matching App's 2-line node card!
                if (cardH >= 4)
                {
                    At(y + 2, x, box, vBar + new string(' ', innerW) + vBar, border, action);
                    var actText = TerminalText.Clip(TerminalText.SingleLine(TeamPresentation.Activity(m)), Math.Max(1, innerW - 3));
                    At(y + 2, x + 4, Math.Max(1, innerW - 3), actText, Ink.Quiet, action);
                }
            }

            // Subteam toggle button right beside node + single-line summary below node (App §4.2)
            if (foldable)
            {
                var toggleRow = y + anchorYOffset;
                var toggleX = x + box + 1;
                if (toggleX + 3 <= cols)
                {
                    var glyph = node.Collapsed ? "[▸]" : "[▾]";
                    At(toggleRow, toggleX, 3, glyph, node.AttentionDescendants > 0 ? Ink.Error : Ink.Info, "fold:" + m.Id);
                }
                var summaryRow = y + cardH;
                if (summaryRow >= 0 && summaryRow < rows)
                {
                    var sub = $"子团队 ×{node.Descendants} · 活跃 {node.ActiveDescendants}" +
                        (node.AttentionDescendants > 0 ? $" · ! {node.AttentionDescendants}" : "");
                    At(summaryRow, x + 1, Math.Min(cols - Math.Max(0, x + 1), box + 8), sub,
                        node.AttentionDescendants > 0 ? Ink.Error : Ink.Quiet, action);
                }
            }
        }

        // Overview minimap (only when overflowing viewport & sufficient space, avoiding Inspector card).
        if ((worldW <= cols && worldH <= rows) || cols < 30 || rows < 9) return;
        var mapW = Math.Clamp(cols / 5, 12, 22);
        var mapH = Math.Clamp(rows / 4, 4, 7);
        var mx = avoidRightForMinimap
            ? 1
            : (Screen(focus).X + box / 2 < cols / 2 ? cols - mapW - 1 : 1);
        var my = top + rows - mapH - (avoidRightForMinimap ? 2 : 0);
        if (my < top) my = top;
        if (my + mapH > top + rows) my = Math.Max(top, top + rows - mapH);
        ClearBox(my, mx, mapW, mapH, "card-bg");
        Draw(my, mx, mapW, "╭小地图" + new string('─', Math.Max(0, mapW - 8)) + "╮", Ink.ToolBorder, "card-bg");
        Draw(my + mapH - 1, mx, mapW, "╰" + new string('─', Math.Max(0, mapW - 2)) + "╯", Ink.ToolBorder, "card-bg");
        for (var row = 1; row < mapH - 1; ++row)
        {
            var inY = (row - 1) * worldH / (mapH - 2) < first + rows && row * worldH / (mapH - 2) > first;
            Draw(my + row, mx, mapW, "│" + new string(' ', Math.Max(0, mapW - 2)) + "│", Ink.ToolBorder, "card-bg");
            if (!inY) continue;
            for (var col = 0; col < mapW - 2; ++col)
                if (col * worldW / (mapW - 2) < left + cols && (col + 1) * worldW / (mapW - 2) > left)
                    Draw(my + row, mx + col + 1, 1, "·", Ink.Info, "card-bg");
        }
        foreach (var node in graph.Nodes.Append(focus))
        {
            var point = World(node);
            var cx = mx + 1 + Math.Clamp((point.X + box / 2) * (mapW - 2) / Math.Max(1, worldW), 0, Math.Max(0, mapW - 3));
            var cy = my + 1 + Math.Clamp(point.Y * (mapH - 2) / Math.Max(1, worldH), 0, Math.Max(0, mapH - 3));
            var alert = node.AttentionDescendants > 0 || node.Member.State is "failed" or "error";
            Draw(cy, cx, 1, node == focus ? "◆" : alert ? "!" : "●",
                node == focus ? Ink.BorderActive : alert ? Ink.Error : StateInk(node.Member.State), "map:" + node.Member.Id);
        }
    }

    internal static Ink StateInk(string state) => state switch
    {
        "running" => Ink.ToolSuccess,
        "suspended" or "waiting" => Ink.ToolWarn,
        "failed" or "error" => Ink.Error,
        _ => Ink.Quiet
    };
}
