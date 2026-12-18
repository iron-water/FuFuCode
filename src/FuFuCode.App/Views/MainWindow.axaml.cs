using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;

namespace FuFuCode.App;

public partial class MainWindow : Window
{
    internal static void OpenExternal(string path) => Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    private readonly AppActionRegistry _actions = new();
    public AppActionRegistry ActionsForTesting => _actions;
    internal Task ExecuteWorkbenchActionAsync(string id) => _actions.ExecuteAsync(id);
    private void Register(string id, string title, string group, string shortcut, string description,
        Func<Task> action, Func<string?>? disabled = null, bool hideWhenUnavailable = false) =>
        _actions.Register(new(id, title, group, shortcut, description, action,
            disabled, false,
            hideWhenUnavailable || id.StartsWith("page.", StringComparison.Ordinal) || id.StartsWith("session.", StringComparison.Ordinal)));
    internal string? CurrentSessionId => _host?.Current.Session.Id;
    private string? Ready() => _vm is null ? "会话尚未就绪" : null;
    private string? NavigationReady() => _host is null ? "会话尚未就绪" : _switching || _restarting ? "正在切换会话" : null;
    private string? IdleReal() => _host is null ? "Mock 没有持久对话"
        : _switching || _vm?.Input.IsTurnActive == true ? "请等待当前回合结束" : null;
    private WorkbenchCustomizationViewModel _customization = null!;
    internal WorkbenchCustomizationViewModel CustomizationForTesting => _customization;
    private AppExtensionHost? _extensionHost;

    internal AppExtensionHost? ExtensionHost => _extensionHost;
    internal FuFuCode.Core.Extensions.ExtensionRuntime? ExtensionRuntime => _extensionHost?.Runtime;
    internal Views.ChatPage ChatPageForPlugins => _chatPage;

    // M3.1：启动时可由最近项目解析或“选择项目”态补全；运行中切换项目整体替换。
    private AppOptions _options;
    private readonly CancellationTokenSource _bootstrapCts = new();
    private RealSessionHost? _host;
    private ExtensionUiDialogHost? _dialogHost;
    // 当前挂有草稿防抖 Input.PropertyChanged 订阅的 VM（重建前先解除，避免多份订阅与旧计时器）。
    private bool _closed;
    private bool _closeApproved;
    private bool _closingInProgress;
    private bool _switching;
    // 视图离开项目不释放后台会话；本窗口关闭时只释放自己持有的引用。
    private readonly List<RealSessionHost> _backgroundHosts = new();
    internal bool IsClosedForSharing => _closed;

    /// <summary>同进程其它窗口改动会话元数据后刷新对话标题（来源窗口自己忽略）。</summary>
    private void OnSessionMetadataChanged(object? source)
    {
        if (ReferenceEquals(source, this) || _closed || _host is null || _vm is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _host is null || _vm is null) return;
            _vm.Settings.RefreshSharedSessionModel();
            RefreshConversationName();
        });
    }
    private ResourceDictionary? _micaOverrides;
    // 最近一次启动/重启失败（时间+消息）——跨视图模型重建保留，扩展页顶部展示。
    private string? _lastStartupFailure;
    private bool _restarting;
    // 设置页发起的重启：重启成功重新 Attach 后把已存 SelectedModel 应用到当前空闲会话。
    private bool _settingsApplyModelAfterRestart;
    // 自测接缝：注入重启操作与信任询问，验证失败后的无活动会话/遮罩/重试行为。
    internal Func<CancellationToken, Task>? RestartOperationForTesting;
    internal Func<ProjectTrustStatus, Task<ProjectTrustDecision?>>? AskTrustForTesting;
    // 自测接缝：注入启动打开操作（验证启动失败遮罩流程）。
    internal Func<CancellationToken, Task<RealSessionHost>>? OpenHostForTesting;
    // 页面视图常驻：导航往返不重建，保住时间线滚动位置与 InputBox 的 Tunnel/preedit 接线。
    private readonly Views.ChatPage _chatPage = new();
    private readonly Views.SettingsPage _settingsPage = new();
    private MainViewModel? _vm;
    // 已接扩展 UI 的会话对象与解除句柄：同一会话重复 AttachRealSession 时不再叠加订阅
    // （句柄用于替换视图模型时解除旧接线，引用比较作为第二道防线）。
    private IChatSession? _extensionUiWiredSession;
    private FuFuCode.Core.Hosting.RemoteChatSession? _resyncWiredChat;
    private Action<FuFuCode.Core.Hosting.HostSnapshot>? _resyncHandler;
    private IDisposable? _extensionUiWiring;
    // Overlays.AttachGlobalContext 的页面切换处理器：持引用以便换 VM/关闭时解除。
    private PropertyChangedEventHandler? _globalVmPropertyChanged;
    private AppSettingsStore? _settingsStore;
    // 自测隔离：无头测试通过 Program.SelfTestDataRoot 指定数据根，同一根复用一份存储。
    private static AppSettingsStore? _selfTestSettingsStore;
    private static string? _selfTestSettingsRoot;

    /// <summary>无参构造保持 mock 会话（无头自测与设计器使用）；真实会话经 <see cref="AppOptions"/> 注入。</summary>
    public MainWindow() : this(AppOptions.Mock)
    {
    }

    public MainWindow(AppOptions options) : this(options, null) { }

    internal MainWindow(AppOptions options, RealSessionHost? sharedHost)
    {
        _host = sharedHost;
        _options = options;
        if (Program.SelfTestMode)
            ConfirmDiscardSettingsForTesting = _ => Task.FromResult(true);
        InitializeComponent();
        Core.Diagnostics.StartupProbe.Mark("window.xaml", "InitializeComponent done");
        InitializeWorkspaceShell();
        Core.Diagnostics.StartupProbe.Mark("window.workspace-shell", "dock/workbench pages registered");
        InitializeCaption();
        InitializeRowHover();
        Overlays.InitializeGlobalWorkspace();
        Core.Diagnostics.StartupProbe.Mark("window.global", "caption and global workspace ready");
        Appearance.InitializeCustomization();
        Core.Diagnostics.StartupProbe.Mark("window.customization", "customization/skin initialized");
        // BRW-1：在 _customization 就绪后创建浏览器设置，便于一次性迁移旧偏好。
        Browser.InitializeBrowserSettings();
        Core.Diagnostics.StartupProbe.Mark("window.browser-settings", "browser settings initialized");
        Shortcuts.InitializeShortcuts();
        PluginPages.InitializePluginPages();
        Core.Diagnostics.StartupProbe.Mark("window.plugin-pages", "extension pages synchronized");
        InitializeStorage();
        Core.Diagnostics.StartupProbe.Mark("window.storage", "storage page initialized");
        AddHandler(GotFocusEvent, (_, e) => { if (e.Source is TextBox text) Commands.LastTextFocus = text; }, Avalonia.Interactivity.RoutingStrategies.Bubble);

        // Mica：仅当系统实际启用了 Mica 才把页面/侧栏背景换为透明层，其余（含无头）保持实色。
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty || args.Property == WindowStateProperty) SyncConversationHook();
            if (args.Property == ActualTransparencyLevelProperty)
            {
                ApplyMicaOverrides();
            }
        };

        var windowTitle = options.Mode == AppSessionMode.Mock ? "FuFuCode（mock 演示）" : "FuFuCode";
        if (!string.IsNullOrWhiteSpace(options.ReviewLabel)) windowTitle += " · " + options.ReviewLabel;
        Title = windowTitle;
        if (options.Mode == AppSessionMode.Mock)
        {
            AttachSession(new Mock.MockChatSession());
        }
        else if (sharedHost is null)
        {
            Startup.ShowStartup("正在启动会话…", inProgress: true);
        }
        else
        {
            // 新窗口是已运行会话的新视图，不显示整套应用启动遮罩。
            Startup.HideStartupOverlay();
            NavigationProgress.IsVisible = true;
        }

        Loaded += OnLoaded;
        Opened += (_, _) => Core.Diagnostics.StartupProbe.Mark("window.opened", "native window shown");
        Activated += OnWindowActivatedSyncExternal;
        Activated += (_, _) => ApplyMicaOverrides();
        Deactivated += (_, _) => ApplyMicaOverrides();
        Closing += OnClosing;
        Closed += OnClosed;
        // 同进程其它窗口改动会话元数据后刷新本窗口标题。
        Integration.SessionChangeBus.Changed += OnSessionMetadataChanged;
        Tray.AttachBackgroundMode(EffectiveSettingsStore);
    }

    private Task OpenFolderAsync(string path)
    {
        // 系统外壳打开目录（Windows=Explorer；其它平台按默认处理程序）。
        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
        });
        return Task.CompletedTask;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsRightPanelOpen))
        {
            if (!_syncingDockState && _vm is { } viewModel)
            {
                // 右栏即使没有页签也可打开，使用栏头的添加入口，不能自动恢复已关闭页面。
                _dockLayout.Hidden[DockZone.Right] = !viewModel.IsRightPanelOpen;
                if (Bounds.Width < 1100)
                {
                    _rightDrawerOpen = viewModel.IsRightPanelOpen;
                    if (_rightDrawerOpen) _leftDrawerOpen = false;
                }
                Dock.SaveWorkspaceDimensions();
            }
            if (_vm?.IsRightPanelOpen == true)
            {
                _rightReturnFocus = FocusManager?.GetFocusedElement() as Control;
            }
            if (!_syncingDockState) Dock.ApplyWorkspaceLayout();
            if (_vm?.IsRightPanelOpen == false) RestoreFocus(_rightReturnFocus);
        }

        if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            UpdatePageHost();
            Dock.ApplyWorkspaceLayout(snap: true);
        }
    }

    private void UpdatePageHost()
    {
        if (_vm is null)
        {
            return;
        }

        if (_vm.CurrentPage == AppPage.Settings) BindSettingsPage(showing: true);
        PageHost.Content = _vm.CurrentPage switch
        {
            AppPage.Settings => _settingsPage,
            AppPage.Topology => LabmenPage,
            _ => (object)_chatPage,
        };
        SyncConversationHook();
        SyncSurfaceScope();
    }

    private void BindSettingsPage(bool showing)
    {
        var target = showing ? _vm?.Settings : null;
        if (!ReferenceEquals(_settingsPage.DataContext, target)) _settingsPage.DataContext = target;
    }

    private void RefreshConversationName()
    {
        if (_host is not { HasLiveSession: true } host || _vm?.Conversation is not { } header || header.Id != host.Current.Session.Id) return;
        try
        {
            header.CurrentName = host.Manager.Metadata.GetSession(host.Current.Session.Id).Name ?? string.Empty;
            RefreshIsland();
        }
        catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException or KeyNotFoundException)
        {
            Trace.TraceWarning("刷新对话标题失败：" + error.Message);
        }
    }

    /// <summary>命令浮层：调用名填入输入框并切回对话页聚焦。</summary>
    private void FillCommand(CommandEntry entry)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        vm.Input.InsertInvocation(entry.Invocation);
        vm.CurrentPage = AppPage.Chat;
    }

    /// <summary>设置页写入的存储；真实模式为 host.Manager.Settings，mock 为进程级设置。</summary>
    private AppSettingsStore EffectiveSettingsStore =>
        Tray.BackgroundStore ?? (_settingsStore ??= App.SettingsStore);

    /// <summary>自测接缝：当前窗口生效的设置存储。</summary>
    internal AppSettingsStore BackgroundStoreForTesting => EffectiveSettingsStore;

    private static AppSettingsStore SelfTestSettingsStore(string root)
    {
        if (_selfTestSettingsStore is null || !string.Equals(_selfTestSettingsRoot, root, StringComparison.Ordinal))
        {
            _selfTestSettingsStore = new AppSettingsStore(new AppDataLayout(root));
            _selfTestSettingsRoot = root;
        }
        return _selfTestSettingsStore;
    }

    private void OnScrollToEndRequested() => ScrollToEnd();

    private void ScrollToEnd() => FindChatPage()?.ScrollToEnd();

    /// <summary>对话页由页面模板实例化，滚动/输入细节封装在 ChatPage 内。</summary>
    private Views.ChatPage? FindChatPage() =>
        this.GetVisualDescendants().OfType<Views.ChatPage>().FirstOrDefault();
}
