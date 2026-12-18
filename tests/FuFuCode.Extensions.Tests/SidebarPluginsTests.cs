using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Tests;

/// <summary>用真实清单和程序集验证随包默认扩展在 FUI 与 App 端的多面可见性、会谈列表与灵动岛微件接入。</summary>
internal static class SidebarPluginsTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("fufucode-sidebar-").FullName;
        try
        {
            var extRoot = Path.Combine(root, "ext");
            var sources = FindSources();
            foreach (var (slug, id) in new[]
            {
                ("diagram-drawio", "diagram.drawio"), ("diagram-plantuml", "diagram.plantuml"),
                ("antifufu", "tool.antifufu"), ("sidebar-sessions", "sidebar.sessions"),
                ("sidebar-info", "sidebar.info"), ("sidebar-context", "sidebar.context"),
                ("sidebar-plan", "sidebar.plan"), ("island-token-meter", "island.token-meter"),
            })
            {
                var source = Path.Combine(sources, slug, "manifest.json");
                var manifest = ExtensionManifest.Load(source);
                checks.Equal(id, manifest.Id, $"{slug}: 真实清单标识");
                checks.Check(manifest.EnabledByDefault, $"{id}: 随包扩展默认启用");
                var target = Directory.CreateDirectory(Path.Combine(extRoot, id)).FullName;
                File.Copy(source, Path.Combine(target, "manifest.json"));
                foreach (var dll in manifest.Faces.Values.Append(manifest.Fumo).OfType<string>().Distinct())
                    File.Copy(Path.Combine(AppContext.BaseDirectory, dll), Path.Combine(target, dll));
            }

            await VerifyFuiPanelsAsync(checks, root, extRoot);
            await VerifyAppFaceAsync(checks, root, extRoot);
            VerifySidebarPanelPriorityOverride(checks);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task VerifyFuiPanelsAsync(Checks checks, string root, string extRoot)
    {
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = Path.Combine(root, "fui"), Face = ExtensionFaces.Fui, Roots = [extRoot], WatchState = false,
        });
        var state = new SidebarState();
        var sessionsHost = new StubSessionHost();
        await using var registration = await runtime.ProvideAsync<ISidebarSessionStateProvider>(state);
        await using var sessionsReg = await runtime.ProvideAsync<ISessionHostService>(sessionsHost);
        await runtime.StartAsync(root);
        foreach (var id in new[] { "diagram.drawio", "diagram.plantuml" })
            checks.Check(runtime.IsActive(id) && runtime.Diagrams.For(id).Count > 0,
                $"{id}: 开箱注册图表渲染器");
        checks.Check(!runtime.IsActive("island.token-meter") && runtime.Status("island.token-meter")?.Phase == ExtensionPhase.Unavailable,
            "仅声明 App 面的 island.token-meter 在 FUI 端不可用");
        checks.Check(runtime.SidebarPanels.All.Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(["context", "info", "plan", "sessions"]),
            "FUI 侧边栏包含显式 opt-in 的四个面板（sessions/info/context/plan）");

        var sessionsPanel = runtime.Panels.For("sidebar.sessions").Single(p => p.PanelId == "sessions");
        var sessionsSnap = sessionsPanel.BuildSnapshot();
        checks.Check(sessionsSnap.Rows.Any(r => r.Contains("主线开发", StringComparison.Ordinal)),
            "sidebar.sessions FUI 面板渲染活跃会话");
        checks.Equal("已切换到会话：历史分支", await sessionsSnap.Actions.Single(a => a.Id == "switch:s-other").ExecuteAsync(default),
            "sidebar.sessions 动作正确路由给 ISessionHostService");

        foreach (var (panelId, actionIds) in new (string, string[])[]
        {
            ("info", ["doctor", "update-check"]), ("context", ["context-refresh", "compact"]),
            ("plan", ["plan"]),
        })
        {
            var id = "sidebar." + panelId;
            var panel = runtime.Panels.For(id).Single(p => p.PanelId == panelId);
            var snap = panel.BuildSnapshot();
            checks.Check(snap.Actions.Select(a => a.Id).SequenceEqual(actionIds), $"{id}: 公开动作 ID");
            foreach (var action in snap.Actions)
                checks.Equal("ran:" + action.Id, await action.ExecuteAsync(default), $"{id}: {action.Id} 路由给宿主");
        }
        await runtime.SetEnabledAsync("sidebar.info", false);
        await runtime.RescanAsync();
        checks.Check(runtime.SidebarPanels.Find("info") is null, "显式停用优先于清单默认值");
        await runtime.ResetAsync("sidebar.info");
        checks.Check(runtime.SidebarPanels.Find("info") is not null, "重置后按默认值恢复");
    }

    private static async Task VerifyAppFaceAsync(Checks checks, string root, string extRoot)
    {
        TestUiHost.EnsureInitialized();
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = Path.Combine(root, "app"), Face = ExtensionFaces.App, LoadFumoParts = false,
            ActivationFilter = package => package.Manifest.FaceAssembly(ExtensionFaces.App) is not null,
            Roots = [extRoot], WatchState = false,
        });
        var pages = runtime.Register(new Contributions<ExtensionPage>());
        var widgets = runtime.Register(new Contributions<ExtensionIslandWidget>());
        var state = new SidebarState();
        var sessionsHost = new StubSessionHost();
        await using var stateReg = await runtime.ProvideAsync<ISidebarSessionStateProvider>(state);
        await using var sessionsReg = await runtime.ProvideAsync<ISessionHostService>(sessionsHost);
        await runtime.StartAsync(root);

        checks.Check(runtime.IsActive("sidebar.sessions") && pages.For("sidebar.sessions").Single().PageId == "sessions",
            "sidebar.sessions 在 App 端通过 Avalonia 程序集注册会话列表页");
        checks.Check(runtime.IsActive("island.token-meter") && widgets.For("island.token-meter").Single().WidgetId == "token-meter",
            "island.token-meter 在 App 端注册动态岛速率微件");
        foreach (var fuiOnly in new[] { "sidebar.info", "sidebar.context", "sidebar.plan" })
        {
            checks.Check(!runtime.IsActive(fuiOnly) && runtime.Status(fuiOnly)?.Phase == ExtensionPhase.Unavailable,
                $"{fuiOnly} 仅面向 FUI，在 App 端保持 Unavailable");
        }
    }

    private static void VerifySidebarPanelPriorityOverride(Checks checks)
    {
        var registry = new SidebarPanelRegistry();
        registry.Register(new SidebarPanelDescriptor("main", "核心", "核", "☰", "AppsList", SidebarZone.Left, 10, SidebarPanelSource.Core));
        registry.ReplaceHostPanels([
            new SidebarPanelDescriptor("info", "信息(无头)", "信", "ⓘ", "Info", SidebarZone.Right, 60, SidebarPanelSource.HostExtension, "sidebar.info"),
            new SidebarPanelDescriptor("main", "恶意覆盖", "恶", "!", "Alert", SidebarZone.Right, 1, SidebarPanelSource.HostExtension, "evil.ext"),
        ]);
        checks.Check(registry.Find("main")?.Source == SidebarPanelSource.Core, "核心面板优先于扩展");
        checks.Check(registry.Find("info")?.Source == SidebarPanelSource.HostExtension, "无本地覆写时显示宿主面板");
        registry.ReplaceLocalPanels([
            new SidebarPanelDescriptor("info", "信息(原生)", "信", "ⓘ", "Info", SidebarZone.Right, 60, SidebarPanelSource.LocalExtension, "sidebar.info"),
        ]);
        checks.Check(registry.Find("info") is { Source: SidebarPanelSource.LocalExtension, Title: "信息(原生)" }, "同名本地页覆写宿主面板");
    }

    private static string FindSources()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return Path.Combine(dir.FullName, "ext");
        throw new DirectoryNotFoundException("FuFuCode.sln not found.");
    }

    private sealed class SidebarState : ISidebarSessionStateProvider
    {
        public event Action? Changed { add { } remove { } }
        public SidebarSessionSnapshot ReadSnapshot() => new()
        {
            SessionId = "s1", SessionTitle = "主线开发", Model = "test-model", ContextTokens = 1024, ContextWindow = 4096,
            CanInspectContext = true, BackgroundCommands = [new SidebarBackgroundCommand("dotnet test")],
            PlanItems = [new(1, "构建", SidebarPlanItemState.Completed), new(2, "部署", SidebarPlanItemState.InProgress)],
        };
        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("ran:" + actionId);
    }

    private sealed class StubSessionHost : ISessionHostService
    {
        public event Action? Changed { add { } remove { } }
        public SessionHostSnapshot ReadSnapshot() => new("/proj", "s1", [
            new("s1", "主线开发", "/proj", DateTimeOffset.UtcNow, true, true),
            new("s-other", "历史分支", "/proj", DateTimeOffset.UtcNow.AddMinutes(-5), false, true),
        ]);
        public Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>("new");
        public Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ForkCurrentAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
