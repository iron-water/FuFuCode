using System.Text;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>One terminal-sized raster, never a grid the size of the team. Paint and hit testing share the same cells.</summary>
internal sealed class LabmenCanvas(int width, int height)
{
    private struct Cell
    {
        public string? Glyph, Action;
        public Ink Ink;
        public int Mask, Priority;
    }

    private readonly Cell[,] _cells = new Cell[height, width - 1]; // Leave the wrap-pending column untouched.
    private static readonly string[] Lines = [" ", "─", "─", "─", "│", "┌", "┐", "┬", "│", "└", "┘", "┴", "│", "├", "┤", "┼"];
    internal int Columns => width - 1;

    internal void Draw(int row, int x, int size, string text, Ink ink, string? action = null, int? right = null)
    {
        var end = Math.Min(right ?? Columns, Columns);
        if (row < 0 || row >= height || x >= end || size <= 0 || x + size <= 0) return;
        var value = TerminalText.Clip(TerminalText.SingleLine(text), size);
        for (var i = 0; i < value.Length && x < end;)
        {
            var length = TerminalText.NextGlyph(value.AsSpan(i), out var cells);
            if (cells > 0 && x >= 0 && x + cells <= end)
            {
                // Empty glyphs are the second cell of a wide cluster. A minimap can cover either half.
                if (_cells[row, x].Glyph == "" && x > 0) _cells[row, x - 1] = default;
                if (x + cells < Columns && _cells[row, x + cells].Glyph == "") _cells[row, x + cells] = default;
                _cells[row, x] = new() { Glyph = value.Substring(i, length), Ink = ink, Action = action };
                if (cells == 2) _cells[row, x + 1] = new() { Glyph = "", Ink = ink, Action = action };
            }
            i += length;
            x += cells;
        }
    }

    internal void Bar(int row, params (string Text, string Key)[] items)
    {
        var x = 0;
        foreach (var (text, key) in items)
        {
            var size = TerminalText.Width(text);
            if (size == 0 || size + x > Columns) continue; // Never make a cut-off action clickable.
            Draw(row, x, size, text, Ink.Info, key);
            x += size + 1;
        }
    }

    internal TerminalFrame Frame(TeamCommand? confirmation = null)
    {
        var rows = new ScreenRow[height];
        var hits = new List<LabmenHit>();
        var buffer = new StringBuilder();
        var spans = new List<StyledSpan>();
        for (var y = 0; y < height; ++y)
        {
            spans.Clear();
            var last = Columns - 1;
            while (last >= 0 && _cells[y, last] is { Glyph: null, Mask: 0 }) --last;
            for (var x = 0; x <= last;)
            {
                var start = x;
                var first = _cells[y, x];
                buffer.Clear();
                do
                {
                    ref var cell = ref _cells[y, x++];
                    buffer.Append(cell.Glyph ?? Lines[cell.Mask]);
                } while (x <= last && _cells[y, x].Ink == first.Ink && _cells[y, x].Action == first.Action);
                spans.Add(new(buffer.ToString(), first.Ink));
                if (first.Action != null) hits.Add(new(y, start, x, first.Action, first.Action == "Y" ? confirmation : null));
            }
            var line = StyledSpanList.From(spans);
            rows[y] = new(line.Text, Spans: line);
        }
        return new(width, rows, 0, 0, height, 0, Mouse: new(LabmenHits: [.. hits]));
    }

    private readonly record struct Point(int X, int Y);

    internal void Graph(TeamTopology graph, string? selected, string? preview, int top, int cols, int rows, bool focused)
    {
        if (graph.Nodes.Length == 0 || cols <= 0 || rows <= 0) return;
        const int gap = 9, pitchY = 5;
        var columns = graph.Nodes.Max(n => n.Column) + 1;
        var fit = Math.Min(columns, 3);
        var box = Math.Clamp((cols - 8 - gap * (fit - 1)) / fit, Math.Clamp(cols, 6, 12), 21);
        var pitchX = box + gap;
        var worldW = (columns - 1) * pitchX + box + 8;
        var worldH = (graph.Nodes.Max(n => n.Row) + 1) * pitchY;
        var focus = graph.Nodes.FirstOrDefault(n => n.Member.Id == selected) ?? graph.Nodes[0];
        Point World(TeamTopologyNode n) => new(4 + n.Column * pitchX, 2 + n.Row * pitchY);
        static int Start(int center, int size, int world) => world <= size ? (world - size) / 2 :
            Math.Clamp(center - size / 2, 0, world - size);
        var left = Start(World(focus).X + box / 2, cols, worldW);
        var first = Start(World(focus).Y, rows, worldH);
        Point Screen(TeamTopologyNode n) => new(World(n).X - left, World(n).Y - first);
        var positions = graph.Nodes.ToDictionary(n => n.Member.Id, Screen, StringComparer.Ordinal);

        // Mask bits: right, left, down, up. Clip the run, not its endpoints, so a cut edge has no fake corner.
        void Segment(int x, int y, int endX, int endY, Ink ink, int priority)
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
                if (priority >= cell.Priority) { cell.Ink = ink; cell.Priority = priority; }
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

        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in graph.Edges)
        {
            var a = positions[edge.From];
            var b = positions[edge.To];
            var related = edge.From == selected || edge.To == selected;
            if (edge.Kind == "operator" && b.X == a.X + pitchX)
            {
                var lane = a.X + box + gap / 2;
                var color = related ? Ink.Info : Ink.Quiet;
                Segment(a.X + box - 1, a.Y, lane, a.Y, color, 1);
                Segment(lane, a.Y, lane, b.Y, color, 1);
                Segment(lane, b.Y, b.X - 1, b.Y, color, 1);
                Mark(b.X - 1, b.Y, "▶", color, 10);
                continue;
            }
            var (tag, ink, rank) = edge.Kind switch
            {
                "wait" => ("W", Ink.Approval, 5),
                "conflict" => ("!", Ink.Error, 4),
                "introduction" => ("I", Ink.SyntaxType, 3),
                "peer" => ("P", Ink.Link, 2),
                _ => ("·", Ink.Info, 1)
            };
            if (edge.Kind == "conflict") { conflicts.Add(edge.From); conflicts.Add(edge.To); }
            // Secondary links use the two free rows between node bands. The vertical leg stays in a gutter,
            // including for peers in one column, back edges and long links crossing several columns.
            var below = edge.Kind is "wait" or "peer";
            var ay = a.Y + (below ? 2 : -2);
            var by = b.Y + (below ? 2 : -2);
            // Separate the two link types sharing a lane and the two ends of a reciprocal link.
            var port = box / 2 + (edge.Kind is "wait" or "conflict" ? -2 : 1);
            var ax = a.X + port;
            var bx = b.X + port + 1;
            var via = (a.X < b.X || a.X == b.X && below) ? b.X - 3 : b.X + box + 2;
            Segment(ax, ay, via, ay, ink, rank);
            Segment(via, ay, via, by, ink, rank);
            Segment(via, by, bx, by, ink, rank);
            Mark(ax, ay, tag, ink, 20 + rank);
            Mark(bx, by, below ? "▲" : "▼", ink, 10 + rank);
        }

        foreach (var node in graph.Nodes)
        {
            var m = node.Member;
            var (x, y) = positions[m.Id];
            if (x + box <= 0 || x >= cols || y < -1 || y > rows) continue;
            var chosen = selected == m.Id && focused;
            var error = m.State is "failed" or "error" || conflicts.Contains(m.Id);
            var attention = node.NeedsAttention || m.WaitingFor != null || m.State is "suspended" or "waiting" || node.AttentionDescendants > 0;
            var border = error ? Ink.Error : attention ? Ink.Approval : chosen ? Ink.BorderActive :
                preview == m.Id ? Ink.Info : Ink.ToolBorder;
            var action = "member:" + m.Id;
            var foldable = node is { Column: > 0, Descendants: > 0 };
            void At(int row, string text, Ink ink, string hit)
            {
                if (row >= 0 && row < rows) Draw(top + row, x, box, text, ink, hit, cols);
            }
            var rule = new string(chosen ? '═' : '─', box - 2);
            At(y - 1, chosen ? $"╔{rule}╗" : $"┌{rule}┐", border, action);
            At(y + 1, chosen ? $"╚{rule}╝" : $"└{rule}┘", border, action);
            if (foldable && y > 0 && y <= rows)
                Draw(top + y - 1, x + 1, box - 2, $"{(node.Collapsed ? '▸' : '▾')} ×{node.Descendants}", border, "fold:" + m.Id, cols);
            if (node.Collapsed && y + 1 >= 0 && y + 1 < rows)
                Draw(top + y + 1, x + 1, box - 2, $"●{node.ActiveDescendants} !{node.AttentionDescendants}", border, action, cols);
            if (y < 0 || y >= rows) continue;
            var bar = chosen ? "║" : "│";
            At(y, bar + new string(' ', box - 2) + bar, border, action);
            Draw(top + y, x + 1, box - 2, $"{node.Symbol} {m.Name}", chosen ? Ink.Selection :
                error ? Ink.Error : attention ? Ink.Approval : Ink.Plain, action, cols);
        }

        if (worldW <= cols && worldH <= rows || cols < 24 || rows < 8) return;
        // Keep the map in the corner opposite the selection. Map cells carry member IDs, not array indexes.
        var mapW = Math.Clamp(cols / 4, 10, 24);
        var mapH = Math.Clamp(rows / 4, 4, 8);
        var mx = Screen(focus).X + box / 2 < cols / 2 ? cols - mapW : 0;
        var my = top + (Screen(focus).Y < rows / 2 ? rows - mapH : 0);
        Draw(my, mx, mapW, "┌小地图" + new string('─', mapW - 8) + "┐", Ink.Quiet);
        Draw(my + mapH - 1, mx, mapW, "└" + new string('─', mapW - 2) + "┘", Ink.Quiet);
        for (var row = 1; row < mapH - 1; ++row)
        {
            var inY = (row - 1) * worldH / (mapH - 2) < first + rows && row * worldH / (mapH - 2) > first;
            Draw(my + row, mx, mapW, "│" + new string(' ', mapW - 2) + "│", Ink.Quiet);
            if (!inY) continue;
            for (var col = 0; col < mapW - 2; ++col)
                if (col * worldW / (mapW - 2) < left + cols && (col + 1) * worldW / (mapW - 2) > left)
                    Draw(my + row, mx + col + 1, 1, "·", Ink.Info);
        }
        foreach (var node in graph.Nodes.Append(focus))
        {
            var point = World(node);
            var cx = mx + 1 + (point.X + box / 2) * (mapW - 2) / worldW;
            var cy = my + 1 + point.Y * (mapH - 2) / worldH;
            var alert = node.AttentionDescendants > 0 || node.Member.State is "failed" or "error";
            Draw(cy, cx, 1, node == focus ? "◆" : alert ? "!" : "●",
                node == focus ? Ink.Selection : alert ? Ink.Error : Ink.ToolPath, "map:" + node.Member.Id);
        }
    }
}
