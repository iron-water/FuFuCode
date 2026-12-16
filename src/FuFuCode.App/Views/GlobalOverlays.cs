using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Features.SettingsExperience;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>全局浮层：命令面板、通知中心、角标提示与全局快捷键分派。</summary>
internal sealed class GlobalOverlays(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal CommandPaletteViewModel Palette { get; set; } = null!;
    private NotificationPreferencesViewModel _notificationPreferences = null!;
    internal NotificationCenterViewModel Notifications { get; set; } = null!;
    private readonly Views.CommandPaletteView _paletteView = new();
    internal Views.NotificationCenterView NotificationsView { get; } = new();
    internal Control? OverlayReturnFocus { get; set; }
    private string? _overlayKind;
    internal CommandPaletteViewModel PaletteForTesting => Palette;
    internal NotificationCenterViewModel NotificationsForTesting => Notifications;
    internal bool NotificationCenterVisibleForTesting => NotificationsView.IsEffectivelyVisible;

    internal void InitializeGlobalWorkspace()
    {
        var dataRoot = Program.SelfTestMode
            ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata")
            : _shell.Options.CreateAppDataLayout().Root;
        _notificationPreferences = new(new NotificationPreferencesStore(Path.Combine(dataRoot, "notification-preferences.json")));
        Notifications = new(_notificationPreferences);
        Palette = new(_shell.Actions)
        {
            SessionSource = PaletteSessions,
            SettingSource = PaletteSettings,
        };
        Palette.SessionActivated += async id =>
        {
            if (_shell.Host is not null && _shell.Host.Current.Session.Id != id) await _shell.SwitchSessionAsync(id);
            if (_shell.Host is null || _shell.Host.Current.Session.Id == id) await _shell.NavigateWorkspaceAsync(AppPage.Chat);
        };
        Palette.SettingActivated += async id =>
        {
            await _shell.NavigateWorkspaceAsync(AppPage.Settings);
            _shell.ViewModel?.Settings.SelectCategory(id);
        };
        _paletteView.DataContext = Palette;
        NotificationsView.DataContext = Notifications;
        Palette.CloseRequested += () => CloseGlobalOverlay("commands");
        Notifications.CloseRequested += () => _shell.CloseDockPage("notifications");
        NotificationsView.Focusable = true;
        Notifications.TeamRequested += async (team, member) => await _shell.OpenTeamInboxAsync(team, member);
        Notifications.SessionRequested += async id =>
        {
            if (_shell.Host is not null && _shell.Host.Current.Session.Id != id) await _shell.SwitchSessionAsync(id);
            if (_shell.Host is null || _shell.Host.Current.Session.Id == id) await _shell.NavigateWorkspaceAsync(AppPage.Chat);
        };
        Notifications.PropertyChanged += OnNotificationPropertyChanged;
        // 应用级反馈统一走 NoticeHub：这里只接边角提示，悬浮留给审批/会话失败。
        NoticeHub.Shared.CornerRequested += ShowCornerNotice;
        _shell.NoticeDelivery.InitializeNotificationDelivery();
        _shell.RenderDockPages();
        _shell.Actions.ExecutionFailed += message => _shell.ViewModel?.Timeline.AddNotification("动作失败：" + message);

        string? SessionUnavailable() => _shell.ViewModel is null ? "会话尚未就绪" : null;
        string? WorkAreaUnavailable() => _shell.ViewModel is null ? "会话尚未就绪" : _shell.ViewModel.IsSettingsPage ? "返回工作区后可使用" : null;
        _shell.Register("commands", "命令面板", "全局", "Ctrl+K / Ctrl+Shift+P", "搜索动作、会话与设置；输入框斜杠命令仍归 composer", () => { if (_overlayKind == "commands") CloseGlobalOverlay("commands"); else { OpenGlobalOverlay("commands"); Palette.Open(); } return Task.CompletedTask; });
        _shell.Register("settings", "设置", "全局", "", "切换设置与工作区", () => _shell.NavigateWorkspaceAsync(_shell.ViewModel?.IsSettingsPage == true ? _shell.SettingsReturnPage : AppPage.Settings), SessionUnavailable);
        _shell.Register("chat", "返回对话", "导航", "", "返回当前会话", () => _shell.NavigateWorkspaceAsync(AppPage.Chat), SessionUnavailable);
        _shell.Register("extensions", "扩展", "导航", "", "管理已安装的扩展", _shell.OpenExtensionMarketAsync, SessionUnavailable);
        _shell.Register("terminal", "交互终端", "工作区", "Ctrl+J", "独立于 Agent RPC 的项目终端（终端扩展提供）",
            () => { if (_shell.TerminalPage is { } page) _shell.OpenDockPage(page.PageId, DockZone.Bottom); return Task.CompletedTask; },
            () => _shell.TerminalPage is null ? "未安装或未启用交互终端扩展" : WorkAreaUnavailable(), hideWhenUnavailable: true);
        string? TerminalMissing() => _shell.TerminalPage is null ? "未安装或未启用交互终端扩展" : _shell.TerminalPage.HasTabs ? null : "请先打开终端";
        _shell.Register("terminal.copy", "复制终端选区", "终端", "", "复制固定输出快照中的选择，退出后仍可用", () => _shell.TerminalPage?.CopySelectionAsync() ?? Task.CompletedTask,
            () => _shell.TerminalPage?.HasOutputSelection == true ? null : "请先选择终端输出");
        _shell.Register("terminal.paste", "粘贴到终端草稿", "终端", "", "保留草稿并追加剪贴板；需显式运行，绝不自动发送", () => _shell.TerminalPage?.PasteToDraftAsync() ?? Task.CompletedTask, TerminalMissing);
        _shell.Register("terminal.find", "查找终端输出", "终端", "", "在当前终端有界输出中查找", () => { _shell.TerminalPage?.FindOutput(); return Task.CompletedTask; }, TerminalMissing);
        _shell.Register("terminal.bottom", "终端返回底部", "终端", "", "恢复跟随当前终端输出", () => { _shell.TerminalPage?.ReturnToBottom(); return Task.CompletedTask; }, TerminalMissing);
        _shell.Register("terminal.copy-or-interrupt", "终端复制或中断", "终端", "", "输出有选区时复制，否则中断；命令框文字选择由编辑器复制", () => _shell.TerminalPage?.CopyOrInterruptAsync() ?? Task.CompletedTask, TerminalMissing);
        _shell.Register("terminal.interrupt", "中断终端命令", "终端", "", "中断当前终端的 shell 命令", () => { _shell.TerminalPage?.Interrupt(); return Task.CompletedTask; },
            () => _shell.TerminalPage?.HasRunningTab == true ? null : "没有运行中的终端");
        _shell.Register("terminal.new", "新建终端", "终端", "", "在当前项目新增独立终端", () => { if (_shell.TerminalPage is { } page) { page.CreateTerminal(); _shell.OpenDockPage(page.PageId, DockZone.Bottom); } return Task.CompletedTask; },
            () => _shell.TerminalPage is null ? "未安装或未启用交互终端扩展" : null);
        _shell.Register("workspace.mode", "切换对话 / 协作拓扑", "Labmen", "F6", "在对话与协作拓扑间切换",
            () => _shell.NavigateWorkspaceAsync(_shell.ViewModel?.CurrentPage == AppPage.Topology ? AppPage.Chat : AppPage.Topology),
            SessionUnavailable, hideWhenUnavailable: true);
        _shell.Register("topology", "Labmen 协作拓扑", "Labmen", "", "查看成员与连接",
            () => _shell.NavigateWorkspaceAsync(AppPage.Topology), SessionUnavailable, hideWhenUnavailable: true);
        _shell.Window.Activated += (_, _) => Notifications.SetWindowFocused(true);
        _shell.Window.Deactivated += (_, _) => Dispatcher.UIThread.Post(_shell.NoticeDelivery.RefreshNotificationFocus);
        _shell.Window.SizeChanged += (_, _) => ResizeGlobalOverlay();
        ResizeGlobalOverlay();
    }


    /// <summary>搜索与恢复直接按持久索引定位，不依赖当前页或会话树。只在打开面板时取一次快照。</summary>
    private IReadOnlyList<CommandPaletteItemViewModel> PaletteSessions()
    {
        if (_shell.Host is not { HasLiveSession: true } host) return [];
        var metadata = host.Manager.Metadata;
        var projects = metadata.ListProjects().ToDictionary(p => p.Id, p => p.Path);
        return metadata.ListAllSessions()
            .Select(item => new CommandPaletteItemViewModel(
                item.Id, FuFuCode.Core.SessionTitles.Display(item), "对话",
                $"{projects.GetValueOrDefault(item.ProjectId)} · {item.LastOpened.LocalDateTime:MM-dd HH:mm}", string.Empty,
                null, false, false, CommandPaletteItemKind.Session)
            {
                SearchText = "--resume " + item.Id + " 恢复会话",
            })
            .ToArray();
    }

    /// <summary>命令面板的设置结果：目录条目直接作为可跳转项。</summary>
    private static IReadOnlyList<CommandPaletteItemViewModel> PaletteSettings() =>
        SettingsNavCatalog.All.Select(item => new CommandPaletteItemViewModel(
            item.Id, item.Title, "设置", SettingsNavCatalog.TierTitle(item.Tier), string.Empty,
            null, false, false, CommandPaletteItemKind.Setting)
        {
            SearchText = item.SearchTerms,
        }).ToArray();

    internal void AttachGlobalContext(MainViewModel vm)
    {
        vm.Settings.AttachNotificationPreferences(_notificationPreferences);
        if (_shell.Host is { } host)
        {
            FuFuCode.Core.Diagnostics.StartupProbe.Mark("global.notifications.begin", "notification context");
            Notifications.Attach(host.Current.Session.Id, host.Current.Coordinator.Snapshot.Generation ?? Guid.Empty, vm.Session);
            FuFuCode.Core.Diagnostics.StartupProbe.Mark("global.notifications.end", "notification context ready");
        }
        else
        {
            Notifications.Attach("mock-window", Guid.NewGuid(), vm.Session);
        }
        // Input.SubmissionStarting/SubmissionRejected 在 _shell.AttachSession 中随 VM 创建接一次，
        // 这里不再重复订阅（重复会让通知中心为同一次提交建多个运行）。
        // 页面切换处理器持有字段引用，换 VM 时在 _shell.AttachSession 中解除，避免旧 VM 继续驱动全局动作。
        _shell.GlobalVmPropertyChanged = (_, args) => { if (args.PropertyName == nameof(MainViewModel.CurrentPage)) _shell.Actions.RefreshCapabilities(); };
        vm.PropertyChanged += _shell.GlobalVmPropertyChanged;
        _shell.Actions.RefreshCapabilities();
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("global.customization.begin", "customization attach");
        _shell.Appearance.AttachCustomization(vm);
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("global.customization.end", "customization attached");
    }

    /// <summary>打开通知中心页（仅当通知中心扩展已启用并挂载了停靠页时生效）。</summary>
    internal void OpenNotificationCenterOverlay()
    {
        if (!_shell.WorkbenchPages.ContainsKey("notifications")) return;
        _shell.AnimateNextLayout = true;
        _shell.OpenDockPage("notifications", DockZone.Right);
        Notifications.Open();
        Views.SurfaceMotion.Show(NotificationsView, offsetY: 5);
        NotificationsView.Focus();
    }

    private void OpenGlobalOverlay(string kind)
    {
        if (_overlayKind is null) OverlayReturnFocus = _shell.Window.FocusManager?.GetFocusedElement() as Control;
        Palette.IsOpen = false;
        _overlayKind = kind;
        _shell.GlobalOverlayHost.Content = kind == "commands" ? _paletteView : NotificationsView;
        _shell.GlobalOverlay.IsVisible = true;
        Views.SurfaceMotion.Show(_shell.GlobalOverlayHost, offsetY: -6, scale: true);
        _shell.SetBrowserOcclusion(true);
        ResizeGlobalOverlay();
        if (kind != "commands") Dispatcher.UIThread.Post(() => _shell.GlobalOverlayHost.Focus());
    }

    private void ResizeGlobalOverlay()
    {
        _shell.GlobalOverlayHost.Width = Math.Max(320, Math.Min(680, (_shell.Window.Bounds.Width > 0 ? _shell.Window.Bounds.Width : _shell.Window.Width) - 48));
        _shell.GlobalOverlayHost.MaxHeight = Math.Max(160, (_shell.Window.Bounds.Height > 0 ? _shell.Window.Bounds.Height : _shell.Window.Height) - 80);
    }

    private void CloseGlobalOverlay(string? expected = null)
    {
        if (expected is not null && expected != _overlayKind) return;
        Palette.IsOpen = false;
        _overlayKind = null;
        Views.SurfaceMotion.Hide(_shell.GlobalOverlayHost, () =>
        {
            if (_overlayKind is not null) return;
            _shell.GlobalOverlay.IsVisible = false;
            _shell.GlobalOverlayHost.Content = null;
            _shell.SetBrowserOcclusion(false);
        });
        _shell.RestoreFocus(OverlayReturnFocus);
        OverlayReturnFocus = null;
    }

    internal void GlobalScrim_Click(object? sender, RoutedEventArgs e) => CloseGlobalOverlay();
    private void OnNotificationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _shell.NotificationPrompt.DataContext = Notifications.LatestPrompt;
        // 浮层只在用户选择该渠道时出现；关掉浮层渠道后浮窗仍按原策略提醒。
        if (_shell.NoticeDelivery.ViewModel is not null) _shell.NoticeDelivery.RefreshNotificationChannel();
        else SetNotificationPromptVisible(Notifications.HasPrompt);
    }

    /// <summary>边角指示：状态栏中央一行，按类别换图标与颜色，几秒后自动淡出。</summary>
    internal void ShowCornerNotice(Notice notice)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowCornerNotice(notice));
            return;
        }
        if (_shell.IsClosed) return;

        _shell.CornerNoticeText.Text = notice.Text;
        var (icon, brush) = notice.Kind switch
        {
            NoticeKind.Error => ("Icon.ErrorCircle", "AppCriticalForeground"),
            NoticeKind.Success => ("Icon.CheckmarkCircle", "AppSuccessForeground"),
            NoticeKind.Warning => ("Icon.Alert", "SystemFillColorAttentionBrush"),
            NoticeKind.Progress => ("Icon.RecordStop", "AppTextDim"),
            _ => ("Icon.Info", "AppTextDim"),
        };
        if (_shell.Window.TryFindResource(icon, null, out var geometry)) _shell.CornerNoticeIcon.Data = geometry as Avalonia.Media.Geometry;
        if (_shell.Window.TryFindResource(brush, null, out var foreground)) _shell.CornerNoticeIcon.Foreground = foreground as Avalonia.Media.IBrush;

        _cornerNoticeTimer?.Stop();
        Views.Motion.SetVisible(_shell.CornerNotice, true, offsetY: 3);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(notice.Kind == NoticeKind.Error ? 10 : 6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_cornerNoticeTimer, timer)) _cornerNoticeTimer = null;
            Views.Motion.SetVisible(_shell.CornerNotice, false, offsetY: 3);
        };
        _cornerNoticeTimer = timer;
        timer.Start();
    }

    private DispatcherTimer? _cornerNoticeTimer;
    private DispatcherTimer? _notificationPromptTimer;

    /// <summary>
    /// 右上提醒的统一出入口：淡入淡出，不需要操作的通知 8 秒后自动消失。
    /// 待审批提醒不自动消失——它必须由用户明确允许或拒绝。
    /// </summary>
    internal void SetNotificationPromptVisible(bool visible)
    {
        _notificationPromptTimer?.Stop();
        _notificationPromptTimer = null;
        Views.Motion.SetVisible(_shell.NotificationPrompt, visible, offsetY: 6);
        if (!visible || Notifications.LatestPrompt is not { RequiresAction: false }) return;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_notificationPromptTimer, timer)) _notificationPromptTimer = null;
            Notifications.DismissPromptCommand.Execute(null);
        };
        _notificationPromptTimer = timer;
        timer.Start();
    }
    internal void NotificationPromptOpen_Click(object? sender, RoutedEventArgs e) => Notifications.ActivateCommand.Execute(Notifications.LatestPrompt);
    internal void NotificationPromptDismiss_Click(object? sender, RoutedEventArgs e) => Notifications.DismissPromptCommand.Execute(null);

    internal bool HandleGlobalShortcut(KeyEventArgs e)
    {
        if (e.Handled || _shell.ShortcutsPage?.IsRecording == true || _shell.IsShortcutCompositionActive()) return false;
        if (e.Key == Key.Escape && _overlayKind is not null)
        {
            if (_overlayKind == "commands") return false; // Palette owns IME-aware Escape.
            CloseGlobalOverlay(); return true;
        }
        if (e.Key == Key.Escape && _shell.ViewModel?.IsChatPage == false)
        { _ = _shell.NavigateWorkspaceAsync(_shell.ViewModel.IsSettingsPage ? _shell.SettingsReturnPage : AppPage.Chat); return true; }
        var focused = _shell.Window.FocusManager?.GetFocusedElement() as Control;
        return _shell.RouteConfiguredShortcut(e, focused);
    }
}
