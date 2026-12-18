using System.Collections.Concurrent;
using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string ExtensionPanelActionPrefix = "ext-panel-action:";
    private readonly SidebarPanelRegistry _fallbackSidebarRegistry = new();
    private readonly ConcurrentDictionary<string, HostExtensionPanelSnapshot> _hostPanelSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _hostPanelFetches = new(StringComparer.OrdinalIgnoreCase);

    internal ISidebarPanelRegistry SidebarRegistry =>
        (_active as IFuiExtensionSession)?.Extensions.SidebarPanels ?? _fallbackSidebarRegistry;

    private int _unseenLines;
    // Left panel state (backwards-compatible with SidePanel* properties)
    private bool _sidePanelOpen;
    private bool _sidePanelFocused;
    private bool _sidePanelZoomed;
    private string _sidePanelId = FuiSidePanelCatalog.DefaultId;
    private double _sidePanelRatio = FuiSidePanelCatalog.DefaultRatio;
    private bool _sidePanelTimeline = true;
    private int _sidePanelScroll;
    private bool _sidePanelTimelinePreview;
    private int _sidePanelPreviewTurn = -1;
    private int _sidePanelPreviewScroll;
    private int _sidePanelTimelinePage = -1;

    // Right panel state (panel r — dual sidebar support matching FuFuCode Desktop)
    private bool _rightPanelOpen;
    private bool _rightPanelFocused;
    private bool _rightPanelZoomed;
    private string _rightPanelId = FuiSidePanelCatalog.DefaultId;
    private double _rightPanelRatio = FuiSidePanelCatalog.DefaultRightRatio;
    private bool _rightPanelTimeline = true;

    private void InitNavigationSettings(FuiSettings settings)
    {
        _sidePanelOpen = settings.SidePanelOpen;
        _sidePanelId = FuiSidePanelCatalog.NormalizeStoredId(settings.SidePanelId);
        _sidePanelRatio = settings.SidePanelRatio;
        _sidePanelTimeline = settings.SidePanelTimeline;
        _rightPanelOpen = settings.RightPanelOpen;
        _rightPanelId = FuiSidePanelCatalog.NormalizeStoredId(settings.RightPanelId);
        _rightPanelRatio = settings.RightPanelRatio;
        _rightPanelTimeline = settings.RightPanelTimeline;
    }

    private void NormalizeActiveSidebarIds()
    {
        _sidePanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _sidePanelId);
        _rightPanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _rightPanelId);
    }
    private int _rightPanelScroll;
    private bool _rightPanelTimelinePreview;
    private int _rightPanelPreviewTurn = -1;
    private int _rightPanelPreviewScroll;
    private int _rightPanelTimelinePage = -1;
    private string? _cachedWorkspaceKey;
    private FuiWorkspaceStatus _cachedWorkspace = new("未知", "未知", false);
    private string? _cachedShellLabel;
    private string? _cachedBuildLabel;

    private void InvalidateWorkspaceStatusCache()
    {
        _cachedWorkspaceKey = null;
        _cachedShellLabel = null;
        _cachedBuildLabel = null;
    }

    private string CurrentShellLabel() => _cachedShellLabel ??= FuiDoctor.ShortShellLabel();

    private string CurrentBuildLabel() => _cachedBuildLabel ??= FuiDoctor.ShortBuildLabel();

    private string LatestBuildLabel()
    {
        if (_versionSnapshot is null && _active is IFuiDoctorSession)
            RefreshLatestVersion(force: false);
        var snap = _versionSnapshot ?? FuiVersionChecker.GetQuickSnapshot(RunningFuiBuild);
        if (!string.IsNullOrWhiteSpace(snap.PendingLocalVersion))
            return $"v{snap.PendingLocalVersion} 本机待切入";
        if (!string.IsNullOrWhiteSpace(snap.LatestRemoteVersion))
        {
            var latest = snap.LatestRemoteVersion.TrimStart('v', 'V');
            return snap.UpdateAvailable == true
                ? $"v{latest} 可更新"
                : $"v{latest} (已是最新)";
        }
        return _versionCheckTask is { IsCompleted: false } ? "检查中…" : "点击检查 (GitHub)";
    }

    private long? CurrentContextTokens() =>
        (_active as IFuiStatusProvider)?.ContextTokens ?? _sidebarContextInfo?.Round?.PromptTokens;

    private long? CurrentContextWindow() =>
        (_active as IFuiStatusProvider)?.ContextWindow ?? _sidebarContextInfo?.ContextWindow ?? _sidebarContextInfo?.Round?.Request?.CapacityTokens;

    private double CurrentCompactionThreshold() =>
        (_active as IFuiStatusProvider)?.CompactionThreshold ?? _sidebarContextInfo?.CompactionThreshold ?? 0.85;

    private FuiWorkspaceStatus CurrentWorkspaceStatus()
    {
        var dataRoot = _dataRoot ?? _terminalState?.DataRoot;
        var project = _active.Project;
        var key = $"{dataRoot}\0{project}";
        if (!string.Equals(_cachedWorkspaceKey, key, StringComparison.Ordinal))
        {
            _cachedWorkspace = FuiDoctor.ResolveWorkspace(dataRoot, project);
            _cachedWorkspaceKey = key;
        }
        return _cachedWorkspace;
    }

    // Divider drag state: 0 = none, 1 = left divider, 2 = right divider
    private int _draggingDivider;

    private int _lastTerminalWidth;
    private int _lastSidebarWidth;
    private int _lastSidebarMaxScroll;
    private int _lastRightSidebarWidth;
    private int _lastRightSidebarMaxScroll;
    private TerminalFrame? _lastFrame;
    private Task<ChangeRangeReport>? _sidebarChangesTask;
    private ChangeRangeReport? _sidebarChangesReport;
    private string? _sidebarChangesProject;
    private Task<FuiSessionInfo?>? _sidebarContextTask;
    private FuiSessionInfo? _sidebarContextInfo;
    private string? _sidebarContextSessionId;
    private bool _sidebarContextDirty = true;
    private Task<FuiVersionSnapshot?>? _versionCheckTask;
    private FuiVersionSnapshot? _versionSnapshot;

    private string? CurrentSessionTitle =>
        (_active as IFuiSessionTitleSession)?.SessionTitle ?? (_active as IFuiStatusProvider)?.SessionTitle;

    internal bool SidePanelOpen => _sidePanelOpen;
    internal bool SidePanelFocused => _sidePanelFocused;
    internal string SidePanelId => _sidePanelId;
    internal bool SidePanelTimeline => _sidePanelTimeline;
    internal bool SidePanelTimelinePreview => _sidePanelTimelinePreview;
    internal int SidePanelPreviewTurn => _sidePanelPreviewTurn;
    internal int SidePanelTimelinePage => _sidePanelTimelinePage;
    internal bool RightPanelOpen => _rightPanelOpen;
    internal bool RightPanelFocused => _rightPanelFocused;
    internal string RightPanelId => _rightPanelId;
    internal bool RightPanelTimeline => _rightPanelTimeline;
    internal bool RightPanelTimelinePreview => _rightPanelTimelinePreview;
    internal int RightPanelPreviewTurn => _rightPanelPreviewTurn;
    internal int RightPanelTimelinePage => _rightPanelTimelinePage;
    internal double SidePanelRatio => _sidePanelRatio;
    internal double RightPanelRatio => _rightPanelRatio;

    internal void UpdateLayoutMetrics(int terminalWidth, int sidebarWidth, int sidebarMaxScroll,
        int rightSidebarWidth = 0, int rightSidebarMaxScroll = 0, TerminalFrame? lastFrame = null)
    {
        _lastTerminalWidth = terminalWidth;
        _lastSidebarWidth = sidebarWidth;
        _lastSidebarMaxScroll = sidebarMaxScroll;
        _lastRightSidebarWidth = rightSidebarWidth;
        _lastRightSidebarMaxScroll = rightSidebarMaxScroll;
        if (lastFrame is not null)
        {
            _lastFrame = lastFrame;
            if (_pickerDetailAutoReveal && lastFrame.Mouse is { } mouseRegions)
            {
                _pickerDetailScroll = mouseRegions.PickerDetailScroll;
                _pickerDetailAutoReveal = false;
            }
        }
        if (_sidePanelTimelinePreview)
        {
            if (_sidePanelPreviewScroll > sidebarMaxScroll) _sidePanelPreviewScroll = Math.Max(0, sidebarMaxScroll);
        }
        else if (_sidePanelScroll > sidebarMaxScroll) _sidePanelScroll = Math.Max(0, sidebarMaxScroll);
        if (_rightPanelTimelinePreview)
        {
            if (_rightPanelPreviewScroll > rightSidebarMaxScroll) _rightPanelPreviewScroll = Math.Max(0, rightSidebarMaxScroll);
        }
        else if (_rightPanelScroll > rightSidebarMaxScroll) _rightPanelScroll = Math.Max(0, rightSidebarMaxScroll);
        if (sidebarWidth == 0 && _sidePanelFocused) _sidePanelFocused = false;
        if (rightSidebarWidth == 0 && _rightPanelFocused) _rightPanelFocused = false;
    }

    private void NoteTranscriptAppended(string kind)
    {
        if (ShouldPreserveTranscriptViewport && kind is not "info")
            _unseenLines++;
    }

    private void JumpToLatest()
    {
        _scroll = 0;
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        MarkUserScrollChanged();
        Dirty = true;
    }

    private int _helpScroll;

    private void OpenHelpModal()
    {
        _helpScroll = 0;
        OpenPicker("help", FuiHelpOverlay.ModalTitle, [],
            options: new(PreserveOrder: true, Kind: FuiOverlayKind.Help,
                Footer: "输入 / 查看全部斜杠命令与详尽说明 · Esc / ? 关闭 · 任意打字退出"));
    }

    private bool HandleHelpModalKey(ConsoleKeyInfo key, int pageSize)
    {
        if (_picker is null || _pickerAction != "help") return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.F1 || key.Key == ConsoleKey.Enter ||
            (ctrl && key.Key == ConsoleKey.C) ||
            (!ctrl && !alt && key.KeyChar is '?' or '？'))
        {
            ClosePicker();
            return true;
        }
        var maxScroll = Math.Max(0, _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 40);
        if (key.Key == ConsoleKey.UpArrow)
        {
            _helpScroll = Math.Max(0, _helpScroll - 1);
            return true;
        }
        if (key.Key == ConsoleKey.DownArrow)
        {
            _helpScroll = Math.Min(maxScroll, _helpScroll + 1);
            return true;
        }
        if (key.Key == ConsoleKey.PageUp)
        {
            _helpScroll = Math.Max(0, _helpScroll - Math.Max(1, pageSize));
            return true;
        }
        if (key.Key == ConsoleKey.PageDown)
        {
            _helpScroll = Math.Min(maxScroll, _helpScroll + Math.Max(1, pageSize));
            return true;
        }
        if (key.Key == ConsoleKey.Home)
        {
            _helpScroll = 0;
            return true;
        }
        if (key.Key == ConsoleKey.End)
        {
            _helpScroll = maxScroll;
            return true;
        }
        // Any printable character (including '/') closes Help and flows straight into the composer.
        if (!ctrl && !alt && !char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            ClosePicker();
            return false;
        }
        return true;
    }

    private void HandleCtrlL()
    {
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < FuiSidePanelCatalog.MinTotalColumns)
        {
            _status = $"窗口宽度不足（需 ≥ {FuiSidePanelCatalog.MinTotalColumns} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        if (!_sidePanelOpen)
        {
            _sidePanelOpen = true;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            _sidePanelScroll = 0;
            PersistSidePanelSettings();
            EnsureSidebarPanelData();
            _status = $"左侧栏 · {SidebarRegistry.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else if (!_sidePanelFocused)
        {
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            EnsureSidebarPanelData();
            _status = $"左侧栏 · {SidebarRegistry.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else
        {
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            PersistSidePanelSettings();
            _status = "已关闭左侧栏";
        }
        Dirty = true;
    }

    private void CloseSidePanel(FuiSidePanelSide side)
    {
        ExitTimelinePreview(side);
        if (side == FuiSidePanelSide.Left)
        {
            if (!_sidePanelOpen) return;
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            _status = "已关闭左侧栏";
        }
        else
        {
            if (!_rightPanelOpen) return;
            _rightPanelOpen = false;
            _rightPanelFocused = false;
            _status = "已关闭右侧栏";
        }
        PersistSidePanelSettings();
        Dirty = true;
    }

    private void HandleAltL()
    {
        if (_sidePanelOpen)
        {
            CloseSidePanel(FuiSidePanelSide.Left);
            return;
        }
        var minCols = _rightPanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            _status = $"窗口宽度不足（需 ≥ {minCols} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        _sidePanelOpen = true;
        _sidePanelFocused = true;
        _rightPanelFocused = false;
        _sidePanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"左侧栏 · {SidebarRegistry.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        Dirty = true;
    }

    private void HandleAltR()
    {
        if (_rightPanelOpen)
        {
            CloseSidePanel(FuiSidePanelSide.Right);
            return;
        }
        var minCols = _sidePanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            _status = $"窗口宽度不足（双侧栏需 ≥ {minCols} 列）";
            Dirty = true;
            return;
        }
        _rightPanelOpen = true;
        _rightPanelFocused = true;
        _sidePanelFocused = false;
        _rightPanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"右侧栏 · {SidebarRegistry.Find(_rightPanelId)?.Title ?? _rightPanelId}";
        Dirty = true;
    }

    private void RunPanelCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            var tabs = BuildSidePanelTabs();
            var choices = new List<FuiChoice>();
            foreach (var tab in tabs)
            {
                var badge = tab.Badge is { Length: > 0 } b ? $" ({b})" : "";
                choices.Add(new($"l:{tab.Id}", $"[左栏] {tab.Icon} {tab.Title}{badge}",
                    tab.Id == _sidePanelId && _sidePanelOpen ? "左侧当前打开" : "打开并聚焦左侧栏 (/panel l)"));
            }
            foreach (var tab in tabs)
            {
                var badge = tab.Badge is { Length: > 0 } b ? $" ({b})" : "";
                choices.Add(new($"r:{tab.Id}", $"[右栏] {tab.Icon} {tab.Title}{badge}",
                    tab.Id == _rightPanelId && _rightPanelOpen ? "右侧当前打开" : "打开并聚焦右侧栏 (/panel r)"));
            }
            choices.Add(new("l:timeline", $"[左栏] 会话刻度：{(_sidePanelTimeline ? "已展开" : "已收起")}", "切换左侧栏内会话刻度"));
            choices.Add(new("r:timeline", $"[右栏] 会话刻度：{(_rightPanelTimeline ? "已展开" : "已收起")}", "切换右侧栏内会话刻度"));
            choices.Add(new("tabs", "☰ 管理侧栏可见页签（勾选显示/隐藏）", "按需勾选已启用的侧栏扩展"));
            choices.Add(new("layout", $"{FuiGlyphs.Settings} 界面与双侧栏交互调优（滑条 / 开关 / 实时预览）", "打开 GUI 调优弹窗 (/panel layout)"));
            OpenPicker("panel", "左右侧栏面板 (panel l / r)", choices, options: new(PreserveOrder: true));
            return;
        }

        if (arg.Equals("layout", StringComparison.OrdinalIgnoreCase))
        {
            OpenLayoutStudioDialog();
            return;
        }

        var parts = arg.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var side = FuiSidePanelSide.Left;
        var verbIndex = 0;
        if (parts[0].Equals("l", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("left", StringComparison.OrdinalIgnoreCase))
        {
            side = FuiSidePanelSide.Left;
            verbIndex = 1;
        }
        else if (parts[0].Equals("r", StringComparison.OrdinalIgnoreCase) ||
                 parts[0].Equals("right", StringComparison.OrdinalIgnoreCase))
        {
            side = FuiSidePanelSide.Right;
            verbIndex = 1;
        }

        var lower = verbIndex < parts.Length ? parts[verbIndex].ToLowerInvariant() : "toggle";
        ExecuteSidePanelAction(side, lower);
    }

    private void ApplyPanelPickerChoice(string value)
    {
        if (value == "layout")
            OpenLayoutStudioDialog();
        else if (value == "tabs")
            OpenSidePanelTabs();
        else if (value.StartsWith("r:", StringComparison.Ordinal))
            ExecuteSidePanelAction(FuiSidePanelSide.Right, value[2..]);
        else if (value.StartsWith("l:", StringComparison.Ordinal))
            ExecuteSidePanelAction(FuiSidePanelSide.Left, value[2..]);
        else
            OpenSidePanel(value, focus: true, FuiSidePanelSide.Left);
    }

    private void ExecuteSidePanelAction(FuiSidePanelSide side, string lower)
    {
        var label = side == FuiSidePanelSide.Left ? "左侧栏" : "右侧栏";
        if (lower == "toggle")
        {
            if (side == FuiSidePanelSide.Left)
            {
                if (_sidePanelOpen)
                {
                    _sidePanelOpen = false;
                    _sidePanelFocused = false;
                    PersistSidePanelSettings();
                    _status = "已关闭左侧栏";
                }
                else OpenSidePanel(_sidePanelId, focus: true, FuiSidePanelSide.Left);
            }
            else
            {
                if (_rightPanelOpen)
                {
                    _rightPanelOpen = false;
                    _rightPanelFocused = false;
                    PersistSidePanelSettings();
                    _status = "已关闭右侧栏";
                }
                else OpenSidePanel(_rightPanelId, focus: true, FuiSidePanelSide.Right);
            }
            Dirty = true;
            return;
        }
        if (lower == "focus")
        {
            OpenSidePanel(side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId, focus: true, side);
            return;
        }
        if (lower == "zoom")
        {
            if (side == FuiSidePanelSide.Left)
            {
                if (!_sidePanelOpen) OpenSidePanel(_sidePanelId, focus: true, FuiSidePanelSide.Left);
                _sidePanelZoomed = !_sidePanelZoomed;
                _status = _sidePanelZoomed ? "左侧栏已放大" : "左侧栏已恢复默认宽度";
            }
            else
            {
                if (!_rightPanelOpen) OpenSidePanel(_rightPanelId, focus: true, FuiSidePanelSide.Right);
                _rightPanelZoomed = !_rightPanelZoomed;
                _status = _rightPanelZoomed ? "右侧栏已放大" : "右侧栏已恢复默认宽度";
            }
            Dirty = true;
            return;
        }
        if (lower is "timeline" or "ticks" or "刻度")
        {
            TogglePanelTimeline(side);
            return;
        }
        if (SidebarRegistry.Find(lower) is { } target)
        {
            OpenSidePanel(target.Id, focus: true, side);
            return;
        }
        var availableIds = string.Join("、", SidebarRegistry.All.Select(d => d.Id));
        Error($"未知{label}操作：{lower}。可选：{availableIds}、toggle、focus、zoom、timeline。");
    }

    internal void TogglePanelTimeline(FuiSidePanelSide side)
    {
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelTimeline = !_sidePanelTimeline;
            if (!_sidePanelTimeline) ExitTimelinePreview(FuiSidePanelSide.Left);
            _status = _sidePanelTimeline ? "左侧栏：已展开会话刻度" : "左侧栏：已收起会话刻度";
        }
        else
        {
            _rightPanelTimeline = !_rightPanelTimeline;
            if (!_rightPanelTimeline) ExitTimelinePreview(FuiSidePanelSide.Right);
            _status = _rightPanelTimeline ? "右侧栏：已展开会话刻度" : "右侧栏：已收起会话刻度";
        }
        PersistSidePanelSettings();
        Dirty = true;
    }

    private void ExitTimelinePreview(FuiSidePanelSide side)
    {
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelTimelinePreview = false;
            _sidePanelPreviewTurn = -1;
            _sidePanelPreviewScroll = 0;
            _sidePanelTimelinePage = -1;
        }
        else
        {
            _rightPanelTimelinePreview = false;
            _rightPanelPreviewTurn = -1;
            _rightPanelPreviewScroll = 0;
            _rightPanelTimelinePage = -1;
        }
    }

    private void HandleTimelineClick(FuiSidePanelSide side, int turnIndex, int scrollOffset, int maxScroll)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var regions = _lastFrame?.Mouse;
        var currentPage = isLeft ? (regions?.LeftTimelinePage ?? 0) : (regions?.RightTimelinePage ?? 0);
        var targets = isLeft ? regions?.LeftTimelineTicks : regions?.RightTimelineTicks;
        string? snippet = null;
        if (turnIndex >= 0 && targets is not null)
        {
            foreach (var target in targets.Values)
            {
                if (target.TurnIndex == turnIndex)
                {
                    snippet = target.Preview;
                    if (scrollOffset < 0) scrollOffset = target.ScrollOffset;
                    break;
                }
            }
        }
        var shortSnippet = string.IsNullOrWhiteSpace(snippet)
            ? ""
            : "：" + TerminalText.Clip(snippet, 28);

        ref var previewOpen = ref (isLeft ? ref _sidePanelTimelinePreview : ref _rightPanelTimelinePreview);
        ref var previewTurn = ref (isLeft ? ref _sidePanelPreviewTurn : ref _rightPanelPreviewTurn);
        ref var previewScroll = ref (isLeft ? ref _sidePanelPreviewScroll : ref _rightPanelPreviewScroll);
        ref var timelinePage = ref (isLeft ? ref _sidePanelTimelinePage : ref _rightPanelTimelinePage);

        if (!previewOpen)
        {
            previewOpen = true;
            timelinePage = currentPage;
            var offsetInPage = turnIndex >= 0 ? Math.Max(0, turnIndex - currentPage * FuiSidePanelCatalog.MaxTicksPerPage) : 0;
            previewScroll = Math.Max(0, offsetInPage - 2);
            previewTurn = turnIndex;
            _sidePanelFocused = isLeft;
            _rightPanelFocused = !isLeft;
            _status = turnIndex >= 0
                ? $"预览 #{turnIndex + 1}{shortSnippet} · 再次点击跳转"
                : "会话预览 · 点击条目预览，再次点击跳转";
            Dirty = true;
            return;
        }

        if (turnIndex < 0)
        {
            _sidePanelFocused = isLeft;
            _rightPanelFocused = !isLeft;
            Dirty = true;
            return;
        }

        if (turnIndex == previewTurn)
        {
            if (scrollOffset >= 0)
            {
                _scroll = Math.Clamp(scrollOffset, 0, Math.Max(0, maxScroll));
                if (_scroll == 0) _unseenLines = 0;
                MarkUserScrollChanged();
            }
            ExitTimelinePreview(side);
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            _status = $"已跳转至 #{turnIndex + 1}{shortSnippet}";
            Dirty = true;
            return;
        }

        previewTurn = turnIndex;
        _sidePanelFocused = isLeft;
        _rightPanelFocused = !isLeft;
        _status = $"预览 #{turnIndex + 1}{shortSnippet} · 再次点击跳转";
        Dirty = true;
    }

    private void ToggleActivePanelTimelinePreview()
    {
        if (_sidePanelOpen && _sidePanelTimelinePreview)
        {
            ExitTimelinePreview(FuiSidePanelSide.Left);
            _status = "已退出左侧栏会话刻度预览";
            Dirty = true;
            return;
        }
        if (_rightPanelOpen && _rightPanelTimelinePreview)
        {
            ExitTimelinePreview(FuiSidePanelSide.Right);
            _status = "已退出右侧栏会话刻度预览";
            Dirty = true;
            return;
        }
        var targetSide = _rightPanelOpen && (!_sidePanelOpen || _rightPanelFocused)
            ? FuiSidePanelSide.Right
            : FuiSidePanelSide.Left;
        if (targetSide == FuiSidePanelSide.Left && !_sidePanelOpen)
            HandleAltL();
        else if (targetSide == FuiSidePanelSide.Right && !_rightPanelOpen)
            HandleAltR();
        if ((targetSide == FuiSidePanelSide.Left && !_sidePanelOpen) ||
            (targetSide == FuiSidePanelSide.Right && !_rightPanelOpen))
            return;
        if (targetSide == FuiSidePanelSide.Left && !_sidePanelTimeline)
            TogglePanelTimeline(FuiSidePanelSide.Left);
        else if (targetSide == FuiSidePanelSide.Right && !_rightPanelTimeline)
            TogglePanelTimeline(FuiSidePanelSide.Right);
        HandleTimelineClick(targetSide, -1, -1, 0);
    }

    private void ChangeTimelinePage(FuiSidePanelSide side, int delta)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var regions = _lastFrame?.Mouse;
        var currentPage = isLeft ? (regions?.LeftTimelinePage ?? Math.Max(0, _sidePanelTimelinePage))
            : (regions?.RightTimelinePage ?? Math.Max(0, _rightPanelTimelinePage));
        var pageCount = Math.Max(1, isLeft ? (regions?.LeftTimelinePageCount ?? 1) : (regions?.RightTimelinePageCount ?? 1));
        var nextPage = Math.Clamp(currentPage + delta, 0, pageCount - 1);
        if (isLeft)
        {
            _sidePanelTimelinePage = nextPage;
            _sidePanelPreviewScroll = 0;
            _sidePanelPreviewTurn = -1;
            if (_sidePanelTimelinePreview) { _sidePanelFocused = true; _rightPanelFocused = false; }
        }
        else
        {
            _rightPanelTimelinePage = nextPage;
            _rightPanelPreviewScroll = 0;
            _rightPanelPreviewTurn = -1;
            if (_rightPanelTimelinePreview) { _rightPanelFocused = true; _sidePanelFocused = false; }
        }
        _status = $"会话刻度：第 {nextPage + 1}/{pageCount} 页";
        Dirty = true;
    }

    private void OpenSidePanel(string id, bool focus, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var desc = SidebarRegistry.Find(id) ?? SidebarRegistry.Find(FuiSidePanelCatalog.DefaultId) ?? SidebarRegistry.All.FirstOrDefault();
        if (desc is null)
        {
            Error("尚未启用侧栏扩展，请使用 /extensions。");
            return;
        }
        var otherOpen = side == FuiSidePanelSide.Left ? _rightPanelOpen : _sidePanelOpen;
        var minCols = otherOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            if (string.IsNullOrWhiteSpace(desc.FullscreenCommand) || !TriggerUiAction(desc.FullscreenCommand))
                Error($"窗口宽度不足（需 ≥ {minCols} 列）以显示侧栏。");
            return;
        }
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelOpen = true;
            _sidePanelId = desc.Id;
            _sidePanelFocused = focus;
            if (focus) _rightPanelFocused = false;
            _sidePanelScroll = 0;
            _status = $"左侧栏 · {desc.Title}";
        }
        else
        {
            _rightPanelOpen = true;
            _rightPanelId = desc.Id;
            _rightPanelFocused = focus;
            if (focus) _sidePanelFocused = false;
            _rightPanelScroll = 0;
            _status = $"右侧栏 · {desc.Title}";
        }
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void UpdateDraggedDivider(int mouseColumn)
    {
        if (_draggingDivider == 0) return;
        var totalCols = Math.Max(1, (_lastTerminalWidth > 0 ? _lastTerminalWidth : 120) - 1);
        if (_draggingDivider == 1)
        {
            _sidePanelZoomed = false;
            var desiredWidth = Math.Clamp(mouseColumn, FuiSidePanelCatalog.MinPanelColumns, totalCols - FuiSidePanelCatalog.MinChatColumns);
            _sidePanelRatio = Math.Clamp(desiredWidth / (double)totalCols, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
            _status = $"左侧栏宽度：{(int)Math.Round(_sidePanelRatio * 100)}%";
            Dirty = true;
        }
        else if (_draggingDivider == 2)
        {
            _rightPanelZoomed = false;
            var desiredWidth = Math.Clamp(totalCols - mouseColumn - 1, FuiSidePanelCatalog.MinPanelColumns, totalCols - FuiSidePanelCatalog.MinChatColumns);
            _rightPanelRatio = Math.Clamp(desiredWidth / (double)totalCols, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
            _status = $"右侧栏宽度：{(int)Math.Round(_rightPanelRatio * 100)}%";
            Dirty = true;
        }
    }

    private void FinishDividerDrag()
    {
        if (_draggingDivider == 0) return;
        _draggingDivider = 0;
        PersistSidePanelSettings();
        Dirty = true;
    }

    private bool HandleSidePanelKey(ConsoleKeyInfo key, int viewportRows)
    {
        var activeSide = _sidePanelOpen && _sidePanelFocused ? FuiSidePanelSide.Left
            : _rightPanelOpen && _rightPanelFocused ? FuiSidePanelSide.Right
            : (FuiSidePanelSide?)null;
        if (activeSide is null || _picker is not null || _approvals.Count != 0)
            return false;

        var side = activeSide.Value;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (ctrl && key.Key == ConsoleKey.L)
        {
            HandleCtrlL();
            return true;
        }
        if (alt && !ctrl && key.Key == ConsoleKey.L)
        {
            HandleAltL();
            return true;
        }
        if (alt && !ctrl && key.Key == ConsoleKey.R)
        {
            HandleAltR();
            return true;
        }
        if (ctrl || alt) return false;

        var isLeft = side == FuiSidePanelSide.Left;
        var inPreview = isLeft ? _sidePanelTimelinePreview : _rightPanelTimelinePreview;
        var activeTabId = isLeft ? _sidePanelId : _rightPanelId;
        if (!inPreview && HandleInboxSidebarKey(key, side))
            return true;
        if (!inPreview && HandleSessionsSidebarKey(key, side))
            return true;
        var maxPanelScroll = isLeft ? _lastSidebarMaxScroll : _lastRightSidebarMaxScroll;
        ref var panelScroll = ref (inPreview
            ? ref (isLeft ? ref _sidePanelPreviewScroll : ref _rightPanelPreviewScroll)
            : ref (isLeft ? ref _sidePanelScroll : ref _rightPanelScroll));

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                if (inPreview)
                {
                    ExitTimelinePreview(side);
                    _status = "已退出会话预览，恢复原面板";
                    Dirty = true;
                    return true;
                }
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                _status = VisibleLabmen is not null ? "焦点已返回拓扑" : "焦点已返回聊天";
                Dirty = true;
                return true;
            case ConsoleKey.LeftArrow:
                if (inPreview) ChangeTimelinePage(side, -1);
                else CycleSidePanel(-1, side);
                return true;
            case ConsoleKey.RightArrow:
                if (inPreview) ChangeTimelinePage(side, 1);
                else CycleSidePanel(1, side);
                return true;
            case ConsoleKey.UpArrow:
                if (inPreview && StepTimelinePreviewSelection(side, -1, ref panelScroll, maxPanelScroll))
                    return true;
                panelScroll = Math.Max(0, panelScroll - 1);
                Dirty = true;
                return true;
            case ConsoleKey.DownArrow:
                if (inPreview && StepTimelinePreviewSelection(side, 1, ref panelScroll, maxPanelScroll))
                    return true;
                panelScroll = Math.Min(maxPanelScroll, panelScroll + 1);
                Dirty = true;
                return true;
            case ConsoleKey.PageUp:
                panelScroll = Math.Max(0, panelScroll - Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.PageDown:
                panelScroll = Math.Min(maxPanelScroll, panelScroll + Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.Home:
                panelScroll = 0;
                if (inPreview) StepTimelinePreviewSelection(side, int.MinValue, ref panelScroll, maxPanelScroll);
                Dirty = true;
                return true;
            case ConsoleKey.End:
                panelScroll = maxPanelScroll;
                if (inPreview) StepTimelinePreviewSelection(side, int.MaxValue, ref panelScroll, maxPanelScroll);
                Dirty = true;
                return true;
            case ConsoleKey.Enter:
                if (inPreview)
                {
                    var selectedTurn = isLeft ? _sidePanelPreviewTurn : _rightPanelPreviewTurn;
                    var tickMap = isLeft ? _lastFrame?.Mouse?.LeftTimelineTicks : _lastFrame?.Mouse?.RightTimelineTicks;
                    if (selectedTurn >= 0 && tickMap is not null)
                    {
                        foreach (var target in tickMap.Values)
                        {
                            if (target.TurnIndex == selectedTurn)
                            {
                                HandleTimelineClick(side, target.TurnIndex, target.ScrollOffset,
                                    _lastFrame?.MaxScroll ?? 0);
                                return true;
                            }
                        }
                    }
                    if (selectedTurn >= 0)
                        HandleTimelineClick(side, selectedTurn, -1, _lastFrame?.MaxScroll ?? 0);
                    return true;
                }
                var activeId = isLeft ? _sidePanelId : _rightPanelId;
                if (SidebarRegistry.Find(activeId) is { FullscreenCommand.Length: > 0 } current)
                {
                    _sidePanelFocused = false;
                    _rightPanelFocused = false;
                    TriggerUiAction(current.FullscreenCommand);
                }
                return true;
        }

        switch (key.KeyChar)
        {
            case '[':
                if (inPreview) ChangeTimelinePage(side, -1);
                else CycleSidePanel(-1, side);
                return true;
            case ']':
                if (inPreview) ChangeTimelinePage(side, 1);
                else CycleSidePanel(1, side);
                return true;
            case '+' or '=':
                if (isLeft)
                {
                    _sidePanelZoomed = false;
                    _sidePanelRatio = Math.Clamp(_sidePanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                else
                {
                    _rightPanelZoomed = false;
                    _rightPanelRatio = Math.Clamp(_rightPanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case '-' or '_':
                if (isLeft)
                {
                    _sidePanelZoomed = false;
                    _sidePanelRatio = Math.Clamp(_sidePanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                else
                {
                    _rightPanelZoomed = false;
                    _rightPanelRatio = Math.Clamp(_rightPanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case 'z' or 'Z':
                ExecuteSidePanelAction(side, "zoom");
                return true;
            case 't' or 'T':
                TogglePanelTimeline(side);
                return true;
            case 'x' or 'X' or 'q' or 'Q':
                CloseSidePanel(side);
                return true;
            case 'r' or 'R':
                var refreshTabId = isLeft ? _sidePanelId : _rightPanelId;
                RefreshActiveSidePanel(refreshTabId);
                Dirty = true;
                return true;
            case >= '1' and <= '9':
                var visibleTabs = FuiSidePanelCatalog.ResolveVisible(SidebarRegistry, _settings.HiddenSidePanelTabs, activeTabId);
                var idx = key.KeyChar - '1';
                if (idx < visibleTabs.Count)
                    SelectSidePanelTab(visibleTabs[idx].Id, side);
                return true;
        }
        return true;
    }

    private bool StepTimelinePreviewSelection(FuiSidePanelSide side, int delta, ref int panelScroll, int maxPanelScroll)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var tickMap = isLeft ? _lastFrame?.Mouse?.LeftTimelineTicks : _lastFrame?.Mouse?.RightTimelineTicks;
        if (tickMap is null || tickMap.Count == 0) return false;
        var ordered = tickMap.Values
            .GroupBy(t => t.TurnIndex)
            .Select(g => g.First())
            .OrderBy(t => t.TurnIndex)
            .ToArray();
        if (ordered.Length == 0) return false;

        ref var previewTurn = ref (isLeft ? ref _sidePanelPreviewTurn : ref _rightPanelPreviewTurn);
        int nextIdx;
        if (delta == int.MinValue)
        {
            nextIdx = 0;
        }
        else if (delta == int.MaxValue)
        {
            nextIdx = ordered.Length - 1;
        }
        else
        {
            var currentTurn = previewTurn;
            var curIdx = Array.FindIndex(ordered, t => t.TurnIndex == currentTurn);
            if (curIdx < 0)
            {
                nextIdx = delta > 0 ? 0 : ordered.Length - 1;
            }
            else if (curIdx + delta < 0)
            {
                if (panelScroll > 0)
                {
                    panelScroll = Math.Max(0, panelScroll - 1);
                    Dirty = true;
                }
                return true;
            }
            else if (curIdx + delta >= ordered.Length)
            {
                if (panelScroll < maxPanelScroll)
                {
                    panelScroll = Math.Min(maxPanelScroll, panelScroll + 1);
                    Dirty = true;
                }
                return true;
            }
            else
            {
                nextIdx = curIdx + delta;
            }
        }

        var chosen = ordered[nextIdx];
        previewTurn = chosen.TurnIndex;
        var snippet = string.IsNullOrWhiteSpace(chosen.Preview) ? "" : " · " + TerminalText.Clip(chosen.Preview, 36);
        _status = $"预览 #{chosen.TurnIndex + 1}{snippet} · Enter 跳转";
        Dirty = true;
        return true;
    }

    private void CycleSidePanel(int delta, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var currentId = side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId;
        var visible = FuiSidePanelCatalog.ResolveVisible(SidebarRegistry, _settings.HiddenSidePanelTabs, currentId);
        if (visible.Count == 0) return;
        var current = 0;
        for (var i = 0; i < visible.Count; i++)
        {
            if (visible[i].Id.Equals(currentId, StringComparison.OrdinalIgnoreCase))
            {
                current = i;
                break;
            }
        }
        var next = (current + delta + visible.Count) % visible.Count;
        SelectSidePanelTab(visible[next].Id, side);
    }

    private void SelectSidePanelTab(string id, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var desc = SidebarRegistry.Find(id);
        if (desc is null) return;
        ExitTimelinePreview(side);
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelId = desc.Id;
            _sidePanelScroll = 0;
            _status = $"左侧栏 · {desc.Title}";
        }
        else
        {
            _rightPanelId = desc.Id;
            _rightPanelScroll = 0;
            _status = $"右侧栏 · {desc.Title}";
        }
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void PersistSidePanelSettings()
    {
        var updated = _settingsStore.Update(s => s with
        {
            SidePanelOpen = _sidePanelOpen,
            SidePanelId = _sidePanelId,
            SidePanelRatio = _sidePanelRatio,
            SidePanelTimeline = _sidePanelTimeline,
            RightPanelOpen = _rightPanelOpen,
            RightPanelId = _rightPanelId,
            RightPanelRatio = _rightPanelRatio,
            RightPanelTimeline = _rightPanelTimeline
        });
        if (updated.Ok) _settings = _settingsStore.Current;
    }

    private void EnsureSidebarPanelData()
    {
        if ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context"))
            RefreshSidebarContext(force: false);
        if (_sidePanelOpen && SidebarRegistry.Find(_sidePanelId) is { Source: SidebarPanelSource.HostExtension } leftHost)
            EnsureHostSidebarSnapshot(leftHost, force: false);
        if (_rightPanelOpen && SidebarRegistry.Find(_rightPanelId) is { Source: SidebarPanelSource.HostExtension } rightHost)
            EnsureHostSidebarSnapshot(rightHost, force: false);
    }

    private void RefreshActiveSidePanel(string panelId)
    {
        if (string.Equals(panelId, InboxSidebarPanelId, StringComparison.OrdinalIgnoreCase))
        {
            ActivateInboxSidebarAction(InboxActionPrefix + "refresh");
            return;
        }
        if (string.Equals(panelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) &&
            IsSessionsSidebarEnabled())
        {
            HandleSessionsSidebarAction(SessionsActionPrefix + "refresh");
            return;
        }
        if (string.Equals(panelId, "context", StringComparison.OrdinalIgnoreCase))
        {
            RefreshSidebarContext(force: true);
            _status = "正在刷新上下文采样…";
            return;
        }
        var desc = SidebarRegistry.Find(panelId);
        if (desc is null) return;
        if (desc.Source == SidebarPanelSource.HostExtension)
        {
            EnsureHostSidebarSnapshot(desc, force: true);
            _status = $"正在刷新 {desc.Title}…";
            return;
        }
        if (TryFindLocalExtensionPanel(desc.Id) is { } local)
        {
            var refreshAction = local.Panel.BuildSnapshot().Actions
                .FirstOrDefault(a => string.Equals(a.Id, "refresh", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(a.Id, "reload", StringComparison.OrdinalIgnoreCase));
            if (refreshAction is not null)
            {
                RunExtensionSidebarAction(local.ExtensionId, local.Panel.PanelId, refreshAction.Id);
                return;
            }
        }
        _status = $"已刷新 {desc.Title}";
    }

    private void ResetSidebarContextState()
    {
        _sidebarContextTask = null;
        _sidebarContextInfo = null;
        _sidebarContextSessionId = null;
        _sidebarContextDirty = true;
    }

    private void MarkSidebarContextDirty()
    {
        _sidebarContextDirty = true;
        if ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context"))
            RefreshSidebarContext(force: true);
    }

    private void RefreshSidebarContext(bool force)
    {
        if (_active is not IFuiSessionInspector inspector) return;
        if (_sidebarContextTask is { IsCompleted: false }) return;
        if (!force && !_sidebarContextDirty && _sidebarContextInfo is not null &&
            string.Equals(_sidebarContextSessionId, _active.Id, StringComparison.Ordinal))
            return;
        var sessionId = _active.Id;
        _sidebarContextSessionId = sessionId;
        _sidebarContextDirty = false;
        _sidebarContextTask = Task.Run(async () =>
        {
            try { return (FuiSessionInfo?)await inspector.InspectAsync(token).ConfigureAwait(false); }
            catch { return null; }
        }, token);
    }

    private void RefreshSidebarChanges(bool force)
    {
        if (_sidebarChangesTask is { IsCompleted: false }) return;
        if (!force && _sidebarChangesReport is not null &&
            string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal))
            return;
        var project = _active.Project;
        _sidebarChangesProject = project;
        _sidebarChangesTask = Task.Run(() => ChangeRangeQuery.WorkspaceAsync(project, token), token);
    }

    private void RefreshLatestVersion(bool force)
    {
        if (_active is not IFuiDoctorSession) return;
        if (_versionCheckTask is { IsCompleted: false }) return;
        if (!force && _versionSnapshot is { } snap &&
            DateTimeOffset.UtcNow - snap.CheckedAt < TimeSpan.FromMinutes(10))
            return;
        _versionCheckTask = Task.Run<FuiVersionSnapshot?>(async () =>
        {
            try { return await FuiVersionChecker.CheckLatestAsync(RunningFuiBuild, force: force, timeoutMs: 4000, ct: token).ConfigureAwait(false); }
            catch { return null; }
        }, token);
    }

    private void ObserveSidebarTasks()
    {
        if (_sidebarChangesTask is { IsCompleted: true } changesTask)
        {
            _sidebarChangesTask = null;
            try
            {
                _sidebarChangesReport = changesTask.GetAwaiter().GetResult();
                RefreshToolsHubIfOpen();
                Dirty = true;
            }
            catch
            {
                // Keep sidebar resilient if git is unavailable in a temp/non-repo folder.
            }
        }
        if (_sidebarContextTask is { IsCompleted: true } contextTask)
        {
            _sidebarContextTask = null;
            try
            {
                var info = contextTask.GetAwaiter().GetResult();
                if (info is not null && string.Equals(info.Id, _active.Id, StringComparison.Ordinal))
                {
                    _sidebarContextInfo = info;
                    RefreshToolsHubIfOpen();
                    Dirty = true;
                }
            }
            catch
            {
                // Keep sidebar resilient if background context inspection fails.
            }
        }
        if (_versionCheckTask is { IsCompleted: true } versionTask)
        {
            _versionCheckTask = null;
            try
            {
                if (versionTask.GetAwaiter().GetResult() is { } ver)
                {
                    _versionSnapshot = ver;
                    if (_status == "正在检查最新版本…")
                        _status = ver.Summary;
                    RefreshToolsHubIfOpen();
                    Dirty = true;
                }
            }
            catch
            {
                // Keep UI resilient if background version check fails.
            }
        }
    }

    private void RefreshToolsHubIfOpen()
    {
        if (_picker is null || _pickerAction != "tools-hub") return;
        _picker.ReplaceChoices(BuildToolsHubChoices());
    }

    private int EstimateSidePanelInnerWidth(FuiSidePanelSide side)
    {
        var totalCols = Math.Max(1, (_lastTerminalWidth > 0 ? _lastTerminalWidth : 120) - 1);
        FuiSidePanelView? leftStub = _sidePanelOpen
            ? new(_sidePanelId, false, _sidePanelZoomed, _sidePanelRatio, 0, [], [], "")
            : null;
        FuiSidePanelView? rightStub = _rightPanelOpen
            ? new(_rightPanelId, false, _rightPanelZoomed, _rightPanelRatio, 0, [], [], "", FuiSidePanelSide.Right)
            : null;
        FuiSidePanelCatalog.ComputeWidths(totalCols, leftStub, rightStub, out var leftW, out var rightW);
        var isLeft = side == FuiSidePanelSide.Left;
        var panelWidth = isLeft ? leftW : rightW;
        if (panelWidth <= 0) panelWidth = FuiSidePanelCatalog.MinPanelColumns;
        var timelineExpanded = isLeft ? _sidePanelTimeline : _rightPanelTimeline;
        var timelineCols = timelineExpanded && panelWidth >= 18 ? FuiSidePanelCatalog.TimelineColumns : 0;
        return Math.Max(8, panelWidth - timelineCols - 2);
    }

    private FuiSidePanelView? BuildSidePanelView()
    {
        if (!_sidePanelOpen) return null;
        EnsureInboxSidebarPanelRegistered();
        var tabs = BuildSidePanelTabs(_sidePanelId);
        var innerWidth = EstimateSidePanelInnerWidth(FuiSidePanelSide.Left);
        var (lines, actions, zones) = _sidePanelTimelinePreview
            ? ((IReadOnlyList<ScreenRow>)[], (IReadOnlyList<string?>?)null, (IReadOnlyList<MouseZone[]?>?)null)
            : BuildSidePanelLines(_sidePanelId, innerWidth);
        var leftKey = FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleLeftPanel);
        var hint = _sidePanelFocused
            ? (string.Equals(_sidePanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) && !_sidePanelTimelinePreview && IsSessionsSidebarEnabled()
                ? "↑↓选 · Enter开 · /筛 · n新建 · Esc收/退"
                : "←→切页 · Esc返回 · t刻度 · +/-宽")
            : $"{leftKey} 开关 · 拖边调宽";
        var scroll = _sidePanelTimelinePreview ? _sidePanelPreviewScroll : _sidePanelScroll;
        return new(_sidePanelId, _sidePanelFocused, _sidePanelZoomed, _sidePanelRatio, scroll, tabs, lines, hint,
            FuiSidePanelSide.Left, _sidePanelTimeline,
            TimelinePreviewOpen: _sidePanelTimelinePreview,
            TimelinePreviewTurn: _sidePanelPreviewTurn,
            TimelinePage: _sidePanelTimelinePage,
            TimelinePageSize: _settings.TimelinePageSize,
            LineActions: actions,
            LineZones: zones);
    }

    private FuiSidePanelView? BuildRightPanelView()
    {
        if (!_rightPanelOpen) return null;
        EnsureInboxSidebarPanelRegistered();
        var tabs = BuildSidePanelTabs(_rightPanelId);
        var innerWidth = EstimateSidePanelInnerWidth(FuiSidePanelSide.Right);
        var (lines, actions, zones) = _rightPanelTimelinePreview
            ? ((IReadOnlyList<ScreenRow>)[], (IReadOnlyList<string?>?)null, (IReadOnlyList<MouseZone[]?>?)null)
            : BuildSidePanelLines(_rightPanelId, innerWidth);
        var rightKey = FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleRightPanel);
        var hint = _rightPanelFocused
            ? (string.Equals(_rightPanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) && !_rightPanelTimelinePreview && IsSessionsSidebarEnabled()
                ? "↑↓选 · Enter开 · /筛 · n新建 · Esc收/退"
                : "←→切页 · Esc返回 · t刻度 · +/-宽")
            : $"{rightKey} 开关 · 拖边调宽";
        var scroll = _rightPanelTimelinePreview ? _rightPanelPreviewScroll : _rightPanelScroll;
        return new(_rightPanelId, _rightPanelFocused, _rightPanelZoomed, _rightPanelRatio, scroll, tabs, lines, hint,
            FuiSidePanelSide.Right, _rightPanelTimeline,
            TimelinePreviewOpen: _rightPanelTimelinePreview,
            TimelinePreviewTurn: _rightPanelPreviewTurn,
            TimelinePage: _rightPanelTimelinePage,
            TimelinePageSize: _settings.TimelinePageSize,
            LineActions: actions,
            LineZones: zones);
    }
}
