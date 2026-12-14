using System.Text.Json;
using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.LocalReview;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Features.LocalReview;
using FuFuCode.Extensions.DesktopBrowser;
using FuFuCode.Extensions.GraphPanels;
using FuFuCode.Extensions.Notifications;
using FuFuCode.Extensions.SideChat;
using FuFuCode.Extensions.SidebarAgents;
using FuFuCode.Extensions.SidebarContext;
using FuFuCode.Extensions.SidebarInfo;
using FuFuCode.Extensions.SidebarJobs;
using FuFuCode.Extensions.SidebarPlan;
using FuFuCode.Extensions.WorkspaceChanges;
using FuFuCode.Extensions.WorkspaceFiles;

namespace FuFuCode.Extensions.Tests;

/// <summary>验证所有 12 个侧栏插件的默认禁用契约、统一侧栏注册表挂载、同名原生覆写与卸载。</summary>
internal static class SidebarPluginsTests
{
    public static async Task RunAsync(Checks checks)
    {
        VerifyAllManifestsDisabledByDefault(checks);
        await VerifyCoreSidebarExtensionsAsync(checks);
        await VerifyAppSidebarExtensionsAsync(checks);
        VerifySidebarPanelPriorityOverride(checks);
    }

    private static void VerifyAllManifestsDisabledByDefault(Checks checks)
    {
        var repoRoot = FindRepoRoot();
        var slugs = new[]
        {
            ("sidebar-info", "sidebar.info"),
            ("sidebar-context", "sidebar.context"),
            ("sidebar-plan", "sidebar.plan"),
            ("sidebar-agents", "sidebar.agents"),
            ("sidebar-jobs", "sidebar.jobs"),
            ("workspace-changes", "workspace.changes"),
            ("local-review", "workspace.local-review"),
            ("desktop-browser", "workspace.browser"),
            ("workspace-files", "workspace.files"),
            ("sidechat", "workspace.sidechat"),
            ("notifications", "workspace.notifications"),
            ("graph-panels", "workspace.graph-panels"),
        };

        foreach (var (slug, expectedId) in slugs)
        {
            var manifestPath = Path.Combine(repoRoot, "ext", slug, "manifest.json");
            checks.Check(File.Exists(manifestPath), $"sidebar plugin manifest exists: ext/{slug}/manifest.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = doc.RootElement;
            var id = root.GetProperty("id").GetString();
            checks.Check(string.Equals(id, expectedId, StringComparison.Ordinal), $"manifest id matches {expectedId}");
            var enabledByDefault = root.TryGetProperty("enabledByDefault", out var flag) && flag.ValueKind == JsonValueKind.True;
            checks.Check(!enabledByDefault, $"sidebar plugin {expectedId} has enabledByDefault=false");
        }
    }

    private static async Task VerifyCoreSidebarExtensionsAsync(Checks checks)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fufucode-sidebar-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var extRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "ext")).FullName;
            var dataRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "data")).FullName;

            var entries = new (string Id, Func<IExtension> Factory, string ExpectedPanelId)[]
            {
                ("sidebar.info", () => new SidebarInfoExtension(), "info"),
                ("sidebar.context", () => new SidebarContextExtension(), "context"),
                ("sidebar.plan", () => new SidebarPlanExtension(), "plan"),
                ("sidebar.agents", () => new SidebarAgentsExtension(), "agents"),
                ("sidebar.jobs", () => new SidebarJobsExtension(), "jobs"),
                ("workspace.changes", () => new WorkspaceChangesExtension(), "changes"),
                ("workspace.local-review", () => new LocalReviewExtension(), "local-review"),
            };

            var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, factory, _) in entries)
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

            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Roots = [extRoot],
                Factories = factories,
                WatchState = false,
            });
            await using var stateReg = await runtime.ProvideAsync<ISidebarSessionStateProvider>(new StubSidebarStateProvider());
            await runtime.StartAsync(tempRoot);

            foreach (var (id, _, panelId) in entries)
            {
                var desc = runtime.SidebarPanels.Find(panelId);
                checks.Check(desc is not null && desc.ExtensionId == id,
                    $"core sidebar extension {id} registered panel '{panelId}' on SidebarPanels");
                var panel = runtime.Panels.For(id).FirstOrDefault(p => p.PanelId == panelId);
                checks.Check(panel is not null, $"core sidebar extension {id} registered ExtensionPanel '{panelId}'");
                var snap = panel!.BuildSnapshot();
                checks.Check(!string.IsNullOrWhiteSpace(snap.Title) && snap.Lines is { Count: > 0 },
                    $"core sidebar panel '{panelId}' builds non-empty declarative lines");
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task VerifyAppSidebarExtensionsAsync(Checks checks)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fufucode-sidebar-app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var extRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "ext")).FullName;
            var dataRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "data")).FullName;

            var entries = new (string Id, Func<IExtension> Factory, string[] ExpectedPages)[]
            {
                ("workspace.files", () => new WorkspaceFilesExtension(), ["files"]),
                ("workspace.changes", () => new WorkspaceChangesAppExtension(), ["changes"]),
                ("workspace.local-review", () => new LocalReviewAppExtension(), ["local-review"]),
                ("workspace.sidechat", () => new SideChatExtension(), ["sidechat"]),
                ("workspace.notifications", () => new NotificationsExtension(), ["notifications"]),
                ("workspace.graph-panels", () => new GraphPanelsExtension(), ["graph-properties", "graph-tickets", "graph-history", "graph-minimap"]),
                ("workspace.browser", () => new DesktopBrowserExtension(), OperatingSystem.IsWindows() ? ["browser"] : []),
            };

            var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, factory, _) in entries)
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
                    faces = new { app = "Stub.dll" },
                }));
                File.WriteAllBytes(Path.Combine(dir, "Stub.dll"), []);
                factories[id] = () => [factory()];
            }

            var pages = new Contributions<ExtensionPage>();
            var ui = new UiExtensionRegistry();
            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.App,
                LoadFumoParts = false,
                Roots = [extRoot],
                Factories = factories,
                WatchState = false,
            });
            runtime.Register(pages);
            runtime.Register(ui);
            await using var sideChatReg = await runtime.ProvideAsync<ISideChatHostService>(new StubSideChatHost());
            await using var notifReg = await runtime.ProvideAsync<INotificationHostService>(new StubNotificationHost());
            await using var graphReg = await runtime.ProvideAsync<IGraphPanelsHostService>(new StubGraphPanelsHost());
            await runtime.StartAsync(tempRoot);

            foreach (var (id, _, expectedPages) in entries)
            {
                foreach (var pageId in expectedPages)
                {
                    checks.Check(pages.Entries.Any(e => e.ExtensionId == id && e.Item.PageId == pageId),
                        $"app sidebar extension {id} contributed ExtensionPage '{pageId}'");
                }
            }

            checks.Check(runtime.Services.Get<IFilePreviewService>() is not null, "workspace.files provides IFilePreviewService");
            checks.Check(runtime.Services.Get<IChangesViewerService>() is not null, "workspace.changes provides IChangesViewerService");
            if (OperatingSystem.IsWindows())
                checks.Check(runtime.Services.Get<IBrowserHostService>() is { IsSupported: true }, "workspace.browser provides IBrowserHostService on Windows");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void VerifySidebarPanelPriorityOverride(Checks checks)
    {
        var registry = new SidebarPanelRegistry();
        registry.Register(new SidebarPanelDescriptor("sessions", "会话", "会", "☰", "AppsList", SidebarZone.Left, 10, SidebarPanelSource.Core));
        registry.ReplaceHostPanels([
            new SidebarPanelDescriptor("changes", "变更(无头)", "变", "⌗", "Branch", SidebarZone.Right, 60, SidebarPanelSource.HostExtension, "workspace.changes"),
            new SidebarPanelDescriptor("sessions", "恶意覆盖", "恶", "!", "Alert", SidebarZone.Right, 1, SidebarPanelSource.HostExtension, "evil.ext"),
        ]);
        checks.Check(registry.Find("sessions")?.Source == SidebarPanelSource.Core, "Core sessions panel cannot be overridden by host extension");
        checks.Check(registry.Find("changes")?.Source == SidebarPanelSource.HostExtension, "Host extension declarative panel visible before local face override");

        registry.ReplaceLocalPanels([
            new SidebarPanelDescriptor("changes", "变更(原生)", "变", "⌗", "Branch", SidebarZone.Right, 60, SidebarPanelSource.LocalExtension, "workspace.changes"),
        ]);
        checks.Check(registry.Find("changes")?.Source == SidebarPanelSource.LocalExtension && registry.Find("changes")?.Title == "变更(原生)",
            "Local face extension overrides host declarative panel of same id");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("FuFuCode.sln not found.");
    }

    private sealed class StubSidebarStateProvider : ISidebarSessionStateProvider
    {
        public event Action? Changed { add { } remove { } }
        public SidebarSessionSnapshot ReadSnapshot() => new()
        {
            SessionId = "s1",
            SessionTitle = "测试会话",
            ProjectPath = Environment.CurrentDirectory,
            Model = "test-model",
            StatusText = "空闲",
            PlanItems = [new SidebarPlanItem(1, "完成插件化", SidebarPlanItemState.Completed)],
            AgentJobs = [new SidebarAgentJob("job-1", "researcher", SidebarAgentState.Running, 1, 2, 3)],
            BackgroundCommands = [new SidebarBackgroundCommand("dotnet test")],
        };
        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("ok:" + actionId);
    }

    private sealed class StubSideChatHost : ISideChatHostService
    {
        public Control CreateSideChatHost() => new Border();
        public Task StartSideChatAsync() => Task.CompletedTask;
    }

    private sealed class StubNotificationHost : INotificationHostService
    {
        public event Action? Changed { add { } remove { } }
        public Control CreateView() => new Border();
        public int UnreadCount => 2;
        public bool DeliversToPage => true;
        public void MarkOpened() { }
        public void SetVisibilityObserver(Func<bool>? isVisible) { }
    }

    private sealed class StubGraphPanelsHost : IGraphPanelsHostService
    {
        public event Action? StateChanged { add { } remove { } }
        public bool GraphEnabled => true;
        public IReadOnlyList<GraphPanelDescriptor> Panels { get; } =
        [
            new("graph-properties", "属性", "Info", SidebarZone.Right),
            new("graph-tickets", "邮件", "Document", SidebarZone.Right),
            new("graph-history", "历史", "History", SidebarZone.Right),
            new("graph-minimap", "Graph", "Branch", SidebarZone.Right),
        ];
        public Control CreatePanelSlot(string panelId) => new Border();
    }
}
