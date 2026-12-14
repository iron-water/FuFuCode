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
    private IAsyncDisposable? _sidebarStateLease;
    private IDisposable? _coreSessionsRegistration;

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
        Remote = new RemoteSessionOptions(layout, "fui") { ConversationHook = true, CheckpointsMode = checkpointsMode, StartHost = StartHostForTesting };
        Host = new RemoteHostClient(Remote);
        Interaction = new FuiExtensionInteraction();
        Extensions = new ExtensionRuntime(new()
        {
            DataRoot = layout.Root,
            Face = ExtensionFaces.Fui,
            Factories = ExtensionFactoriesForTesting,
            Interaction = () => Interaction,
            // 无头常驻扩展（定时任务、工具、后端等）统一在 FumoHost 中激活（H5）；
            // FUI 进程激活声明了 faces.fui 的扩展与图表渲染扩展，同时经 Host.SidebarPanelsAsync 汇聚 FumoHost 侧栏面板。
            ActivationFilter = ExtensionFactoriesForTesting is not null
                ? null
                : pkg => pkg.Manifest.FaceAssembly(ExtensionFaces.Fui) is not null ||
                         string.Equals(pkg.Manifest.Category, "diagram", StringComparison.OrdinalIgnoreCase),
        });
        _coreSessionsRegistration = Extensions.SidebarPanels.Register(FuiSidePanelCatalog.SessionsDescriptor);
        Extensions.Changed += OnExtensionsChanged;
    }

    public AppDataLayout Layout { get; }
    public DesktopMetadataStore Metadata { get; }
    public AppSettingsStore Settings { get; }
    public ICredentialResolver Credentials { get; }
    public RemoteSessionOptions Remote { get; }
    public RemoteHostClient Host { get; }
    public ExtensionRuntime Extensions { get; }
    public FuiExtensionInteraction Interaction { get; }

    public IDisposable AttachSidebarStateProvider(ISidebarSessionStateProvider provider) =>
        _sidebarState.Attach(provider);

    public string NextTabId() => "t" + Interlocked.Increment(ref _tabSequence);

    public RemoteSessionOptions RemoteForTab(string? tabId) =>
        string.IsNullOrWhiteSpace(tabId) ? Remote : Remote with { ClientId = tabId };

    public async Task StartAsync(string projectPath, CancellationToken cancellationToken)
    {
        _sidebarStateLease = await Extensions.ProvideAsync<ISidebarSessionStateProvider>(_sidebarState, cancellationToken)
            .ConfigureAwait(false);
        await Extensions.StartAsync(projectPath, cancellationToken).ConfigureAwait(false);
        FuiDiagramHost.Default.Attach(Extensions);
        await SyncHostSidebarPanelsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SyncHostSidebarPanelsAsync(CancellationToken cancellationToken = default)
    {
        if (ExtensionFactoriesForTesting is not null) return;
        try
        {
            var client = new RemoteHostClient(Remote with { StartHost = false });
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
        catch (Exception ex) when (ex is HostUnavailableException or HostRequestException or TimeoutException or OperationCanceledException)
        {
            // 宿主未就绪或离线测试时保持现有本地注册项
        }
    }

    private void OnExtensionsChanged()
    {
        if (ExtensionFactoriesForTesting is not null) return;
        _ = Task.Run(() => SyncHostSidebarPanelsAsync(CancellationToken.None));
    }

    public void Retain() => Interlocked.Increment(ref _references);

    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        Extensions.Changed -= OnExtensionsChanged;
        _coreSessionsRegistration?.Dispose();
        _coreSessionsRegistration = null;
        Interaction.DetachAll();
        FuiDiagramHost.Default.Detach(Extensions);
        if (_sidebarStateLease is not null)
        {
            await _sidebarStateLease.DisposeAsync().ConfigureAwait(false);
            _sidebarStateLease = null;
        }
        await Extensions.DisposeAsync().ConfigureAwait(false);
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
}
