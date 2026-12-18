using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>
/// FUI 进程里与具体会话无关的部分：数据根、元数据与全局设置（会话目录、草稿、标题标记这类元数据），
/// 连接宿主的选项，以及本进程的扩展运行时（扩展管理、侧栏注册表、图表渲染与扩展交互）。会话只由 FumoHost 持有。
/// 打开者持有一个临时引用，每个打开的会话再各持一个。
/// </summary>
internal sealed class FumoClientRuntime
{
    private int _references = 1;
    private int _tabSequence;
    private readonly SwitchableSidebarStateProvider _sidebarState = new();
    private readonly SwitchableSessionHostService _sessionHost = new();
    private IAsyncDisposable? _sidebarStateLease;
    private IAsyncDisposable? _sessionHostLease;
    private readonly SemaphoreSlim _syncExtensions = new(1, 1);
    private volatile IReadOnlyDictionary<string, HostExtension>? _hostExtensionStates;
    public IReadOnlyDictionary<string, HostExtension>? HostExtensionStates => _hostExtensionStates;

    /// <summary>测试接缝：按扩展 ID 注入内存夹具，不加载磁盘程序集。</summary>
    internal static IReadOnlyDictionary<string, Func<IReadOnlyList<IExtension>>>? ExtensionFactoriesForTesting { get; set; }

    /// <summary>测试接缝：使用进程内宿主并测试宿主重启时关掉自动拉起外部进程，避免与新进程内宿主争锁。</summary>
    internal static bool StartHostForTesting { get; set; } = true;

    public FumoClientRuntime(AppDataLayout layout, string? checkpointsMode = null)
    {
        Layout = layout;
        Metadata = new DesktopMetadataStore(layout);
        Settings = new AppSettingsStore(layout);
        Credentials = new LocalMagpieCredentialResolver(layout);
        Remote = new RemoteSessionOptions(layout, "fui") { ConversationHook = false, CheckpointsMode = checkpointsMode, StartHost = StartHostForTesting };
        Host = new RemoteHostClient(Remote);
        Teams = new RemoteTeamClient(Remote);
        Surfaces = new RemoteSurfaceClient(Remote);
        Interaction = new FuiExtensionInteraction();
        var factories = ExtensionFactoriesForTesting;
        if (factories is null) _hostExtensionStates = new Dictionary<string, HostExtension>(StringComparer.OrdinalIgnoreCase);
        Extensions = new ExtensionRuntime(new()
        {
            DataRoot = layout.Root,
            Face = ExtensionFaces.Fui,
            Factories = factories,
            Interaction = () => Interaction,
            // 正式客户端只加载端部件；混合扩展也不再本地执行其 fumo DLL。内存夹具保留完整生命周期。
            LoadFumoParts = factories is not null,
            ActivationFilter = factories is not null ? null : pkg => pkg.Manifest.FaceAssembly(ExtensionFaces.Fui) is not null,
        });
    }

    public AppDataLayout Layout { get; }
    public DesktopMetadataStore Metadata { get; }
    public AppSettingsStore Settings { get; }
    public ICredentialResolver Credentials { get; }
    public RemoteSessionOptions Remote { get; }
    public RemoteHostClient Host { get; }
    public RemoteTeamClient Teams { get; }
    public RemoteSurfaceClient Surfaces { get; }
    public ExtensionRuntime Extensions { get; }
    public FuiExtensionInteraction Interaction { get; }

    public IDisposable AttachSidebarStateProvider(ISidebarSessionStateProvider provider) =>
        _sidebarState.Attach(provider);

    public IDisposable AttachSessionHostService(ISessionHostService service) =>
        _sessionHost.Attach(service);

    public string NextTabId() => "t" + Interlocked.Increment(ref _tabSequence);

    public RemoteSessionOptions RemoteForTab(string? tabId) =>
        string.IsNullOrWhiteSpace(tabId) ? Remote : Remote with { ClientId = tabId };

    public async Task StartAsync(string projectPath, CancellationToken cancellationToken)
    {
        _sidebarStateLease = await Extensions.ProvideAsync<ISidebarSessionStateProvider>(_sidebarState, cancellationToken)
            .ConfigureAwait(false);
        _sessionHostLease = await Extensions.ProvideAsync<ISessionHostService>(_sessionHost, cancellationToken)
            .ConfigureAwait(false);
        await Extensions.StartAsync(projectPath, cancellationToken).ConfigureAwait(false);
        FuiDiagramHost.Default.Attach(Extensions);
        Extensions.Changed += OnExtensionsChanged;
        // 首次同步在 RemoteSession.Open/Create 后执行；此前 FumoHost 可能尚未启动。
    }

    public async Task SyncHostExtensionsAsync(CancellationToken cancellationToken = default)
    {
        if (_hostExtensionStates is null) return;
        await _syncExtensions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _references) == 0) return;
            var client = new RemoteHostClient(Remote with { StartHost = false });
            var snapshot = await client.ListExtensionsAsync(cancellationToken).ConfigureAwait(false);
            _hostExtensionStates = snapshot.Extensions.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
            var formats = await client.DiagramsAsync(cancellationToken).ConfigureAwait(false);
            FuiDiagramHost.Default.SetHostRenderers(Extensions, formats, client.RenderDiagramAsync);
            var remotePanels = await client.SidebarPanelsAsync(cancellationToken).ConfigureAwait(false);
            var descriptors = remotePanels.Select(p => new SidebarPanelDescriptor(
                Id: p.PanelId,
                Title: p.Title,
                ShortTitle: p.ShortTitle,
                Icon: p.Icon,
                AppIconKey: p.AppIconKey,
                DefaultZone: p.DefaultZone,
                Order: p.Order,
                Source: SidebarPanelSource.HostExtension,
                ExtensionId: p.ExtensionId,
                FullscreenCommand: p.FullscreenCommand,
                Aliases: p.Aliases)).ToArray();
            Extensions.SidebarPanels.ReplaceHostPanels(descriptors);
        }
        catch (Exception ex) when (ex is HostUnavailableException or HostRequestException or TimeoutException)
        {
            // 连接恢复后重取宿主声明，不通过加载本地无头 DLL 兜底。
        }
        finally { _syncExtensions.Release(); }
    }

    internal void OnExtensionsChanged()
    {
        if (_hostExtensionStates is null) return;
        _ = Task.Run(() => SyncHostExtensionsAsync());
    }

    public void Retain() => Interlocked.Increment(ref _references);

    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        Extensions.Changed -= OnExtensionsChanged;
        Interaction.DetachAll();
        FuiDiagramHost.Default.Detach(Extensions);
        if (_sidebarStateLease is not null)
        {
            await _sidebarStateLease.DisposeAsync().ConfigureAwait(false);
            _sidebarStateLease = null;
        }
        if (_sessionHostLease is not null)
        {
            await _sessionHostLease.DisposeAsync().ConfigureAwait(false);
            _sessionHostLease = null;
        }
        try { await Extensions.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            await Surfaces.DisposeAsync().ConfigureAwait(false);
            await Teams.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class SwitchableSidebarStateProvider : ISidebarSessionStateProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ISidebarSessionStateProvider> _stack = [];

        public event Action? Changed;

        public IDisposable Attach(ISidebarSessionStateProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            lock (_gate) _stack.Add(provider);
            provider.Changed += ForwardChanged;
            Changed?.Invoke();
            return new DetachHandle(() =>
            {
                provider.Changed -= ForwardChanged;
                lock (_gate) _stack.Remove(provider);
                Changed?.Invoke();
            });
        }

        private void ForwardChanged() => Changed?.Invoke();

        private ISidebarSessionStateProvider? Active()
        {
            lock (_gate) return _stack.Count > 0 ? _stack[^1] : null;
        }

        public SidebarSessionSnapshot ReadSnapshot() =>
            Active()?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;

        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default) =>
            Active() is { } active
                ? active.ExecuteActionAsync(actionId, cancellationToken)
                : ValueTask.FromResult(string.Empty);

        private sealed class DetachHandle(Action detach) : IDisposable
        {
            private Action? _detach = detach;
            public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
        }
    }

    private sealed class SwitchableSessionHostService : ISessionHostService
    {
        private readonly Lock _gate = new();
        private readonly List<ISessionHostService> _stack = [];

        public event Action? Changed;

        public IDisposable Attach(ISessionHostService service)
        {
            ArgumentNullException.ThrowIfNull(service);
            lock (_gate) _stack.Add(service);
            service.Changed += ForwardChanged;
            Changed?.Invoke();
            return new DetachHandle(() =>
            {
                service.Changed -= ForwardChanged;
                lock (_gate) _stack.Remove(service);
                Changed?.Invoke();
            });
        }

        private void ForwardChanged() => Changed?.Invoke();

        private ISessionHostService? Active()
        {
            lock (_gate) return _stack.Count > 0 ? _stack[^1] : null;
        }

        public SessionHostSnapshot ReadSnapshot() => Active()?.ReadSnapshot() ?? SessionHostSnapshot.Empty;

        public Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default) =>
            Active()?.NewSessionAsync(name, cancellationToken) ?? Task.FromResult<string?>(null);

        public Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Active()?.SwitchSessionAsync(sessionId, cancellationToken) ?? Task.CompletedTask;

        public Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default) =>
            Active()?.RenameSessionAsync(sessionId, newTitle, cancellationToken) ?? Task.CompletedTask;

        public Task ForkCurrentAsync(CancellationToken cancellationToken = default) =>
            Active()?.ForkCurrentAsync(cancellationToken) ?? Task.CompletedTask;

        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Active()?.DeleteSessionAsync(sessionId, cancellationToken) ?? Task.CompletedTask;

        private sealed class DetachHandle(Action detach) : IDisposable
        {
            private Action? _detach = detach;
            public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
        }
    }
}
