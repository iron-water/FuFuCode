using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal const string SessionsSidebarPanelId = "sessions";
    private const string SessionsActionPrefix = "sess:";

    private string? _selectedSidebarSessionId;
    private string _sidebarSessionsFilter = "";
    private string? _sessionsSidebarError;
    private string? _pendingDeletedSidebarSessionId;
    private readonly List<string> _renderedSidebarSessionOrder = [];
    private int _sessionsSidebarHeaderRows;
    private SessionHostSnapshot? _lastSessionsSidebarSnapshot;

    private bool IsSessionsSidebarEnabled() =>
        _active is IFuiExtensionSession && SidebarRegistry.Find(SessionsSidebarPanelId) is not null;

    private ISessionHostService? TryGetSessionHostService() =>
        (_active as IFuiExtensionSession)?.Extensions.Services.Get<ISessionHostService>();

    private SessionHostSnapshot ReadSidebarSessionsSnapshot()
    {
        if (_active is not IFuiExtensionSession extSession)
            return SessionHostSnapshot.Empty;
        try
        {
            if (TryGetSessionHostService() is { } hostService)
                return hostService.ReadSnapshot();
            return extSession.ReadOwnProjectSessions();
        }
        catch
        {
            return _lastSessionsSidebarSnapshot ?? SessionHostSnapshot.Empty;
        }
    }

    private SessionListEntry? FindSidebarSessionEntry(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var snap = _lastSessionsSidebarSnapshot ?? ReadSidebarSessionsSnapshot();
        var match = FindInSnapshot(snap, sessionId);
        if (match is not null) return match;
        var fresh = ReadSidebarSessionsSnapshot();
        _lastSessionsSidebarSnapshot = fresh;
        return FindInSnapshot(fresh, sessionId);

        static SessionListEntry? FindInSnapshot(SessionHostSnapshot s, string id)
        {
            foreach (var entry in s.Sessions)
                if (string.Equals(entry.Id, id, StringComparison.Ordinal))
                    return entry;
            return null;
        }
    }

    private bool IsSidebarSessionCurrent(SessionListEntry entry) =>
        entry.IsCurrent || string.Equals(entry.Id, _active.Id, StringComparison.Ordinal);

    private bool IsSidebarSessionRunning(SessionListEntry entry, bool isCurrent)
    {
        if (entry.IsRunning) return true;
        if (isCurrent && _busy) return true;
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (i == _activeTabIndex) continue;
            var tab = _tabs[i];
            if (string.Equals(tab.Session.Id, entry.Id, StringComparison.Ordinal) && tab.IsRunning)
                return true;
        }
        return false;
    }

    private int FindTabIndexBySessionId(string sessionId)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var id = i == _activeTabIndex ? _active.Id : _tabs[i].Session.Id;
            if (string.Equals(id, sessionId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static string SessionDisplayTitle(SessionListEntry entry)
    {
        var clean = TerminalText.SingleLine(entry.Title ?? "").Trim();
        if (clean.Length > 0) return clean;
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        return shortId.Length > 0 ? $"会话 #{shortId}" : "未命名会话";
    }

    private bool MatchesSidebarSessionFilter(SessionListEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_sidebarSessionsFilter)) return true;
        var query = _sidebarSessionsFilter.Trim();
        if (entry.Title is { Length: > 0 } title && title.Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        if (entry.Preview is { Length: > 0 } preview && preview.Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        return entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions, IReadOnlyList<MouseZone[]?> Zones)
        BuildSessionsSidebarLines(int innerWidth)
    {
        innerWidth = Math.Max(8, innerWidth);
        var snap = ReadSidebarSessionsSnapshot();
        _lastSessionsSidebarSnapshot = snap;

        var lines = new List<ScreenRow>(snap.Sessions.Count + 10);
        var actions = new List<string?>(snap.Sessions.Count + 10);
        var zones = new List<MouseZone[]?>(snap.Sessions.Count + 10);

        void AddRow(ScreenRow row, string? action = null, MouseZone[]? rowZones = null)
        {
            lines.Add(row);
            actions.Add(action);
            zones.Add(rowZones);
        }

        var projectPath = !string.IsNullOrWhiteSpace(snap.ProjectPath) ? snap.ProjectPath : _active.Project;
        var projectLabel = TerminalText.ProjectLabel(projectPath ?? "");
        if (string.IsNullOrWhiteSpace(projectLabel)) projectLabel = "-";
        var countText = $" ({snap.Sessions.Count})";
        var headerPrefix = "当前项目 · ";
        var projBudget = Math.Max(1, innerWidth - TerminalText.Width(headerPrefix) - TerminalText.Width(countText));
        AddRow(new(headerPrefix + TerminalText.Clip(TerminalText.SingleLine(projectLabel), projBudget) + countText, Ink.Header));

        var hasFilter = !string.IsNullOrWhiteSpace(_sidebarSessionsFilter);
        var toolbar = new (string Label, string Action, Ink Ink)[]
        {
            ("+新建", SessionsActionPrefix + "new", Ink.Header),
            (hasFilter ? "筛选*" : "筛选", SessionsActionPrefix + "filter", hasFilter ? Ink.ToolWarn : Ink.Info),
            ("↻", SessionsActionPrefix + "refresh", Ink.Quiet)
        };
        AppendSessionChipRows(lines, actions, zones, toolbar, innerWidth, leftBorder: null, rightBorder: null, fallbackAction: null);

        if (hasFilter)
        {
            const string filterPrefix = "筛选：";
            const string clearToken = "[×清除]";
            var prefixW = TerminalText.Width(filterPrefix);
            var clearW = TerminalText.Width(clearToken);
            var queryBudget = Math.Max(1, innerWidth - prefixW - clearW - 1);
            var clippedQuery = TerminalText.Clip(TerminalText.SingleLine(_sidebarSessionsFilter.Trim()), queryBudget);
            var leftText = filterPrefix + clippedQuery;
            var leftW = TerminalText.Width(leftText);
            var filterSpans = StyledSpanList.From([
                new(leftText, Ink.ToolWarn),
                new(" ", Ink.Plain),
                new(clearToken, Ink.Quiet)
            ]);
            AddRow(
                new(filterSpans.Text, Ink.ToolWarn, Spans: filterSpans),
                null,
                [
                    new MouseZone(0, leftW, SessionsActionPrefix + "filter"),
                    new MouseZone(leftW + 1, Math.Min(innerWidth, leftW + 1 + clearW), SessionsActionPrefix + "clear-filter")
                ]);
        }

        if (!string.IsNullOrWhiteSpace(_sessionsSidebarError))
            AddRow(new("⚠ " + TerminalText.SingleLine(_sessionsSidebarError), Ink.Error), SessionsActionPrefix + "clear-error");

        AddRow(new(""));

        _sessionsSidebarHeaderRows = lines.Count;
        _renderedSidebarSessionOrder.Clear();

        var filtered = new List<SessionListEntry>(snap.Sessions.Count);
        foreach (var entry in snap.Sessions)
        {
            if (MatchesSidebarSessionFilter(entry))
                filtered.Add(entry);
        }

        if (snap.Sessions.Count == 0)
        {
            AddRow(new("当前项目暂无可恢复会话。", Ink.Quiet));
            AddRow(new("发送首条消息或点击 [+新建]。", Ink.Quiet));
            return (lines, actions, zones);
        }

        if (filtered.Count == 0)
        {
            AddRow(new("没有匹配当前筛选的会话。", Ink.Quiet));
            AppendSessionChipRows(lines, actions, zones,
                [("×清除筛选", SessionsActionPrefix + "clear-filter", Ink.Info)],
                innerWidth, leftBorder: null, rightBorder: null, fallbackAction: null);
            return (lines, actions, zones);
        }

        for (var i = 0; i < filtered.Count; i++)
        {
            var entry = filtered[i];
            _renderedSidebarSessionOrder.Add(entry.Id);
            var isCurrent = IsSidebarSessionCurrent(entry);
            var isRunning = IsSidebarSessionRunning(entry, isCurrent);
            var isSelected = string.Equals(entry.Id, _selectedSidebarSessionId, StringComparison.Ordinal);
            if (isSelected)
                AppendExpandedSessionCard(lines, actions, zones, entry, isCurrent, isRunning, innerWidth);
            else
                AppendCollapsedSessionRow(lines, actions, zones, entry, isCurrent, isRunning, innerWidth);
        }

        AddRow(new(""));
        AddRow(new(TerminalText.Clip("点击会话展开操作 · r 刷新", innerWidth), Ink.Quiet));
        return (lines, actions, zones);
    }

    private void AppendCollapsedSessionRow(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        SessionListEntry entry,
        bool isCurrent,
        bool isRunning,
        int innerWidth)
    {
        var mark = isRunning ? "◉ " : (isCurrent ? "● " : "○ ");
        var markInk = isRunning ? Ink.ToolWarn : (isCurrent ? Ink.Assistant : Ink.Quiet);
        var forkPrefix = string.IsNullOrWhiteSpace(entry.ParentSessionId) ? "" : "⑂";
        var age = FormatSessionRelativeTime(entry.LastOpened);
        var markW = TerminalText.Width(mark);
        var forkW = TerminalText.Width(forkPrefix);
        var ageW = TerminalText.Width(age);
        var showAge = innerWidth >= markW + forkW + 6 + ageW + 1;
        var titleBudget = Math.Max(1, innerWidth - markW - forkW - (showAge ? ageW + 1 : 0));
        var title = TerminalText.Clip(SessionDisplayTitle(entry), titleBudget);
        var titleW = TerminalText.Width(title);

        var spans = new List<StyledSpan>(5)
        {
            new(mark, markInk)
        };
        if (forkW > 0) spans.Add(new(forkPrefix, Ink.Quiet));
        spans.Add(new(title, isCurrent ? Ink.Header : Ink.Plain));
        if (showAge)
        {
            var pad = Math.Max(1, innerWidth - markW - forkW - titleW - ageW);
            spans.Add(new(new string(' ', pad), Ink.Plain));
            spans.Add(new(age, Ink.Quiet));
        }

        var spanList = StyledSpanList.From(spans);
        lines.Add(new(spanList.Text, isCurrent ? Ink.Header : Ink.Plain, Spans: spanList));
        actions.Add(SessionsActionPrefix + "select:" + entry.Id);
        zones.Add(null);
    }

    private void AppendExpandedSessionCard(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        SessionListEntry entry,
        bool isCurrent,
        bool isRunning,
        int innerWidth)
    {
        var cardW = Math.Max(8, innerWidth);
        var rule = new string('─', Math.Max(0, cardW - 2));
        var contentBudget = Math.Max(4, cardW - 4);
        var openAction = SessionsActionPrefix + "open:" + entry.Id;
        var keepAction = SessionsActionPrefix + "keep";

        // Top border (click collapses card)
        lines.Add(new($"╭{rule}╮", Ink.BorderActive));
        actions.Add(SessionsActionPrefix + "deselect");
        zones.Add(null);

        // Title row (click switches/opens; collapses when already current)
        var mark = isRunning ? "◉ " : (isCurrent ? "● " : "▸ ");
        var markInk = isRunning ? Ink.ToolWarn : (isCurrent ? Ink.Assistant : Ink.Header);
        var forkPrefix = string.IsNullOrWhiteSpace(entry.ParentSessionId) ? "" : "⑂";
        var age = FormatSessionRelativeTime(entry.LastOpened);
        var markW = TerminalText.Width(mark);
        var forkW = TerminalText.Width(forkPrefix);
        var ageW = TerminalText.Width(age);
        var showAge = contentBudget >= markW + forkW + 5 + ageW + 1;
        var titleBudget = Math.Max(1, contentBudget - markW - forkW - (showAge ? ageW + 1 : 0));
        var title = TerminalText.Clip(SessionDisplayTitle(entry), titleBudget);
        var titleW = TerminalText.Width(title);

        var titleSpans = new List<StyledSpan>(7)
        {
            new("│ ", Ink.BorderActive),
            new(mark, markInk)
        };
        if (forkW > 0) titleSpans.Add(new(forkPrefix, Ink.Info));
        titleSpans.Add(new(title, Ink.Header));
        var used = markW + forkW + titleW;
        if (showAge)
        {
            var gap = Math.Max(1, contentBudget - used - ageW);
            titleSpans.Add(new(new string(' ', gap), Ink.Plain));
            titleSpans.Add(new(age, Ink.Quiet));
            used += gap + ageW;
        }
        else if (used < contentBudget)
        {
            titleSpans.Add(new(new string(' ', contentBudget - used), Ink.Plain));
        }
        titleSpans.Add(new(" │", Ink.BorderActive));
        var titleSpanList = StyledSpanList.From(titleSpans);
        lines.Add(new(titleSpanList.Text, Ink.Header, Spans: titleSpanList));
        actions.Add(openAction);
        zones.Add(null);

        // Metadata row: #shortId · message count · status badge
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        var metaParts = new List<string>(3);
        if (shortId.Length > 0) metaParts.Add("#" + shortId);
        if (entry.MessageCount > 0) metaParts.Add($"{entry.MessageCount}条");
        if (isRunning) metaParts.Add("运行中");
        else if (isCurrent) metaParts.Add("当前");
        else if (FindTabIndexBySessionId(entry.Id) >= 0) metaParts.Add("已开标签");
        if (metaParts.Count > 0)
            AppendCardTextRow(lines, actions, zones, string.Join(" · ", metaParts), Ink.Quiet, contentBudget, openAction);

        // Optional 1-line preview
        if (!string.IsNullOrWhiteSpace(entry.Preview))
        {
            var previewClean = TerminalText.SingleLine(entry.Preview).Trim();
            if (previewClean.Length > 0 && !string.Equals(previewClean, SessionDisplayTitle(entry), StringComparison.Ordinal))
                AppendCardTextRow(lines, actions, zones, previewClean, Ink.Quiet, contentBudget, openAction);
        }

        // Action chips inside card (wrapped cleanly across compact rows)
        var cardChips = new List<(string Label, string Action, Ink Ink)>(9);
        if (isCurrent)
        {
            cardChips.Add(("↗新标签", SessionsActionPrefix + "open-wt:" + entry.Id, Ink.Header));
            cardChips.Add(("⊞克隆标签", SessionsActionPrefix + "open-tab:" + entry.Id, Ink.Info));
            cardChips.Add(("✎改名", SessionsActionPrefix + "rename:" + entry.Id, Ink.Plain));
            cardChips.Add(("⑂分叉", SessionsActionPrefix + "fork:" + entry.Id, Ink.Plain));
            cardChips.Add(("⇩导出", SessionsActionPrefix + "export:" + entry.Id, Ink.Plain));
            if (_active is IFuiSessionTitleSession)
                cardChips.Add(("✦AI改名", SessionsActionPrefix + "rename-ai:" + entry.Id, Ink.Info));
            cardChips.Add(("⎘命令", SessionsActionPrefix + "copy-cmd:" + entry.Id, Ink.Plain));
            cardChips.Add(("⎘ID", SessionsActionPrefix + "copy-id:" + entry.Id, Ink.Quiet));
        }
        else
        {
            cardChips.Add(("↗新标签", SessionsActionPrefix + "open-wt:" + entry.Id, Ink.Header));
            cardChips.Add(("⊞内标签", SessionsActionPrefix + "open-tab:" + entry.Id, Ink.Info));
            cardChips.Add(("⇄切换", SessionsActionPrefix + "switch:" + entry.Id, Ink.Info));
            cardChips.Add(("✎改名", SessionsActionPrefix + "rename:" + entry.Id, Ink.Plain));
            cardChips.Add(("⑂分叉", SessionsActionPrefix + "fork:" + entry.Id, Ink.Plain));
            cardChips.Add(("⎘命令", SessionsActionPrefix + "copy-cmd:" + entry.Id, Ink.Plain));
            cardChips.Add(("⎘ID", SessionsActionPrefix + "copy-id:" + entry.Id, Ink.Quiet));
            cardChips.Add(("×删除", SessionsActionPrefix + "delete:" + entry.Id, Ink.Error));
        }

        AppendSessionChipRows(lines, actions, zones, cardChips, cardW, leftBorder: "│ ", rightBorder: " │", fallbackAction: keepAction);

        // Bottom border (click collapses card)
        lines.Add(new($"╰{rule}╯", Ink.BorderActive));
        actions.Add(SessionsActionPrefix + "deselect");
        zones.Add(null);
    }

    private static void AppendCardTextRow(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        string text,
        Ink ink,
        int contentBudget,
        string? action)
    {
        var clipped = TerminalText.Clip(text, contentBudget);
        var pad = Math.Max(0, contentBudget - TerminalText.Width(clipped));
        var spans = StyledSpanList.From(pad > 0
            ? [new("│ ", Ink.BorderActive), new(clipped, ink), new(new string(' ', pad), Ink.Plain), new(" │", Ink.BorderActive)]
            : [new("│ ", Ink.BorderActive), new(clipped, ink), new(" │", Ink.BorderActive)]);
        lines.Add(new(spans.Text, ink, Spans: spans));
        actions.Add(action);
        zones.Add(null);
    }

    private static void AppendSessionChipRows(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        IReadOnlyList<(string Label, string Action, Ink Ink)> chips,
        int width,
        string? leftBorder,
        string? rightBorder,
        string? fallbackAction)
    {
        var leftW = leftBorder is null ? 0 : TerminalText.Width(leftBorder);
        var rightW = rightBorder is null ? 0 : TerminalText.Width(rightBorder);
        var contentBudget = Math.Max(4, width - leftW - rightW);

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
            actions.Add(fallbackAction);
            zones.Add(rowZones.ToArray());
        }

        BeginRow();
        var usedInContent = 0;
        for (var i = 0; i < chips.Count; i++)
        {
            var chip = chips[i];
            var token = "[" + chip.Label + "]";
            var tokenW = TerminalText.Width(token);
            if (tokenW > contentBudget)
            {
                token = TerminalText.Clip(token, contentBudget);
                tokenW = TerminalText.Width(token);
                if (tokenW == 0) continue;
            }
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
            var start = col;
            rowSpans.Add(new(token, chip.Ink));
            col += tokenW;
            usedInContent += tokenW;
            rowZones.Add(new MouseZone(start, col, chip.Action));
        }
        FlushRow();
    }

    private static string FormatSessionRelativeTime(DateTimeOffset timestamp)
    {
        if (timestamp == default) return "";
        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes}m";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours}h";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays}d";
        return timestamp.ToLocalTime().ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private bool HandleSessionsSidebarKey(ConsoleKeyInfo key, FuiSidePanelSide side)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var activeTabId = isLeft ? _sidePanelId : _rightPanelId;
        if (!string.Equals(activeTabId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) ||
            !IsSessionsSidebarEnabled())
            return false;

        ref var panelScroll = ref (isLeft ? ref _sidePanelScroll : ref _rightPanelScroll);

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                if (_selectedSidebarSessionId is not null)
                {
                    _selectedSidebarSessionId = null;
                    _status = "已收起会话操作卡";
                    Dirty = true;
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(_sidebarSessionsFilter))
                {
                    _sidebarSessionsFilter = "";
                    panelScroll = 0;
                    _status = "已清除会话筛选";
                    Dirty = true;
                    return true;
                }
                return false;

            case ConsoleKey.UpArrow:
            case ConsoleKey.DownArrow:
                if (_renderedSidebarSessionOrder.Count == 0) return false;
                var currentIdx = _selectedSidebarSessionId is null
                    ? -1
                    : _renderedSidebarSessionOrder.IndexOf(_selectedSidebarSessionId);
                var nextIdx = key.Key == ConsoleKey.DownArrow
                    ? (currentIdx < 0 ? 0 : Math.Min(_renderedSidebarSessionOrder.Count - 1, currentIdx + 1))
                    : (currentIdx <= 0 ? 0 : currentIdx - 1);
                var nextId = _renderedSidebarSessionOrder[nextIdx];
                _selectedSidebarSessionId = nextId;
                var targetTop = _sessionsSidebarHeaderRows + nextIdx;
                var targetBottom = targetTop + 7;
                var bodyRows = Math.Max(4, (_lastFrame?.Rows.Length ?? 24) - 4);
                if (targetTop < panelScroll) panelScroll = targetTop;
                else if (targetBottom >= panelScroll + bodyRows) panelScroll = Math.Max(0, targetBottom - bodyRows + 1);
                if (FindSidebarSessionEntry(nextId) is { } moved)
                    _status = $"已展开「{SessionDisplayTitle(moved)}」";
                Dirty = true;
                return true;

            case ConsoleKey.Enter:
                if (_selectedSidebarSessionId is null)
                {
                    if (_renderedSidebarSessionOrder.Count == 0) return false;
                    _selectedSidebarSessionId = _renderedSidebarSessionOrder[0];
                    if (FindSidebarSessionEntry(_selectedSidebarSessionId) is { } first)
                        _status = $"已展开「{SessionDisplayTitle(first)}」· 再按 Enter 打开";
                    Dirty = true;
                    return true;
                }
                if (FindSidebarSessionEntry(_selectedSidebarSessionId) is { } activeEntry)
                {
                    OpenSidebarSession(activeEntry, modeOverride: null);
                    return true;
                }
                return true;

            case ConsoleKey.F2:
                if (ResolveSelectedOrCurrentSidebarSession() is { } renameEntry)
                    OpenSessionRenameDialog(renameEntry);
                return true;

            case ConsoleKey.Delete:
                if (_selectedSidebarSessionId is not null &&
                    FindSidebarSessionEntry(_selectedSidebarSessionId) is { } delEntry &&
                    !IsSidebarSessionCurrent(delEntry))
                {
                    OpenSessionDeleteConfirmDialog(delEntry);
                }
                else
                {
                    _status = "仅可删除非当前的历史会话";
                    Dirty = true;
                }
                return true;
        }

        switch (key.KeyChar)
        {
            case 'n' or 'N':
                HandleSessionsSidebarAction(SessionsActionPrefix + "new");
                return true;
            case '/':
                OpenSessionFilterDialog();
                return true;
            case 'f' or 'F':
                if (ResolveSelectedOrCurrentSidebarSession() is { } forkEntry)
                    HandleSessionsSidebarAction(SessionsActionPrefix + "fork:" + forkEntry.Id);
                return true;
            case 'e' or 'E':
                if (ResolveSelectedOrCurrentSidebarSession() is { } editEntry)
                    OpenSessionRenameDialog(editEntry);
                return true;
            case 'c' or 'C':
                if (ResolveSelectedOrCurrentSidebarSession() is { } copyEntry)
                    CopySidebarSessionReference(copyEntry, copyCommand: true);
                return true;
            case 'o' or 'O':
                if (ResolveSelectedOrCurrentSidebarSession() is { } openEntry)
                    OpenSidebarSession(openEntry, modeOverride: "terminal-tab");
                return true;
            case 'r' or 'R':
                HandleSessionsSidebarAction(SessionsActionPrefix + "refresh");
                return true;
        }

        return false;
    }

    private SessionListEntry? ResolveSelectedOrCurrentSidebarSession()
    {
        if (_selectedSidebarSessionId is not null && FindSidebarSessionEntry(_selectedSidebarSessionId) is { } sel)
            return sel;
        if (FindSidebarSessionEntry(_active.Id) is { } cur)
            return cur;
        return new SessionListEntry(_active.Id, CurrentSessionTitle ?? "", _active.Project, DateTimeOffset.UtcNow, true, true);
    }

    private bool HandleSessionsSidebarAction(string action)
    {
        if (!action.StartsWith(SessionsActionPrefix, StringComparison.Ordinal))
            return false;

        var rest = action[SessionsActionPrefix.Length..];
        if (rest == "keep") return true;
        if (rest == "clear-error")
        {
            _sessionsSidebarError = null;
            Dirty = true;
            return true;
        }
        if (rest == "deselect")
        {
            _selectedSidebarSessionId = null;
            _status = "已收起会话操作卡";
            Dirty = true;
            return true;
        }
        if (rest == "refresh")
        {
            _sessionsSidebarError = null;
            _lastSessionsSidebarSnapshot = null;
            _status = "已刷新会话列表";
            Dirty = true;
            return true;
        }
        if (rest == "filter")
        {
            OpenSessionFilterDialog();
            return true;
        }
        if (rest == "clear-filter")
        {
            _sidebarSessionsFilter = "";
            _sessionsSidebarError = null;
            ResetSessionsSidebarScroll();
            _status = "已清除会话筛选";
            Dirty = true;
            return true;
        }
        if (rest == "new")
        {
            _sessionsSidebarError = null;
            if (FuiCommands.Get("new") is not { } newCmd) return true;
            if (!_busy && _send is null && _stop is null && _job is null && _approvals.Count == 0 && CanRun(newCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(newCmd, "");
                return true;
            }
            if (_busy && _active is IFuiTabSession && _job is null)
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                StartOpenTab(null);
                _status = "当前会话运行中，已在新内标签创建会话";
                return true;
            }
            if (CanRun(newCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(newCmd, "");
            }
            return true;
        }

        if (rest.StartsWith("select:", StringComparison.Ordinal))
        {
            var id = rest["select:".Length..];
            _selectedSidebarSessionId = id;
            _sessionsSidebarError = null;
            if (FindSidebarSessionEntry(id) is { } selected)
            {
                var hint = IsSidebarSessionCurrent(selected) ? "再点标题收起" : "再点标题打开";
                _status = $"已展开「{SessionDisplayTitle(selected)}」· {hint}，或选择卡片内操作";
            }
            Dirty = true;
            return true;
        }

        if (TrySplitSessionAction(rest, "open:", out var openId))
        {
            if (FindSidebarSessionEntry(openId) is { } entry)
                OpenSidebarSession(entry, modeOverride: null);
            return true;
        }
        if (TrySplitSessionAction(rest, "open-wt:", out var openWtId))
        {
            if (FindSidebarSessionEntry(openWtId) is { } entry)
                OpenSidebarSession(entry, modeOverride: "terminal-tab");
            return true;
        }
        if (TrySplitSessionAction(rest, "open-tab:", out var openTabId))
        {
            if (FindSidebarSessionEntry(openTabId) is { } entry)
                OpenSidebarSession(entry, modeOverride: "internal-tab");
            return true;
        }
        if (TrySplitSessionAction(rest, "switch:", out var switchId))
        {
            if (FindSidebarSessionEntry(switchId) is { } entry)
                OpenSidebarSession(entry, modeOverride: "switch");
            return true;
        }
        if (TrySplitSessionAction(rest, "rename:", out var renameId))
        {
            if (FindSidebarSessionEntry(renameId) is { } entry)
                OpenSessionRenameDialog(entry);
            return true;
        }
        if (TrySplitSessionAction(rest, "rename-ai:", out _))
        {
            _sessionsSidebarError = null;
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            TriggerManualAiRename();
            return true;
        }
        if (TrySplitSessionAction(rest, "fork:", out var forkId))
        {
            if (FindSidebarSessionEntry(forkId) is { } entry)
                StartSidebarSessionFork(entry);
            return true;
        }
        if (TrySplitSessionAction(rest, "export:", out _))
        {
            _sessionsSidebarError = null;
            if (FuiCommands.Get("export") is { } exportCmd && CanRun(exportCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(exportCmd, "");
            }
            return true;
        }
        if (TrySplitSessionAction(rest, "copy-cmd:", out var copyCmdId))
        {
            if (FindSidebarSessionEntry(copyCmdId) is { } entry)
                CopySidebarSessionReference(entry, copyCommand: true);
            return true;
        }
        if (TrySplitSessionAction(rest, "copy-id:", out var copyId))
        {
            if (FindSidebarSessionEntry(copyId) is { } entry)
                CopySidebarSessionReference(entry, copyCommand: false);
            return true;
        }
        if (TrySplitSessionAction(rest, "delete:", out var deleteId))
        {
            if (FindSidebarSessionEntry(deleteId) is { } entry)
            {
                if (IsSidebarSessionCurrent(entry))
                {
                    _sessionsSidebarError = "不能删除当前正在打开的会话。";
                    Dirty = true;
                }
                else
                {
                    OpenSessionDeleteConfirmDialog(entry);
                }
            }
            return true;
        }

        return false;
    }

    private static bool TrySplitSessionAction(string rest, string prefix, out string id)
    {
        if (rest.StartsWith(prefix, StringComparison.Ordinal))
        {
            id = rest[prefix.Length..];
            return id.Length > 0;
        }
        id = "";
        return false;
    }

    private void ResetSessionsSidebarScroll()
    {
        if (string.Equals(_sidePanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase))
            _sidePanelScroll = 0;
        if (string.Equals(_rightPanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase))
            _rightPanelScroll = 0;
    }

    private void OpenSidebarSession(SessionListEntry entry, string? modeOverride)
    {
        _sessionsSidebarError = null;
        var isCurrent = IsSidebarSessionCurrent(entry);
        var title = SessionDisplayTitle(entry);

        if (modeOverride == "terminal-tab")
        {
            var workDir = !string.IsNullOrWhiteSpace(entry.ProjectPath) ? entry.ProjectPath : _active.Project;
            var launched = FuiTerminalSpawner.Launch(new FuiTerminalLaunchRequest(
                workDir, entry.Id, title, _dataRoot, _checkpointsMode));
            if (launched.Launched)
            {
                _status = "已打开 " + (launched.Message ?? title);
                Dirty = true;
                return;
            }
            if (!launched.Supported)
            {
                if (_active is IFuiTabSession)
                {
                    OpenSidebarSessionInInternalTab(entry, isCurrent);
                    _status = "当前终端不支持原生新标签，已改为 FUI 内标签打开";
                }
                else
                {
                    _status = launched.Message ?? "当前终端不支持原生新开标签页";
                }
                Dirty = true;
                return;
            }
            _sessionsSidebarError = launched.Message ?? "新开终端标签页失败";
            Error(_sessionsSidebarError);
            return;
        }

        if (modeOverride == "internal-tab")
        {
            OpenSidebarSessionInInternalTab(entry, isCurrent);
            return;
        }

        // Default / "switch"
        if (isCurrent)
        {
            _selectedSidebarSessionId = null;
            _status = "已收起当前会话操作卡";
            Dirty = true;
            return;
        }

        var existingTab = FindTabIndexBySessionId(entry.Id);
        if (existingTab >= 0)
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            SwitchToTab(existingTab);
            _status = $"已切换到标签页「{title}」";
            Dirty = true;
            return;
        }

        if (FuiCommands.Get("resume") is not { } resumeCmd) return;
        if (!CanRun(resumeCmd, entry.Id))
        {
            if (_busy)
                _sessionsSidebarError = "当前会话运行中，可点 [⊞内标签] 或 [↗新标签] 打开。";
            Dirty = true;
            return;
        }
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        Run(resumeCmd, entry.Id);
    }

    private void OpenSidebarSessionInInternalTab(SessionListEntry entry, bool isCurrent)
    {
        if (isCurrent)
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            StartCloneTab();
            return;
        }
        var existingTab = FindTabIndexBySessionId(entry.Id);
        if (existingTab >= 0)
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            SwitchToTab(existingTab);
            _status = $"已切换到标签页「{SessionDisplayTitle(entry)}」";
            Dirty = true;
            return;
        }
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        StartOpenTab(entry.Id);
    }

    private void OpenSessionFilterDialog()
    {
        var queryField = FuiDialogField.TextInput(
            "query",
            "筛选关键词",
            initialValue: _sidebarSessionsFilter,
            placeholder: "匹配标题、预览或会话 ID（留空显示全部）");
        OpenDialog(new FuiDialog(
            "sess-filter",
            "筛选当前项目会话",
            [queryField],
            [new("apply", "应用", Primary: true), new("clear", "清除"), new("cancel", "取消")],
            footerHint: "Enter 应用 · Tab 切换按钮 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn == "clear")
                {
                    _sidebarSessionsFilter = "";
                    ResetSessionsSidebarScroll();
                    _status = "已清除会话筛选";
                    Dirty = true;
                    return;
                }
                if (btn != "apply") return;
                _sidebarSessionsFilter = TerminalText.SingleLine(dlg.Fields[0].TextValue).Trim();
                ResetSessionsSidebarScroll();
                _status = _sidebarSessionsFilter.Length == 0
                    ? "已清除会话筛选"
                    : $"会话筛选：{_sidebarSessionsFilter}";
                Dirty = true;
            }));
    }

    private void OpenSessionRenameDialog(SessionListEntry entry)
    {
        var isCurrent = IsSidebarSessionCurrent(entry);
        var currentTitle = isCurrent && !string.IsNullOrWhiteSpace(CurrentSessionTitle)
            ? CurrentSessionTitle!
            : entry.Title ?? "";
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        var titleField = FuiDialogField.TextInput(
            "title",
            "会话名称",
            initialValue: TerminalText.SingleLine(currentTitle).Trim(),
            placeholder: "输入新的会话名称…");
        OpenDialog(new FuiDialog(
            "sess-rename",
            isCurrent ? "重命名当前会话" : "重命名会话",
            [titleField],
            [new("save", "保存", Primary: true), new("cancel", "取消")],
            subtitle: shortId.Length > 0 ? $"#{shortId}" : null,
            footerHint: "Enter 保存 · Esc 取消",
            onBeforeSubmit: (btn, dlg) =>
            {
                if (btn != "save") return true;
                var candidate = TerminalText.SingleLine(dlg.Fields[0].TextValue).Trim();
                if (candidate.Length == 0)
                {
                    _status = "会话名称不能为空";
                    Error("会话名称不能为空。");
                    return false;
                }
                return true;
            },
            onSubmit: (btn, dlg) =>
            {
                if (btn != "save") return;
                var trimmed = TerminalText.SingleLine(dlg.Fields[0].TextValue).Trim();
                if (trimmed.Length == 0) return;
                CommitSidebarSessionRename(entry, trimmed);
            }));
    }

    private void CommitSidebarSessionRename(SessionListEntry entry, string newTitle)
    {
        _sessionsSidebarError = null;
        if (IsSidebarSessionCurrent(entry))
        {
            if (FuiCommands.Get("rename") is { } cmd && CanRun(cmd, newTitle))
                Run(cmd, newTitle);
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var host = (_active as IFuiExtensionSession)?.HostClient;
        var hostService = TryGetSessionHostService();
        if (host is null && hostService is null)
        {
            _sessionsSidebarError = "当前会话不支持重命名其他历史会话。";
            Error(_sessionsSidebarError);
            return;
        }
        var targetId = entry.Id;
        Begin("sess-rename", async ct =>
        {
            if (host is not null)
                await FuiHostCalls.Run(() => host.RenameSessionAsync(targetId, newTitle, userSet: true, ct)).ConfigureAwait(false);
            else
                await hostService!.RenameSessionAsync(targetId, newTitle, ct).ConfigureAwait(false);
            return new Result(Action: new FuiActionResult($"已将会话重命名为「{newTitle}」。"));
        });
    }

    private void OpenSessionDeleteConfirmDialog(SessionListEntry entry)
    {
        var title = SessionDisplayTitle(entry);
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        var tag = shortId.Length > 0 ? $" (#{shortId})" : "";
        OpenDialog(new FuiDialog(
            "sess-delete-confirm",
            "确认删除会话",
            [FuiDialogField.Note("warn", $"确定要永久删除会话「{title}」{tag} 吗？\n\n此操作会移除该会话的元数据与本地记录，且无法撤销。")],
            [new("cancel", "取消", Primary: true), new("delete", "永久删除", Destructive: true)],
            footerHint: "Tab / ←→ 切换按钮 · Enter 确认 · Esc 取消",
            onSubmit: (btn, _) =>
            {
                if (btn == "delete")
                    CommitSidebarSessionDelete(entry);
            }));
    }

    private void CommitSidebarSessionDelete(SessionListEntry entry)
    {
        if (IsSidebarSessionCurrent(entry))
        {
            _sessionsSidebarError = "不能删除当前正在打开的会话。";
            Error(_sessionsSidebarError);
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var hostService = TryGetSessionHostService();
        var extSession = _active as IFuiExtensionSession;
        if (hostService is null && extSession is null)
        {
            _sessionsSidebarError = "当前会话不支持删除历史会话。";
            Error(_sessionsSidebarError);
            return;
        }
        _sessionsSidebarError = null;
        _pendingDeletedSidebarSessionId = entry.Id;
        var targetId = entry.Id;
        var title = SessionDisplayTitle(entry);
        Begin("sess-delete", async ct =>
        {
            if (hostService is not null)
                await hostService.DeleteSessionAsync(targetId, ct).ConfigureAwait(false);
            else
                extSession!.DeleteOwnProjectSession(targetId);
            return new Result(Action: new FuiActionResult($"已删除会话「{title}」。"));
        });
    }

    private void StartSidebarSessionFork(SessionListEntry entry)
    {
        _sessionsSidebarError = null;
        if (IsSidebarSessionCurrent(entry))
        {
            if (FuiCommands.Get("fork") is { } forkCmd && CanRun(forkCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(forkCmd, "");
            }
            return;
        }
        if (_active is not IFuiExtensionSession { HostClient: { } host })
        {
            _sessionsSidebarError = "当前会话不支持分叉其他历史会话。";
            Error(_sessionsSidebarError);
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var sourceId = entry.Id;
        var title = SessionDisplayTitle(entry);
        Begin("sess-fork", async ct =>
        {
            var points = await FuiHostCalls.Run(() => host.ForkPointsAsync(sourceId, ct)).ConfigureAwait(false);
            if (points.Count == 0)
                return new Result(Action: new FuiActionResult($"会话「{title}」暂无可分叉的消息节点。"));
            var choices = points
                .Select(p => new FuiChoice($"{sourceId}|{p.EntryId}", p.Text, p.EntryId))
                .ToArray();
            return new Result(
                Choices: choices,
                Title: $"选择分叉点 · {TerminalText.Clip(title, 24)}",
                Footer: "↑↓ 选择分叉起点 · Enter 创建分叉并打开 · Esc 取消");
        }, cancellable: true);
    }

    private void ApplySessionsSidebarForkChoice(string value)
    {
        var sep = value.IndexOf('|');
        if (sep <= 0 || sep + 1 >= value.Length) return;
        var sourceSessionId = value[..sep];
        var entryId = value[(sep + 1)..];
        if (_active is not IFuiExtensionSession { HostClient: { } host })
        {
            Error("当前会话不支持分叉其他历史会话。");
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var label = FindSidebarSessionEntry(sourceSessionId) is { } target
            ? SessionDisplayTitle(target)
            : TerminalLayout.SessionLabel(sourceSessionId);
        var workbench = _active as IFuiWorkbenchSession;
        var tabSession = _active as IFuiTabSession;
        var canSwitch = workbench is not null && !_busy && _send is null && _stop is null && _approvals.Count == 0;
        var tabId = tabSession is not null ? NextControllerTabId() : null;
        _sessionsSidebarError = null;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        Begin("sess-fork-exec", async ct =>
        {
            var forked = await FuiHostCalls.Run(() => host.ForkSessionAsync(sourceSessionId, entryId, ct)).ConfigureAwait(false);
            var newId = forked.Session.Id;
            if (!canSwitch && tabSession is not null)
            {
                var opened = await tabSession.OpenTabAsync(tabId!, newId, ct).ConfigureAwait(false);
                return new Result(NewTab: opened, NewTabId: tabId);
            }
            if (canSwitch && workbench is not null)
            {
                var resumed = await workbench.ExecuteAsync("resume", newId, ct).ConfigureAwait(false);
                return new Result(Action: resumed with { Notice = $"已从「{label}」分叉并打开新会话。" });
            }
            if (tabSession is not null)
            {
                var opened = await tabSession.OpenTabAsync(tabId!, newId, ct).ConfigureAwait(false);
                return new Result(NewTab: opened, NewTabId: tabId);
            }
            return new Result(Action: new FuiActionResult($"已从「{label}」创建分叉会话 #{TerminalLayout.SessionLabel(newId)}，可用 /resume 打开。"));
        });
    }

    private void CopySidebarSessionReference(SessionListEntry entry, bool copyCommand)
    {
        if (string.IsNullOrWhiteSpace(entry.Id)) return;
        var appData = FuiTerminalSpawner.ShouldPassAppData(_dataRoot) ? _dataRoot : null;
        var workDir = !string.IsNullOrWhiteSpace(entry.ProjectPath) ? entry.ProjectPath : _active.Project;
        var title = string.IsNullOrWhiteSpace(entry.Title) ? null : entry.Title;
        var text = copyCommand
            ? (TuiOptions.FormatResumeCommand(entry.Id, title, workDir, appData) ?? entry.Id)
            : entry.Id;
        var result = _clipboard.CopyText(text);
        _osc52Copy?.Invoke(text);
        var label = copyCommand ? "恢复命令" : "会话 ID";
        var msg = result.Success || _osc52Copy is not null
            ? $"已复制{label}：{TerminalText.Clip(text, 48)}"
            : $"复制{label}失败：" + (result.Error ?? "未知原因");
        _status = msg;
        if (_labmen is not null) _labmen = _labmen with { Message = msg };
        Dirty = true;
    }

    private void OnSessionsSidebarJobCompleted(string jobId)
    {
        _sessionsSidebarError = null;
        _lastSessionsSidebarSnapshot = null;
        if (jobId == "sess-delete")
        {
            if (_pendingDeletedSidebarSessionId is not null &&
                string.Equals(_selectedSidebarSessionId, _pendingDeletedSidebarSessionId, StringComparison.Ordinal))
            {
                _selectedSidebarSessionId = null;
            }
            _pendingDeletedSidebarSessionId = null;
        }
        else if (jobId == "sess-fork-exec")
        {
            _selectedSidebarSessionId = null;
        }
    }

    private void OnSessionsSidebarJobFailed(string jobId, string message)
    {
        _sessionsSidebarError = message;
        if (jobId == "sess-delete")
            _pendingDeletedSidebarSessionId = null;
    }
}
