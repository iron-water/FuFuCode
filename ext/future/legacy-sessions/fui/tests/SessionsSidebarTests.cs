using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class SessionsSidebarTests
{
    internal static async Task RunAsync()
    {
        DefaultThreeSidebarTabsAndSettingsToggle();
        TerminalSpawnerPlansAndSemicolonEscape();
        SessionOrganizationBridgeThreeTierRoundTrip();
        await SessionsSidebarThreeTierTreeAndCardFlowAsync();
    }

    private static void DefaultThreeSidebarTabsAndSettingsToggle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fui-sidebar-tabs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = FuiSettingsStore.Load(tempDir);
            var defaults = store.Current;
            Eq("sessions", defaults.SidePanelId, "default left sidebar tab should be sessions");
            Eq("sessions", defaults.RightPanelId, "default right sidebar tab should be sessions");
            Eq("terminal-tab", defaults.SessionOpenMode, "default session open mode should be terminal-tab");
            Eq(0, defaults.HiddenSidePanelTabs.Count, "default hidden sidebar tabs should be empty");

            var session = new FakeDirectorySession();
            var ui = new TuiController(session, CancellationToken.None, settings: store);
            var layout = new TerminalLayout();

            ui.Key(new('\0', ConsoleKey.L, false, true, false), 14, 0); // Alt+L open left sidebar
            var frame = layout.Arrange(ui.View(), 120, 26);
            var tabRow = frame.Rows[0].Text;
            Require(tabRow.Contains("会话", StringComparison.Ordinal),
                $"default core tab bar should show 会话 (got: {tabRow})");
            Require(!tabRow.Contains("信息", StringComparison.Ordinal) &&
                    !tabRow.Contains("上下", StringComparison.Ordinal) &&
                    !tabRow.Contains("计划", StringComparison.Ordinal) &&
                    !tabRow.Contains("代理", StringComparison.Ordinal) &&
                    !tabRow.Contains("作业", StringComparison.Ordinal) &&
                    !tabRow.Contains("变更", StringComparison.Ordinal),
                $"default core tab bar without sidebar extensions should only show sessions (got: {tabRow})");

            // Register a plugin panel and verify ToggleVisibleTab hides/shows it via HiddenSidePanelTabs.
            var registry = FuiSidePanelCatalog.CreateCoreRegistry();
            registry.Register(new FuFuCode.Core.Extensions.SidebarPanelDescriptor(
                Id: "plan",
                Title: "计划",
                ShortTitle: "计",
                Icon: "☑",
                AppIconKey: "Checklist",
                DefaultZone: FuFuCode.Core.Extensions.SidebarZone.Right,
                Order: 30,
                Source: FuFuCode.Core.Extensions.SidebarPanelSource.LocalExtension,
                ExtensionId: "sidebar.plan"));

            var hiddenPlan = FuiSidePanelCatalog.ToggleVisibleTab(store.Current, registry, "plan");
            Require(store.Update(_ => hiddenPlan).Ok, "persisting updated hiddenSidePanelTabs should succeed");
            var reloaded = FuiSettingsStore.Load(tempDir).Current;
            Require(reloaded.HiddenSidePanelTabs.Contains("plan", StringComparer.OrdinalIgnoreCase),
                "hiddenSidePanelTabs should persist across reload");

            // Toggling again unhides it.
            var unhiddenPlan = FuiSidePanelCatalog.ToggleVisibleTab(reloaded, registry, "plan");
            Require(!unhiddenPlan.HiddenSidePanelTabs.Contains("plan", StringComparer.OrdinalIgnoreCase),
                "toggling a hidden tab makes it visible again");

            // Verify at least 1 tab must remain visible.
            var onlySessionsLeft = FuiSettings.Default with { HiddenSidePanelTabs = ["plan"] };
            var stillVisible = FuiSidePanelCatalog.ToggleVisibleTab(onlySessionsLeft, registry, "sessions");
            Require(!stillVisible.HiddenSidePanelTabs.Contains("sessions", StringComparer.OrdinalIgnoreCase),
                "cannot hide the last remaining sidebar tab");

            // Verify SessionOpenMode persistence round-trip.
            Require(store.Update(s => s with { SessionOpenMode = "fui-tab" }).Ok, "persisting sessionOpenMode");
            Eq("fui-tab", FuiSettingsStore.Load(tempDir).Current.SessionOpenMode, "sessionOpenMode round-trip");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TerminalSpawnerPlansAndSemicolonEscape()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fui-spawner-root-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(tempRoot, "my;project");
        var customData = Path.Combine(tempRoot, "custom-data");

        // 1. Windows Terminal plan with ';' escaping and custom app-data + checkpoints
        if (OperatingSystem.IsWindows())
        {
            var wtEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["WT_SESSION"] = "11111111-2222-3333-4444-555555555555"
            };
            var plan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
                WorkingDirectory: projectDir,
                SessionId: "sess-abc-123",
                Title: "A;B 测试标题",
                DataRoot: customData,
                CheckpointsMode: "off",
                ExecutablePath: @"C:\CustomPrograms\FuFuCode\fui\fui.exe"), wtEnv);
            Require(plan is not null, "WT_SESSION should produce a Windows Terminal launch plan");
            Eq("windows-terminal", plan!.TerminalKind, "terminal kind should be windows-terminal");
            Require(plan.Arguments.Contains("-w") && plan.Arguments.Contains("0") && plan.Arguments.Contains("new-tab"),
                "WT args must target current window new-tab");
            Require(plan.Arguments.Contains(@"A\;B 测试标题"),
                "semicolon in WT title must be escaped");
            Require(plan.Arguments.Any(a => a.Contains(@"my\;project", StringComparison.Ordinal)),
                "semicolon in WT working directory must be escaped");
            Require(plan.Arguments.Contains("--session") && plan.Arguments.Contains("sess-abc-123"),
                "WT command must pass --session");
            Require(plan.Arguments.Contains("--app-data") && plan.Arguments.Contains(customData),
                "WT command must forward custom --app-data");
            Require(plan.Arguments.Contains("--checkpoints=off"),
                "WT command must forward --checkpoints mode");

            // New session omits --session
            var newPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
                WorkingDirectory: projectDir,
                SessionId: null,
                Title: "FuFuCode",
                DataRoot: null,
                CheckpointsMode: null,
                ExecutablePath: @"C:\CustomPrograms\FuFuCode\fui\fui.exe"), wtEnv);
            Require(newPlan is not null && !newPlan.Arguments.Contains("--session"),
                "new session launch must omit --session");
        }

        // 2. WezTerm & tmux plans
        var wezPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
            WorkingDirectory: projectDir,
            SessionId: "s1",
            Title: "T",
            DataRoot: null,
            CheckpointsMode: null,
            ExecutablePath: "fui.exe"),
            new Dictionary<string, string?> { ["WEZTERM_PANE"] = "1" });
        Require(wezPlan is not null && wezPlan.TerminalKind == "wezterm" && wezPlan.Arguments[0] == "cli",
            "WEZTERM_PANE should build wezterm cli spawn plan");

        var tmuxPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
            WorkingDirectory: projectDir,
            SessionId: "s1",
            Title: "T",
            DataRoot: null,
            CheckpointsMode: null,
            ExecutablePath: "fui.exe"),
            new Dictionary<string, string?> { ["TMUX"] = "/tmp/tmux-1000/default,123,0" });
        Require(tmuxPlan is not null && tmuxPlan.TerminalKind == "tmux" && tmuxPlan.Arguments[0] == "new-window",
            "TMUX should build tmux new-window plan");

        // 3. Unsupported environment returns null plan and Launch reports Supported=false
        var unsupported = FuiTerminalSpawner.Launch(new FuiTerminalLaunchRequest(
            WorkingDirectory: projectDir,
            SessionId: "s1",
            Title: "T",
            DataRoot: null,
            CheckpointsMode: null,
            ExecutablePath: "fui.exe"),
            new Dictionary<string, string?>());
        Require(!unsupported.Launched && !unsupported.Supported,
            "plain terminal without WT/WezTerm/tmux must report Supported=false");
    }

    private static void SessionOrganizationBridgeThreeTierRoundTrip()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fui-org-bridge-" + Guid.NewGuid().ToString("N"));
        var projDir = Path.Combine(tempRoot, "proj-a");
        Directory.CreateDirectory(projDir);
        try
        {
            var layout = new AppDataLayout(tempRoot);
            var store = new DesktopMetadataStore(layout);
            var proj = store.GetOrCreateProject(projDir);
            var sess = store.CreateSession(proj, "测试会话", BackendId.NativeCSharp);

            var sec = SessionOrganizationBridge.AddSection(store, "核心研发");
            SessionOrganizationBridge.RenameSection(store, sec.Id, "主力研发");
            SessionOrganizationBridge.SetProjectSection(store, proj, sec.Id);
            SessionOrganizationBridge.PlaceSession(store, sess.Id, null, sec.Id);

            var loaded = SessionOrganizationBridge.Load(store, out var corrupt);
            Require(!corrupt, "organization state must remain valid");
            Eq(1, loaded.Sections.Count, "section should be persisted");
            Eq("主力研发", loaded.Sections[0].Name, "renamed section title should persist");
            Eq(sec.Id, SessionOrganizationBridge.DescribeProject(loaded, proj).SectionId,
                "project should belong to section");
            Require(loaded.Sessions.TryGetValue(sess.Id, out var placement) &&
                    placement.ProjectId is null && placement.SectionId == sec.Id,
                "session direct section placement should persist");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task SessionsSidebarThreeTierTreeAndCardFlowAsync()
    {
        var capturedPlans = new List<FuiTerminalLaunchPlan>();
        var prevLauncher = FuiTerminalSpawner.TestLauncher;
        var prevWt = Environment.GetEnvironmentVariable("WT_SESSION");
        try
        {
            Environment.SetEnvironmentVariable("WT_SESSION", "test-wt-session");
            FuiTerminalSpawner.TestLauncher = plan =>
            {
                capturedPlans.Add(plan);
                return (true, null);
            };

            var session = new FakeDirectorySession();
            var ui = new TuiController(session, CancellationToken.None);
            var layout = new TerminalLayout();

            // Open left sidebar (default tab is "sessions").
            ui.Key(new('\0', ConsoleKey.L, false, true, false), 14, 0);
            Eq("sessions", ui.SidePanelId, "Alt+L opens sessions sidebar by default");

            // Wait for background LoadSessionDirectoryAsync task to finish.
            for (var i = 0; i < 40 && ui.SidebarSessionsSnapshot is null; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Require(ui.SidebarSessionsSnapshot is not null, "sessions sidebar snapshot should load asynchronously");

            var frame = layout.Arrange(ui.View(), 120, 32);
            ui.UpdateLayoutMetrics(120, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll, lastFrame: frame);
            var bodyText = string.Join("\n", frame.Rows.Select(r => r.Text));

            Require(bodyText.Contains("置顶", StringComparison.Ordinal), "pinned group renders");
            Require(bodyText.Contains("分区", StringComparison.Ordinal) && bodyText.Contains("主力区", StringComparison.Ordinal),
                "section tier renders matching App 3-tier layout");
            Require(bodyText.Contains("FuFuCode", StringComparison.Ordinal) && bodyText.Contains("SGline", StringComparison.Ordinal),
                "projects render inside sections and unsectioned group");
            Require(bodyText.Contains("展开其余 2 条", StringComparison.Ordinal),
                "projects with >5 sessions fold remaining rows into 展开其余 N 条");

            // 1. Click unselected session 's-other' -> expands into bordered card, does NOT open yet!
            var targetRow = FindRowByBodyAction(frame.Mouse, "sess:select:s-other");
            Require(targetRow >= 2, "unselected session row should have sess:select:s-other action");
            ClickAt(ui, layout, frame, col: 4, row: targetRow);

            Eq("s-other", ui.SelectedSidebarSessionId, "first click expands session card in-place");
            Eq(0, capturedPlans.Count, "first click must NOT open session yet");

            var expandedFrame = layout.Arrange(ui.View(), 120, 32);
            ui.UpdateLayoutMetrics(120, expandedFrame.Mouse!.SidebarWidth, expandedFrame.Mouse.SidebarMaxScroll, lastFrame: expandedFrame);
            var expandedText = string.Join("\n", expandedFrame.Rows.Select(r => r.Text));
            Require(expandedText.Contains("╭", StringComparison.Ordinal) && expandedText.Contains("╰", StringComparison.Ordinal),
                "expanded card renders top/bottom box borders");
            Require(expandedText.Contains("[↗新标签]", StringComparison.Ordinal) &&
                    expandedText.Contains("[✎改名]", StringComparison.Ordinal) &&
                    expandedText.Contains("[★置顶]", StringComparison.Ordinal) &&
                    expandedText.Contains("[⇢项目]", StringComparison.Ordinal) &&
                    expandedText.Contains("[▤分区]", StringComparison.Ordinal) &&
                    expandedText.Contains("[×删除]", StringComparison.Ordinal),
                "expanded card exposes App-aligned inline action chips");

            // 2. Click inline [★置顶] chip inside card -> toggles pin without opening!
            var (pinRow, pinCol) = FindZoneCenter(expandedFrame.Mouse!, "sess:pin:s-other");
            Require(pinRow >= 2, "card should have clickable horizontal zone for sess:pin:s-other");
            ClickAt(ui, layout, expandedFrame, pinCol, pinRow);
            Require(session.PinnedToggles.Contains("s-other"), "clicking [★置顶] invokes ToggleSessionPinned");
            Eq(0, capturedPlans.Count, "clicking [★置顶] must not open session");

            // 3. Click inline [×删除] chip -> opens confirmation dialog -> confirm calls DeleteSession!
            var (delRow, delCol) = FindZoneCenter(expandedFrame.Mouse!, "sess:delete:s-other");
            Require(delRow >= 2, "card should have clickable horizontal zone for sess:delete:s-other");
            ClickAt(ui, layout, expandedFrame, delCol, delRow);
            Require(ui.ActiveDialog is { Id: "session:delete" }, "clicking [×删除] opens permanent delete confirmation dialog");
            ui.Key(new('\0', ConsoleKey.Escape, false, false, false), 14, 0); // cancel delete for now

            // 4. Second click on expanded card's title row -> opens in new terminal tab!
            expandedFrame = layout.Arrange(ui.View(), 120, 32);
            var openRow = FindRowByBodyAction(expandedFrame.Mouse!, "sess:open:s-other");
            Require(openRow >= 2, "expanded card title row should have sess:open:s-other action");
            ClickAt(ui, layout, expandedFrame, col: 4, row: openRow);

            Eq(1, capturedPlans.Count, "second click on expanded card title row opens new terminal tab");
            Require(capturedPlans[0].Arguments.Contains("s-other"),
                "terminal spawner receives target session ID");
            Require(session.MarkedRead.Contains("s-other"),
                "opening an unread session clears its unread state");
            Eq(null, ui.SelectedSidebarSessionId, "opening session collapses the expanded card");

            // 5. Click right-aligned '+' on project row -> launches new session in THAT project!
            var afterOpenFrame = layout.Arrange(ui.View(), 120, 32);
            var (addRow, addCol) = FindZoneCenter(afterOpenFrame.Mouse!, "sess:proj-new:proj-sg");
            Require(addRow >= 2, "project row should expose horizontal '+' zone for sess:proj-new:proj-sg");
            ClickAt(ui, layout, afterOpenFrame, addCol, addRow);
            Eq(2, capturedPlans.Count, "clicking project '+' launches new terminal tab for that project");
            Require(!capturedPlans[1].Arguments.Contains("--session"),
                "project '+' launch starts a new session without --session");
            Require(capturedPlans[1].Arguments.Any(a => a.Contains("SGline", StringComparison.OrdinalIgnoreCase)),
                "project '+' launch targets that project's directory");
        }
        finally
        {
            FuiTerminalSpawner.TestLauncher = prevLauncher;
            Environment.SetEnvironmentVariable("WT_SESSION", prevWt);
        }
    }

    private static int FindRowByBodyAction(MouseRegions mouse, string action)
    {
        if (mouse.LeftSidebarBodyActions is null) return -1;
        foreach (var (row, act) in mouse.LeftSidebarBodyActions)
            if (act == action) return row;
        return -1;
    }

    private static (int Row, int Col) FindZoneCenter(MouseRegions mouse, string action)
    {
        if (mouse.LeftSidebarBodyZones is null) return (-1, -1);
        foreach (var (row, zones) in mouse.LeftSidebarBodyZones)
        {
            foreach (var z in zones)
            {
                if (z.Action == action)
                    return (row, (z.Start + z.End) / 2);
            }
        }
        return (-1, -1);
    }

    private static void ClickAt(TuiController ui, TerminalLayout layout, TerminalFrame frame, int col, int row)
    {
        var ev = new MouseEvent(0, col, row, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(frame.Mouse, ev);
        ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit);
        ui.Update();
    }

    private sealed class FakeDirectorySession : ITuiSession, IFuiSessionDirectorySession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => @"C:\Projects\FuFuCode";
        public string Id => "s-current";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public List<string> PinnedToggles { get; } = [];
        public List<string> MarkedRead { get; } = [];
        public List<string> Deleted { get; } = [];

        public Task<FuiSessionDirectorySnapshot> LoadSessionDirectoryAsync(CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            var sCurrent = new FuiSessionEntry("s-current", "proj-fufu", @"C:\Projects\FuFuCode", "FuFuCode",
                "sec-1", null, 0, "FUI构建", now.AddMinutes(-2), Pinned: true, Unread: false, Archived: false,
                IsCurrent: true, IsBusy: false, HasPendingApproval: false);
            var sOther = new FuiSessionEntry("s-other", "proj-fufu", @"C:\Projects\FuFuCode", "FuFuCode",
                "sec-1", null, 0, "FUI修复", now.AddHours(-1), Pinned: false, Unread: true, Archived: false,
                IsCurrent: false, IsBusy: false, HasPendingApproval: false);
            var extras = Enumerable.Range(1, 5).Select(i => new FuiSessionEntry(
                $"s-extra-{i}", "proj-fufu", @"C:\Projects\FuFuCode", "FuFuCode",
                "sec-1", i == 1 ? "s-other" : null, i == 1 ? 1 : 0, $"历史会话 {i}", now.AddDays(-i),
                Pinned: false, Unread: false, Archived: false, IsCurrent: false, IsBusy: false, HasPendingApproval: false)).ToArray();

            var fufuProj = new FuiSessionProjectNode("proj-fufu", "FuFuCode", @"C:\Projects\FuFuCode", "sec-1",
                [sCurrent, sOther, .. extras]);
            var sgProj = new FuiSessionProjectNode("proj-sg", "SGline", @"C:\Projects\SGline", null, []);
            var sec = new FuiSessionSectionNode("sec-1", "主力区", [fufuProj], []);

            return Task.FromResult(new FuiSessionDirectorySnapshot(
                PinnedSessions: [sCurrent],
                Sections: [sec],
                UnsectionedProjects: [sgProj],
                LooseSessions: [],
                ArchivedSessions: [],
                AllProjects: [fufuProj, sgProj],
                AllSections: [new SessionSectionRecord("sec-1", "主力区")],
                DataRoot: null,
                CheckpointsMode: null));
        }

        public Task RenameAnySessionAsync(string sessionId, string newName, CancellationToken ct) => Task.CompletedTask;
        public void ToggleSessionPinned(string sessionId) => PinnedToggles.Add(sessionId);
        public void ToggleSessionUnread(string sessionId) { }
        public void MarkSessionRead(string sessionId) => MarkedRead.Add(sessionId);
        public void SetSessionArchived(string sessionId, bool archived) { }
        public Task<IReadOnlyList<SessionForkPoint>> ForkPointsForSessionAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionForkPoint>>([]);
        public Task<string> ForkAnySessionAsync(string sessionId, string entryId, CancellationToken ct) =>
            Task.FromResult("s-forked");
        public Task<string> MoveAnySessionToProjectAsync(string sessionId, string? targetProjectId, CancellationToken ct) =>
            Task.FromResult("moved");
        public void PlaceSessionInSection(string sessionId, string? sectionId) { }
        public SessionSectionRecord CreateSection(string name) => new("sec-new", name);
        public void RenameSection(string sectionId, string name) { }
        public void SetProjectSection(string projectId, string? sectionId) { }
        public void DeleteSession(string sessionId) => Deleted.Add(sessionId);
        public Task<ITuiSession> OpenNewSessionInProjectAsync(string tabId, string projectPath, CancellationToken ct) =>
            Task.FromResult<ITuiSession>(this);
        public Task<ITuiSession> SwitchToNewSessionInProjectAsync(string projectPath, CancellationToken ct) =>
            Task.FromResult<ITuiSession>(this);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected <{expected}>, actual <{actual}>");
    }
}
