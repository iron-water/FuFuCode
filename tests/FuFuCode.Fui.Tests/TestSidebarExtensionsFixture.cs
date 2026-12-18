using System.Text.Json;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.SidebarContext;
using FuFuCode.Extensions.SidebarInfo;
using FuFuCode.Extensions.SidebarPlan;
using FuFuCode.Extensions.SidebarSessions;

namespace FuFuCode.Fui.Tests;

/// <summary>
/// FUI 侧栏集成夹具：用真实的 4 个无头侧栏插件构造进程内 <see cref="ExtensionRuntime"/>，
/// 供测试会话实现 <see cref="IFuiExtensionSession"/> 并端到端验证声明式侧栏管线。
/// </summary>
internal sealed class TestSidebarExtensionsFixture : IAsyncDisposable
{
    private readonly string _root;
    private readonly SwitchableStateProvider _stateProvider = new();
    private IAsyncDisposable? _stateReg;

    private TestSidebarExtensionsFixture(string root, ExtensionRuntime runtime)
    {
        _root = root;
        Runtime = runtime;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        };
    }

    public ExtensionRuntime Runtime { get; }

    public IDisposable AttachStateProvider(ISidebarSessionStateProvider provider) => _stateProvider.Attach(provider);

    public static TestSidebarExtensionsFixture Create() => Create(sessionHost: null, enableSessions: true);

    public static TestSidebarExtensionsFixture Create(ISessionHostService? sessionHost, bool enableSessions = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "fui-sidebar-fixture-" + Guid.NewGuid().ToString("N"));
        var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
        var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;

        var entries = new List<(string Id, Func<IExtension> Factory)>
        {
            ("sidebar.info", () => new SidebarInfoExtension()),
            ("sidebar.context", () => new SidebarContextExtension()),
            ("sidebar.plan", () => new SidebarPlanExtension()),
        };
        if (enableSessions)
            entries.Insert(0, ("sidebar.sessions", () => new SidebarSessionsExtension()));

        var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, factory) in entries)
        {
            var dir = Directory.CreateDirectory(Path.Combine(extRoot, id)).FullName;
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new
            {
                sdk = 2,
                id,
                version = "2.0.0",
                name = id,
                category = "workspace",
                enabledByDefault = true,
                fumo = "Stub.dll",
            }));
            File.WriteAllBytes(Path.Combine(dir, "Stub.dll"), []);
            factories[id] = () => [factory()];
        }

        var runtime = new ExtensionRuntime(new()
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            Factories = factories,
            WatchState = false,
        });

        var fixture = new TestSidebarExtensionsFixture(root, runtime);
        fixture._sessionReg = runtime.ProvideAsync<ISessionHostService>(sessionHost ?? new StubSessionHost()).GetAwaiter().GetResult();
        fixture._stateReg = runtime.ProvideAsync<ISidebarSessionStateProvider>(fixture._stateProvider).GetAwaiter().GetResult();
        runtime.StartAsync(Environment.CurrentDirectory).GetAwaiter().GetResult();
        return fixture;
    }

    private IAsyncDisposable? _sessionReg;

    public async ValueTask DisposeAsync()
    {
        if (_sessionReg is not null)
        {
            try { await _sessionReg.DisposeAsync().ConfigureAwait(false); } catch { }
            _sessionReg = null;
        }
        if (_stateReg is not null)
        {
            try { await _stateReg.DisposeAsync().ConfigureAwait(false); } catch { }
            _stateReg = null;
        }
        try { await Runtime.DisposeAsync().ConfigureAwait(false); } catch { }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class SwitchableStateProvider : ISidebarSessionStateProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ISidebarSessionStateProvider> _stack = [];
        public event Action? Changed;

        public IDisposable Attach(ISidebarSessionStateProvider provider)
        {
            lock (_gate) _stack.Add(provider);
            Changed?.Invoke();
            return new Detach(() =>
            {
                lock (_gate) _stack.Remove(provider);
                Changed?.Invoke();
            });
        }

        private ISidebarSessionStateProvider? Active()
        {
            lock (_gate) return _stack.Count > 0 ? _stack[^1] : null;
        }

        public SidebarSessionSnapshot ReadSnapshot() => Active()?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;

        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default) =>
            Active()?.ExecuteActionAsync(actionId, cancellationToken) ?? ValueTask.FromResult(string.Empty);

        private sealed class Detach(Action onDispose) : IDisposable
        {
            private Action? _onDispose = onDispose;
            public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
        }
    }

    private sealed class StubSessionHost : ISessionHostService
    {
        public event Action? Changed { add { } remove { } }

        public SessionHostSnapshot ReadSnapshot()
        {
            var proj = Environment.CurrentDirectory;
            var now = DateTimeOffset.UtcNow;
            var list = new List<SessionListEntry>
            {
                new("nav-session-0123456789", "主线会话", proj, now, IsCurrent: true, IsResumable: true),
            };
            for (var i = 1; i <= 5; i++)
                list.Add(new($"hist-{i}", $"历史会话 {i}", proj, now.AddMinutes(-i * 10), IsCurrent: false, IsResumable: true));
            return new(proj, "nav-session-0123456789", list);
        }

        public Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>("new");
        public Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ForkCurrentAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
