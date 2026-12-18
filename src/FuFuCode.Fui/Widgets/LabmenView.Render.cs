using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal readonly record struct LabmenRect(int Top, int Left, int Width, int Height)
{
    internal bool Contains(int row, int col) =>
        Width > 0 && Height > 0 && row >= Top && row < Top + Height && col >= Left && col < Left + Width;
}

internal sealed partial record LabmenView
{
    private readonly record struct RibbonItem(string Text, Ink Ink, string? Action, bool Enabled = true);

    private readonly record struct InspectorLine(string Text, Ink Ink, string? Action = null);

    internal TerminalFrame Render(int width, int height) => Render(width, height, conversationId: null);

    internal TerminalFrame Render(int width, int height, string? conversationId)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var cols = Math.Max(0, width - 1);
        var screen = new LabmenCanvas(cols, height);
        Paint(screen, conversationId);
        var (rows, hits) = screen.BuildRows(Pending);
        return new(width, rows, -1, 0, height, 0, Mouse: new(LabmenHits: hits));
    }

    internal ScreenRow[] RenderRegion(
        int columns,
        int height,
        int rowOffset,
        int colOffset,
        string? conversationId,
        out LabmenHit[] hits)
    {
        columns = Math.Max(0, columns);
        height = Math.Max(1, height);
        var screen = new LabmenCanvas(columns, height, rowOffset, colOffset);
        Paint(screen, conversationId);
        var (rows, builtHits) = screen.BuildRows(Pending);
        hits = builtHits;
        return rows;
    }

    internal (int RibbonRow, int DividerRow, int CanvasTop, int CanvasRows, int StatusRow) ComputeBands(int height)
    {
        height = Math.Max(1, height);
        var showRibbon = !BarHidden && height >= 4;
        var showStatus = height >= 6;
        var showDivider = showRibbon && height >= 8;

        if (!showRibbon)
        {
            var statusRow = showStatus ? height - 1 : -1;
            var canvasRows = Math.Max(1, height - (showStatus ? 1 : 0));
            return (-1, -1, 0, canvasRows, statusRow);
        }

        if (BarPlacement == LabmenCommandBarPlacement.Bottom)
        {
            var ribbonRow = height - 1;
            var dividerRow = showDivider ? height - 2 : -1;
            var statusRow = showStatus ? (showDivider ? height - 3 : height - 2) : -1;
            var bottomChrome = 1 + (showDivider ? 1 : 0) + (showStatus ? 1 : 0);
            var canvasRows = Math.Max(1, height - bottomChrome);
            return (ribbonRow, dividerRow, 0, canvasRows, statusRow);
        }

        // Top placement (default)
        var topDivider = showDivider ? 1 : -1;
        var topCanvas = 1 + (showDivider ? 1 : 0);
        var topStatus = showStatus ? height - 1 : -1;
        var topCanvasRows = Math.Max(1, height - topCanvas - (showStatus ? 1 : 0));
        return (0, topDivider, topCanvas, topCanvasRows, topStatus);
    }

    internal LabmenRect ComputeInspectorRect(int cols, int height)
    {
        var (_, _, canvasTop, canvasRows, _) = ComputeBands(height);
        if (!InspectorOpen || Member is null || Team is null || Pending is not null || LifetimeIndex is not null || BillOpen)
            return default;
        if (cols < 20 || canvasRows < 6)
            return new(canvasTop, 0, cols, canvasRows);
        if (cols >= 84 && canvasRows >= 12)
        {
            var w = Math.Min(Math.Clamp(cols * 38 / 100, 34, 44), Math.Max(26, cols - 20));
            var h = Math.Max(9, canvasRows - 2);
            return new(canvasTop + 1, Math.Max(0, cols - w - 1), w, h);
        }
        var narrowW = Math.Max(20, cols - 2);
        var narrowH = Math.Clamp(canvasRows / 2, Math.Min(canvasRows, 7), Math.Min(canvasRows, 11));
        return new(canvasTop + Math.Max(0, canvasRows - narrowH), Math.Max(0, (cols - narrowW) / 2), narrowW, narrowH);
    }

    internal LabmenRect ComputeBillRect(int cols, int height)
    {
        if (!BillOpen || Team is null) return default;
        var (_, _, canvasTop, canvasRows, _) = ComputeBands(height);
        var w = Math.Clamp(cols - 4, Math.Min(cols, 32), 74);
        var h = Math.Clamp(canvasRows - 2, Math.Min(canvasRows, 8), 20);
        var left = Math.Max(0, (cols - w) / 2);
        var top = canvasTop + Math.Max(0, (canvasRows - h) / 2);
        return new(top, left, w, h);
    }

    internal bool IsPointInScrollableCard(int localRow, int localCol, int cols, int height)
    {
        if (BillOpen) return ComputeBillRect(cols, height).Contains(localRow, localCol);
        if (InspectorOpen && Pending is null && LifetimeIndex is null)
            return ComputeInspectorRect(cols, height).Contains(localRow, localCol);
        return false;
    }

    private void Paint(LabmenCanvas screen, string? conversationId)
    {
        var cols = screen.Columns;
        var height = screen.Height;
        if (cols <= 0 || height <= 0) return;

        var (ribbonRow, dividerRow, canvasTop, canvasRows, statusRow) = ComputeBands(height);
        var anchors = new Dictionary<string, int>(StringComparer.Ordinal);

        if (ribbonRow >= 0)
            DrawRibbon(screen, ribbonRow, cols, conversationId, anchors);
        if (dividerRow >= 0)
            screen.Draw(dividerRow, 0, cols, new string('─', cols), Ink.ToolBorder);

        var inspectorRect = ComputeInspectorRect(cols, height);
        var wideInspector = inspectorRect.Width > 0 && inspectorRect.Left > cols / 3;

        if (Team is { } team)
        {
            var topology = Topology;
            // Keep topology centered in the unobscured portion when the right Inspector is docked wide.
            var graphCols = wideInspector ? Math.Clamp(inspectorRect.Left - 1, 0, cols) : cols;
            var graphRows = !wideInspector && inspectorRect.Height > 0
                ? Math.Clamp(inspectorRect.Top - canvasTop, 0, canvasRows)
                : canvasRows;
            screen.Graph(team, topology, Member?.Id, PreviewId, canvasTop, graphCols, graphRows,
                ZoomPercent, avoidRightForMinimap: wideInspector, panX: PanX, panY: PanY);

            // On-demand bottom-left edge legend: only when wait or conflict edges actually exist.
            if (Pending is null && LifetimeIndex is null && !BillOpen && OpenMenu is null)
                DrawEdgeLegendIfNeeded(screen, topology, canvasTop, graphRows, graphCols);
        }
        else
        {
            DrawEmptyState(screen, canvasTop, canvasRows, cols);
        }

        // Hidden ribbon restore pill pinned top-right of canvas (matches App Ctrl+F1 restore pill).
        if (BarHidden && Pending is null && LifetimeIndex is null)
        {
            var pill = cols >= 26 ? "[Ctrl+F1 工具栏]" : "[工具栏]";
            var pw = TerminalText.Width(pill);
            if (pw <= cols)
                screen.Draw(canvasTop, cols - pw, pw, pill, Ink.Info, "bar:show");
        }

        if (statusRow >= 0)
            DrawStatusStrip(screen, statusRow, cols);

        // Floating layers (order: Inspector -> Bill -> Dropdown Menu -> Lifetime Picker -> Confirmation Modal).
        if (inspectorRect.Width > 0 && Team is { } inspTeam && Member is { } inspMember)
            DrawInspectorCard(screen, inspectorRect, inspTeam, inspMember);

        if (BillOpen && Team is { } billed)
            DrawBillOverlay(screen, ComputeBillRect(cols, height), billed);

        if (OpenMenu is { } menuId && Pending is null && LifetimeIndex is null)
            DrawMenuOverlay(screen, menuId, ribbonRow, canvasTop, canvasRows, cols, conversationId, anchors);

        if (LifetimeIndex is { } choice && Team is { } editing)
            DrawLifetimeOverlay(screen, canvasTop, canvasRows, cols, editing, choice);

        if (Team is { } target && Pending is { } command)
            DrawConfirmationOverlay(screen, canvasTop, canvasRows, cols, target, command);
    }

    private void DrawRibbon(
        LabmenCanvas screen,
        int row,
        int cols,
        string? conversationId,
        Dictionary<string, int> anchors)
    {
        var team = Team;
        var hasTeam = team is not null;
        var pendingInbox = PendingInboxCount;
        var canAttach = CanAttach(conversationId);
        var hasSubteams = HasCollapsibleSubteams;

        var lifetimeShort = team is null ? "" : ShortLifetime(team.KeepAlive);
        var collabItems = new RibbonItem[]
        {
            new("[N 调集]", hasTeam ? Ink.Info : Ink.Header, "cmd:summon", true),
            new(hasTeam ? $"[L 存活·{lifetimeShort}]" : "[L 存活]", hasTeam ? Ink.Info : Ink.Quiet, "cmd:lifetime", hasTeam),
            new("[A 接入]", canAttach ? Ink.Info : Ink.Quiet, "cmd:attach", canAttach),
            new("[D 删整队]", hasTeam ? Ink.Error : Ink.Quiet, "cmd:delete", hasTeam)
        };
        var navItems = new RibbonItem[]
        {
            new(pendingInbox > 0 ? $"[收件箱 {pendingInbox}]" : "[收件箱]",
                pendingInbox > 0 ? Ink.Approval : Ink.Info, "cmd:inbox", true),
            new("[返回对话]", Ink.Info, "cmd:back", true),
            new("[新对话]", Ink.Info, "cmd:new-chat", true)
        };
        var viewItems = new RibbonItem[]
        {
            new("[-]", hasTeam && ZoomPercent > 50 ? Ink.Info : Ink.Quiet, "cmd:zoom-out", hasTeam),
            new($"{ZoomPercent}%", hasTeam ? Ink.Plain : Ink.Quiet, "cmd:zoom-fit", hasTeam),
            new("[+]", hasTeam && ZoomPercent < 150 ? Ink.Info : Ink.Quiet, "cmd:zoom-in", hasTeam),
            new("[适应]", hasTeam ? Ink.Info : Ink.Quiet, "cmd:zoom-fit", hasTeam),
            new("[R 刷新]", Ink.Info, "cmd:refresh", true),
            new("[B 统计]", BillOpen ? Ink.Header : hasTeam ? Ink.Info : Ink.Quiet, "cmd:bill", hasTeam)
        };
        var hierItems = new RibbonItem[]
        {
            new("[E 展开]", hasSubteams ? Ink.Info : Ink.Quiet, "cmd:expand-all", hasSubteams),
            new("[C 收起]", hasSubteams ? Ink.Info : Ink.Quiet, "cmd:collapse-all", hasSubteams)
        };

        var collabCollapsed = new RibbonItem("[协作▾]", OpenMenu == "group:collaborate" ? Ink.Header : Ink.Info, "menu:group:collaborate");
        var navCollapsed = new RibbonItem(pendingInbox > 0 ? $"[导航({pendingInbox})▾]" : "[导航▾]",
            OpenMenu == "group:navigate" ? Ink.Header : pendingInbox > 0 ? Ink.Approval : Ink.Info, "menu:group:navigate");
        var viewCollapsed = new RibbonItem("[视图▾]", OpenMenu == "group:view" ? Ink.Header : Ink.Info, "menu:group:view");
        var hierCollapsed = new RibbonItem("[层级▾]", OpenMenu == "group:hierarchy" ? Ink.Header : hasSubteams ? Ink.Info : Ink.Quiet, "menu:group:hierarchy");

        static int GroupWidth(RibbonItem[] items)
        {
            var sum = 0;
            for (var i = 0; i < items.Length; i++)
            {
                if (i > 0) sum += 1;
                sum += TerminalText.Width(items[i].Text);
            }
            return sum;
        }

        const string optionsGlyph = "[⋯]";
        var optionsW = TerminalText.Width(optionsGlyph) + 1;
        var available = Math.Max(0, cols - optionsW);

        // Group 0: Team selector (never collapses; shrinks last).
        var hasMultiTeams = Teams.Length > 1;
        var teamIdxText = hasMultiTeams && team is not null ? $"{Array.IndexOf(Teams, team) + 1}/{Teams.Length} " : "";
        var fullGoal = team is null ? "暂无团队" : TerminalText.SingleLine(team.Goal);
        var teamChrome = (hasMultiTeams ? 4 : 0) + 2 + TerminalText.Width(teamIdxText) + (hasTeam ? 2 : 0);
        var desiredTeamW = Math.Clamp(teamChrome + TerminalText.Width(fullGoal), 12, 26);

        var sep = cols >= 120 ? " │ " : "│";
        var sepW = TerminalText.Width(sep);

        bool hierExp = true, viewExp = true, navExp = true, collabExp = true;
        int NeededWidth(int teamW, int sW) =>
            teamW
            + sW + (collabExp ? GroupWidth(collabItems) : TerminalText.Width(collabCollapsed.Text))
            + sW + (navExp ? GroupWidth(navItems) : TerminalText.Width(navCollapsed.Text))
            + sW + (viewExp ? GroupWidth(viewItems) : TerminalText.Width(viewCollapsed.Text))
            + sW + (hierExp ? GroupWidth(hierItems) : TerminalText.Width(hierCollapsed.Text));

        // Priority collapse: tighten separators first, then 1 层级 -> 2 视图 -> 3 导航 -> 4 协作 -> shrink 团队
        if (NeededWidth(desiredTeamW, sepW) > available && sepW > 1)
        {
            sep = "│";
            sepW = 1;
        }
        if (NeededWidth(desiredTeamW, sepW) > available) hierExp = false;
        if (NeededWidth(desiredTeamW, sepW) > available) viewExp = false;
        if (NeededWidth(desiredTeamW, sepW) > available) navExp = false;
        if (NeededWidth(desiredTeamW, sepW) > available) collabExp = false;
        var teamW = desiredTeamW;
        if (NeededWidth(teamW, sepW) > available)
            teamW = Math.Max(6, available - (NeededWidth(0, sepW)));

        var x = 0;
        var rightLimit = Math.Max(0, cols - optionsW);

        // Paint Group 0: Team
        anchors["team"] = x;
        if (team is null)
        {
            var label = TerminalText.Clip("○ 暂无团队", Math.Min(teamW, rightLimit));
            var lw = TerminalText.Width(label);
            screen.Draw(row, x, lw, label, Ink.Quiet, right: rightLimit);
            x += lw;
        }
        else
        {
            if (hasMultiTeams && teamW >= 12 && x + 2 < rightLimit)
            {
                screen.Draw(row, x, 1, "◀", Ink.Info, "team:prev", rightLimit);
                x += 2;
            }
            var dotInk = TeamStateInk(team);
            var tailReserve = hasMultiTeams && teamW >= 12 ? 2 : 0;
            var pillBudget = Math.Max(4, Math.Min(rightLimit - x - tailReserve, teamW - (hasMultiTeams && teamW >= 12 ? 4 : 0)));
            var dot = "● ";
            var suffix = " ▾";
            var textBudget = Math.Max(1, pillBudget - 4);
            var goalPiece = TerminalText.Clip(teamIdxText + fullGoal, textBudget);
            var goalW = TerminalText.Width(goalPiece);
            screen.Draw(row, x, 2, dot, dotInk, "menu:team", rightLimit);
            if (goalW > 0 && x + 2 < rightLimit)
                screen.Draw(row, x + 2, goalW, goalPiece,
                    OpenMenu == "team" ? Ink.Selection : Ink.Header, "menu:team", rightLimit);
            var suffixX = x + 2 + goalW;
            if (suffixX + 2 <= rightLimit)
            {
                screen.Draw(row, suffixX, 2, suffix, Ink.Info, "menu:team", rightLimit);
                x = suffixX + 2;
            }
            else
            {
                x = Math.Min(rightLimit, suffixX);
            }
            if (hasMultiTeams && teamW >= 12 && x + 2 <= rightLimit)
            {
                x += 1;
                screen.Draw(row, x, 1, "▶", Ink.Info, "team:next", rightLimit);
                x += 1;
            }
        }

        void PaintGroup(string groupId, bool expanded, RibbonItem[] items, RibbonItem collapsed)
        {
            if (x >= rightLimit) return;
            if (x + sepW < rightLimit)
            {
                screen.Draw(row, x, sepW, sep, Ink.ToolBorder, right: rightLimit);
                x += sepW;
            }
            anchors["group:" + groupId] = x;
            if (!expanded)
            {
                var w = TerminalText.Width(collapsed.Text);
                if (x + w <= rightLimit)
                {
                    screen.Draw(row, x, w, collapsed.Text, collapsed.Ink, collapsed.Action, rightLimit);
                    x += w;
                }
                return;
            }
            for (var i = 0; i < items.Length; i++)
            {
                if (i > 0) x += 1;
                var item = items[i];
                var w = TerminalText.Width(item.Text);
                if (x + w > rightLimit) break;
                screen.Draw(row, x, w, item.Text, item.Ink, item.Enabled ? item.Action : null, rightLimit);
                x += w;
            }
        }

        PaintGroup("collaborate", collabExp, collabItems, collabCollapsed);
        PaintGroup("navigate", navExp, navItems, navCollapsed);
        PaintGroup("view", viewExp, viewItems, viewCollapsed);
        PaintGroup("hierarchy", hierExp, hierItems, hierCollapsed);

        // Right-fixed [⋯] options menu (always accessible).
        var optX = Math.Max(0, cols - TerminalText.Width(optionsGlyph));
        anchors["options"] = optX;
        screen.Draw(row, optX, TerminalText.Width(optionsGlyph), optionsGlyph,
            OpenMenu == "options" ? Ink.Selection : Ink.Info, "menu:options");
    }

    private void DrawEmptyState(LabmenCanvas screen, int canvasTop, int canvasRows, int cols)
    {
        var body = Message ?? "暂无活跃团队 · 从当前会话调集协作团队后，这里会展示实时树状拓扑与成员状态。";
        if (cols < 34 || canvasRows < 7)
        {
            screen.Draw(canvasTop + Math.Min(1, Math.Max(0, canvasRows - 1)), 0, cols, body, Ink.Quiet);
            if (canvasRows >= 3)
                screen.Bar(canvasTop + Math.Min(2, canvasRows - 1), ("[N 调集成员]", "cmd:summon"), ("[R 刷新]", "cmd:refresh"), ("[Esc 返回]", "cmd:back"));
            return;
        }

        var w = Math.Clamp(cols - 8, 34, 58);
        var innerW = w - 4;
        var wrapped = new List<TerminalText.Slice>();
        TerminalText.Wrap(TerminalText.Clean(body), innerW, 0, wrapped);
        var h = Math.Clamp(wrapped.Count + 5, 6, Math.Max(6, canvasRows - 1));
        var left = Math.Max(0, (cols - w) / 2);
        var top = canvasTop + Math.Max(0, (canvasRows - h) / 2);

        screen.DrawCardFrame(top, left, w, h, "Labmen 协作拓扑", Ink.ToolBorder, blockAction: "card-bg");
        var maxBodyLines = Math.Max(1, h - 4);
        for (var i = 0; i < Math.Min(wrapped.Count, maxBodyLines); i++)
            screen.Draw(top + 1 + i, left + 2, innerW, wrapped[i].Text, Ink.Quiet, "card-bg");

        var btnRow = top + h - 2;
        var bx = left + 2;
        var btns = new (string Text, Ink Ink, string Action)[]
        {
            ("[N 调集成员]", Ink.Header, "cmd:summon"),
            ("[R 刷新]", Ink.Info, "cmd:refresh"),
            ("[Esc 返回对话]", Ink.Quiet, "cmd:back")
        };
        foreach (var (text, ink, act) in btns)
        {
            var bw = TerminalText.Width(text);
            if (bx + bw > left + w - 2) break;
            screen.Draw(btnRow, bx, bw, text, ink, act);
            bx += bw + 2;
        }
    }

    private static void DrawEdgeLegendIfNeeded(LabmenCanvas screen, TeamTopology graph, int canvasTop, int graphRows, int graphCols)
    {
        if (graphRows < 5 || graphCols < 22) return;
        var hasWait = graph.Edges.Any(e => e.Kind == "wait");
        var hasConflict = graph.Edges.Any(e => e.Kind == "conflict");
        if (!hasWait && !hasConflict) return;

        var row = canvasTop + graphRows - 1;
        var x = 1;
        if (hasWait)
        {
            const string waitPill = " ┄W 等待 ";
            var w = TerminalText.Width(waitPill);
            if (x + w < graphCols)
            {
                screen.Draw(row, x, w, waitPill, Ink.Approval, "card-bg");
                x += w + 1;
            }
        }
        if (hasConflict)
        {
            const string confPill = " ━! 冲突 ";
            var w = TerminalText.Width(confPill);
            if (x + w < graphCols)
                screen.Draw(row, x, w, confPill, Ink.Error, "card-bg");
        }
    }

    private void DrawStatusStrip(LabmenCanvas screen, int row, int cols)
    {
        if (ConfirmStop && Member is { } stopping)
        {
            screen.Draw(row, 0, cols, $"⚠ 再次按 X 停止成员 {TerminalText.SingleLine(stopping.Name)} · 按其他键取消", Ink.Approval);
            return;
        }
        if (!string.IsNullOrWhiteSpace(Message))
        {
            screen.Draw(row, 0, cols, TerminalText.SingleLine(Message), Ink.Info);
            return;
        }
        if (PreviewId is { } pid && Team is { } team && team.Members.FirstOrDefault(m => m.Id == pid) is { } pm)
        {
            var summary = $"预览 · {TerminalText.SingleLine(pm.Name)} · {TeamPresentation.Activity(pm)} · {pm.Workspace} · {pm.TokenDisplay} tokens";
            screen.Draw(row, 0, cols, summary, Ink.Info);
            return;
        }
        if (Team is { } activeTeam)
        {
            var b = activeTeam.Bill;
            var left = $"槽 {activeTeam.ActiveSlots} · 成员 {activeTeam.Members.Length} · {b.TokenDisplay} tokens · {b.EffectiveParallelism:F2}× 并行";
            var right = InspectorOpen
                ? "F 跟随 · S 发送 · T 插话 · PgUp/PgDn 滚动 · Esc 关闭详情"
                : "↑↓←→ 2D 选节点 · [/] 切团队 · Enter 详情 · I 收件箱 · F6 返回";
            var lw = TerminalText.Width(left);
            var rw = TerminalText.Width(right);
            if (lw + rw + 2 <= cols)
            {
                screen.Draw(row, 0, lw, left, Ink.Quiet);
                screen.Draw(row, cols - rw, rw, right, Ink.Quiet);
            }
            else
            {
                screen.Draw(row, 0, cols, left, Ink.Quiet);
            }
            return;
        }
        screen.Draw(row, 0, cols, "N 调集成员 · I 侧栏收件箱 · R 刷新 · F6/Esc 返回对话", Ink.Quiet);
    }

    private void DrawInspectorCard(LabmenCanvas screen, LabmenRect rect, TeamSnapshot team, TeamMember member)
    {
        var topology = Topology;
        var node = topology.Nodes.FirstOrDefault(n => n.Member.Id == member.Id);
        var symbol = node?.Symbol ?? "●";
        var stateLabel = MemberStateLabel(member);
        var borderInk = member.State is "failed" or "error" ? Ink.Error : Ink.BorderActive;
        screen.DrawCardFrame(rect.Top, rect.Left, rect.Width, rect.Height,
            $"{symbol} {TerminalText.SingleLine(member.Name)} [{stateLabel}]",
            borderInk, closeAction: "inspector:close", blockAction: "card-bg");

        var innerX = rect.Left + 2;
        var innerW = Math.Max(1, rect.Width - 4);
        if (rect.Height < 5) return;

        // Meta row (exact App field hierarchy: activity · workspace · tokens · operator)
        var names = team.Members.ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
        var opName = member.OperatorId is { } opId ? names.GetValueOrDefault(opId, opId) : "根节点";
        var meta = $"{TeamPresentation.Activity(member)} · {member.Workspace} · {member.TokenDisplay} tok · 上级 {opName}";
        screen.Draw(rect.Top + 1, innerX, innerW, meta, Ink.Quiet, "card-bg");

        // Build actions list (matching App: Follow, Send, Steer, fork-only Publish, Subteam toggle, Stop)
        var foldable = node is { Column: > 0, Descendants: > 0 };
        var actions = new List<(string Text, Ink Ink, string Action)>(6)
        {
            ("[F 跟随]", Ink.Header, "cmd:follow"),
            ("[S 发送]", Ink.Info, "cmd:send"),
            ("[T 插话]", Ink.Info, "cmd:steer")
        };
        if (member.Workspace == "fork")
            actions.Add(("[P 发布]", Ink.ToolSuccess, "cmd:publish"));
        if (foldable)
            actions.Add((node!.Collapsed ? "[▸ 展开子队]" : "[▾ 收起子队]", Ink.Info, "fold:" + member.Id));
        actions.Add((ConfirmStop ? "[X 确认停止]" : "[X 停止]", ConfirmStop ? Ink.Approval : Ink.Error, "cmd:stop"));

        // Calculate whether actions need 1 or 2 rows inside the card footer.
        var actionRows = LayoutActionRows(actions, innerW);
        var footerActionCount = Math.Min(actionRows.Count, rect.Height >= 9 ? 2 : 1);
        var hasTopDivider = rect.Height >= 7;
        var hasBottomDivider = rect.Height >= 8;

        var bodyTop = rect.Top + (hasTopDivider ? 3 : 2);
        var actionTop = rect.Top + rect.Height - 1 - footerActionCount;
        var bodyBottom = actionTop - (hasBottomDivider ? 1 : 0);
        if (hasTopDivider)
            screen.DrawCardDivider(rect.Top + 2, rect.Left, rect.Width, borderInk, "card-bg");
        if (hasBottomDivider && bodyBottom > bodyTop)
            screen.DrawCardDivider(bodyBottom, rect.Left, rect.Width, borderInk, "card-bg");

        var bodyHeight = Math.Max(0, bodyBottom - bodyTop);
        if (bodyHeight > 0)
        {
            var bodyLines = BuildInspectorLines(team, topology, node, member, names, innerW);
            var maxScroll = Math.Max(0, bodyLines.Count - bodyHeight);
            var offset = Math.Clamp(InspectorScroll, 0, maxScroll);
            var showScrollHint = bodyLines.Count > bodyHeight && bodyHeight >= 3;
            var visibleCount = showScrollHint ? bodyHeight - 1 : bodyHeight;
            for (var i = 0; i < visibleCount && offset + i < bodyLines.Count; i++)
            {
                var line = bodyLines[offset + i];
                screen.Draw(bodyTop + i, innerX, innerW, line.Text, line.Ink, line.Action ?? "card-bg");
            }
            if (showScrollHint)
            {
                var endLine = Math.Min(bodyLines.Count, offset + visibleCount);
                screen.Draw(bodyTop + bodyHeight - 1, innerX, innerW,
                    $"PgUp/PgDn 滚动 · {offset + 1}–{endLine}/{bodyLines.Count}", Ink.Quiet, "card-bg");
            }
        }

        // Paint action buttons
        for (var r = 0; r < footerActionCount; r++)
        {
            var ax = innerX;
            foreach (var (text, ink, act) in actionRows[r])
            {
                var bw = TerminalText.Width(text);
                if (ax + bw > innerX + innerW) break;
                screen.Draw(actionTop + r, ax, bw, text, ink, act);
                ax += bw + 1;
            }
        }
    }

    private static List<List<(string Text, Ink Ink, string Action)>> LayoutActionRows(
        List<(string Text, Ink Ink, string Action)> buttons,
        int maxW)
    {
        var rows = new List<List<(string Text, Ink Ink, string Action)>> { new() };
        var curW = 0;
        foreach (var btn in buttons)
        {
            var bw = TerminalText.Width(btn.Text);
            var sep = curW > 0 ? 1 : 0;
            if (curW > 0 && curW + sep + bw > maxW)
            {
                rows.Add([btn]);
                curW = bw;
            }
            else
            {
                rows[^1].Add(btn);
                curW += sep + bw;
            }
        }
        return rows;
    }

    private static List<InspectorLine> BuildInspectorLines(
        TeamSnapshot team,
        TeamTopology graph,
        TeamTopologyNode? node,
        TeamMember member,
        Dictionary<string, string> names,
        int cols)
    {
        var result = new List<InspectorLine>();
        string Name(string id) => names.GetValueOrDefault(id, id == "human" ? "人类" : id);

        void AddWrapped(string? text, Ink ink, string? action = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var slices = new List<TerminalText.Slice>();
            TerminalText.Wrap(TerminalText.Clean(text), Math.Max(1, cols), 0, slices);
            foreach (var s in slices)
                result.Add(new(s.Text, ink, action));
        }

        // 1. Pending inbox hint card (matching App: deep-link straight to Sidebar Inbox)
        var pendingCount = CountPendingForMember(team, member.Id);
        if (pendingCount > 0)
        {
            AddWrapped($"● 此成员有 {pendingCount} 项待人工处理收件", Ink.Approval);
            result.Add(new("[打开侧栏收件箱 (I)]", Ink.Header, "cmd:inbox"));
        }

        // 2. Waiting & deadline
        var links = graph.Edges.Where(e => e.From == member.Id || e.To == member.Id).ToArray();
        if (member.WaitingFor != null)
            AddWrapped("等待 → " + Name(member.WaitingFor), Ink.ToolWarn);
        else if (member.WaitCall != null)
            AddWrapped("等待 → " + string.Join("、",
                links.Where(e => e.Kind == "wait" && e.From == member.Id).Select(e => Name(e.To)).DefaultIfEmpty("下属")), Ink.ToolWarn);
        if (member.WaitDeadline is { } deadline)
            AddWrapped($"等待截止：{deadline.ToLocalTime():g}", Ink.Quiet);

        // 3. Subteam summary
        if (node is { Descendants: > 0 })
        {
            var subText = $"子团队：共 {node.Descendants} 名下属 · 活跃 {node.ActiveDescendants}" +
                (node.AttentionDescendants > 0 ? $" · 需关注 {node.AttentionDescendants}" : "");
            AddWrapped(subText, node.AttentionDescendants > 0 ? Ink.Error : Ink.Info);
        }

        // 4. Output warning
        if (!string.IsNullOrWhiteSpace(member.OutputWarning))
            AddWrapped("⚠ " + member.OutputWarning, Ink.ToolWarn);

        // 5. Goal
        if (!string.IsNullOrWhiteSpace(member.Goal))
            AddWrapped("目标：" + member.Goal, Ink.Plain);

        // 6. Batch acceptance
        if (!string.IsNullOrWhiteSpace(member.BatchDoneWhen))
            AddWrapped("本批验收：" + member.BatchDoneWhen, Ink.Info);

        // 7. Result
        if (!string.IsNullOrWhiteSpace(member.Result))
            AddWrapped("结果：" + member.Result, Ink.Plain);

        // 8. Key non-operator relations (wait/conflict/peer/introduction)
        foreach (var edge in links.Where(e => e.Kind != "operator"))
        {
            var ink = edge.Kind switch
            {
                "conflict" => Ink.Error,
                "wait" => Ink.Approval,
                _ => Ink.Quiet
            };
            AddWrapped($"关系：{Name(edge.From)} ─{edge.Kind}→ {Name(edge.To)}", ink);
        }

        if (result.Count == 0)
            result.Add(new("暂无更多成员详情。", Ink.Quiet));
        return result;
    }

    private static List<TerminalText.Slice> BillLines(TeamSnapshot team, int cols)
    {
        var b = team.Bill;
        var lines = new List<TerminalText.Slice>();
        void Add(string text) => TerminalText.Wrap(TerminalText.Clean(text), Math.Max(1, cols), 0, lines);
        Add($"状态 · {TeamPresentation.State(team)} · 存活 {TeamPresentation.Lifetime(team.KeepAlive)} ({team.KeepAlive}) · 成员 {team.Members.Length} · 活跃槽 {team.ActiveSlots}");
        Add($"团队 ID · {team.Id}");
        Add("完成条件 · " + (string.IsNullOrWhiteSpace(team.DoneWhen) ? "未指定" : team.DoneWhen));
        if (b.CompletionMet is { } met) Add("完成条件评估（仅供参考） · " + (met ? "已满足" : "尚未满足"));
        Add($"结果 · 发布 {b.Publications} · 导出 {b.Exports} · 发布失败 {b.PublicationFailures}");
        Add($"发布核验 {b.PublishChecks} · 已核验发布 {b.VerifiedPublications}");
        Add($"速度 · 墙钟 {b.WallSeconds:F1}s · 活跃 {b.ActiveSeconds:F1}s · 有效并行 {b.EffectiveParallelism:F2}×");
        Add($"关键路径 {b.CriticalSeconds:F1}s · 墙钟差 {b.LossSeconds:F1}s · 等待 {b.WaitSeconds:F1}s");
        Add($"成本 · {b.TokenDisplay} tokens · 未报告 {b.UnknownTokenMessages} 条 · 消息 {b.Messages}");
        if (b.TokensPerPublication is { } per) Add($"每次发布 {per:N0} tokens");
        Add($"摩擦 · 失败 {b.Failures} · 取消 {b.Cancellations} · 冲突 {b.Conflicts} · 死锁 {b.Deadlocks}");
        Add($"人工 · 等人 {b.HumanWaitSeconds:F1}s · 提问 {b.Questions} · 人工消息 {b.HumanMessages} · 收件 {b.InboxItems}");
        return lines;
    }

    private void DrawBillOverlay(LabmenCanvas screen, LabmenRect rect, TeamSnapshot team)
    {
        if (rect.Width < 10 || rect.Height < 4) return;
        screen.DrawCardFrame(rect.Top, rect.Left, rect.Width, rect.Height,
            $"团队统计与验收 · {TerminalText.SingleLine(team.Goal)}", Ink.BorderActive, closeAction: "bill:close");
        var innerX = rect.Left + 2;
        var innerW = Math.Max(1, rect.Width - 4);
        var lines = BillLines(team, innerW);
        var hasFooter = rect.Height >= 5;
        var bodyRows = Math.Max(1, rect.Height - (hasFooter ? 3 : 2));
        var offset = Math.Clamp(BillOffset, 0, Math.Max(0, lines.Count - bodyRows));

        for (var i = 0; i < bodyRows && offset + i < lines.Count; i++)
        {
            var text = lines[offset + i].Text;
            var ink = text.StartsWith("状态 ·", StringComparison.Ordinal) || text.StartsWith("完成条件评估", StringComparison.Ordinal)
                ? Ink.Info
                : Ink.Plain;
            screen.Draw(rect.Top + 1 + i, innerX, innerW, text, ink, "card-bg");
        }

        if (hasFooter)
        {
            var footerRow = rect.Top + rect.Height - 2;
            var fx = innerX;
            var controls = new (string Text, Ink Ink, string Action)[]
            {
                ("[R 刷新]", Ink.Info, "cmd:bill-refresh"),
                ("[↑]", Ink.Info, "UpArrow"),
                ("[↓]", Ink.Info, "DownArrow"),
                ("[Esc 关闭]", Ink.Quiet, "bill:close")
            };
            var range = $"{offset + 1}–{Math.Min(lines.Count, offset + bodyRows)}/{lines.Count}";
            var rangeW = TerminalText.Width(range);
            var controlLimit = innerX + innerW - rangeW - 1;
            foreach (var (text, ink, act) in controls)
            {
                var bw = TerminalText.Width(text);
                if (fx + bw > controlLimit) break;
                screen.Draw(footerRow, fx, bw, text, ink, act);
                fx += bw + 1;
            }
            if (rangeW <= innerW)
                screen.Draw(footerRow, innerX + innerW - rangeW, rangeW, range, Ink.Quiet, "card-bg");
        }
    }

    private void DrawMenuOverlay(
        LabmenCanvas screen,
        string menuId,
        int ribbonRow,
        int canvasTop,
        int canvasRows,
        int cols,
        string? conversationId,
        Dictionary<string, int> anchors)
    {
        var items = new List<(string Label, Ink Ink, string? Action)>();
        string title;
        var team = Team;
        var hasTeam = team is not null;
        var pendingInbox = PendingInboxCount;

        switch (menuId)
        {
            case "options":
                title = "命令栏位置";
                items.Add(((BarPlacement == LabmenCommandBarPlacement.Top ? "● " : "  ") + "位于顶部", Ink.Plain, "bar:top"));
                items.Add(((BarPlacement == LabmenCommandBarPlacement.Bottom ? "● " : "  ") + "位于底部", Ink.Plain, "bar:bottom"));
                items.Add(("  隐藏命令栏 (Ctrl+F1)", Ink.Info, "bar:hide"));
                break;

            case "team":
                title = $"切换团队 ({Teams.Length})";
                foreach (var t in Teams)
                {
                    var active = t.Id == team?.Id;
                    var p = CountPendingForTeam(t);
                    var badge = p > 0 ? $" !{p}" : "";
                    var text = $"{(active ? "● " : "  ")}{TerminalText.Clip(TerminalText.SingleLine(t.Goal), 24)} ({t.Members.Length}){badge}";
                    items.Add((text, active ? Ink.Header : p > 0 ? Ink.Approval : Ink.Plain, "team:" + t.Id));
                }
                if (items.Count == 0) items.Add(("  暂无团队", Ink.Quiet, null));
                break;

            case "group:collaborate":
                title = "协作";
                items.Add(("[N] 调集成员", Ink.Header, "cmd:summon"));
                items.Add(($"[L] 存活策略" + (hasTeam ? $" · {ShortLifetime(team!.KeepAlive)}" : ""),
                    hasTeam ? Ink.Info : Ink.Quiet, hasTeam ? "cmd:lifetime" : null));
                var canAttach = CanAttach(conversationId);
                items.Add(("[A] 接入当前会话", canAttach ? Ink.Info : Ink.Quiet, canAttach ? "cmd:attach" : null));
                items.Add(("[D] 删除整队", hasTeam ? Ink.Error : Ink.Quiet, hasTeam ? "cmd:delete" : null));
                break;

            case "group:navigate":
                title = "导航";
                items.Add((pendingInbox > 0 ? $"[I] 侧栏收件箱 ({pendingInbox})" : "[I] 侧栏收件箱",
                    pendingInbox > 0 ? Ink.Approval : Ink.Info, "cmd:inbox"));
                items.Add(("[F6] 返回对话", Ink.Info, "cmd:back"));
                items.Add(("[F2] 新建对话", Ink.Info, "cmd:new-chat"));
                break;

            case "group:view":
                title = "视图";
                items.Add(($"[-] 缩小 (当前 {ZoomPercent}%)", hasTeam && ZoomPercent > 50 ? Ink.Info : Ink.Quiet, hasTeam ? "cmd:zoom-out" : null));
                items.Add(("[+] 放大", hasTeam && ZoomPercent < 150 ? Ink.Info : Ink.Quiet, hasTeam ? "cmd:zoom-in" : null));
                items.Add(("[0] 适应视口", hasTeam ? Ink.Info : Ink.Quiet, hasTeam ? "cmd:zoom-fit" : null));
                items.Add(("[R] 刷新拓扑", Ink.Info, "cmd:refresh"));
                items.Add(("[B] 团队统计与验收", hasTeam ? Ink.Info : Ink.Quiet, hasTeam ? "cmd:bill" : null));
                break;

            case "group:hierarchy":
                title = "层级";
                var canFold = HasCollapsibleSubteams;
                items.Add(("[E] 展开全部子团队", canFold ? Ink.Info : Ink.Quiet, canFold ? "cmd:expand-all" : null));
                items.Add(("[C] 收起全部子团队", canFold ? Ink.Info : Ink.Quiet, canFold ? "cmd:collapse-all" : null));
                break;

            default:
                return;
        }

        var maxItemW = items.Max(i => TerminalText.Width(i.Label));
        var w = Math.Clamp(Math.Max(maxItemW, TerminalText.Width(title) + 6) + 4, Math.Min(cols, 20), Math.Min(cols, 38));
        var maxVisible = Math.Max(1, Math.Min(items.Count, Math.Max(1, canvasRows - 2)));
        var h = maxVisible + 2;
        if (w < 10 || h > screen.Height) return;

        var anchorX = anchors.TryGetValue(menuId, out var ax) ? ax : Math.Max(0, cols - w);
        var left = Math.Clamp(anchorX, 0, Math.Max(0, cols - w));
        int top;
        if (BarPlacement == LabmenCommandBarPlacement.Bottom && ribbonRow >= 0)
            top = Math.Max(0, ribbonRow - h);
        else
            top = Math.Min(Math.Max(0, screen.Height - h), Math.Max(canvasTop, ribbonRow + 1));

        screen.DrawCardFrame(top, left, w, h, title, Ink.BorderActive, closeAction: "menu:close");
        var innerW = Math.Max(1, w - 4);
        for (var i = 0; i < maxVisible; i++)
        {
            var (label, ink, act) = items[i];
            screen.Draw(top + 1 + i, left + 2, innerW, label, ink, act ?? "card-bg");
        }
    }

    internal LabmenView Scroll(int delta, int cols, int height)
    {
        if (Team is not { } team) return this;
        if (BillOpen)
        {
            var rect = ComputeBillRect(cols, height);
            var innerW = Math.Max(1, rect.Width - 4);
            var bodyRows = Math.Max(1, rect.Height - (rect.Height >= 5 ? 3 : 2));
            var max = Math.Max(0, BillLines(team, innerW).Count - bodyRows);
            return this with { BillOffset = Math.Clamp(Math.Min(BillOffset, max) + delta, 0, max) };
        }
        if (InspectorOpen && Member is { } member)
        {
            var rect = ComputeInspectorRect(cols, height);
            var innerW = Math.Max(1, rect.Width - 4);
            var names = team.Members.ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
            var topo = Topology;
            var node = topo.Nodes.FirstOrDefault(n => n.Member.Id == member.Id);
            var total = BuildInspectorLines(team, topo, node, member, names, innerW).Count;
            var bodyRows = Math.Max(1, rect.Height - 6);
            var max = Math.Max(0, total - bodyRows);
            return this with { InspectorScroll = Math.Clamp(Math.Min(InspectorScroll, max) + delta, 0, max) };
        }
        return this;
    }

    private const string LastWindow = "关窗指最后一个团队对话窗口关闭或切出该团队。查看拓扑或收件箱不算关窗。";

    private static string ShortLifetime(string keepAlive) => keepAlive switch
    {
        "auto" => "自动",
        "finish" => "完成",
        "suspend" => "挂起",
        "cancel" => "取消",
        _ => "未知"
    };

    private static string MemberStateLabel(TeamMember member) => member.State switch
    {
        "running" => "运行中",
        "waiting" => "等待中",
        "suspended" => "已挂起",
        "failed" or "error" => "失败",
        "canceled" or "cancelled" => "已取消",
        "ended" or "completed" => "已结束",
        "idle" => "空闲",
        _ => string.IsNullOrWhiteSpace(member.State) ? "未知" : member.State
    };

    private static Ink TeamStateInk(TeamSnapshot team)
    {
        if (team.Inbox.Any(TeamPresentation.NeedsAction) || team.Members.Any(m => m.WaitingFor == "human"))
            return Ink.Approval;
        if (team.Members.Any(m => m.State is "failed" or "error"))
            return Ink.Error;
        if (team.Members.Any(m => m.State == "running"))
            return Ink.ToolSuccess;
        if (team.Members.Any(m => m.State is "suspended" or "waiting" || m.WaitingFor != null || m.WaitCall != null))
            return Ink.ToolWarn;
        return Ink.Quiet;
    }

    private static string LifetimeHelp(TeamSnapshot team, string mode) => mode switch
    {
        "auto" when team.Headless => "本团队创建时无窗口，允许后台继续；因关窗挂起的任务可能立即恢复。",
        "auto" => "关窗时，近 5 分钟内有多个窗口离开该团队则挂起，否则取消下属任务。",
        "finish" => "无窗口也继续运行；因关窗挂起的任务可能立即恢复。",
        "suspend" => "关窗时挂起任务，重新打开团队对话时恢复。",
        "cancel" => "关窗时取消下属任务，不删除团队。设置策略不会立即停止任务。",
        _ => ""
    };

    private static void DrawLifetimeOverlay(LabmenCanvas screen, int canvasTop, int canvasRows, int cols, TeamSnapshot team, int choice)
    {
        // Modal lifetime picker: prevent click-through to canvas/ribbon controls behind the card.
        var w = Math.Clamp(cols - 4, Math.Min(cols, 28), 66);
        var innerW = Math.Max(1, w - 4);
        var lastWindowSlices = new List<TerminalText.Slice>();
        TerminalText.Wrap(LastWindow, innerW, 0, lastWindowSlices);
        var helpSlices = new List<TerminalText.Slice>();
        TerminalText.Wrap(LifetimeHelp(team, Lifetimes[choice]), innerW, 0, helpSlices);

        var neededH = 2 + lastWindowSlices.Count + Lifetimes.Length + helpSlices.Count + 2;
        var h = Math.Min(Math.Max(canvasRows, screen.Height), Math.Max(8, neededH));
        var top = h <= canvasRows
            ? canvasTop + Math.Max(0, (canvasRows - h) / 2)
            : Math.Max(0, (screen.Height - h) / 2);
        var left = Math.Max(0, (cols - w) / 2);

        screen.DrawCardFrame(top, left, w, h, $"团队存活策略 · {TerminalText.SingleLine(team.Goal)}", Ink.BorderActive, closeAction: "Escape");
        var innerX = left + 2;
        if (h < 9 || cols < 24)
        {
            screen.Draw(top + 1, innerX, innerW, "请放大窗口后再选择。", Ink.Approval, "card-bg");
            if (h >= 4) screen.Draw(top + h - 2, innerX, innerW, "[Esc 返回]", Ink.Info, "Escape");
            screen.SuppressHitsExcept(a => a is "Escape");
            return;
        }

        var r = top + 1;
        var limit = top + h - 2;
        for (var i = 0; i < lastWindowSlices.Count && r < limit - Lifetimes.Length; i++)
            screen.Draw(r++, innerX, innerW, lastWindowSlices[i].Text, Ink.Quiet, "card-bg");

        for (var i = 0; i < Lifetimes.Length && r < limit; i++)
        {
            var mode = Lifetimes[i];
            var current = team.KeepAlive == mode ? "当前 · " : "";
            screen.Draw(r++, innerX, innerW, $"[{i + 1}] {current}{mode} · {TeamPresentation.Lifetime(mode)}",
                i == choice ? Ink.Selection : Ink.Info, $"D{i + 1}");
        }
        for (var i = 0; i < helpSlices.Count && r < limit; i++)
            screen.Draw(r++, innerX, innerW, helpSlices[i].Text, Ink.Plain, "card-bg");

        var footerRow = top + h - 2;
        var fx = innerX;
        foreach (var (text, ink, act) in new (string, Ink, string)[]
        {
            ("[Enter 复核变更]", Ink.Header, "Enter"),
            ("[↑]", Ink.Info, "UpArrow"),
            ("[↓]", Ink.Info, "DownArrow"),
            ("[Esc 返回]", Ink.Quiet, "Escape")
        })
        {
            var bw = TerminalText.Width(text);
            if (fx + bw > innerX + innerW) break;
            screen.Draw(footerRow, fx, bw, text, ink, act);
            fx += bw + 1;
        }
        screen.SuppressHitsExcept(a => a is "D1" or "D2" or "D3" or "D4" or "Enter" or "Escape" or "UpArrow" or "DownArrow");
    }

    private void DrawConfirmationOverlay(LabmenCanvas screen, int canvasTop, int canvasRows, int cols, TeamSnapshot team, TeamCommand command)
    {
        var w = Math.Clamp(cols - 4, Math.Min(cols, 28), 68);
        var innerW = Math.Max(1, w - 4);
        string Label(string text) => TerminalText.Clip(TerminalText.SingleLine(text), Math.Max(1, innerW - 10));
        var (title, confirm, description, danger) = command.Action switch
        {
            "attach" => ("接入当前普通会话", "确认接入",
                $"当前会话 {command.MemberId} 将加入团队，接受所选操作者的协作权限约束。\n操作者：{Label(Member?.Name ?? "")} · {command.OtherId}", false),
            "lifetime" when command.Body is { } mode => ("更改团队存活策略", "确认更改",
                $"整队 {team.Members.Length} 人：{TeamPresentation.Lifetime(team.KeepAlive)} ({team.KeepAlive}) → " +
                $"{TeamPresentation.Lifetime(mode)} ({mode})\n{LastWindow}\n{LifetimeHelp(team, mode)}", mode == "cancel"),
            "delete" => ("删除整队", "确认删除整队",
                "将删除团队记录及调集生成的成员会话，无法撤销。原对话与人工接入的会话保留。", true),
            _ => throw new InvalidOperationException("未知团队操作。")
        };

        var rows = new List<TerminalText.Slice>();
        TerminalText.Wrap(TerminalText.Clean($"团队：{Label(team.Goal)} · {team.Id}\n{description}"), innerW, 0, rows);

        var borderInk = danger ? Ink.Error : Ink.Approval;
        var maxCardH = Math.Max(canvasRows, screen.Height);
        var neededH = rows.Count + 4; // top border + body + spacer/actions + bottom border
        var h = Math.Min(maxCardH, Math.Max(6, neededH));
        var top = h <= canvasRows
            ? canvasTop + Math.Max(0, (canvasRows - h) / 2)
            : Math.Max(0, (screen.Height - h) / 2);
        var left = Math.Max(0, (cols - w) / 2);

        screen.DrawCardFrame(top, left, w, h, $"确认{title}？", borderInk, closeAction: "Escape");
        var innerX = left + 2;
        var bodyRoom = Math.Max(0, h - 3);
        if (rows.Count > bodyRoom || cols < 24 || h < 6)
        {
            screen.Draw(top + 1, innerX, innerW, "请放大窗口后再确认。", Ink.Approval, "card-bg");
            if (h >= 4) screen.Draw(top + h - 2, innerX, innerW, "[Esc 取消]", Ink.Info, "Escape");
            screen.SuppressHitsExcept(a => a is "Escape");
            return;
        }

        for (var i = 0; i < rows.Count; i++)
            screen.Draw(top + 1 + i, innerX, innerW, rows[i].Text, Ink.Plain, "card-bg");

        var footerRow = top + h - 2;
        var yesText = $"[Y {confirm}]";
        var yesW = TerminalText.Width(yesText);
        screen.Draw(footerRow, innerX, yesW, yesText, danger ? Ink.Error : Ink.Approval, "Y");
        if (innerX + yesW + 2 + 10 <= innerX + innerW)
            screen.Draw(footerRow, innerX + yesW + 2, 10, "[Esc 取消]", Ink.Info, "Escape");

        screen.SuppressHitsExcept(a => a is "Y" or "Escape");
    }
}
