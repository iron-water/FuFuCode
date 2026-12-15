using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal readonly record struct LabmenHit(int Row, int Start, int End, string Action);

internal sealed record LabmenView(TeamSnapshot[] Teams, string? TeamId = null, string? MemberId = null,
    string? NoticeId = null, bool Inbox = false, bool ConfirmStop = false, string? Message = null,
    int DetailOffset = 0)
{
    internal TeamSnapshot? Team => Teams.FirstOrDefault(x => x.Id == TeamId) ?? Teams.FirstOrDefault();
    internal TeamMember? Member => Team?.Members.FirstOrDefault(x => x.Id == MemberId) ?? Team?.Members.FirstOrDefault();
    internal TeamNotice? Notice => Team?.Inbox.FirstOrDefault(x => x.DeliveryId == NoticeId) ?? Team?.Inbox.FirstOrDefault();

    internal TeamCommand? ReplyCommand => Notice is { Delivery: "ask", To: "human" } question && Team is { } team
        ? new("reply", team.Id, question.From, InReplyTo: question.DeliveryId) : null;

    internal static HashSet<(string Team, string Id)> NoticeKeys(IEnumerable<TeamSnapshot> teams) =>
        teams.SelectMany(t => t.Inbox.Where(n => n.To == "human" || n.Delivery == "result")
            .Select(n => (t.Id, n.DeliveryId))).ToHashSet();

    internal static TeamSnapshot[] MergeTeams(TeamSnapshot[] current, TeamSnapshot[] changes) =>
        changes.Concat(current).GroupBy(t => t.Id).Select(group => group.MaxBy(t => t.Updated)!).ToArray();

    internal LabmenView Refresh(TeamSnapshot[] teams, string? focus)
    {
        var next = new LabmenView(teams.OrderByDescending(t => t.Updated).ToArray(), focus);
        if (next.Team is null || next.Team.Id != Team?.Id) return next;
        next = next with { MemberId = Member?.Id, NoticeId = Notice?.DeliveryId, Inbox = Inbox, Message = Message };
        return next with
        {
            ConfirmStop = next.Member?.Id == Member?.Id && ConfirmStop,
            DetailOffset = next.Notice?.DeliveryId == Notice?.DeliveryId ? DetailOffset : 0
        };
    }

    internal LabmenView Move(int delta, bool teams = false)
    {
        static string? Next(IEnumerable<string> values, string? value, int delta)
        {
            var ids = values.ToArray();
            return ids.Length == 0 ? null : ids[Math.Clamp(Array.IndexOf(ids, value) + delta, 0, ids.Length - 1)];
        }
        if (teams) return new(Teams, Next(Teams.Select(x => x.Id), Team?.Id, delta));
        if (Team is not { } t) return this;
        return Inbox ? this with { NoticeId = Next(t.Inbox.Select(x => x.DeliveryId), Notice?.DeliveryId, delta), DetailOffset = 0 }
            : this with { MemberId = Next(t.Members.Select(x => x.Id), Member?.Id, delta), ConfirmStop = false };
    }

    internal TerminalFrame Render(int width, int height)
    {
        var cols = width - 1;
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));
        var hits = new List<LabmenHit>();
        void Draw(int y, int x, int size, string text, Ink ink, string? action = null)
        {
            if (y < 0 || y >= height || x >= cols || size <= 0) return;
            var clipped = TerminalText.Clip(TerminalText.SingleLine(text), Math.Min(size, cols - x));
            var pad = x - TerminalText.Width(rows[y].Text);
            if (pad < 0) return;
            var spans = rows[y].Spans?.ToList() ?? [];
            if (pad > 0) spans.Add(new(new string(' ', pad)));
            spans.Add(new(clipped, ink));
            var line = StyledSpanList.From(spans);
            rows[y] = new(line.Text, ink, Spans: line);
            if (action != null) hits.Add(new(y, x, x + TerminalText.Width(clipped), action));
        }
        void Bar(int y, params (string Text, string Key)[] items)
        {
            var x = 0;
            foreach (var (text, key) in items)
            {
                Draw(y, x, cols - x, text, Ink.Info, key);
                x += TerminalText.Width(text) + 1;
            }
        }
        Bar(0, ("[对话]", "Escape"), ("[←]", "LeftArrow"), ("[→]", "RightArrow"), ("[N 调集]", "N"),
            ("[Tab 收件箱]", "Tab"), ("[R 刷新]", "R"), ("[新对话]", "F2"));
        if (Team is not { } t)
            Draw(2, 0, cols, Message ?? "暂无团队 · 按 N 从当前会话调集", Ink.Quiet);
        else
        {
            var member = Member;
            var notice = Notice;
            var names = t.Members.ToDictionary(x => x.Id, x => x.Name);
            string Name(string id) => names.GetValueOrDefault(id, id);
            Draw(1, 0, cols, $"Labmen {Array.IndexOf(Teams, t) + 1}/{Teams.Length}  {t.Goal}", Ink.Header);
            var sidebar = cols >= 76 ? Math.Min(44, cols / 3) : Inbox ? cols : 0;
            var graph = cols - sidebar;
            var count = Math.Max(0, height - 8);
            Draw(2, 0, graph, $"拓扑 · {t.Members.Length} 成员   ↑↓ 选择", Inbox ? Ink.Quiet : Ink.PanelTitle, "graph");
            var center = Array.FindIndex(t.Members, m => m.Id == member?.Id);
            var start = Math.Clamp(center - count / 2, 0, Math.Max(0, t.Members.Length - count));
            var edges = t.Edges.ToLookup(e => e.To);
            for (var i = start; i < Math.Min(start + count, t.Members.Length); ++i)
            {
                var m = t.Members[i];
                var symbol = m.State.ToLowerInvariant() switch
                {
                    "running" => "●", "failed" or "error" => "✕", "suspended" or "waiting" => "◌",
                    "cancelled" or "canceled" => "×", "completed" or "ended" => "✓", _ => "○"
                };
                var y = 3 + i - start;
                var source = m.OperatorId ?? edges[m.Id].FirstOrDefault()?.From;
                var split = source is null ? 0 : graph / 3;
                if (source != null)
                {
                    Draw(y, 0, split, Name(source), Ink.Quiet, "member:" + source);
                    Draw(y, split, 5, " ──▶ ", Ink.Quiet);
                    split += 5;
                }
                var ink = symbol == "✕" ? Ink.Error : m.WaitingFor != null ? Ink.Approval : Ink.Plain;
                Draw(y, split, graph - split, $"{(m.Id == member?.Id ? '›' : ' ')}{symbol} {m.Name}  {m.State}",
                    !Inbox && m.Id == member?.Id ? Ink.Selection : ink, "member:" + m.Id);
            }
            Draw(2, graph, sidebar, $"│ 收件箱 ({t.Inbox.Length})", Inbox ? Ink.PanelTitle : Ink.Quiet, "inbox");
            center = Array.FindIndex(t.Inbox, n => n.DeliveryId == notice?.DeliveryId);
            start = Math.Clamp(center - count / 2, 0, Math.Max(0, t.Inbox.Length - count));
            for (var i = start; i < Math.Min(start + count, t.Inbox.Length); ++i)
            {
                var n = t.Inbox[i];
                Draw(3 + i - start, graph, sidebar, $"│ {Name(n.From)} · {n.Body}",
                    Inbox && n.DeliveryId == notice?.DeliveryId ? Ink.Selection : Ink.Quiet, "notice:" + n.DeliveryId);
            }
            if (height >= 8)
            {
                var b = t.Bill;
                Draw(height - 5, 0, cols, $"槽 {t.ActiveSlots} · {b.Tokens:N0} tokens · {b.EffectiveParallelism:F2}× 并行 · {b.WallSeconds:F1}s · 等待 {b.WaitSeconds:F1}s · 失败 {b.Failures} · 提问 {b.Questions}", Ink.Quiet);
                if (Inbox && notice != null)
                {
                    var lines = new List<TerminalText.Slice>();
                    TerminalText.Wrap(TerminalText.Clean(notice.Body), Math.Max(1, cols), 0, lines);
                    var offset = Math.Clamp(DetailOffset, 0, lines.Count - 1);
                    Draw(height - 4, 0, cols, $"PgUp/PgDn {offset + 1}/{lines.Count} · {Name(notice.From)} · {notice.Delivery} · {notice.Time.ToLocalTime():g}", Ink.Header);
                    Draw(height - 3, 0, cols, lines[offset].Text, Ink.Plain);
                }
                else if (member != null)
                {
                    Draw(height - 4, 0, cols, $"{member.Name} · {member.Workspace} · {member.Tokens:N0} tokens · {member.Goal}", Ink.Header);
                    var links = t.Edges.Where(e => e.From == member.Id || e.To == member.Id)
                        .Select(e => $"{Name(e.From)} ─{e.Kind}→ {Name(e.To)}");
                    Draw(height - 3, 0, cols, member.WaitingFor is { } wait ? "等待 → " + Name(wait) : member.Result ?? string.Join("  ", links), Ink.Plain);
                }
                Draw(height - 2, 0, cols, ConfirmStop ? $"再次按 X 停止 {member?.Name}" : Message ?? "Esc 返回对话", ConfirmStop ? Ink.Approval : Ink.Quiet);
                if (Inbox)
                {
                    if (ReplyCommand != null)
                        Bar(height - 1, ("[Enter 回复提问]", "Enter"), ("[Tab 拓扑]", "Tab"));
                    else if (notice is { Delivery: "approval", To: "human" })
                        Bar(height - 1, ("[Enter 前往审批]", "Enter"), ("[Tab 拓扑]", "Tab"));
                    else
                        Bar(height - 1, ("[Tab 拓扑]", "Tab"));
                }
                else if (member?.Workspace == "fork")
                    Bar(height - 1, ("[Enter 跟随]", "Enter"), ("[S 发送]", "S"), ("[I 插话]", "I"), ("[P 发布]", "P"), ("[X 停止]", "X"), ("[B 账单]", "B"));
                else
                    Bar(height - 1, ("[Enter 跟随]", "Enter"), ("[S 发送]", "S"), ("[I 插话]", "I"), ("[X 停止]", "X"), ("[B 账单]", "B"));
            }
        }
        return new(width, rows, 0, 0, height, 0, Mouse: new(LabmenHits: [.. hits]));
    }
}
