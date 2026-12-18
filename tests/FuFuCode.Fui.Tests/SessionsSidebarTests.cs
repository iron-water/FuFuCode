using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class SessionsSidebarTests
{
    private const string CurrentId = "11112222333344445555666677778888";
    private const string OtherId = "aaaabbbbccccddddeeeeffff00001111";
    private const string ThirdId = "99998888777766665555444433332222";

    internal static void Run()
    {
        TerminalSpawnerBuildPlanTests();
        RespectsOptInWhenSessionsExtensionDisabled();
        ExpandCardChipsAndCollapseOnLeftAndRightSidebar();
        FilterAndClearDialog();
        CopyCommandAndCopyId();
        OpenInNativeTerminalTabAndFallback();
        DeleteRequiresConfirmationDialog();
        RenameDialogValidatesAndSaves();
        KeyboardNavigationAndEscapeHierarchy();
    }

    private static void TerminalSpawnerBuildPlanTests()
    {
        var workDir = Environment.CurrentDirectory;
        var defaultRoot = AppDataLayout.DefaultRoot();
        var customRoot = Path.Combine(Path.GetTempPath(), "fui-custom-data-root");

        if (OperatingSystem.IsWindows())
        {
            var wtEnv = new Dictionary<string, string?> { ["WT_SESSION"] = "wt-guid-1" };
            var plan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
                workDir, OtherId, "修复;分号标题", defaultRoot, "on",
                ExecutablePath: @"C:\CustomPrograms\FuFuCode\fui\fui.exe"), wtEnv);
            Require(plan is not null && plan.TerminalKind == "windows-terminal", "WT plan created on Windows");
            Require(plan!.Arguments.Contains("--title", StringComparer.Ordinal) &&
                    plan.Arguments.Contains(@"修复\;分号标题", StringComparer.Ordinal),
                "WT escapes semicolons in title");
            Require(plan.Arguments.Contains("--session", StringComparer.Ordinal) &&
                    plan.Arguments.Contains(OtherId, StringComparer.Ordinal),
                "WT plan passes --session");
            Require(!plan.Arguments.Contains("--app-data", StringComparer.Ordinal),
                "WT plan omits --app-data for default root");
            Require(plan.Arguments.Contains("--checkpoints=on", StringComparer.Ordinal),
                "WT plan forwards --checkpoints mode");

            var customPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
                workDir, OtherId, "Custom", customRoot, null,
                ExecutablePath: @"C:\CustomPrograms\FuFuCode\fui\fui.exe"), wtEnv);
            Require(customPlan is not null &&
                    customPlan.Arguments.Contains("--app-data", StringComparer.Ordinal) &&
                    customPlan.Arguments.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(customRoot)), StringComparer.Ordinal),
                "WT plan includes --app-data for custom root");
        }

        var wezEnv = new Dictionary<string, string?> { ["WEZTERM_PANE"] = "1" };
        var wezPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
            workDir, OtherId, "Wez", null, null,
            ExecutablePath: "dotnet", EntryAssemblyPath: "/tmp/fui.dll"), wezEnv);
        Require(wezPlan is not null && wezPlan.TerminalKind == "wezterm" &&
                wezPlan.Arguments.Contains("/tmp/fui.dll", StringComparer.Ordinal),
            "WezTerm plan includes entry dll when launched via dotnet");

        var tmuxEnv = new Dictionary<string, string?> { ["TMUX"] = "/tmp/tmux-1000/default,1,0" };
        var tmuxPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
            workDir, null, "Tmux", null, null, ExecutablePath: "/usr/bin/fui"), tmuxEnv);
        Require(tmuxPlan is not null && tmuxPlan.TerminalKind == "tmux" &&
                tmuxPlan.Arguments.Contains("new-window", StringComparer.Ordinal) &&
                !tmuxPlan.Arguments.Contains("--session", StringComparer.Ordinal),
            "tmux plan uses new-window and omits --session when null");

        var emptyPlan = FuiTerminalSpawner.BuildPlan(new FuiTerminalLaunchRequest(
            workDir, OtherId, "None", null, null, ExecutablePath: "/usr/bin/fui"),
            new Dictionary<string, string?>());
        Eq(null, emptyPlan, "unsupported terminal environment returns null plan");
    }

    private static void RespectsOptInWhenSessionsExtensionDisabled()
    {
        using var env = new SessionsHarness(enableSessions: false);
        var frame = env.OpenLeftAndRender();
        var panel = env.Ui.View().SidePanel!;
        var body = string.Join('\n', panel.Lines.Select(l => l.Text));
        Require(!panel.Tabs.Any(t => string.Equals(t.Id, "sessions", StringComparison.OrdinalIgnoreCase)),
            "disabled sidebar.sessions is omitted from sidebar tab bar");
        Require(env.Ui.SidePanelId != "sessions" || body.Contains("该侧栏面板当前未启用", StringComparison.Ordinal),
            "disabled sidebar.sessions does not activate without disabled hint");
        Require(!body.Contains("[+新建]", StringComparison.Ordinal) &&
                !body.Contains("主线开发", StringComparison.Ordinal),
            "disabled sidebar.sessions does not force-render native session list");
        Require(frame.Rows.Length > 0, "layout succeeds when sessions extension disabled");
    }

    private static void ExpandCardChipsAndCollapseOnLeftAndRightSidebar()
    {
        using var env = new SessionsHarness(includeTitleSession: true);
        var frame = env.OpenLeftAndRender(width: 120, height: 32);
        var panel = env.Ui.View().SidePanel!;
        var initialText = string.Join('\n', panel.Lines.Select(l => l.Text));
        Require(initialText.Contains("主线开发", StringComparison.Ordinal) &&
                initialText.Contains("修复粘贴", StringComparison.Ordinal) &&
                initialText.Contains("文档整理", StringComparison.Ordinal),
            "sessions sidebar displays all own-project sessions");
        Require(!initialText.Contains('╭') && !initialText.Contains("新建空白会话", StringComparison.Ordinal),
            "sessions start collapsed and omit old non-clickable placeholder line");
        AssertPanelLinesAndZonesClean(panel, env.LeftInnerWidth(frame));

        // Click non-current forked session row -> expands rounded card with active chips only.
        env.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
        frame = env.Render(120, 32);
        panel = env.Ui.View().SidePanel!;
        var expandedText = string.Join('\n', panel.Lines.Select(l => l.Text));
        Require(expandedText.Contains('╭') && expandedText.Contains('╰'), "expanded session renders rounded card");
        Require(expandedText.Contains("#aaaabbbbcccc", StringComparison.Ordinal), "expanded card shows short session id");
        Require(expandedText.Contains("12条", StringComparison.Ordinal), "expanded card shows message count");
        Require(expandedText.Contains("剪贴板图片预览", StringComparison.Ordinal), "expanded card shows preview line");
        Require(expandedText.Contains('⑂'), "forked session shows fork indicator");
        var actions = CollectZoneActions(panel);
        foreach (var expected in new[] { "open-wt", "open-tab", "switch", "rename", "fork", "copy-cmd", "copy-id", "delete" })
            Require(actions.Contains($"sess:{expected}:{OtherId}"), $"non-current card includes chip [{expected}]");
        foreach (var retired in new[] { "pin", "unread", "archive", "section", "project" })
            Require(!actions.Any(a => a.StartsWith($"sess:{retired}:", StringComparison.Ordinal)),
                $"retired chip [{retired}] is absent");
        AssertPanelLinesAndZonesClean(panel, env.LeftInnerWidth(frame));

        // Click card border -> collapses card.
        env.ClickLeftBodyAction(frame, "sess:deselect");
        frame = env.Render(120, 32);
        Require(!env.Ui.View().SidePanel!.Lines.Any(l => l.Text.Contains('╭')),
            "clicking card border collapses expanded card");

        // Click current session -> expands without switch/delete, with export & AI rename.
        env.ClickLeftBodyAction(frame, "sess:select:" + CurrentId);
        frame = env.Render(120, 32);
        panel = env.Ui.View().SidePanel!;
        var currentActions = CollectZoneActions(panel);
        foreach (var expected in new[] { "open-wt", "open-tab", "rename", "rename-ai", "fork", "export", "copy-cmd", "copy-id" })
            Require(currentActions.Contains($"sess:{expected}:{CurrentId}"), $"current card includes chip [{expected}]");
        Require(!currentActions.Contains($"sess:switch:{CurrentId}") &&
                !currentActions.Contains($"sess:delete:{CurrentId}"),
            "current card omits switch and delete chips");
        AssertPanelLinesAndZonesClean(panel, env.LeftInnerWidth(frame));

        // Also open on right sidebar (dual sidebars + timeline expanded) and verify hit-testing + zone bounds.
        env.Render(140, 32);
        env.Ui.Key(new('r', ConsoleKey.R, false, true, false), 24, 0); // Alt+R opens right sidebar
        env.Ui.Key(new('1', (ConsoleKey)0, false, false, false), 24, 0); // switch right tab to sessions (index 0)
        env.Ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 24, 0); // collapse card if expanded
        env.Ui.Key(new('t', (ConsoleKey)0, false, false, false), 24, 0); // toggle timeline strip
        frame = env.Render(140, 32);
        Require(env.Ui.RightPanelOpen && env.Ui.RightPanelId == "sessions", "right sidebar switched to sessions tab");
        AssertPanelLinesAndZonesClean(env.Ui.View().RightPanel!, env.RightInnerWidth(frame));
        env.ClickRightBodyAction(frame, "sess:select:" + OtherId);
        frame = env.Render(140, 32);
        AssertPanelLinesAndZonesClean(env.Ui.View().RightPanel!, env.RightInnerWidth(frame));
        var (row, col) = FindRightZoneCell(frame, "sess:copy-id:" + OtherId);
        var click = new MouseEvent(0, col, row, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(frame.Mouse!, click);
        Eq(MouseHitKind.RightSidebarBody, hit.Kind, "right sidebar chip hits RightSidebarBody");
        Eq("sess:copy-id:" + OtherId, hit.Action, "right sidebar chip zone aligns with column");
    }

    private static void FilterAndClearDialog()
    {
        using var env = new SessionsHarness();
        var frame = env.OpenLeftAndRender();
        env.ClickLeftZone(frame, "sess:filter");
        Require(env.Ui.View().Dialog is { Id: "sess-filter" }, "clicking [筛选] opens filter dialog");
        Type(env.Ui, "剪贴板");
        env.Ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        frame = env.Render();
        var text = string.Join('\n', env.Ui.View().SidePanel!.Lines.Select(l => l.Text));
        Require(text.Contains("修复粘贴", StringComparison.Ordinal) &&
                !text.Contains("主线开发", StringComparison.Ordinal) &&
                text.Contains("筛选*", StringComparison.Ordinal),
            "filter matches session preview and marks toolbar chip");
        AssertPanelLinesAndZonesClean(env.Ui.View().SidePanel!, env.LeftInnerWidth(frame));

        env.ClickLeftZone(frame, "sess:clear-filter");
        frame = env.Render();
        text = string.Join('\n', env.Ui.View().SidePanel!.Lines.Select(l => l.Text));
        Require(text.Contains("主线开发", StringComparison.Ordinal) &&
                text.Contains("文档整理", StringComparison.Ordinal),
            "clicking [×清除] restores full session list");
    }

    private static void CopyCommandAndCopyId()
    {
        using (var env = new SessionsHarness(dataRoot: AppDataLayout.DefaultRoot()))
        {
            var frame = env.OpenLeftAndRender();
            env.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
            frame = env.Render();
            env.ClickLeftZone(frame, "sess:copy-cmd:" + OtherId);
            var expectedCmd = TuiOptions.FormatResumeCommand(OtherId, "修复粘贴", env.Session.Project, appData: null)!;
            Eq(expectedCmd, env.Clipboard.LastText, "[⎘命令] copies resume command to clipboard");
            Eq(expectedCmd, env.LastOsc52, "[⎘命令] sends resume command via OSC 52");
            Require(!expectedCmd.Contains("--app-data", StringComparison.Ordinal),
                "default data root omits --app-data from copied resume command");

            env.ClickLeftZone(frame, "sess:copy-id:" + OtherId);
            Eq(OtherId, env.Clipboard.LastText, "[⎘ID] copies full session id");
            Eq(OtherId, env.LastOsc52, "[⎘ID] sends full session id via OSC 52");
        }

        var customRoot = Path.Combine(Path.GetTempPath(), "fui-copy-custom-root");
        using (var customEnv = new SessionsHarness(dataRoot: customRoot))
        {
            var frame = customEnv.OpenLeftAndRender();
            customEnv.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
            frame = customEnv.Render();
            customEnv.ClickLeftZone(frame, "sess:copy-cmd:" + OtherId);
            Require(customEnv.Clipboard.LastText!.Contains("--app-data", StringComparison.Ordinal),
                "custom data root includes --app-data in copied resume command");
        }
    }

    private static void OpenInNativeTerminalTabAndFallback()
    {
        var prevWt = Environment.GetEnvironmentVariable("WT_SESSION");
        var prevWez = Environment.GetEnvironmentVariable("WEZTERM_PANE");
        var prevTmux = Environment.GetEnvironmentVariable("TMUX");
        try
        {
            using var env = new SessionsHarness();
            FuiTerminalLaunchPlan? captured = null;
            FuiTerminalSpawner.TestLauncher = plan => { captured = plan; return (true, null); };
            if (OperatingSystem.IsWindows())
                Environment.SetEnvironmentVariable("WT_SESSION", "wt-test-session");
            else
                Environment.SetEnvironmentVariable("WEZTERM_PANE", "1");

            var frame = env.OpenLeftAndRender();
            env.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
            frame = env.Render();
            env.ClickLeftZone(frame, "sess:open-wt:" + OtherId);
            Require(captured is not null &&
                    captured.Arguments.Contains(OtherId, StringComparer.Ordinal) &&
                    captured.Arguments.Contains("--project", StringComparer.Ordinal),
                "[↗新标签] spawns native terminal tab with --project and --session");

            // Unsupported terminal falls back to internal FUI tab.
            captured = null;
            Environment.SetEnvironmentVariable("WT_SESSION", null);
            Environment.SetEnvironmentVariable("WEZTERM_PANE", null);
            Environment.SetEnvironmentVariable("TMUX", null);
            env.ClickLeftBodyAction(frame, "sess:select:" + ThirdId);
            frame = env.Render();
            env.ClickLeftZone(frame, "sess:open-wt:" + ThirdId);
            WaitUntil(env.Ui, () => env.Ui.TabCount == 2);
            Require(env.Session.OpenedTabSessions.Contains(ThirdId), "unsupported env opened ThirdId in internal tab");
            Require(captured is null, "unsupported env does not call native launcher");

            // Switch back to first tab and click [⊞内标签] on already-open ThirdId -> activates existing tab.
            env.Ui.Key(new('1', ConsoleKey.D1, false, true, false), 20, 0);
            env.Ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
            frame = env.Render();
            var beforeOpens = env.Session.OpenedTabSessions.Count;
            env.ClickLeftZone(frame, "sess:open-tab:" + ThirdId);
            Eq(beforeOpens, env.Session.OpenedTabSessions.Count, "[⊞内标签] reuses already-open tab");

            // [⇄切换] on unopened session runs workbench resume command (switch back to tab 0 first).
            env.Ui.Key(new('1', ConsoleKey.D1, false, true, false), 20, 0);
            env.Ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
            frame = env.Render();
            env.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
            frame = env.Render();
            env.ClickLeftZone(frame, "sess:switch:" + OtherId);
            WaitUntil(env.Ui, () => env.Ui.View().Lines.Any(l => l.Text.Contains("ok:resume:" + OtherId, StringComparison.Ordinal)));
            Require(env.Session.Executed.Any(x => x.Action == "resume" && x.Argument == OtherId),
                "[⇄切换] executed workbench resume");

            // [⊞克隆标签] on current session invokes CloneTabAsync.
            env.Ui.Key(new('\u000c', ConsoleKey.L, false, false, true), 20, 0);
            frame = env.Render();
            env.ClickLeftBodyAction(frame, "sess:select:" + CurrentId);
            frame = env.Render();
            env.ClickLeftZone(frame, "sess:open-tab:" + CurrentId);
            WaitUntil(env.Ui, () => env.Ui.TabCount == 3);
            Eq(1, env.Session.CloneCount, "[⊞克隆标签] cloned current session into a new tab");
        }
        finally
        {
            FuiTerminalSpawner.TestLauncher = null;
            Environment.SetEnvironmentVariable("WT_SESSION", prevWt);
            Environment.SetEnvironmentVariable("WEZTERM_PANE", prevWez);
            Environment.SetEnvironmentVariable("TMUX", prevTmux);
        }
    }

    private static void DeleteRequiresConfirmationDialog()
    {
        using var env = new SessionsHarness();
        var frame = env.OpenLeftAndRender();
        env.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
        frame = env.Render();
        env.ClickLeftZone(frame, "sess:delete:" + OtherId);
        Require(env.Host.DeletedIds.Count == 0, "clicking [×删除] does not delete before confirmation");
        Require(env.Ui.View().Dialog is { Id: "sess-delete-confirm" }, "delete confirmation dialog opens");

        // Pressing Enter on default button cancels safely.
        env.Ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        Require(env.Ui.View().Dialog is null && env.Host.DeletedIds.Count == 0,
            "default Enter cancels delete dialog without deleting");

        // Confirm delete via Tab -> Enter.
        env.ClickLeftZone(frame, "sess:delete:" + OtherId);
        Require(env.Ui.View().Dialog is { Id: "sess-delete-confirm" }, "delete confirmation dialog reopens");
        env.Ui.Key(new('\t', ConsoleKey.Tab, false, false, false), 20, 0);
        env.Ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        WaitUntil(env.Ui, () => env.Ui.View().Lines.Any(l => l.Text.Contains("已删除会话", StringComparison.Ordinal)));
        Require(env.Host.DeletedIds.Contains(OtherId), "host service deleted target session");
        frame = env.Render();
        var text = string.Join('\n', env.Ui.View().SidePanel!.Lines.Select(l => l.Text));
        Require(!text.Contains("修复粘贴", StringComparison.Ordinal) && !text.Contains('╭'),
            "deleted session disappears and expanded card collapses");
    }

    private static void RenameDialogValidatesAndSaves()
    {
        using var env = new SessionsHarness();
        var frame = env.OpenLeftAndRender();
        env.ClickLeftBodyAction(frame, "sess:select:" + OtherId);
        frame = env.Render();
        env.ClickLeftZone(frame, "sess:rename:" + OtherId);
        var dlg = env.Ui.View().Dialog;
        Require(dlg is { Id: "sess-rename" } && dlg.Fields[0].TextValue == "修复粘贴",
            "rename dialog opens prefilled with current session title");

        for (var i = 0; i < 12; i++)
            env.Ui.Key(new('\b', ConsoleKey.Backspace, false, false, false), 20, 0);
        env.Ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        Require(env.Ui.View().Dialog is { Id: "sess-rename" } && env.Host.Renames.Count == 0,
            "empty rename input keeps dialog open and rejects save");

        Type(env.Ui, "粘贴链路已修");
        env.Ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        WaitUntil(env.Ui, () => env.Ui.View().Lines.Any(l => l.Text.Contains("已将会话重命名为", StringComparison.Ordinal)));
        Require(env.Host.Renames.Any(r => r.Id == OtherId && r.Title == "粘贴链路已修"), "host service renamed target session");
        Require(env.Ui.View().Dialog is null, "rename dialog closes after valid submit");
    }

    private static void KeyboardNavigationAndEscapeHierarchy()
    {
        using var env = new SessionsHarness();
        env.OpenLeftAndRender();

        env.Ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
        Require(env.Ui.View().SidePanel!.Lines.Any(l => l.Text.Contains("#111122223333", StringComparison.Ordinal)),
            "first DownArrow selects and expands first session");
        env.Ui.Key(new('\0', ConsoleKey.Delete, false, false, false), 20, 0);
        Require(env.Ui.View().Dialog is null, "Delete on current session does not open delete dialog");

        env.Ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
        Require(env.Ui.View().SidePanel!.Lines.Any(l => l.Text.Contains("#aaaabbbbcccc", StringComparison.Ordinal)),
            "second DownArrow moves selection to second session");
        env.Ui.Key(new('\0', ConsoleKey.UpArrow, false, false, false), 20, 0);
        Require(env.Ui.View().SidePanel!.Lines.Any(l => l.Text.Contains("#111122223333", StringComparison.Ordinal)),
            "UpArrow moves selection back to first session");

        // Set a filter via '/' shortcut, then confirm 3-step Esc: collapse -> clear filter -> unfocus.
        env.Ui.Key(new('/', (ConsoleKey)0, false, false, false), 20, 0);
        Require(env.Ui.View().Dialog is { Id: "sess-filter" }, "'/' opens filter dialog");
        Type(env.Ui, "主线");
        env.Ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);

        env.Ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        Require(env.Ui.SidePanelFocused && !env.Ui.View().SidePanel!.Lines.Any(l => l.Text.Contains('╭')),
            "first Esc collapses expanded card while keeping sidebar focused");
        env.Ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        Require(env.Ui.SidePanelFocused &&
                env.Ui.View().SidePanel!.Lines.Any(l => l.Text.Contains("修复粘贴", StringComparison.Ordinal)),
            "second Esc clears active filter while keeping sidebar focused");
        env.Ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);
        Require(env.Ui.SidePanelOpen && !env.Ui.SidePanelFocused,
            "third Esc returns focus while keeping sidebar open");
    }

    private static HashSet<string> CollectZoneActions(FuiSidePanelView panel)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (panel.LineZones is null) return set;
        foreach (var rowZones in panel.LineZones)
        {
            if (rowZones is null) continue;
            foreach (var z in rowZones) set.Add(z.Action);
        }
        return set;
    }

    private static void AssertPanelLinesAndZonesClean(FuiSidePanelView panel, int innerWidth)
    {
        for (var i = 0; i < panel.Lines.Count; i++)
        {
            var text = panel.Lines[i].Text;
            Require(!text.Contains('\x1b'), $"sidebar line {i} must not contain raw ANSI escapes");
            var w = TerminalText.Width(text);
            if (panel.LineZones is not null && i < panel.LineZones.Count && panel.LineZones[i] is { Length: > 0 } zones)
            {
                Require(w <= innerWidth, $"line {i} width {w} exceeds innerWidth {innerWidth}: [{text}]");
                foreach (var z in zones)
                    Require(z.Start >= 0 && z.End > z.Start && z.End <= innerWidth,
                        $"zone [{z.Start},{z.End}) '{z.Action}' out of innerWidth {innerWidth}");
            }
        }
    }

    private static (int Row, int Col) FindRightZoneCell(TerminalFrame frame, string action)
    {
        var start = frame.Mouse!.RightSidebarStart;
        foreach (var (row, zones) in frame.Mouse.RightSidebarBodyZones!)
        {
            foreach (var z in zones)
                if (z.Action == action)
                    return (row, start + z.Start);
        }
        throw new Exception($"Right sidebar zone not found: {action}");
    }

    private static void WaitUntil(TuiController ui, Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ui.Update();
            if (predicate()) return;
            Thread.Sleep(10);
        }
        ui.Update();
        Require(predicate(), "timed out waiting for async session sidebar action");
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class RecordingClipboard : IFuiClipboard
    {
        public string? LastText { get; private set; }
        public FuiClipboardResult CopyText(string text)
        {
            LastText = text;
            return new(true, text.Length, text.Length, null);
        }
    }

    private sealed class FakeSessionHostService : ISessionHostService
    {
        private readonly Lock _gate = new();
        private readonly List<SessionListEntry> _entries;
        public event Action? Changed { add { } remove { } }
        public List<string> DeletedIds { get; } = [];
        public List<(string Id, string Title)> Renames { get; } = [];

        public FakeSessionHostService(string project)
        {
            var now = DateTimeOffset.UtcNow;
            _entries =
            [
                new(CurrentId, "主线开发", project, now, IsCurrent: true, IsResumable: true, MessageCount: 8),
                new(OtherId, "修复粘贴", project, now.AddMinutes(-15), IsCurrent: false, IsResumable: true,
                    MessageCount: 12, Preview: "剪贴板图片预览未清理", ParentSessionId: CurrentId),
                new(ThirdId, "文档整理", project, now.AddHours(-3), IsCurrent: false, IsResumable: true, MessageCount: 4)
            ];
        }

        public SessionHostSnapshot ReadSnapshot()
        {
            lock (_gate)
                return new(Environment.CurrentDirectory, CurrentId, _entries.ToArray());
        }

        public Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("new-id");
        public Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                Renames.Add((sessionId, newTitle));
                var idx = _entries.FindIndex(e => e.Id == sessionId);
                if (idx >= 0) _entries[idx] = _entries[idx] with { Title = newTitle };
            }
            return Task.CompletedTask;
        }
        public Task ForkCurrentAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                DeletedIds.Add(sessionId);
                _entries.RemoveAll(e => e.Id == sessionId);
            }
            return Task.CompletedTask;
        }
    }

    private class FakeSession(string id, TestSidebarExtensionsFixture fixture)
        : ITuiSession, IFuiExtensionSession, IFuiWorkbenchSession, IFuiTabSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => Environment.CurrentDirectory;
        public string Id => id;
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public ExtensionRuntime Extensions => fixture.Runtime;
        public List<(string Action, string Argument)> Executed { get; } = [];
        public List<string?> OpenedTabSessions { get; } = [];
        public int CloneCount { get; private set; }

        public void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink) { }
        public void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink) { }
        public IDisposable AttachSidebarStateProvider(ISidebarSessionStateProvider provider) => fixture.AttachStateProvider(provider);
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        public Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
        {
            Executed.Add((action, argument));
            return Task.FromResult(new FuiActionResult($"ok:{action}:{argument}"));
        }
        public Task<ITuiSession> CloneTabAsync(string tabId, CancellationToken ct)
        {
            CloneCount++;
            return Task.FromResult<ITuiSession>(new FakeSession(Id, fixture));
        }
        public Task<ITuiSession> OpenTabAsync(string tabId, string? sessionId, CancellationToken ct)
        {
            OpenedTabSessions.Add(sessionId);
            return Task.FromResult<ITuiSession>(new FakeSession(sessionId ?? "blank-new", fixture));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTitleSession(string id, TestSidebarExtensionsFixture fixture)
        : FakeSession(id, fixture), IFuiSessionTitleSession
    {
        public string? SessionTitle => "主线开发";
        public Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply, string? preferredModel, CancellationToken ct) =>
            Task.FromResult<string?>("AI标题");
        public Task RenameSessionAsync(string title, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class SessionsHarness : IDisposable
    {
        private readonly TestSidebarExtensionsFixture _fixture;
        private readonly TerminalLayout _layout = new();
        public FakeSessionHostService Host { get; }
        public FakeSession Session { get; }
        public RecordingClipboard Clipboard { get; } = new();
        public string? LastOsc52 { get; private set; }
        public TuiController Ui { get; }

        public SessionsHarness(bool enableSessions = true, bool includeTitleSession = false, string? dataRoot = null)
        {
            Host = new FakeSessionHostService(Environment.CurrentDirectory);
            _fixture = TestSidebarExtensionsFixture.Create(Host, enableSessions);
            Session = includeTitleSession
                ? new FakeTitleSession(CurrentId, _fixture)
                : new FakeSession(CurrentId, _fixture);
            Ui = new TuiController(
                Session,
                CancellationToken.None,
                dataRoot: dataRoot,
                settings: FuiSettingsStore.CreateEphemeral(),
                clipboard: Clipboard,
                osc52Copy: text => LastOsc52 = text);
        }

        public TerminalFrame OpenLeftAndRender(int width = 120, int height = 28)
        {
            Ui.Key(new('\u000c', ConsoleKey.L, false, false, true), height - 6, 0);
            return Render(width, height);
        }

        public TerminalFrame Render(int width = 120, int height = 28)
        {
            var frame = _layout.Arrange(Ui.View(), width, height);
            Ui.UpdateLayoutMetrics(width, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
                frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
            // Re-arrange once if width changed from initial default so chip rows match exact pane width.
            frame = _layout.Arrange(Ui.View(), width, height);
            Ui.UpdateLayoutMetrics(width, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
                frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
            return frame;
        }

        public int LeftInnerWidth(TerminalFrame frame)
        {
            var w = frame.Mouse!.SidebarWidth;
            var tl = Ui.SidePanelTimeline && w >= 18 ? FuiSidePanelCatalog.TimelineColumns : 0;
            return Math.Max(1, w - tl - 2);
        }

        public int RightInnerWidth(TerminalFrame frame)
        {
            var w = frame.Mouse!.RightSidebarWidth;
            var tl = Ui.RightPanelTimeline && w >= 18 ? FuiSidePanelCatalog.TimelineColumns : 0;
            return Math.Max(1, w - tl - 2);
        }

        public void ClickLeftBodyAction(TerminalFrame frame, string action)
        {
            var row = frame.Mouse!.LeftSidebarBodyActions!.First(kv => kv.Value == action).Key;
            var col = 2;
            var ev = new MouseEvent(0, col, row, false, MouseWheel.None, false, true);
            var hit = MouseInput.HitTest(frame.Mouse, ev);
            Eq(MouseHitKind.SidebarBody, hit.Kind, $"click left body {action}");
            Ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit);
        }

        public void ClickRightBodyAction(TerminalFrame frame, string action)
        {
            var row = frame.Mouse!.RightSidebarBodyActions!.First(kv => kv.Value == action).Key;
            var col = frame.Mouse.RightSidebarStart + (Ui.RightPanelTimeline ? FuiSidePanelCatalog.TimelineColumns : 0) + 2;
            var ev = new MouseEvent(0, col, row, false, MouseWheel.None, false, true);
            var hit = MouseInput.HitTest(frame.Mouse, ev);
            Eq(MouseHitKind.RightSidebarBody, hit.Kind, $"click right body {action}");
            Ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit);
        }

        public void ClickLeftZone(TerminalFrame frame, string action)
        {
            foreach (var (row, zones) in frame.Mouse!.LeftSidebarBodyZones!)
            {
                foreach (var z in zones)
                {
                    if (z.Action != action) continue;
                    var ev = new MouseEvent(0, z.Start, row, false, MouseWheel.None, false, true);
                    var hit = MouseInput.HitTest(frame.Mouse, ev);
                    Eq(MouseHitKind.SidebarBody, hit.Kind, $"click left zone {action}");
                    Eq(action, hit.Action, $"hit left zone {action}");
                    Ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit);
                    return;
                }
            }
            throw new Exception($"Left sidebar zone not found: {action}");
        }

        public void Dispose() => _fixture.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
