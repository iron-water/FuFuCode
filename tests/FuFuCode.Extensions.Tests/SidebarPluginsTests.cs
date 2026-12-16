using Avalonia.Controls;
using Avalonia.Input;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Tests;

/// <summary>用真实清单和程序集验证默认启用、跨端动作、同一收件箱与通知页，以及显式停用。</summary>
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
                ("sidebar-info", "sidebar.info"), ("sidebar-context", "sidebar.context"),
                ("sidebar-plan", "sidebar.plan"), ("sidebar-jobs", "sidebar.jobs"),
                ("notifications", "workspace.notifications"), ("sidechat", "workspace.sidechat"),
            })
            {
                var source = Path.Combine(sources, slug, "manifest.json");
                var manifest = ExtensionManifest.Load(source);
                checks.Equal(id, manifest.Id, $"{slug}: 真实清单标识");
                checks.Equal(slug != "sidechat", manifest.EnabledByDefault, $"{id}: 首次启用策略");
                var target = Directory.CreateDirectory(Path.Combine(extRoot, id)).FullName;
                File.Copy(source, Path.Combine(target, "manifest.json"));
                foreach (var dll in manifest.Faces.Values.Append(manifest.Fumo).OfType<string>().Distinct())
                    File.Copy(Path.Combine(AppContext.BaseDirectory, dll), Path.Combine(target, dll));
            }

            await VerifyPanelsAsync(checks, root, extRoot);
            await VerifyDockAsync(checks, root, extRoot);
            VerifySidebarPanelPriorityOverride(checks);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task VerifyPanelsAsync(Checks checks, string root, string extRoot)
    {
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = Path.Combine(root, "fui"), Face = ExtensionFaces.Fui, Roots = [extRoot], WatchState = false,
        });
        var state = new SidebarState();
        await using var registration = await runtime.ProvideAsync<ISidebarSessionStateProvider>(state);
        await runtime.StartAsync(root);
        foreach (var id in new[] { "diagram.drawio", "diagram.plantuml" })
            checks.Check(runtime.IsActive(id) && runtime.Diagrams.For(id).Count > 0 && runtime.Panels.For(id).Count > 0,
                $"{id}: 开箱注册图表渲染器与扩展详情状态面板");
        checks.Check(runtime.SidebarPanels.Find("drawio-status") is null && runtime.SidebarPanels.Find("plantuml-status") is null,
            "图表渲染器状态面板未声明 ShowInSidebar，不挂载到侧边栏");
        checks.Check(runtime.SidebarPanels.All.Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(["context", "info", "jobs", "plan"]),
            "侧边栏仅包含显式 opt-in 的四个面板");

        foreach (var (panelId, actionIds) in new (string, string[])[]
        {
            ("info", ["doctor", "update-check"]), ("context", ["context-refresh", "compact"]),
            ("plan", ["plan"]), ("jobs", ["jobs"]),
        })
        {
            var id = "sidebar." + panelId;
            checks.Equal(id, runtime.SidebarPanels.Find(panelId)?.ExtensionId, $"{id}: 注册表面板");
            var panel = runtime.Panels.For(id).Single(p => p.PanelId == panelId);
            var snap = panel.BuildSnapshot();
            checks.Check(snap.Lines is { Count: > 0 }, $"{id}: 非空声明式内容");
            checks.Check(snap.Actions.Select(a => a.Id).SequenceEqual(actionIds), $"{id}: 公开动作 ID");
            foreach (var action in snap.Actions)
                checks.Equal("ran:" + action.Id, await action.ExecuteAsync(default), $"{id}: {action.Id} 路由给宿主");
            if (panelId == "info")
                checks.Check(snap.Lines!.Any(l => l.ActionId == "jobs") && !snap.Lines!.Any(l => l.ActionId == "move"),
                    "信息页仅链接当前后台命令，不再调用旧会话迁移");
            if (panelId == "plan")
                checks.Check(snap.Badge == "1/2" && snap.Rows.Any(r => r.Contains("部署")), "计划进度和内容来自实时快照");
            if (panelId == "jobs")
            {
                checks.Check(snap.Badge == "1" && snap.Metrics.Single().Value == "1" && snap.Rows.Any(r => r.Contains("dotnet test"))
                             && snap.Lines!.All(l => l.ActionId == "jobs"), "后台命令面板只展示命令和运行中数量");
                state.Snapshot = state.Snapshot with { BackgroundCommands = [] };
                var empty = panel.BuildSnapshot();
                checks.Check(empty.Badge is null && empty.Metrics.Single().Value == "0" && empty.Rows.Single().Contains("暂无"),
                    "后台命令结束后立即清空徽标，不残留作业");
            }
        }
        await runtime.SetEnabledAsync("sidebar.info", false);
        await runtime.RescanAsync();
        checks.Check(runtime.SidebarPanels.Find("info") is null, "显式停用优先于清单默认值");
        await runtime.ResetAsync("sidebar.info");
        checks.Check(runtime.SidebarPanels.Find("info") is not null, "重置后按默认值恢复");
    }

    private static async Task VerifyDockAsync(Checks checks, string root, string extRoot)
    {
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = Path.Combine(root, "app"), Face = ExtensionFaces.App, LoadFumoParts = false,
            ActivationFilter = package => package.Manifest.FaceAssembly(ExtensionFaces.App) is not null,
            Roots = [extRoot], WatchState = false,
        });
        var pages = runtime.Register(new Contributions<ExtensionPage>());
        var host = new DockHost();
        await using var sideChat = await runtime.ProvideAsync<ISideChatHostService>(host);
        await using var notifications = await runtime.ProvideAsync<INotificationHostService>(host);
        await using var actions = await runtime.ProvideAsync<IAppActionHostService>(host);
        await using var dock = await runtime.ProvideAsync<IWorkspaceDockService>(host);
        await runtime.StartAsync(root);
        const string id = "workspace.notifications";
        checks.Check(pages.For(id).Single().PageId == "notifications" && host.Badge == "2", "收件箱与通知共用一页和未读计数");
        checks.Check(!runtime.IsActive("workspace.sidechat") && !host.Actions.ContainsKey("session.side"), "二级侧聊未默认接入");
        await host.Actions["inbox"]();
        await host.Actions["inbox"]();
        checks.Check(host.Open == "notifications" && host.IsVisible?.Invoke() == true && host.Badge is null,
            "收件箱动作定位同一通知页、标记已读，多次打开不反向关闭");
        await host.Actions["notifications"]();
        checks.Check(host.Open is null && host.IsVisible?.Invoke() == false, "通知开关关闭同一页");
        host.SetUnread(120);
        checks.Equal("99+", host.Badge, "通知更新同步徽标");
        await runtime.SetEnabledAsync(id, false);
        host.SetUnread(4);
        checks.Check(pages.For(id).Count == 0 && host.Actions.Count == 0 && host.IsVisible is null && host.Badge is null,
            "停用同时撤销两条动作、页面、徽标与事件监听");
        await runtime.SetEnabledAsync("workspace.sidechat", true);
        checks.Check(pages.For("workspace.sidechat").Single().PageId == "sidechat" && host.Actions.ContainsKey("session.side"),
            "侧聊保留独立可选页与启动入口");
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
        public SidebarSessionSnapshot Snapshot { get; set; } = new()
        {
            SessionId = "s1", SessionTitle = "测试会话", Model = "test-model", ContextTokens = 1024, ContextWindow = 4096,
            CanInspectContext = true, BackgroundCommands = [new SidebarBackgroundCommand("dotnet test")],
            PlanItems = [new(1, "构建", SidebarPlanItemState.Completed), new(2, "部署", SidebarPlanItemState.InProgress)],
        };
        public SidebarSessionSnapshot ReadSnapshot() => Snapshot;
        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("ran:" + actionId);
    }

    private sealed class DockHost : ISideChatHostService, INotificationHostService, IWorkspaceDockService, IAppActionHostService
    {
        public Dictionary<string, Func<Task>> Actions { get; } = [];
        public string? Open { get; private set; }
        public string? Badge { get; private set; }
        public Func<bool>? IsVisible { get; private set; }
        public Control CreateSideChatHost() => new Border();
        public Task StartSideChatAsync() => Task.CompletedTask;
        public event Action? Changed;
        public Control CreateView() => new Border();
        public int UnreadCount { get; private set; } = 2;
        public bool DeliversToPage => true;
        public void SetUnread(int count) { UnreadCount = count; Changed?.Invoke(); }
        public void MarkOpened() => SetUnread(0);
        public void SetVisibilityObserver(Func<bool>? isVisible) => IsVisible = isVisible;
        public void OpenPage(string pageId, SidebarZone? zone = null) => Open = pageId;
        public void ClosePage(string pageId) { if (Open == pageId) Open = null; }
        public bool IsPageOpen(string pageId) => Open == pageId;
        public void SetFullView(string pageId, bool full) { }
        public void SetBadge(string pageId, string? badge) { if (pageId == "notifications") Badge = badge; }
        public void NotifyPagesChanged() { }
        public IDisposable RegisterAction(string id, string title, string group, string shortcut, string description,
            Func<Task> execute, Func<string?>? disabledReason = null, bool hideWhenUnavailable = false)
        {
            Actions.Add(id, execute);
            return new Registration(() => Actions.Remove(id));
        }
        public void RefreshCapabilities() { }
        public bool TryRouteScopedNativeShortcut(string scope, uint virtualKey, KeyModifiers modifiers,
            IReadOnlyCollection<string> knownActionIds, Action<string> dispatch) => false;
        private sealed class Registration(Action remove) : IDisposable { public void Dispose() => remove(); }
    }
}
