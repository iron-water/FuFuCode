using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.FilePreview;
using FuFuCode.App.Infrastructure;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Diagnostics.Perf;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.App.Integration;

/// <summary>
/// App 端组合根的扩展运行时宿主：同一数据根每进程只建一个 <see cref="ExtensionRuntime"/>，
/// 且<strong>只加载 <c>faces.app</c> 界面部件</strong>、不监视 <c>extensions.json</c>；
/// 全部 <c>fumo</c> 无头扩展（后端、工具、定时任务、语音朗读、Browser Use、Computer Use 等）
/// 统一由 <c>FumoHost</c> 单进程持有，桌面端经 WS RPC 同步状态与服务。
/// </summary>
public sealed partial class AppExtensionHost : IAsyncDisposable
{
    private static readonly object PoolGate = new();
    private static readonly Dictionary<string, AppExtensionHost> Pool = new(StringComparer.OrdinalIgnoreCase);
    private static AppExtensionHost? s_current;
    private static readonly UiExtensionRegistry FallbackUi = new();
    private static readonly Contributions<ExtensionContent> FallbackContents = new();

    private readonly string _dataRoot;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly List<IAsyncDisposable> _provided = [];
    private readonly SwitchableBrowserUseBridge _browserBridge = new();
    private readonly SwitchableSidebarSessionStateProvider _sidebarState = new();
    private readonly SwitchableWorkspaceDockService _dockService = new();
    private readonly SwitchableWorkspaceSessionBridge _sessionBridge = new();
    private readonly SwitchableAppActionHostService _actionHost = new();
    private readonly SwitchableSideChatHostService _sideChatHost = new();
    private readonly SwitchableNotificationHostService _notificationHost = new();
    private readonly SwitchableSessionHostService _sessionHost = new();
    private readonly BrowserBridgeAttachmentAdapter _browserBridgeAttach;
    private readonly RemoteHostClient _hostClient;
    private readonly RemoteScheduleStore _remoteSchedules;
    private readonly object _hostStateGate = new();
    private HostExtensionsSnapshot? _hostExtensions;
    private bool _hostSchedulesAvailable;
    private IReadOnlyList<HostDiagramRendererInfo> _hostDiagrams = [];
    private HostSurfaceStateSnapshot? _surfaceSnapshot;
    private Func<HostSurfaceActionArgs, CancellationToken, Task<SurfaceMutationResult>>? _runSurfaceAction;
    private Func<SurfaceCommand, CancellationToken, Task<SurfaceMutationResult>>? _executeSurfaceCommand;
    private int _references;
    private bool _started;
    private bool _disposed;

    public ExtensionRuntime Runtime { get; }
    public Contributions<ExtensionPage> Pages { get; } = new();
    public Contributions<ExtensionContent> Contents { get; } = new();
    public Contributions<ExtensionComposer> Composers { get; } = new();
    public Contributions<ExtensionIslandWidget> IslandWidgets { get; } = new();
    public UiExtensionRegistry Ui { get; } = new();
    public BrowserSettingsHost BrowserSettings { get; }
    public ISidebarPanelRegistry SidebarPanels => Runtime.SidebarPanels;

    public IFilePreviewService? FilePreviewService => Runtime.Services.Get<IFilePreviewService>();
    public IChangesViewerService? ChangesViewerService => Runtime.Services.Get<IChangesViewerService>();
    public IBrowserHostService? BrowserHostService => Runtime.Services.Get<IBrowserHostService>();

    /// <summary>当前窗口侧栏状态变化（供声明式侧栏面板自动刷新）。</summary>
    public event Action? SidebarStateChanged;

    /// <summary>跨端元界面状态（元侧边栏 / 灵动岛动态表面）变化时触发。</summary>
    public event Action? SurfaceSnapshotChanged;

    public HostSurfaceStateSnapshot? SurfaceSnapshot
    {
        get { lock (_hostStateGate) return _surfaceSnapshot; }
    }

    /// <summary>本地界面部件或宿主扩展状态变化时触发（可能在后台线程）。</summary>
    public event Action? StateChanged;

    public IScheduleStore? ScheduleStore
    {
        get
        {
            lock (_hostStateGate) return _hostSchedulesAvailable ? _remoteSchedules : null;
        }
    }

    public string DataRoot => _dataRoot;

    /// <summary>宿主里已启用扩展认领的图表格式（围栏语言与文件后缀）；宿主离线时为空。</summary>
    public IReadOnlyList<HostDiagramRendererInfo> HostDiagrams
    {
        get { lock (_hostStateGate) return _hostDiagrams; }
    }

    /// <summary>宿主协议客户端（不拉起宿主）：扩展详情页经它读写无头部件的设置与面板。</summary>
    internal RemoteHostClient HostClient => _hostClient;

    public static AppExtensionHost? Current
    {
        get { lock (PoolGate) return s_current; }
    }

    public static UiExtensionRegistry CurrentUi => Current?.Ui ?? FallbackUi;

    public static Contributions<ExtensionContent> CurrentContents => Current?.Contents ?? FallbackContents;

    private AppExtensionHost(string dataRoot)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        var layout = new AppDataLayout(_dataRoot);
        _hostClient = new RemoteHostClient(new RemoteSessionOptions(layout, "app-ext")
        {
            StartHost = false,
        });
        _remoteSchedules = new RemoteScheduleStore(_hostClient);
        BrowserSettings = new BrowserSettingsHost(_dataRoot);
        _browserBridgeAttach = new BrowserBridgeAttachmentAdapter(this);
        _sidebarState.Changed += () => SidebarStateChanged?.Invoke();
        Runtime = new ExtensionRuntime(new()
        {
            DataRoot = _dataRoot,
            Face = ExtensionFaces.App,
            LoadFumoParts = false,
            WatchState = false,
            ActivationFilter = package => package.Manifest.FaceAssembly(ExtensionFaces.App) is not null,
        });
        Runtime.Register(Pages);
        Runtime.Register(Contents);
        Runtime.Register(Composers);
        Runtime.Register(IslandWidgets);
        Runtime.Register(Ui);
        Pages.Changed += SyncAppLocalSidebarPanels;
        Runtime.Panels.Changed += SyncAppLocalSidebarPanels;
        IslandWidgets.Changed += () => StateChanged?.Invoke();
        Runtime.Changed += () => StateChanged?.Invoke();
        FilePreviewHostBridge.HostDiagramsAccessor = () => Current?.HostDiagrams ?? [];
        FilePreviewHostBridge.DiagramRenderer = async (args, ct) =>
            Current is { } current ? await current.HostClient.RenderDiagramAsync(args, ct).ConfigureAwait(false) : null;
        FilePreviewHostBridge.UiRegistryAccessor = () => CurrentUi;
    }

    public static AppExtensionHost Acquire(string dataRoot)
    {
        var key = Path.GetFullPath(dataRoot);
        lock (PoolGate)
        {
            if (!Pool.TryGetValue(key, out var host) || host._disposed)
            {
                host = new AppExtensionHost(key);
                Pool[key] = host;
            }
            host._references++;
            s_current = host;
            return host;
        }
    }

    public static AppExtensionHost? TryGet(string? dataRoot)
    {
        lock (PoolGate)
        {
            if (!string.IsNullOrWhiteSpace(dataRoot) &&
                Pool.TryGetValue(Path.GetFullPath(dataRoot), out var host) && !host._disposed)
                return host;
            return s_current is { _disposed: false } current ? current : null;
        }
    }

    public void EnsureStarted(string? projectPath) =>
        Task.Run(() => EnsureStartedAsync(projectPath)).GetAwaiter().GetResult();

    public async Task EnsureStartedAsync(string? projectPath, CancellationToken cancellationToken = default)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                if (!string.IsNullOrWhiteSpace(projectPath))
                    await Runtime.SetProjectAsync(projectPath).ConfigureAwait(false);
                return;
            }
            _provided.Add(await Runtime.ProvideAsync<BrowserUseBridge>(_browserBridge, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<IExtensionHostEnvironment>(ExtensionHostEnvironment.Current, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<ISidebarSessionStateProvider>(_sidebarState, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<IWorkspaceDockService>(_dockService, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<IWorkspaceSessionBridge>(_sessionBridge, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<IAppActionHostService>(_actionHost, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<IBrowserBridgeAttachmentService>(_browserBridgeAttach, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<BrowserSettingsHost>(BrowserSettings, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<ISideChatHostService>(_sideChatHost, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<INotificationHostService>(_notificationHost, cancellationToken).ConfigureAwait(false));
            _provided.Add(await Runtime.ProvideAsync<ISessionHostService>(_sessionHost, cancellationToken).ConfigureAwait(false));
            _started = true;
            await Runtime.StartAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }
        finally { _startGate.Release(); }

        if (!Program.SelfTestMode)
            await SyncWithHostAsync(startHost: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 向 <c>FumoHost</c> 同步无头扩展快照、后端可用性与定时/语音服务状态，并按需收敛本地 <c>faces.app</c>。
    /// 宿主未运行且 <paramref name="startHost"/> 为 false 时安静返回（离线/预览/自测模式不拉起宿主进程）。
    /// </summary>
    public async Task<bool> SyncWithHostAsync(bool startHost = false, CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;
            var client = startHost
                ? new RemoteHostClient(_hostClient.Options with { StartHost = RealSessionHost.StartHostForTesting })
                : _hostClient;
            HostExtensionsSnapshot extensions;
            try
            {
                extensions = await client.ListExtensionsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HostUnavailableException or HostRequestException or TimeoutException)
            {
                return false;
            }

            bool schedulesAvailable = false;
            try
            {
                var schedules = await client.SchedulesListAsync(cancellationToken).ConfigureAwait(false);
                schedulesAvailable = schedules.Available;
                if (schedulesAvailable) _remoteSchedules.Apply(schedules);
            }
            catch { }

            IReadOnlyList<HostDiagramRendererInfo> diagrams = [];
            try { diagrams = await client.DiagramsAsync(cancellationToken).ConfigureAwait(false); }
            catch { }

            IReadOnlyList<HostSidebarPanelDescriptor> hostSidebarPanels = [];
            try { hostSidebarPanels = await client.SidebarPanelsAsync(cancellationToken).ConfigureAwait(false); }
            catch { }

            lock (_hostStateGate)
            {
                _hostExtensions = extensions;
                _hostSchedulesAvailable = schedulesAvailable;
                _hostDiagrams = diagrams;
            }

            var mergedPanels = hostSidebarPanels.Select(ToSidebarDescriptor).ToList();
            lock (_hostStateGate)
            {
                if (_surfaceSnapshot is { } currentSurface)
                {
                    foreach (var dyn in currentSurface.Panels)
                    {
                        if (dyn.Source == SidebarPanelSource.HostExtension &&
                            !mergedPanels.Any(p => string.Equals(p.Id, dyn.Id, StringComparison.OrdinalIgnoreCase)))
                            mergedPanels.Add(dyn);
                    }
                }
            }
            Runtime.SidebarPanels.ReplaceHostPanels(mergedPanels);
            await Runtime.ReloadStateAsync(cancellationToken).ConfigureAwait(false);
            StateChanged?.Invoke();
            return true;
        }
        finally { _syncGate.Release(); }
    }

    internal void BindSurfaceCallbacks(
        Func<HostSurfaceActionArgs, CancellationToken, Task<SurfaceMutationResult>>? runAction,
        Func<SurfaceCommand, CancellationToken, Task<SurfaceMutationResult>>? executeCommand)
    {
        lock (_hostStateGate)
        {
            _runSurfaceAction = runAction;
            _executeSurfaceCommand = executeCommand;
        }
    }

    internal void AcceptSurfaceSnapshot(HostSurfaceStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_hostStateGate) _surfaceSnapshot = snapshot;
        var hostPanels = snapshot.Panels
            .Where(p => p.Source == SidebarPanelSource.HostExtension)
            .ToArray();
        Runtime.SidebarPanels.ReplaceHostPanels(hostPanels);
        SurfaceSnapshotChanged?.Invoke();
        SidebarStateChanged?.Invoke();
    }

    internal (MetaSurfaceSpec? Spec, MetaSurfaceSnapshot? Snapshot, SurfaceControlConfig? Controls) ResolveSurface(string surfaceId)
    {
        HostSurfaceStateSnapshot? snap;
        lock (_hostStateGate) snap = _surfaceSnapshot;
        if (snap is null) return (null, null, null);
        var spec = snap.Surfaces.FirstOrDefault(s => string.Equals(s.Id, surfaceId, StringComparison.OrdinalIgnoreCase));
        snap.Snapshots.TryGetValue(spec?.Id ?? surfaceId, out var evaluated);
        return (spec, evaluated, snap.Controls);
    }

    internal Task<SurfaceMutationResult> RunSurfaceActionAsync(string surfaceId, string actionId,
        string? value = null, string[]? values = null, CancellationToken ct = default)
    {
        Func<HostSurfaceActionArgs, CancellationToken, Task<SurfaceMutationResult>>? runner;
        lock (_hostStateGate) runner = _runSurfaceAction;
        if (runner is null)
            return Task.FromResult(new SurfaceMutationResult(false, "当前会话未连接宿主元界面服务。"));
        return runner(new HostSurfaceActionArgs(surfaceId, actionId, value, values), ct);
    }

    internal Task<SurfaceMutationResult> ExecuteSurfaceCommandAsync(SurfaceCommand command, CancellationToken ct = default)
    {
        Func<SurfaceCommand, CancellationToken, Task<SurfaceMutationResult>>? exec;
        lock (_hostStateGate) exec = _executeSurfaceCommand;
        if (exec is null)
            return Task.FromResult(new SurfaceMutationResult(false, "当前会话未连接宿主元界面服务。"));
        return exec(command, ct);
    }

    internal PermissionLockStore CreateSurfaceLockStore(string? projectRoot = null) =>
        new(_dataRoot, projectRoot);

    /// <summary>
    /// 合并 <c>FumoHost</c> 无头状态与本地 <c>faces.app</c> 状态后的统一扩展快照。
    /// 宿主在线时以宿主为无头扩展的唯一事实源；宿主离线（预览/自测）时回退到本地目录与 <c>extensions.json</c>（零文件监视）。
    /// </summary>
    public IReadOnlyList<ExtensionStatus> ListExtensions()
    {
        HostExtensionsSnapshot? hostSnap;
        lock (_hostStateGate) hostSnap = _hostExtensions;
        var hostById = hostSnap?.Extensions.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var local = Runtime.List();
        var merged = new List<ExtensionStatus>(local.Count);
        foreach (var status in local)
        {
            var hasFace = status.Manifest.FaceAssembly(ExtensionFaces.App) is not null;
            var hasFumo = status.Manifest.Fumo is not null;
            if (!hasFumo)
            {
                merged.Add(status);
                continue;
            }

            if (hostById is not null && hostById.TryGetValue(status.Id, out var remote))
            {
                ExtensionPhase phase;
                string? error;
                if (hasFace)
                {
                    if (status.Phase == ExtensionPhase.Failed)
                    {
                        phase = ExtensionPhase.Failed;
                        error = status.Error;
                    }
                    else if (remote.Phase == ExtensionPhase.Failed)
                    {
                        phase = ExtensionPhase.Failed;
                        error = remote.Error;
                    }
                    else if (!remote.Enabled)
                    {
                        phase = ExtensionPhase.Disabled;
                        error = null;
                    }
                    else
                    {
                        phase = status.Phase == ExtensionPhase.Active && remote.Phase == ExtensionPhase.Active
                            ? ExtensionPhase.Active
                            : status.Phase == ExtensionPhase.Active
                                ? remote.Phase
                                : status.Phase;
                        error = status.Error ?? remote.Error;
                    }
                }
                else
                {
                    phase = remote.Phase;
                    error = remote.Error;
                }
                merged.Add(new ExtensionStatus(status.Package, remote.Enabled, remote.ExplicitChoice, status.Offered, phase, error));
                continue;
            }

            // 宿主未连接（离线预览或无头自测）：按本地目录与 extensions.json 如实投影，不声称在 App 内激活了 fumo 部件。
            if (!hasFace)
            {
                var phase = !status.Offered ? ExtensionPhase.Unavailable
                    : status.Enabled ? ExtensionPhase.Active
                    : ExtensionPhase.Disabled;
                merged.Add(status with { Phase = phase });
            }
            else
            {
                merged.Add(status);
            }
        }
        return merged;
    }

    public ExtensionStatus? GetExtensionStatus(string id) =>
        ListExtensions().FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    public bool IsExtensionAvailable(string id) =>
        GetExtensionStatus(id) is { Enabled: true, Offered: true, Phase: not ExtensionPhase.Failed };

    public async Task SetExtensionEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default)
    {
        var synced = await TryMutateHostAsync(
            client => client.SetExtensionEnabledAsync(id, enabled, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!synced)
            await Runtime.SetEnabledAsync(id, enabled, cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    public async Task SetExtensionLockedAsync(string id, bool locked, CancellationToken cancellationToken = default)
    {
        var synced = await TryMutateHostAsync(
            client => client.SetExtensionLockedAsync(id, locked, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!synced)
            await Runtime.SetLockedAsync(id, locked, cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    public async Task ResetExtensionAsync(string id, CancellationToken cancellationToken = default)
    {
        var synced = await TryMutateHostAsync(
            client => client.ResetExtensionAsync(id, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!synced)
            await Runtime.ResetAsync(id, cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    public async Task RetryExtensionAsync(string id, CancellationToken cancellationToken = default)
    {
        var synced = await TryMutateHostAsync(
            client => client.RetryExtensionAsync(id, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        await Runtime.RetryAsync(id, cancellationToken).ConfigureAwait(false);
        if (synced) await SyncWithHostAsync(startHost: false, cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    private async Task<bool> TryMutateHostAsync(Func<RemoteHostClient, Task<HostExtensionsSnapshot>> action,
        CancellationToken cancellationToken)
    {
        if (Program.SelfTestMode) return false;
        try
        {
            var snap = await action(_hostClient).ConfigureAwait(false);
            lock (_hostStateGate) _hostExtensions = snap;
            await Runtime.ReloadStateAsync(cancellationToken).ConfigureAwait(false);
            await SyncWithHostAsync(startHost: false, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HostUnavailableException or TimeoutException)
        {
            return false;
        }
    }

    public IDisposable AttachBrowserBridge(BrowserUseBridge bridge) => _browserBridge.Attach(bridge);

    public async ValueTask ReleaseAsync()
    {
        bool shouldDispose;
        lock (PoolGate)
        {
            if (_references > 0) _references--;
            shouldDispose = _references == 0;
            if (shouldDispose)
            {
                if (Pool.TryGetValue(_dataRoot, out var existing) && ReferenceEquals(existing, this))
                    Pool.Remove(_dataRoot);
                if (ReferenceEquals(s_current, this))
                    s_current = Pool.Values.LastOrDefault(h => !h._disposed);
            }
        }
        if (shouldDispose) await DisposeAsync().ConfigureAwait(false);
    }

    public static async ValueTask DisposeAllAsync()
    {
        AppExtensionHost[] all;
        lock (PoolGate)
        {
            all = Pool.Values.ToArray();
            Pool.Clear();
            s_current = null;
        }
        foreach (var host in all)
        {
            try { await host.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            for (var i = _provided.Count - 1; i >= 0; i--)
            {
                try { await _provided[i].DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
            _provided.Clear();
            await Runtime.DisposeAsync().ConfigureAwait(false);
        }
        finally { _startGate.Release(); }
    }

    private sealed class SwitchableBrowserUseBridge : BrowserUseBridge
    {
        private readonly object _gate = new();
        private readonly List<BrowserUseBridge> _stack = [];

        public IDisposable Attach(BrowserUseBridge bridge)
        {
            lock (_gate) _stack.Add(bridge);
            return new DetachHandle(() => { lock (_gate) _stack.Remove(bridge); });
        }

        private BrowserUseBridge? Active()
        {
            lock (_gate) return _stack.Count > 0 ? _stack[^1] : null;
        }

        public override Task<string?> CallCdpAsync(string method, string parametersJson, CancellationToken cancellationToken = default) =>
            Active()?.CallCdpAsync(method, parametersJson, cancellationToken)
            ?? Task.FromResult<string?>("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string?> EvaluateAsync(string javaScript, CancellationToken cancellationToken = default) =>
            Active()?.EvaluateAsync(javaScript, cancellationToken)
            ?? Task.FromResult<string?>("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<bool> NavigateAsync(string url, CancellationToken cancellationToken = default) =>
            Active()?.NavigateAsync(url, cancellationToken) ?? Task.FromResult(false);

        public override Task<string> ClickAsync(string selector, CancellationToken cancellationToken = default) =>
            Active()?.ClickAsync(selector, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> TypeAsync(string selector, string text, bool clear, CancellationToken cancellationToken = default) =>
            Active()?.TypeAsync(selector, text, clear, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> ScreenshotAsync(string? format = null, CancellationToken cancellationToken = default) =>
            Active()?.ScreenshotAsync(format, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> GetStateAsync(CancellationToken cancellationToken = default) =>
            Active()?.GetStateAsync(cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> ScrollAsync(int deltaX, int deltaY, CancellationToken cancellationToken = default) =>
            Active()?.ScrollAsync(deltaX, deltaY, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> HoverAsync(string selector, CancellationToken cancellationToken = default) =>
            Active()?.HoverAsync(selector, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> KeyAsync(string key, string? selector = null, bool ctrl = false, bool shift = false,
            bool alt = false, bool meta = false, CancellationToken cancellationToken = default) =>
            Active()?.KeyAsync(key, selector, ctrl, shift, alt, meta, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> SelectAsync(string selector, string value, CancellationToken cancellationToken = default) =>
            Active()?.SelectAsync(selector, value, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> WaitAsync(string selector, int timeoutMs, CancellationToken cancellationToken = default) =>
            Active()?.WaitAsync(selector, timeoutMs, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");

        public override Task<string> GetDomAsync(string? selector, int maxText, int maxHtml, CancellationToken cancellationToken = default) =>
            Active()?.GetDomAsync(selector, maxText, maxHtml, cancellationToken) ?? Task.FromResult("{\"error\":\"内置浏览器桥尚未就绪。\"}");
    }

    private sealed class DetachHandle(Action detach) : IDisposable
    {
        private Action? _detach = detach;
        public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
    }
}
