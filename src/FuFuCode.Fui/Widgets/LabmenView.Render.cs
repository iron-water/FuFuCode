using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial record LabmenView
{
    internal TerminalFrame Render(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var screen = new LabmenCanvas(width, height);
        var cols = screen.Columns;
        if (Team is { } target && Pending is { } command)
        {
            DrawConfirmation(screen, height, target, command);
            return screen.Frame(command);
        }
        if (BillOpen && Team is { } billed)
        {
            DrawBill(screen, height, billed);
            return screen.Frame();
        }
        if (cols >= 66)
            screen.Bar(0, ("[对话]", "Escape"), ("[←]", "LeftArrow"), ("[→]", "RightArrow"), ("[N 调集]", "N"),
                ("[Tab 收件箱]", "Tab"), ("[R 刷新]", "R"), ("[新对话]", "F2"), ("[B 账单]", "B"));
        else
            screen.Bar(0, ("[Esc]", "Escape"), ("[←]", "LeftArrow"), ("[→]", "RightArrow"), ("[Tab]", "Tab"),
                ("[B 账单]", "B"), ("[N 调集]", "N"), ("[R]", "R"), ("[F2]", "F2"));
        if (Team is not { } team)
        {
            screen.Draw(2, 0, cols, Message ?? "暂无团队 · 按 N 从当前会话调集", Ink.Quiet);
            return screen.Frame();
        }

        var topology = Topology;
        var names = team.Members.ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
        var sidebar = cols >= 76 ? Math.Min(44, cols / 3) : Inbox ? cols : 0;
        var graph = cols - sidebar;
        var footer = height >= 11 ? 5 : height >= 7 ? 2 : 0;
        var top = height >= 7 ? 3 : 1;
        var rows = Math.Max(0, height - top - footer);
        if (top == 3)
        {
            screen.Draw(1, 0, cols, $"Labmen {Array.IndexOf(Teams, team) + 1}/{Teams.Length} · {team.Goal}", Ink.Header);
            var kinds = topology.Edges.Select(e => e.Kind).ToHashSet(StringComparer.Ordinal);
            var legend = (kinds.Contains("wait") ? "  W 等待" : "") + (kinds.Contains("conflict") ? "  ! 冲突" : "") +
                (kinds.Contains("peer") ? "  P 同伴" : "") + (kinds.Contains("introduction") ? "  I 引介" : "");
            screen.Draw(2, 0, graph, $"拓扑 {topology.Nodes.Length}/{team.Members.Length}{legend}  ↑↓ 选择", Inbox ? Ink.Quiet : Ink.PanelTitle, "graph");
            screen.Draw(2, graph, sidebar, $"│ 收件箱 ({team.Inbox.Length})", Inbox ? Ink.PanelTitle : Ink.Quiet, "inbox");
        }
        screen.Graph(topology, Member?.Id, PreviewId, top, graph, rows, !Inbox);
        if (sidebar > 0)
        {
            var current = Notice?.DeliveryId;
            var center = Array.FindIndex(team.Inbox, n => n.DeliveryId == current);
            var start = Math.Clamp(center - rows / 2, 0, Math.Max(0, team.Inbox.Length - rows));
            for (var i = start; i < Math.Min(start + rows, team.Inbox.Length); ++i)
            {
                var n = team.Inbox[i];
                var ink = Inbox && n.DeliveryId == current ? Ink.Selection : n.Delivery switch
                {
                    "approval" or "ask" or "publish_check" when n.To == "human" => Ink.Approval,
                    "conflict" or "conflict_interrupted" or "deadlock" => Ink.Error,
                    _ => Ink.Quiet
                };
                screen.Draw(top + i - start, graph, sidebar, $"│ {names.GetValueOrDefault(n.From, n.From)} · {n.Body}", ink, "notice:" + n.DeliveryId);
            }
        }
        if (footer >= 5)
        {
            var b = team.Bill;
            screen.Draw(height - 5, 0, cols, $"[B 账单] 槽 {team.ActiveSlots} · {b.TokenDisplay} tokens · {b.EffectiveParallelism:F2}× 并行 · {b.WallSeconds:F1}s · 等待 {b.WaitSeconds:F1}s · 失败 {b.Failures} · 提问 {b.Questions}", Ink.Quiet, "B");
            var (title, detail) = Detail(topology, names, cols);
            var offset = Math.Clamp(PreviewId == null ? DetailOffset : 0, 0, Math.Max(0, detail.Count - 1));
            var page = detail.Count > 1 ? $"{offset + 1}/{detail.Count} · " : "";
            screen.Draw(height - 4, 0, cols, page + title, Ink.Header);
            if (detail.Count > 0) screen.Draw(height - 3, 0, cols, detail[offset].Text, Ink.Plain);
        }
        if (footer >= 2)
        {
            var hint = Inbox ? "PgUp/PgDn 查看全文 · Tab 拓扑" : "↑↓ 选择 · 空格 折叠/展开 · PgUp/PgDn 详情 · Esc 返回";
            screen.Draw(height - 2, 0, cols, ConfirmStop ? $"再次按 X 停止 {Member?.Name}" : Message ?? hint,
                ConfirmStop ? Ink.Approval : Ink.Quiet);
            DrawActions(screen, height - 1);
        }
        return screen.Frame();
    }

    private void DrawActions(LabmenCanvas screen, int row)
    {
        if (Inbox)
        {
            var enter = ReplyCommand != null ? "[Enter 回复提问]" :
                Notice is { Delivery: "approval", To: "human" } ? "[Enter 前往审批]" :
                InboxAction?.Action switch
                {
                    "publish" => "[Enter 核对封存版本]",
                    "resolve_conflict" => "[Enter 解除冲突提示]",
                    _ => ""
                };
            screen.Bar(row, (enter, "Enter"), ("[Tab 拓扑]", "Tab"), ("[上一行]", "PageUp"), ("[下一行]", "PageDown"));
            return;
        }
        if (screen.Columns < 68)
            screen.Bar(row, ("[跟随]", "Enter"), ("[折叠]", "Spacebar"), ("[A 接入]", "A"), ("[D 删整队]", "D"),
                ("[S]", "S"), ("[I]", "I"), (Member?.Workspace == "fork" ? "[P]" : "", "P"), ("[X]", "X"));
        else
            screen.Bar(row, ("[Enter 跟随]", "Enter"), ("[S 发送]", "S"), ("[I 插话]", "I"),
                (Member?.Workspace == "fork" ? "[P 发布]" : "", "P"), ("[X 停止]", "X"),
                ("[A 接入]", "A"), ("[D 删整队]", "D"), ("[空格 折叠]", "Spacebar"));
    }

    private (string Title, List<TerminalText.Slice> Lines) Detail(TeamTopology graph, Dictionary<string, string> names, int cols)
    {
        var lines = new List<TerminalText.Slice>();
        void Add(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) TerminalText.Wrap(TerminalText.Clean(text), Math.Max(1, cols), 0, lines);
        }
        string Name(string id) => names.GetValueOrDefault(id, id == "human" ? "人类" : id);
        if (Inbox)
        {
            if (Notice is not { } n) return ("暂无收件项", lines);
            Add(n.Body);
            return ($"{Name(n.From)} · {n.Delivery} · {n.Time.ToLocalTime():g}", lines);
        }
        var preview = PreviewId == null ? null : graph.Nodes.FirstOrDefault(n => n.Member.Id == PreviewId)?.Member;
        if ((preview ?? Member) is not { } m) return ("暂无成员", lines);
        var links = graph.Edges.Where(e => e.From == m.Id || e.To == m.Id).ToArray();
        if (m.WaitingFor != null) Add("等待 → " + Name(m.WaitingFor));
        else if (m.WaitCall != null)
            Add("等待 → " + string.Join("、", links.Where(e => e.Kind == "wait" && e.From == m.Id).Select(e => Name(e.To)).DefaultIfEmpty("下属")));
        if (m.WaitDeadline is { } deadline) Add($"等待截止 {deadline.ToLocalTime():g}");
        if (m.BatchDoneWhen is { } condition) Add($"本批验收：{condition}");
        Add(m.OutputWarning);
        foreach (var edge in links) Add($"{Name(edge.From)} ─{edge.Kind}→ {Name(edge.To)}");
        Add(m.Goal);
        Add(m.Result);
        return ($"{(preview != null ? "预览 · " : "")}{m.Name} · {m.State} · {m.Workspace} · {m.TokenDisplay} tokens · {m.Goal}", lines);
    }

    private static List<TerminalText.Slice> BillLines(TeamSnapshot team, int cols)
    {
        var b = team.Bill;
        var lines = new List<TerminalText.Slice>();
        void Add(string text) => TerminalText.Wrap(TerminalText.Clean(text), Math.Max(1, cols), 0, lines);
        Add($"结果 · 发布 {b.Publications} · 导出 {b.Exports} · 发布失败 {b.PublicationFailures}");
        Add($"发布核验 {b.PublishChecks} · 已核验发布 {b.VerifiedPublications}");
        Add($"速度 · 墙钟 {b.WallSeconds:F1}s · 活跃 {b.ActiveSeconds:F1}s · 有效并行 {b.EffectiveParallelism:F2}×");
        Add($"关键路径 {b.CriticalSeconds:F1}s · 墙钟差 {b.LossSeconds:F1}s · 等待 {b.WaitSeconds:F1}s");
        Add($"成本 · {b.TokenDisplay} tokens · 未报告 {b.UnknownTokenMessages} 条 · 消息 {b.Messages}");
        if (b.TokensPerPublication is { } per) Add($"每次发布 {per:N0} tokens");
        Add($"摩擦 · 失败 {b.Failures} · 取消 {b.Cancellations} · 冲突 {b.Conflicts} · 死锁 {b.Deadlocks}");
        Add($"人工 · 等人 {b.HumanWaitSeconds:F1}s · 提问 {b.Questions} · 人工消息 {b.HumanMessages} · 收件 {b.InboxItems}");
        if (b.CompletionMet is { } met) Add("完成条件评估（仅供参考） · " + (met ? "已满足" : "尚未满足"));
        Add("完成条件 · " + (string.IsNullOrWhiteSpace(team.DoneWhen) ? "未指定" : team.DoneWhen));
        Add("团队 · " + team.Id);
        return lines;
    }

    internal LabmenView Scroll(int delta, int width, int height)
    {
        if (Team is not { } team) return this;
        if (BillOpen)
        {
            var max = Math.Max(0, BillLines(team, width - 1).Count - Math.Max(1, height - 2));
            return this with { BillOffset = Math.Clamp(Math.Min(BillOffset, max) + delta, 0, max) };
        }
        var names = team.Members.ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
        var end = Math.Max(0, Detail(Topology, names, width - 1).Lines.Count - 1);
        return this with { DetailOffset = Math.Clamp(Math.Min(DetailOffset, end) + delta, 0, end) };
    }

    private void DrawBill(LabmenCanvas screen, int height, TeamSnapshot team)
    {
        var lines = BillLines(team, screen.Columns);
        var count = Math.Max(1, height - 2);
        var offset = Math.Clamp(BillOffset, 0, Math.Max(0, lines.Count - count));
        screen.Draw(0, 0, screen.Columns, $"账单 {offset + 1}–{Math.Min(lines.Count, offset + count)}/{lines.Count} · {team.Goal}", Ink.Header);
        for (var i = 0; i < count && offset + i < lines.Count; ++i)
            screen.Draw(i + 1, 0, screen.Columns, lines[offset + i].Text, Ink.Plain);
        if (height > 2)
            screen.Bar(height - 1, ("[B 返回]", "B"), ("[↑]", "UpArrow"), ("[↓]", "DownArrow"),
                ("[PgUp]", "PageUp"), ("[PgDn]", "PageDown"), ("[R 刷新]", "R"));
    }

    private void DrawConfirmation(LabmenCanvas screen, int height, TeamSnapshot team, TeamCommand command)
    {
        var attach = command.Action == "attach";
        var publish = command.Action == "publish";
        var conflict = command.Action == "resolve_conflict";
        var title = attach ? "接入当前普通会话" : publish ? "核验封存版本并发布" : conflict ? "解除冲突提示" : "删除整队";
        screen.Draw(0, 0, screen.Columns, $"确认{title}？", Ink.Approval);
        var rows = new List<TerminalText.Slice>();
        string Label(string text) => TerminalText.Clip(TerminalText.SingleLine(text), Math.Max(1, screen.Columns - 10));
        var description = attach
            ? $"当前会话 {command.MemberId} 将加入团队，接受所选操作者的协作权限约束。\n操作者：{Label(Member?.Name ?? "")} · {command.OtherId}"
            : publish ? $"{Notice?.Body}\n仅授权此版本发布到团队分支，不会导出或推送。"
            : conflict ? $"{Notice?.Body}\n仅解除此提示，不会合并文件或更改工作区。"
            : "将删除团队记录及调集生成的成员会话，无法撤销。原对话与人工接入的会话保留。";
        TerminalText.Wrap(TerminalText.Clean($"团队：{Label(team.Goal)} · {team.Id}\n{description}"), Math.Max(1, screen.Columns), 0, rows);
        if (rows.Count > height - 2 || screen.Columns < 20)
        {
            screen.Draw(1, 0, screen.Columns, publish ? "请放大窗口或改用 CLI 核验。" : "请放大窗口后再确认。", Ink.Approval);
            if (height > 2) screen.Bar(height - 1, ("[Esc 取消]", "Escape"));
            return;
        }
        for (var i = 0; i < rows.Count; ++i) screen.Draw(i + 1, 0, screen.Columns, rows[i].Text, Ink.Plain);
        var confirm = attach ? "确认接入" : publish ? "确认核验并发布" : conflict ? "解除冲突提示" : "确认删除整队";
        screen.Bar(height - 1, ($"[Y {confirm}]", "Y"), ("[Esc 取消]", "Escape"));
    }
}
