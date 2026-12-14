using System.Globalization;
using FuFuCode.Core;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const int SidebarProjectSessionPreview = 5;

    private Task<FuiSessionDirectorySnapshot?>? _sidebarSessionsTask;
    private FuiSessionDirectorySnapshot? _sidebarSessionsSnapshot;
    private DateTimeOffset _sidebarSessionsLoadedAt;
    private bool _sidebarSessionsDirty = true;
    private string? _selectedSidebarSessionId;
    private string _sidebarSessionsFilter = "";
    private bool _sidebarSessionsShowArchived;

    private readonly HashSet<string> _collapsedSidebarSections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedSidebarProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSidebarProjects = new(StringComparer.Ordinal);
    private bool _sidebarPinnedCollapsed;
    private bool _sidebarSectionsGroupCollapsed;
    private bool _sidebarProjectsGroupCollapsed;
    private bool _sidebarLooseCollapsed;

    private readonly List<string> _renderedSidebarSessionOrder = [];
    private readonly Dictionary<string, int> _renderedSidebarSessionRow = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FuiSessionEntry> _renderedSidebarSessions = new(StringComparer.Ordinal);
    private string? _sessionActionTargetId;
    private string? _projectActionTargetId;

    internal string? SelectedSidebarSessionId => _selectedSidebarSessionId;
    internal FuiSessionDirectorySnapshot? SidebarSessionsSnapshot => _sidebarSessionsSnapshot;

    private void MarkSidebarSessionsDirty(bool refreshNow = false)
    {
        _sidebarSessionsDirty = true;
        if (refreshNow && IsSessionsSidebarVisible())
            RefreshSidebarSessions(force: true);
    }

    private bool IsSessionsSidebarVisible() =>
        (_sidePanelOpen && _sidePanelId == "sessions") ||
        (_rightPanelOpen && _rightPanelId == "sessions");

    private void RefreshSidebarSessions(bool force)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        if (_sidebarSessionsTask is { IsCompleted: false }) return;
        if (!force && !_sidebarSessionsDirty && _sidebarSessionsSnapshot is not null &&
            DateTimeOffset.UtcNow - _sidebarSessionsLoadedAt < TimeSpan.FromSeconds(10))
            return;
        _sidebarSessionsDirty = false;
        _sidebarSessionsTask = Task.Run<FuiSessionDirectorySnapshot?>(async () =>
        {
            try { return await directory.LoadSessionDirectoryAsync(token).ConfigureAwait(false); }
            catch { return null; }
        }, token);
        _sidebarSessionsTask.ContinueWith(_ => _wake?.Invoke(), TaskScheduler.Default);
    }

    private void ObserveSidebarSessionsTask()
    {
        if (_sidebarSessionsTask is not { IsCompleted: true } done) return;
        _sidebarSessionsTask = null;
        try
        {
            var snap = done.GetAwaiter().GetResult();
            if (snap is not null)
            {
                _sidebarSessionsSnapshot = snap;
                _sidebarSessionsLoadedAt = DateTimeOffset.UtcNow;
                Dirty = true;
            }
        }
        catch
        {
            // Keep UI resilient if background session directory scan fails.
        }
    }

    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions, IReadOnlyList<MouseZone[]?> Zones)
        BuildSessionsSidebarContent(int width)
    {
        var w = Math.Max(18, width);
        var lines = new List<ScreenRow>(48);
        var actions = new List<string?>(48);
        var zones = new List<MouseZone[]?>(48);

        _renderedSidebarSessionOrder.Clear();
        _renderedSidebarSessionRow.Clear();
        _renderedSidebarSessions.Clear();

        void AddRow(ScreenRow row, string? action = null, MouseZone[]? rowZones = null)
        {
            lines.Add(row);
            actions.Add(action);
            zones.Add(rowZones);
        }

        var snap = _sidebarSessionsSnapshot;
        var archivedCount = snap?.ArchivedSessions.Count ?? 0;

        // Top toolbar: compact inline action chips wrapped cleanly to sidebar width.
        var toolbarChips = new (string Label, string Action, Ink Ink)[]
        {
            ("+新建", "sess:new", Ink.Header),
            ("+分区", "sess:new-section", Ink.Info),
            (_sidebarSessionsFilter.Length > 0 ? "筛选*" : "筛选", "sess:filter",
                _sidebarSessionsFilter.Length > 0 ? Ink.Header : Ink.Plain),
            (archivedCount > 0 ? $"归档({archivedCount})" : "归档", "sess:toggle-archived",
                _sidebarSessionsShowArchived ? Ink.Header : Ink.Quiet),
            ("↻", "sess:refresh", Ink.Quiet)
        };
        AppendChipRows(lines, actions, zones, toolbarChips, w, leftBorder: null, rightBorder: null);

        if (_sidebarSessionsFilter.Length > 0)
        {
            var clearTag = " [×清除]";
            var clearW = TerminalText.Width(clearTag);
            var prefix = "筛选：";
            var budget = Math.Max(4, w - TerminalText.Width(prefix) - clearW);
            var queryText = TerminalText.Clip(_sidebarSessionsFilter, budget);
            var spans = new List<StyledSpan>(3)
            {
                new(prefix, Ink.Info),
                new(queryText, Ink.Header),
                new(clearTag, Ink.ToolWarn)
            };
            var textW = TerminalText.Width(prefix) + TerminalText.Width(queryText);
            var spanList = StyledSpanList.From(spans);
            AddRow(new(spanList.Text, Ink.Info, Spans: spanList), "sess:filter",
                [new MouseZone(0, textW, "sess:filter"), new MouseZone(textW, textW + clearW, "sess:clear-filter")]);
        }

        if (_active is not IFuiSessionDirectorySession)
        {
            AddRow(new("当前会话未接入会话目录", Ink.Quiet));
            return (lines, actions, zones);
        }

        if (snap is null)
        {
            if (_sidebarSessionsTask is null) RefreshSidebarSessions(force: false);
            AddRow(new("正在加载会话列表…", Ink.Quiet));
            return (lines, actions, zones);
        }

        if (!string.IsNullOrWhiteSpace(snap.RestoreError))
            AddRow(new(snap.RestoreError, Ink.ToolWarn));

        var filter = _sidebarSessionsFilter.Trim();
        var filtering = filter.Length > 0;

        bool MatchesSession(FuiSessionEntry entry) =>
            !filtering ||
            entry.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            entry.ProjectName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            entry.Id.Contains(filter, StringComparison.OrdinalIgnoreCase);

        bool MatchesProject(FuiSessionProjectNode proj) =>
            !filtering ||
            proj.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            proj.Folder.Contains(filter, StringComparison.OrdinalIgnoreCase);

        void RenderSession(FuiSessionEntry entry, int baseIndent, bool archivedGroup = false)
        {
            _renderedSidebarSessions[entry.Id] = entry;
            if (!_renderedSidebarSessionRow.ContainsKey(entry.Id))
            {
                _renderedSidebarSessionOrder.Add(entry.Id);
                _renderedSidebarSessionRow[entry.Id] = lines.Count;
            }

            var isExpanded = string.Equals(_selectedSidebarSessionId, entry.Id, StringComparison.Ordinal);
            if (isExpanded)
            {
                AppendExpandedSessionCard(lines, actions, zones, entry, w, archivedGroup);
                return;
            }

            var depth = Math.Min(entry.Depth, 4);
            var indentStr = new string(' ', Math.Min(baseIndent + depth * 2, Math.Max(0, w - 12)));
            var branchGlyph = depth > 0 ? "└ " : "";
            var (glyph, glyphInk) = SessionStatusGlyph(entry);
            var timeText = FormatRelativeTime(entry.LastActivityUtc);
            var timePart = timeText.Length > 0 ? " " + timeText : "";
            var timeW = TerminalText.Width(timePart);

            var leadW = TerminalText.Width(indentStr) + TerminalText.Width(branchGlyph) + TerminalText.Width(glyph) + 1;
            var titleBudget = Math.Max(4, w - leadW - timeW);
            var titleText = TerminalText.Clip(entry.Title, titleBudget);
            var usedW = leadW + TerminalText.Width(titleText);
            var pad = Math.Max(0, w - usedW - timeW);

            var titleInk = entry.IsCurrent
                ? Ink.Header
                : entry.HasPendingApproval
                    ? Ink.ToolWarn
                    : entry.Unread
                        ? Ink.Info
                        : Ink.Plain;

            var spans = new List<StyledSpan>(7);
            if (indentStr.Length > 0) spans.Add(new(indentStr, Ink.Plain));
            if (branchGlyph.Length > 0) spans.Add(new(branchGlyph, Ink.Quiet));
            spans.Add(new(glyph, glyphInk));
            spans.Add(new(" ", Ink.Plain));
            spans.Add(new(titleText, titleInk));
            if (pad > 0) spans.Add(new(new string(' ', pad), Ink.Plain));
            if (timePart.Length > 0) spans.Add(new(timePart, Ink.Quiet));
            var spanList = StyledSpanList.From(spans);
            AddRow(new(spanList.Text, titleInk, Spans: spanList), "sess:select:" + entry.Id);
        }

        void RenderProject(FuiSessionProjectNode project, int indent)
        {
            var projectMatches = MatchesProject(project);
            var visibleSessions = projectMatches
                ? project.Sessions
                : project.Sessions.Where(MatchesSession).ToArray();
            if (filtering && !projectMatches && visibleSessions.Count == 0)
                return;

            var collapsed = !filtering && _collapsedSidebarProjects.Contains(project.Id);
            var chevron = collapsed ? "▸ " : "▾ ";
            var indentStr = new string(' ', indent);
            var countStr = visibleSessions.Count > 0 ? $" ({visibleSessions.Count})" : "";
            const string menuBtn = " ⋮";
            const string addBtn = " +";
            var rightBtnsW = TerminalText.Width(menuBtn) + TerminalText.Width(addBtn);
            var leadW = indent + TerminalText.Width(chevron);
            var countW = TerminalText.Width(countStr);
            var nameBudget = Math.Max(4, w - leadW - countW - rightBtnsW);
            var nameText = TerminalText.Clip(project.Name, nameBudget);
            var leftUsed = leadW + TerminalText.Width(nameText) + countW;
            var pad = Math.Max(0, w - leftUsed - rightBtnsW);

            var isCurProject = SameProjectPath(project.Folder, _active.Project);
            var nameInk = isCurProject ? Ink.Header : Ink.Info;

            var spans = new List<StyledSpan>(7);
            if (indentStr.Length > 0) spans.Add(new(indentStr, Ink.Plain));
            spans.Add(new(chevron, Ink.Quiet));
            spans.Add(new(nameText, nameInk));
            if (countStr.Length > 0) spans.Add(new(countStr, Ink.Quiet));
            if (pad > 0) spans.Add(new(new string(' ', pad), Ink.Plain));
            var menuStart = leftUsed + pad;
            var menuW = TerminalText.Width(menuBtn);
            var addStart = menuStart + menuW;
            var addW = TerminalText.Width(addBtn);
            spans.Add(new(menuBtn, Ink.Quiet));
            spans.Add(new(addBtn, Ink.Header));

            var spanList = StyledSpanList.From(spans);
            var rowZones = new MouseZone[]
            {
                new(0, menuStart, "sess:proj-toggle:" + project.Id),
                new(menuStart, addStart, "sess:proj-menu:" + project.Id),
                new(addStart, addStart + addW, "sess:proj-new:" + project.Id)
            };
            AddRow(new(spanList.Text, nameInk, Spans: spanList), "sess:proj-toggle:" + project.Id, rowZones);

            if (collapsed) return;

            var expanded = filtering || _expandedSidebarProjects.Contains(project.Id);
            var limit = expanded ? visibleSessions.Count : Math.Min(SidebarProjectSessionPreview, visibleSessions.Count);
            // If the currently selected card sits beyond the preview slice, ensure it stays visible.
            if (!expanded && _selectedSidebarSessionId is { Length: > 0 } selId)
            {
                for (var i = limit; i < visibleSessions.Count; i++)
                {
                    if (string.Equals(visibleSessions[i].Id, selId, StringComparison.Ordinal))
                    {
                        limit = visibleSessions.Count;
                        break;
                    }
                }
            }
            for (var i = 0; i < limit; i++)
                RenderSession(visibleSessions[i], indent + 2);

            if (!filtering && visibleSessions.Count > SidebarProjectSessionPreview)
            {
                var rest = visibleSessions.Count - SidebarProjectSessionPreview;
                var moreLabel = limit < visibleSessions.Count
                    ? $"{new string(' ', indent + 2)}展开其余 {rest} 条"
                    : $"{new string(' ', indent + 2)}收起";
                AddRow(new(moreLabel, Ink.Quiet), "sess:proj-more:" + project.Id);
            }
        }

        void AddGroupHeader(string label, bool collapsed, string actionId)
        {
            var glyph = collapsed ? "▸ " : "▾ ";
            var spans = new List<StyledSpan>(2)
            {
                new(glyph, Ink.Quiet),
                new(label, Ink.Header)
            };
            var spanList = StyledSpanList.From(spans);
            AddRow(new(spanList.Text, Ink.Header, Spans: spanList), actionId);
        }

        // 1. Pinned group (matches Desktop App "置顶")
        var pinned = snap.PinnedSessions.Where(MatchesSession).ToArray();
        if (pinned.Length > 0)
        {
            AddGroupHeader($"置顶 ({pinned.Length})", _sidebarPinnedCollapsed && !filtering, "sess:grp:pinned");
            if (!_sidebarPinnedCollapsed || filtering)
            {
                foreach (var item in pinned)
                    RenderSession(item, baseIndent: 1);
            }
        }

        // 2. Sections group (matches Desktop App "分区 → 项目 → 会话")
        if (snap.Sections.Count > 0)
        {
            var visibleSections = snap.Sections.Where(sec =>
                !filtering ||
                sec.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                sec.Projects.Any(p => MatchesProject(p) || p.Sessions.Any(MatchesSession)) ||
                sec.LooseSessions.Any(MatchesSession)).ToArray();

            if (visibleSections.Length > 0)
            {
                AddGroupHeader($"分区 ({visibleSections.Length})", _sidebarSectionsGroupCollapsed && !filtering, "sess:grp:sections");
                if (!_sidebarSectionsGroupCollapsed || filtering)
                {
                    foreach (var sec in visibleSections)
                    {
                        var secCollapsed = !filtering && _collapsedSidebarSections.Contains(sec.Id);
                        var secChevron = secCollapsed ? " ▸ " : " ▾ ";
                        const string editTag = " ✎";
                        var editW = TerminalText.Width(editTag);
                        var leadW = TerminalText.Width(secChevron);
                        var secTitle = TerminalText.Clip(sec.Name, Math.Max(4, w - leadW - editW));
                        var leftW = leadW + TerminalText.Width(secTitle);
                        var pad = Math.Max(0, w - leftW - editW);
                        var secSpans = new List<StyledSpan>(4)
                        {
                            new(secChevron, Ink.Quiet),
                            new(secTitle, Ink.User)
                        };
                        if (pad > 0) secSpans.Add(new(new string(' ', pad), Ink.Plain));
                        secSpans.Add(new(editTag, Ink.Quiet));
                        var secSpanList = StyledSpanList.From(secSpans);
                        var editStart = leftW + pad;
                        AddRow(new(secSpanList.Text, Ink.User, Spans: secSpanList),
                            "sess:sec-toggle:" + sec.Id,
                            [
                                new MouseZone(0, editStart, "sess:sec-toggle:" + sec.Id),
                                new MouseZone(editStart, editStart + editW, "sess:sec-rename:" + sec.Id)
                            ]);

                        if (secCollapsed) continue;
                        foreach (var proj in sec.Projects)
                            RenderProject(proj, indent: 2);
                        foreach (var looseInSec in sec.LooseSessions.Where(MatchesSession))
                            RenderSession(looseInSec, baseIndent: 2);
                    }
                }
            }
        }

        // 3. Unsectioned Projects group (matches Desktop App "项目 → 会话")
        var visibleUnsectioned = snap.UnsectionedProjects.Where(p =>
            !filtering || MatchesProject(p) || p.Sessions.Any(MatchesSession)).ToArray();
        if (visibleUnsectioned.Length > 0)
        {
            AddGroupHeader("项目", _sidebarProjectsGroupCollapsed && !filtering, "sess:grp:projects");
            if (!_sidebarProjectsGroupCollapsed || filtering)
            {
                foreach (var proj in visibleUnsectioned)
                    RenderProject(proj, indent: 1);
            }
        }

        // 4. Loose / Scratch Sessions group (matches Desktop App "会话")
        var loose = snap.LooseSessions.Where(MatchesSession).ToArray();
        if (loose.Length > 0)
        {
            AddGroupHeader($"会话 ({loose.Length})", _sidebarLooseCollapsed && !filtering, "sess:grp:loose");
            if (!_sidebarLooseCollapsed || filtering)
            {
                foreach (var item in loose)
                    RenderSession(item, baseIndent: 1);
            }
        }

        // 5. Archived group (optional toggle matching Desktop App "管理已归档…")
        if (_sidebarSessionsShowArchived)
        {
            var archived = snap.ArchivedSessions.Where(MatchesSession).ToArray();
            AddGroupHeader($"已归档 ({archived.Length})", false, "sess:toggle-archived");
            if (archived.Length == 0)
                AddRow(new("  暂无已归档会话", Ink.Quiet));
            else
                foreach (var item in archived)
                    RenderSession(item, baseIndent: 1, archivedGroup: true);
        }

        if (_renderedSidebarSessionOrder.Count == 0 && !snap.AllProjects.Any() && !snap.Sections.Any())
            AddRow(new(filtering ? "无匹配会话" : "暂无历史会话 · 点上方 +新建 开始", Ink.Quiet));
        else if (filtering && _renderedSidebarSessionOrder.Count == 0)
            AddRow(new("无匹配会话", Ink.Quiet));

        return (lines, actions, zones);
    }

    private static void AppendExpandedSessionCard(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        FuiSessionEntry entry,
        int width,
        bool archivedGroup)
    {
        var cardW = Math.Max(18, width);
        var innerW = Math.Max(14, cardW - 2);
        var rule = new string('─', innerW);

        // Top border (click collapses card)
        lines.Add(new($"╭{rule}╮", Ink.BorderActive));
        actions.Add("sess:deselect");
        zones.Add(null);

        // Card title row: clicking again immediately opens the session!
        var (glyph, glyphInk) = SessionStatusGlyph(entry);
        var timeText = FormatRelativeTime(entry.LastActivityUtc);
        var timePart = timeText.Length > 0 ? " " + timeText : "";
        var timeW = TerminalText.Width(timePart);
        var contentInnerW = Math.Max(8, innerW - 2); // 1 space padding left & right
        var glyphW = TerminalText.Width(glyph) + 1;
        var titleBudget = Math.Max(4, contentInnerW - glyphW - timeW);
        var titleClip = TerminalText.Clip(entry.Title, titleBudget);
        var usedW = glyphW + TerminalText.Width(titleClip);
        var pad = Math.Max(0, contentInnerW - usedW - timeW);

        var titleSpans = new List<StyledSpan>(8)
        {
            new("│ ", Ink.BorderActive),
            new(glyph, glyphInk),
            new(" ", Ink.Plain),
            new(titleClip, Ink.Selection)
        };
        if (pad > 0) titleSpans.Add(new(new string(' ', pad), Ink.Plain));
        if (timePart.Length > 0) titleSpans.Add(new(timePart, Ink.Quiet));
        titleSpans.Add(new(" │", Ink.BorderActive));
        var titleSpanList = StyledSpanList.From(titleSpans);
        lines.Add(new(titleSpanList.Text, Ink.Selection, Spans: titleSpanList));
        actions.Add("sess:open:" + entry.Id);
        zones.Add(null);

        // Action chips inside card (wrapped cleanly across 2-3 compact rows)
        (string Label, string Action, Ink Ink)[] cardChips = archivedGroup || entry.Archived
            ? [
                ("↗新标签", "sess:open-wt:" + entry.Id, Ink.Header),
                ("⇄切换", "sess:switch:" + entry.Id, Ink.Info),
                ("↺还原", "sess:unarchive:" + entry.Id, Ink.ToolSuccess),
                ("×删除", "sess:delete:" + entry.Id, Ink.Error)
              ]
            : entry.IsCurrent
                ? [
                    ("↗新标签", "sess:open-wt:" + entry.Id, Ink.Header),
                    ("✎改名", "sess:rename:" + entry.Id, Ink.Plain),
                    (entry.Pinned ? "☆取消置顶" : "★置顶", "sess:pin:" + entry.Id, entry.Pinned ? Ink.ToolWarn : Ink.Plain),
                    (entry.Unread ? "○已读" : "●未读", "sess:unread:" + entry.Id, entry.Unread ? Ink.Info : Ink.Plain),
                    ("⑂分叉", "sess:fork:" + entry.Id, Ink.Plain),
                    ("⇢项目", "sess:project:" + entry.Id, Ink.Plain),
                    ("▤分区", "sess:section:" + entry.Id, Ink.Plain),
                    ("⊟归档", "sess:archive:" + entry.Id, Ink.Quiet)
                  ]
                : [
                    ("↗新标签", "sess:open-wt:" + entry.Id, Ink.Header),
                    ("⇄切换", "sess:switch:" + entry.Id, Ink.Info),
                    ("✎改名", "sess:rename:" + entry.Id, Ink.Plain),
                    (entry.Pinned ? "☆取消置顶" : "★置顶", "sess:pin:" + entry.Id, entry.Pinned ? Ink.ToolWarn : Ink.Plain),
                    (entry.Unread ? "○已读" : "●未读", "sess:unread:" + entry.Id, entry.Unread ? Ink.Info : Ink.Plain),
                    ("⑂分叉", "sess:fork:" + entry.Id, Ink.Plain),
                    ("⇢项目", "sess:project:" + entry.Id, Ink.Plain),
                    ("▤分区", "sess:section:" + entry.Id, Ink.Plain),
                    ("⊟归档", "sess:archive:" + entry.Id, Ink.Quiet),
                    ("×删除", "sess:delete:" + entry.Id, Ink.Error)
                  ];

        AppendChipRows(lines, actions, zones, cardChips, cardW, leftBorder: "│ ", rightBorder: " │");

        // Bottom border (click collapses card)
        lines.Add(new($"╰{rule}╯", Ink.BorderActive));
        actions.Add("sess:deselect");
        zones.Add(null);
    }

    private static void AppendChipRows(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        IReadOnlyList<(string Label, string Action, Ink Ink)> chips,
        int width,
        string? leftBorder,
        string? rightBorder)
    {
        var leftW = leftBorder is null ? 0 : TerminalText.Width(leftBorder);
        var rightW = rightBorder is null ? 0 : TerminalText.Width(rightBorder);
        var contentBudget = Math.Max(8, width - leftW - rightW);

        var rowSpans = new List<StyledSpan>(12);
        var rowZones = new List<MouseZone>(6);
        var col = 0;

        void BeginRow()
        {
            rowSpans.Clear();
            rowZones.Clear();
            col = 0;
            if (leftBorder is not null)
            {
                rowSpans.Add(new(leftBorder, Ink.BorderActive));
                col += leftW;
            }
        }

        void FlushRow()
        {
            if (rowZones.Count == 0 && leftBorder is null) return;
            if (rightBorder is not null)
            {
                var pad = Math.Max(0, width - col - rightW);
                if (pad > 0) rowSpans.Add(new(new string(' ', pad), Ink.Plain));
                rowSpans.Add(new(rightBorder, Ink.BorderActive));
            }
            var spanList = StyledSpanList.From(rowSpans);
            lines.Add(new(spanList.Text, Ink.Plain, Spans: spanList));
            actions.Add(null);
            zones.Add(rowZones.ToArray());
        }

        BeginRow();
        var usedInContent = 0;
        for (var i = 0; i < chips.Count; i++)
        {
            var chip = chips[i];
            var token = "[" + chip.Label + "]";
            var tokenW = TerminalText.Width(token);
            var gap = usedInContent == 0 ? 0 : 1;
            if (usedInContent > 0 && usedInContent + gap + tokenW > contentBudget)
            {
                FlushRow();
                BeginRow();
                usedInContent = 0;
                gap = 0;
            }
            if (gap > 0)
            {
                rowSpans.Add(new(" ", Ink.Plain));
                col += 1;
                usedInContent += 1;
            }
            var clipped = TerminalText.Clip(token, Math.Max(1, contentBudget - usedInContent));
            var actualW = TerminalText.Width(clipped);
            rowZones.Add(new MouseZone(col, col + actualW, chip.Action));
            rowSpans.Add(new(clipped, chip.Ink));
            col += actualW;
            usedInContent += actualW;
        }
        if (usedInContent > 0) FlushRow();
    }

    private static (string Glyph, Ink Ink) SessionStatusGlyph(FuiSessionEntry entry)
    {
        if (entry.HasPendingApproval) return ("!", Ink.ToolWarn);
        if (entry.IsBusy) return ("●", Ink.Header);
        if (entry.IsCurrent) return ("▸", Ink.Header);
        if (entry.Pinned) return ("★", Ink.ToolWarn);
        if (entry.Unread) return ("•", Ink.Info);
        return ("·", Ink.Quiet);
    }

    private static string FormatRelativeTime(DateTimeOffset utc)
    {
        if (utc == default) return "";
        var elapsed = DateTimeOffset.UtcNow - utc;
        if (elapsed.TotalSeconds < 60) return "刚刚";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes}m";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours}h";
        if (elapsed.TotalDays < 30) return $"{(int)elapsed.TotalDays}d";
        return utc.ToLocalTime().ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool SameProjectPath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            var fullA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
            var fullB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
            return string.Equals(fullA, fullB,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private bool HandleSessionsSidebarAction(string action)
    {
        if (!action.StartsWith("sess:", StringComparison.Ordinal)) return false;
        var rest = action["sess:".Length..];

        if (rest == "refresh")
        {
            RefreshSidebarSessions(force: true);
            _status = "正在刷新会话列表…";
            Dirty = true;
            return true;
        }
        if (rest == "new")
        {
            CreateSidebarSessionInProject(_active.Project, Path.GetFileName(_active.Project.TrimEnd('\\', '/')));
            return true;
        }
        if (rest == "new-section")
        {
            OpenNewSectionDialog();
            return true;
        }
        if (rest == "filter")
        {
            OpenSessionsFilterDialog();
            return true;
        }
        if (rest == "clear-filter")
        {
            _sidebarSessionsFilter = "";
            ResetSessionsSidebarScroll();
            _status = "已清除会话筛选";
            Dirty = true;
            return true;
        }
        if (rest == "toggle-archived")
        {
            _sidebarSessionsShowArchived = !_sidebarSessionsShowArchived;
            _status = _sidebarSessionsShowArchived ? "已展开已归档会话" : "已隐藏已归档会话";
            Dirty = true;
            return true;
        }
        if (rest == "deselect")
        {
            _selectedSidebarSessionId = null;
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("grp:", StringComparison.Ordinal))
        {
            switch (rest[4..])
            {
                case "pinned": _sidebarPinnedCollapsed = !_sidebarPinnedCollapsed; break;
                case "sections": _sidebarSectionsGroupCollapsed = !_sidebarSectionsGroupCollapsed; break;
                case "projects": _sidebarProjectsGroupCollapsed = !_sidebarProjectsGroupCollapsed; break;
                case "loose": _sidebarLooseCollapsed = !_sidebarLooseCollapsed; break;
            }
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("sec-toggle:", StringComparison.Ordinal))
        {
            var secId = rest["sec-toggle:".Length..];
            if (!_collapsedSidebarSections.Remove(secId)) _collapsedSidebarSections.Add(secId);
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("sec-rename:", StringComparison.Ordinal))
        {
            var secId = rest["sec-rename:".Length..];
            var sec = _sidebarSessionsSnapshot?.AllSections.FirstOrDefault(s => s.Id == secId);
            if (sec is not null) OpenRenameSectionDialog(sec);
            return true;
        }
        if (rest.StartsWith("proj-toggle:", StringComparison.Ordinal))
        {
            var projId = rest["proj-toggle:".Length..];
            if (!_collapsedSidebarProjects.Remove(projId)) _collapsedSidebarProjects.Add(projId);
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("proj-more:", StringComparison.Ordinal))
        {
            var projId = rest["proj-more:".Length..];
            if (!_expandedSidebarProjects.Remove(projId)) _expandedSidebarProjects.Add(projId);
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("proj-new:", StringComparison.Ordinal))
        {
            var projId = rest["proj-new:".Length..];
            var proj = _sidebarSessionsSnapshot?.AllProjects.FirstOrDefault(p => p.Id == projId);
            if (proj is not null) CreateSidebarSessionInProject(proj.Folder, proj.Name);
            return true;
        }
        if (rest.StartsWith("proj-menu:", StringComparison.Ordinal))
        {
            var projId = rest["proj-menu:".Length..];
            var proj = _sidebarSessionsSnapshot?.AllProjects.FirstOrDefault(p => p.Id == projId);
            if (proj is not null) OpenProjectActionsPicker(proj);
            return true;
        }
        if (rest.StartsWith("select:", StringComparison.Ordinal))
        {
            var id = rest["select:".Length..];
            _selectedSidebarSessionId = id;
            if (FindSidebarSessionEntry(id) is { } selected)
                _status = $"已展开「{selected.Title}」· 再点标题打开，或选择卡片内操作";
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("open:", StringComparison.Ordinal))
        {
            var id = rest["open:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSidebarSession(entry, modeOverride: null);
            return true;
        }
        if (rest.StartsWith("open-wt:", StringComparison.Ordinal))
        {
            var id = rest["open-wt:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSidebarSession(entry, modeOverride: "terminal-tab");
            return true;
        }
        if (rest.StartsWith("switch:", StringComparison.Ordinal))
        {
            var id = rest["switch:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSidebarSession(entry, modeOverride: "switch");
            return true;
        }
        if (rest.StartsWith("rename:", StringComparison.Ordinal))
        {
            var id = rest["rename:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSessionRenameDialog(entry);
            return true;
        }
        if (rest.StartsWith("pin:", StringComparison.Ordinal))
        {
            var id = rest["pin:".Length..];
            ToggleSidebarSessionPin(id);
            return true;
        }
        if (rest.StartsWith("unread:", StringComparison.Ordinal))
        {
            var id = rest["unread:".Length..];
            ToggleSidebarSessionUnread(id);
            return true;
        }
        if (rest.StartsWith("fork:", StringComparison.Ordinal))
        {
            var id = rest["fork:".Length..];
            StartSidebarSessionFork(id);
            return true;
        }
        if (rest.StartsWith("project:", StringComparison.Ordinal))
        {
            var id = rest["project:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSessionProjectPicker(entry);
            return true;
        }
        if (rest.StartsWith("section:", StringComparison.Ordinal))
        {
            var id = rest["section:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSessionSectionPicker(entry);
            return true;
        }
        if (rest.StartsWith("archive:", StringComparison.Ordinal))
        {
            var id = rest["archive:".Length..];
            SetSidebarSessionArchived(id, archived: true);
            return true;
        }
        if (rest.StartsWith("unarchive:", StringComparison.Ordinal))
        {
            var id = rest["unarchive:".Length..];
            SetSidebarSessionArchived(id, archived: false);
            return true;
        }
        if (rest.StartsWith("delete:", StringComparison.Ordinal))
        {
            var id = rest["delete:".Length..];
            if (FindSidebarSessionEntry(id) is { } entry)
                OpenSessionDeleteConfirmDialog(entry);
            return true;
        }

        return false;
    }

    private FuiSessionEntry? FindSidebarSessionEntry(string sessionId)
    {
        if (_renderedSidebarSessions.TryGetValue(sessionId, out var rendered))
            return rendered;
        var snap = _sidebarSessionsSnapshot;
        if (snap is null) return null;
        foreach (var item in snap.PinnedSessions) if (item.Id == sessionId) return item;
        foreach (var sec in snap.Sections)
        {
            foreach (var p in sec.Projects)
                foreach (var item in p.Sessions) if (item.Id == sessionId) return item;
            foreach (var item in sec.LooseSessions) if (item.Id == sessionId) return item;
        }
        foreach (var p in snap.UnsectionedProjects)
            foreach (var item in p.Sessions) if (item.Id == sessionId) return item;
        foreach (var item in snap.LooseSessions) if (item.Id == sessionId) return item;
        foreach (var item in snap.ArchivedSessions) if (item.Id == sessionId) return item;
        return null;
    }

    private void ResetSessionsSidebarScroll()
    {
        if (_sidePanelOpen && _sidePanelId == "sessions") _sidePanelScroll = 0;
        if (_rightPanelOpen && _rightPanelId == "sessions") _rightPanelScroll = 0;
    }

    private void OpenSidebarSession(FuiSessionEntry entry, string? modeOverride)
    {
        if (_active is IFuiSessionDirectorySession directory && entry.Unread)
        {
            try { directory.MarkSessionRead(entry.Id); }
            catch { }
        }

        var mode = modeOverride ?? _settings.SessionOpenMode;
        if (mode == "terminal-tab")
        {
            var snap = _sidebarSessionsSnapshot;
            var launch = FuiTerminalSpawner.Launch(new FuiTerminalLaunchRequest(
                WorkingDirectory: entry.ProjectPath,
                SessionId: entry.Id,
                Title: entry.Title,
                DataRoot: snap?.DataRoot ?? _dataRoot ?? _terminalState?.DataRoot,
                CheckpointsMode: snap?.CheckpointsMode));
            if (launch.Launched)
            {
                _selectedSidebarSessionId = null;
                _status = $"已在新终端标签页打开：{entry.Title}";
                MarkSidebarSessionsDirty(refreshNow: true);
                Dirty = true;
                return;
            }
            if (launch.Supported)
            {
                Error(launch.Message ?? "新开终端标签页失败。");
                return;
            }
            // Graceful fallback when running outside WT / WezTerm / tmux.
            if (_active is IFuiTabSession)
            {
                OpenSidebarSessionInFuiTab(entry, fallbackNote: "当前终端不支持原生标签，已改用 FUI 内置标签页打开");
                return;
            }
            SwitchToSidebarSessionInWindow(entry, fallbackNote: "当前终端不支持原生标签，已在当前窗口切换");
            return;
        }

        if (mode == "fui-tab")
        {
            OpenSidebarSessionInFuiTab(entry, fallbackNote: null);
            return;
        }

        SwitchToSidebarSessionInWindow(entry, fallbackNote: null);
    }

    private void OpenSidebarSessionInFuiTab(FuiSessionEntry entry, string? fallbackNote)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (string.Equals(_tabs[i].Session.Id, entry.Id, StringComparison.Ordinal))
            {
                SwitchToTab(i);
                _selectedSidebarSessionId = null;
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                _status = fallbackNote ?? $"已切换到已打开的标签页：{entry.Title}";
                MarkSidebarSessionsDirty(refreshNow: true);
                Dirty = true;
                return;
            }
        }
        _selectedSidebarSessionId = null;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        if (fallbackNote is not null) _status = fallbackNote;
        StartOpenTab(entry.Id);
        MarkSidebarSessionsDirty(refreshNow: true);
    }

    private void SwitchToSidebarSessionInWindow(FuiSessionEntry entry, string? fallbackNote)
    {
        if (string.Equals(entry.Id, _active.Id, StringComparison.Ordinal))
        {
            _selectedSidebarSessionId = null;
            _status = "已在当前会话";
            Dirty = true;
            return;
        }
        if (FuiCommands.Get("resume") is { } resumeCmd)
        {
            _selectedSidebarSessionId = null;
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            if (fallbackNote is not null) _status = fallbackNote;
            if (DeferSessionCommand(resumeCmd, entry.Id)) return;
            if (CanRun(resumeCmd, entry.Id)) Run(resumeCmd, entry.Id);
            MarkSidebarSessionsDirty(refreshNow: true);
        }
    }

    private void CreateSidebarSessionInProject(string projectPath, string projectName)
    {
        var mode = _settings.SessionOpenMode;
        if (mode == "terminal-tab")
        {
            var snap = _sidebarSessionsSnapshot;
            var launch = FuiTerminalSpawner.Launch(new FuiTerminalLaunchRequest(
                WorkingDirectory: projectPath,
                SessionId: null,
                Title: projectName,
                DataRoot: snap?.DataRoot ?? _dataRoot ?? _terminalState?.DataRoot,
                CheckpointsMode: snap?.CheckpointsMode));
            if (launch.Launched)
            {
                _selectedSidebarSessionId = null;
                _status = $"已在新终端标签页新建会话 · {projectName}";
                MarkSidebarSessionsDirty(refreshNow: true);
                Dirty = true;
                return;
            }
            if (launch.Supported)
            {
                Error(launch.Message ?? "新开终端标签页失败。");
                return;
            }
            mode = _active is IFuiTabSession ? "fui-tab" : "switch";
        }

        if (_active is not IFuiSessionDirectorySession directory)
        {
            if (FuiCommands.Get("new") is { } newCmd && CanRun(newCmd, ""))
                Run(newCmd, "");
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }

        _selectedSidebarSessionId = null;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        if (mode == "fui-tab")
        {
            var tabId = NextControllerTabId();
            Begin("tab", async ct => new Result(
                NewTab: await directory.OpenNewSessionInProjectAsync(tabId, projectPath, ct),
                NewTabId: tabId), cancellable: true);
        }
        else
        {
            Begin("new", async ct => new Result(
                Action: new FuiActionResult($"已在项目「{projectName}」新建会话",
                    Replacement: await directory.SwitchToNewSessionInProjectAsync(projectPath, ct))),
                cancellable: true);
        }
    }

    private void ToggleSidebarSessionPin(string sessionId)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        try
        {
            var wasPinned = FindSidebarSessionEntry(sessionId)?.Pinned == true;
            directory.ToggleSessionPinned(sessionId);
            _status = wasPinned ? "已取消置顶" : "已置顶会话";
            MarkSidebarSessionsDirty(refreshNow: true);
            Dirty = true;
        }
        catch (Exception ex) { Error("更新置顶失败：" + ex.Message); }
    }

    private void ToggleSidebarSessionUnread(string sessionId)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        try
        {
            var wasUnread = FindSidebarSessionEntry(sessionId)?.Unread == true;
            directory.ToggleSessionUnread(sessionId);
            _status = wasUnread ? "已标为已读" : "已标为未读";
            MarkSidebarSessionsDirty(refreshNow: true);
            Dirty = true;
        }
        catch (Exception ex) { Error("更新未读状态失败：" + ex.Message); }
    }

    private void SetSidebarSessionArchived(string sessionId, bool archived)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        if (archived && string.Equals(sessionId, _active.Id, StringComparison.Ordinal))
        {
            if (_busy)
            {
                Error("当前会话正在运行，请等待结束或先停止后再归档。");
                return;
            }
            try
            {
                directory.SetSessionArchived(sessionId, archived: true);
                _selectedSidebarSessionId = null;
                _status = "已归档当前会话，正在切换到下一会话…";
                // Match Desktop App: archiving the active session switches to the next non-archived session or starts a new one.
                var next = _renderedSidebarSessionOrder.FirstOrDefault(id => !string.Equals(id, sessionId, StringComparison.Ordinal));
                if (next is not null && FuiCommands.Get("resume") is { } resumeCmd && CanRun(resumeCmd, next))
                    Run(resumeCmd, next);
                else if (FuiCommands.Get("new") is { } newCmd && CanRun(newCmd, ""))
                    Run(newCmd, "");
                MarkSidebarSessionsDirty(refreshNow: true);
                Dirty = true;
            }
            catch (Exception ex) { Error("归档失败：" + ex.Message); }
            return;
        }

        try
        {
            directory.SetSessionArchived(sessionId, archived);
            _selectedSidebarSessionId = null;
            _status = archived ? "已归档会话（可在顶部「归档」查看还原）" : "已还原会话";
            MarkSidebarSessionsDirty(refreshNow: true);
            Dirty = true;
        }
        catch (Exception ex) { Error((archived ? "归档" : "还原") + "失败：" + ex.Message); }
    }

    private void OpenSessionRenameDialog(FuiSessionEntry entry)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        var input = FuiDialogField.TextInput("name", "会话名称", entry.Title, placeholder: "输入新标题");
        OpenDialog(new FuiDialog(
            "session:rename",
            "重命名会话",
            [input],
            [new("save", "保存", Primary: true), new("cancel", "取消")],
            subtitle: $"#{ShortSessionId(entry.Id)} · {entry.ProjectName}",
            footerHint: "Enter 保存 · Esc 取消",
            onSubmit: (buttonId, dlg) =>
            {
                if (buttonId != "save") return;
                var newName = (dlg.FindField("name")?.TextValue ?? "").Trim();
                if (newName.Length == 0) { Error("会话名称不能为空。"); return; }
                if (_job is not null) { Error("上一项操作尚未结束。"); return; }
                var targetId = entry.Id;
                Begin("session-rename", async ct =>
                {
                    await directory.RenameAnySessionAsync(targetId, newName, ct);
                    return new Result(Action: new FuiActionResult($"会话已重命名为：{newName}"));
                }, cancellable: true);
            }));
    }

    private void OpenSessionsFilterDialog()
    {
        var input = FuiDialogField.TextInput("query", "筛选关键词", _sidebarSessionsFilter,
            placeholder: "按标题、项目名或会话 ID 筛选（留空清除）");
        OpenDialog(new FuiDialog(
            "session:filter",
            "筛选会话",
            [input],
            [new("apply", "应用", Primary: true), new("clear", "清除"), new("cancel", "取消")],
            footerHint: "Enter 应用筛选 · Esc 取消",
            onSubmit: (buttonId, dlg) =>
            {
                if (buttonId == "clear")
                {
                    _sidebarSessionsFilter = "";
                    ResetSessionsSidebarScroll();
                    _status = "已清除会话筛选";
                    Dirty = true;
                    return;
                }
                if (buttonId != "apply") return;
                _sidebarSessionsFilter = (dlg.FindField("query")?.TextValue ?? "").Trim();
                ResetSessionsSidebarScroll();
                _status = _sidebarSessionsFilter.Length == 0 ? "已清除会话筛选" : $"筛选会话：{_sidebarSessionsFilter}";
                Dirty = true;
            }));
    }

    private void OpenNewSectionDialog(Action<SessionSectionRecord>? onCreated = null)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        var input = FuiDialogField.TextInput("name", "分区名称", "", placeholder: "例如：核心项目、实验、日常");
        OpenDialog(new FuiDialog(
            "session:new-section",
            "新建分区",
            [input],
            [new("save", "创建", Primary: true), new("cancel", "取消")],
            subtitle: "分区与桌面端共享，用于归类项目与会话",
            footerHint: "Enter 创建 · Esc 取消",
            onSubmit: (buttonId, dlg) =>
            {
                if (buttonId != "save") return;
                var name = (dlg.FindField("name")?.TextValue ?? "").Trim();
                try
                {
                    var created = directory.CreateSection(name);
                    _status = $"已创建分区「{created.Name}」";
                    onCreated?.Invoke(created);
                    MarkSidebarSessionsDirty(refreshNow: true);
                    Dirty = true;
                }
                catch (Exception ex) { Error("创建分区失败：" + ex.Message); }
            }));
    }

    private void OpenRenameSectionDialog(SessionSectionRecord section)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        var input = FuiDialogField.TextInput("name", "分区名称", section.Name, placeholder: "输入新分区名称");
        OpenDialog(new FuiDialog(
            "session:rename-section",
            "重命名分区",
            [input],
            [new("save", "保存", Primary: true), new("cancel", "取消")],
            footerHint: "Enter 保存 · Esc 取消",
            onSubmit: (buttonId, dlg) =>
            {
                if (buttonId != "save") return;
                var name = (dlg.FindField("name")?.TextValue ?? "").Trim();
                try
                {
                    directory.RenameSection(section.Id, name);
                    _status = $"分区已重命名为「{name}」";
                    MarkSidebarSessionsDirty(refreshNow: true);
                    Dirty = true;
                }
                catch (Exception ex) { Error("重命名分区失败：" + ex.Message); }
            }));
    }

    private void OpenSessionDeleteConfirmDialog(FuiSessionEntry entry)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        if (string.Equals(entry.Id, _active.Id, StringComparison.Ordinal))
        {
            Error("不能删除当前打开的会话；请先切换到其他会话。");
            return;
        }
        OpenDialog(new FuiDialog(
            "session:delete",
            "永久删除会话？",
            [
                FuiDialogField.Note("warn",
                    $"将永久删除会话「{entry.Title}」（#{ShortSessionId(entry.Id)}）的历史文件与元数据，无法恢复。\n" +
                    "归档是可恢复的；永久删除不会进入已归档列表。")
            ],
            [new("delete", "永久删除", Primary: true), new("cancel", "取消")],
            subtitle: entry.ProjectName,
            footerHint: "Enter 确认永久删除 · Esc 取消",
            onSubmit: (buttonId, _) =>
            {
                if (buttonId != "delete") return;
                try
                {
                    directory.DeleteSession(entry.Id);
                    if (string.Equals(_selectedSidebarSessionId, entry.Id, StringComparison.Ordinal))
                        _selectedSidebarSessionId = null;
                    _status = $"已永久删除会话：{entry.Title}";
                    MarkSidebarSessionsDirty(refreshNow: true);
                    Dirty = true;
                }
                catch (Exception ex) { Error("删除会话失败：" + ex.Message); }
            }));
    }

    private void StartSidebarSessionFork(string sessionId)
    {
        if (_active is not IFuiSessionDirectorySession directory) return;
        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        var entry = FindSidebarSessionEntry(sessionId);
        _sessionActionTargetId = sessionId;
        Begin("session-fork", async ct =>
        {
            var points = await directory.ForkPointsForSessionAsync(sessionId, ct);
            var choices = points.Select(p => new FuiChoice(p.EntryId, p.Text, p.EntryId)).ToArray();
            return new Result(
                Choices: choices,
                Title: entry is null ? "创建聊天分支 · 选择分叉点" : $"创建分支 · {entry.Title}",
                Footer: "↑↓ 选择用户消息作为分支起点 · Enter 创建新分支 · Esc 取消",
                Message: "该会话还没有可分叉的用户消息。");
        }, cancellable: true);
    }

    private void AcceptSessionForkChoice(string entryId)
    {
        if (_active is not IFuiSessionDirectorySession directory || _sessionActionTargetId is not { } sessionId)
            return;
        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        _sessionActionTargetId = null;
        var parentEntry = FindSidebarSessionEntry(sessionId);
        Begin("session-fork-run", async ct =>
        {
            var childId = await directory.ForkAnySessionAsync(sessionId, entryId, ct);
            return new Result(Action: new FuiActionResult(
                $"已创建会话分支 #{ShortSessionId(childId)}（来自 {parentEntry?.Title ?? ShortSessionId(sessionId)}）"));
        }, cancellable: true);
    }

    private void OpenSessionProjectPicker(FuiSessionEntry entry)
    {
        var snap = _sidebarSessionsSnapshot;
        if (snap is null) return;
        _sessionActionTargetId = entry.Id;
        var choices = new List<FuiChoice>(snap.AllProjects.Count + snap.Sections.Count + 4)
        {
            new("none", "无项目（移入自由会话列表）", "仅调整展示归属，不移动磁盘目录")
        };
        foreach (var sec in snap.Sections)
        {
            if (sec.Projects.Count == 0) continue;
            choices.Add(FuiChoiceGroups.Header($"分区 · {sec.Name}"));
            foreach (var p in sec.Projects)
            {
                var cur = string.Equals(p.Id, entry.ProjectId, StringComparison.Ordinal);
                choices.Add(new("proj:" + p.Id, cur ? $"● {p.Name} · 当前" : p.Name, p.Folder));
            }
        }
        if (snap.UnsectionedProjects.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header("项目"));
            foreach (var p in snap.UnsectionedProjects)
            {
                var cur = string.Equals(p.Id, entry.ProjectId, StringComparison.Ordinal);
                choices.Add(new("proj:" + p.Id, cur ? $"● {p.Name} · 当前" : p.Name, p.Folder));
            }
        }
        OpenPicker("session-project", $"移动项目 · {entry.Title}", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: "Enter 移入目标项目（同步工作目录、历史与桌面端归属）· Esc 取消"));
    }

    private void AcceptSessionProjectChoice(string value)
    {
        if (_active is not IFuiSessionDirectorySession directory || _sessionActionTargetId is not { } sessionId)
            return;
        _sessionActionTargetId = null;

        string? targetProjectId = value.StartsWith("proj:", StringComparison.Ordinal) ? value[5..] : null;
        // Moving the active session to a real project uses the standard /move path so _active is replaced cleanly.
        if (targetProjectId is not null && string.Equals(sessionId, _active.Id, StringComparison.Ordinal))
        {
            var entry = FindSidebarSessionEntry(sessionId);
            if (entry is not null && !string.Equals(entry.ProjectId, targetProjectId, StringComparison.Ordinal) &&
                FuiCommands.Get("move") is { } moveCmd)
            {
                if (DeferSessionCommand(moveCmd, "project:" + targetProjectId)) return;
                if (CanRun(moveCmd, "project:" + targetProjectId)) Run(moveCmd, "project:" + targetProjectId);
                MarkSidebarSessionsDirty(refreshNow: true);
                return;
            }
        }

        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        Begin("session-move", async ct =>
        {
            var notice = await directory.MoveAnySessionToProjectAsync(sessionId, targetProjectId, ct);
            return new Result(Action: new FuiActionResult(notice));
        }, cancellable: true);
    }

    private void OpenSessionSectionPicker(FuiSessionEntry entry)
    {
        var snap = _sidebarSessionsSnapshot;
        if (snap is null) return;
        _sessionActionTargetId = entry.Id;
        var choices = new List<FuiChoice>(snap.AllSections.Count + 2)
        {
            new("none", "无分区", "从独立分区移出")
        };
        foreach (var sec in snap.AllSections)
        {
            var cur = string.Equals(sec.Id, entry.SectionId, StringComparison.Ordinal);
            choices.Add(new("sec:" + sec.Id, cur ? $"● {sec.Name} · 当前" : sec.Name, "将此会话直接归入该分区"));
        }
        choices.Add(new("new", "+ 新建分区并归入…", "创建新分区并将此会话归入其中"));
        OpenPicker("session-section", $"分区归属 · {entry.Title}", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "Enter 设置所属分区（与桌面端同步）· Esc 取消"));
    }

    private void AcceptSessionSectionChoice(string value)
    {
        if (_active is not IFuiSessionDirectorySession directory || _sessionActionTargetId is not { } sessionId)
            return;
        _sessionActionTargetId = null;
        if (value == "new")
        {
            OpenNewSectionDialog(created =>
            {
                try { directory.PlaceSessionInSection(sessionId, created.Id); }
                catch (Exception ex) { Error("设置分区失败：" + ex.Message); }
            });
            return;
        }
        var sectionId = value.StartsWith("sec:", StringComparison.Ordinal) ? value[4..] : null;
        try
        {
            directory.PlaceSessionInSection(sessionId, sectionId);
            _status = sectionId is null ? "已移出分区" : "已更新会话所属分区";
            MarkSidebarSessionsDirty(refreshNow: true);
            Dirty = true;
        }
        catch (Exception ex) { Error("设置分区失败：" + ex.Message); }
    }

    private void OpenProjectActionsPicker(FuiSessionProjectNode project)
    {
        _projectActionTargetId = project.Id;
        var secName = _sidebarSessionsSnapshot?.AllSections
            .FirstOrDefault(s => string.Equals(s.Id, project.SectionId, StringComparison.Ordinal))?.Name ?? "无分区";
        var choices = new FuiChoice[]
        {
            new("new-session", "+ 在此项目新建会话", project.Folder),
            new("section", $"▤ 调整所属分区（当前：{secName}）", "与桌面端「分区 → 项目 → 会话」同步"),
            new("new-wt", "↗ 在新终端标签页新建会话", $"在 {project.Folder} 新开终端标签页")
        };
        OpenPicker("project-menu", $"项目 · {project.Name}", choices,
            options: new FuiPickerOptions(Detail: c => c.Detail, PreserveOrder: true, Footer: "Enter 执行 · Esc 取消"));
    }

    private void AcceptProjectMenuChoice(string value)
    {
        if (_projectActionTargetId is not { } projId) return;
        var project = _sidebarSessionsSnapshot?.AllProjects.FirstOrDefault(p => p.Id == projId);
        if (project is null) return;
        if (value == "new-session")
        {
            CreateSidebarSessionInProject(project.Folder, project.Name);
            return;
        }
        if (value == "new-wt")
        {
            var snap = _sidebarSessionsSnapshot;
            var launch = FuiTerminalSpawner.Launch(new FuiTerminalLaunchRequest(
                WorkingDirectory: project.Folder,
                SessionId: null,
                Title: project.Name,
                DataRoot: snap?.DataRoot ?? _dataRoot ?? _terminalState?.DataRoot,
                CheckpointsMode: snap?.CheckpointsMode));
            if (launch.Launched) { _status = $"已在新终端标签页打开项目：{project.Name}"; Dirty = true; }
            else Error(launch.Message ?? "当前终端不支持新开标签页。");
            return;
        }
        if (value == "section")
            OpenProjectSectionPicker(project);
    }

    private void OpenProjectSectionPicker(FuiSessionProjectNode project)
    {
        var snap = _sidebarSessionsSnapshot;
        if (snap is null) return;
        _projectActionTargetId = project.Id;
        var choices = new List<FuiChoice>(snap.AllSections.Count + 2)
        {
            new("none", "无分区", "将项目放到顶层「项目」列表")
        };
        foreach (var sec in snap.AllSections)
        {
            var cur = string.Equals(sec.Id, project.SectionId, StringComparison.Ordinal);
            choices.Add(new("sec:" + sec.Id, cur ? $"● {sec.Name} · 当前" : sec.Name, "将整个项目归入该分区"));
        }
        choices.Add(new("new", "+ 新建分区并归入…", "创建新分区并将此项目移入其中"));
        OpenPicker("project-section", $"项目分区 · {project.Name}", choices,
            options: new FuiPickerOptions(Detail: c => c.Detail, PreserveOrder: true, Footer: "Enter 设置项目分区 · Esc 取消"));
    }

    private void AcceptProjectSectionChoice(string value)
    {
        if (_active is not IFuiSessionDirectorySession directory || _projectActionTargetId is not { } projId)
            return;
        _projectActionTargetId = null;
        if (value == "new")
        {
            OpenNewSectionDialog(created =>
            {
                try { directory.SetProjectSection(projId, created.Id); }
                catch (Exception ex) { Error("设置项目分区失败：" + ex.Message); }
            });
            return;
        }
        var sectionId = value.StartsWith("sec:", StringComparison.Ordinal) ? value[4..] : null;
        try
        {
            directory.SetProjectSection(projId, sectionId);
            _status = sectionId is null ? "已将项目移出分区" : "已更新项目所属分区";
            MarkSidebarSessionsDirty(refreshNow: true);
            Dirty = true;
        }
        catch (Exception ex) { Error("设置项目分区失败：" + ex.Message); }
    }

    private bool HandleSessionsSidebarKey(ConsoleKeyInfo key, FuiSidePanelSide side, ref int panelScroll, int maxPanelScroll)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            if (_selectedSidebarSessionId is not null)
            {
                _selectedSidebarSessionId = null;
                _status = "已收起会话卡片";
                Dirty = true;
                return true;
            }
            return false; // Let HandleSidePanelKey return focus to chat.
        }

        if (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
        {
            if (_renderedSidebarSessionOrder.Count == 0) return false;
            var delta = key.Key == ConsoleKey.DownArrow ? 1 : -1;
            var curIdx = _selectedSidebarSessionId is null
                ? -1
                : _renderedSidebarSessionOrder.IndexOf(_selectedSidebarSessionId);
            var nextIdx = curIdx < 0
                ? (delta > 0 ? 0 : _renderedSidebarSessionOrder.Count - 1)
                : Math.Clamp(curIdx + delta, 0, _renderedSidebarSessionOrder.Count - 1);
            var nextId = _renderedSidebarSessionOrder[nextIdx];
            _selectedSidebarSessionId = nextId;
            if (_renderedSidebarSessionRow.TryGetValue(nextId, out var row))
                panelScroll = Math.Clamp(Math.Max(0, row - 2), 0, Math.Max(0, maxPanelScroll));
            if (FindSidebarSessionEntry(nextId) is { } entry)
                _status = $"已选中「{entry.Title}」· Enter 打开 · R改名 P置顶 U未读 F分叉 M项目 S分区 A归档";
            Dirty = true;
            return true;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            if (_selectedSidebarSessionId is { } selId && FindSidebarSessionEntry(selId) is { } selected)
            {
                OpenSidebarSession(selected, modeOverride: null);
                return true;
            }
            if (_renderedSidebarSessionOrder.Count > 0)
            {
                _selectedSidebarSessionId = _renderedSidebarSessionOrder[0];
                Dirty = true;
                return true;
            }
            return true;
        }

        if (key.Key == ConsoleKey.Delete && _selectedSidebarSessionId is { } delId &&
            FindSidebarSessionEntry(delId) is { } delEntry)
        {
            OpenSessionDeleteConfirmDialog(delEntry);
            return true;
        }

        if (key.KeyChar == '/')
        {
            OpenSessionsFilterDialog();
            return true;
        }

        if (char.ToLowerInvariant(key.KeyChar) == 'n')
        {
            CreateSidebarSessionInProject(_active.Project, Path.GetFileName(_active.Project.TrimEnd('\\', '/')));
            return true;
        }

        if (_selectedSidebarSessionId is { } activeCardId && FindSidebarSessionEntry(activeCardId) is { } cardEntry)
        {
            switch (char.ToLowerInvariant(key.KeyChar))
            {
                case 'r': OpenSessionRenameDialog(cardEntry); return true;
                case 'p': ToggleSidebarSessionPin(cardEntry.Id); return true;
                case 'u': ToggleSidebarSessionUnread(cardEntry.Id); return true;
                case 'w': OpenSidebarSession(cardEntry, modeOverride: "terminal-tab"); return true;
                case 'f': StartSidebarSessionFork(cardEntry.Id); return true;
                case 'm': OpenSessionProjectPicker(cardEntry); return true;
                case 's': OpenSessionSectionPicker(cardEntry); return true;
                case 'a': SetSidebarSessionArchived(cardEntry.Id, archived: !cardEntry.Archived); return true;
                case 'd': OpenSessionDeleteConfirmDialog(cardEntry); return true;
            }
        }

        return false;
    }
}
