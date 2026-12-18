using System.Text.Json;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class SettingsTests
{
    internal static async Task RunAsync()
    {
        Persistence();
        CorruptFallback();
        SettingsCenter();
        ThemeAndPresentation();
        StatusSegments();
        KeyBindings();
        HandTunableConfigAndInlineEditing();
        await NotificationsAsync();
        CapabilityMatrix();
        HyperlinkRendering();
        FumoSettingsProxyAndCliFlags();
    }

    private static void Persistence()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            Eq(FuiSettings.Default, store.Current, "missing file starts from defaults");
            Eq(null, store.LoadIssue, "missing file is not an error");

            var result = store.Update(settings => settings with
            {
                Theme = "light",
                ShowThinking = false,
                ExpandTools = true,
                Hyperlinks = "on",
                DesktopNotifications = "off",
                StatusSegments = ["model", "queue"],
                StatusTools = ["context", "plan"],
                CompactCards = false,
                MouseWheel = false,
                WheelLines = 3,
                EmojiAutocomplete = "off",
                VimMode = true,
                ComposerShape = "rail",
                ShowWelcome = false,
                Keybindings = new Dictionary<string, string>(settings.Keybindings, StringComparer.Ordinal)
                {
                    [FuiKeyBindingCatalog.Commands] = "ctrl+g"
                }
            });
            Require(result.Ok, result.Error ?? "settings update failed");
            var path = Path.Combine(root.FullName, "fui", "settings.json");
            Require(File.Exists(path), "FUI settings file is under its own data-root namespace");
            Require(!File.Exists(Path.Combine(root.FullName, "settings.json")), "GUI/CLI settings file was not touched");
            Require(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp-*").Any(), "atomic write leaves no temp file");

            var second = FuiSettingsStore.Load(root.FullName);
            Eq("light", second.Current.Theme, "theme persisted");
            Eq(false, second.Current.ShowThinking, "showThinking persisted");
            Eq(true, second.Current.ExpandTools, "expandTools persisted");
            Eq("on", second.Current.Hyperlinks, "hyperlinks persisted");
            Eq("off", second.Current.DesktopNotifications, "notifications persisted");
            Eq("model,queue", string.Join(',', second.Current.StatusSegments), "status segments persisted");
            Eq("context,plan", string.Join(',', second.Current.StatusTools), "status tools persisted");
            Eq(false, second.Current.CompactCards, "compact cards persisted");
            Eq(false, second.Current.MouseWheel, "mouse wheel persisted");
            Eq(3, second.Current.WheelLines, "wheel lines persisted");
            Eq("off", second.Current.EmojiAutocomplete, "emoji completion setting persisted");
            Eq(true, second.Current.VimMode, "Vim mode persisted");
            Eq("rail", second.Current.ComposerShape, "composer shape persisted");
            Eq(false, second.Current.ShowWelcome, "welcome visibility persisted");
            Eq("ctrl+g", second.Current.Keybindings[FuiKeyBindingCatalog.Commands], "key binding persisted");

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Eq(JsonValueKind.Object, document.RootElement.ValueKind, "settings JSON root");
            Eq("light", document.RootElement.GetProperty("theme").GetString(), "JSON field names are stable");
            Eq("rail", document.RootElement.GetProperty("composerShape").GetString(),
                "composer shape JSON field");
            Eq(false, document.RootElement.GetProperty("showWelcome").GetBoolean(), "welcome JSON field");
            Eq("ctrl+g", document.RootElement.GetProperty("keybindings")
                .GetProperty(FuiKeyBindingCatalog.Commands).GetString(), "keybinding JSON shape");
        }
        finally { root.Delete(true); }
    }

    private static void CorruptFallback()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root.FullName, "fui", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ broken");
            var store = FuiSettingsStore.Load(root.FullName);
            Require(store.LoadIssue?.Contains("设置文件损坏", StringComparison.Ordinal) == true,
                "corrupt settings report a visible reason");
            Eq(FuiSettings.Default.Theme, store.Current.Theme, "corrupt settings fall back safely");

            var ui = new TuiController(new Session(), CancellationToken.None, root.FullName, store);
            Require(ui.View().Lines.Any(line => line.Kind == "error" &&
                line.Text.Contains("设置文件损坏", StringComparison.Ordinal)), "startup displays the fallback reason");
            var repair = store.Update(settings => settings with { Theme = "dark" });
            Require(repair.Ok, repair.Error ?? "repair failed");
            Eq(null, store.LoadIssue, "successful repair clears the issue");
            Require(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.before-repair-*.bak").Any(),
                "corrupt file is preserved for diagnosis before repair");
            Eq("dark", FuiSettingsStore.Load(root.FullName).Current.Theme, "repaired settings reload");
        }
        finally { root.Delete(true); }
    }

    private static void SettingsCenter()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var ui = new TuiController(new Session(), CancellationToken.None, root.FullName, store);
            Type(ui, "/settings");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var overlay = ui.View().Overlay!;
            Eq("设置", overlay.Title, "settings picker title");
            Require(overlay.Items.Any(item => item.Value == "settings-cat:appearance" && item.Label == "外观" &&
                        !string.IsNullOrWhiteSpace(item.Detail)) &&
                    overlay.Items.Any(item => item.Value == "settings-cat:advanced" && item.Label == "高级") &&
                    overlay.Items.Any(item => item.Value == "settings-cat:shortcuts" && item.Label == "键盘快捷键") &&
                    overlay.Items.Any(item => item.Value == "settings-cat:config" && item.Label == "配置文件") &&
                    overlay.Items.Count <= 20,
                "settings root presents clean left-column titles without mixed emojis or inline clutter");
            // Entering a category opens its level-2 submenu; Esc pops back to level-1 hub.
            Key(ui, ConsoleKey.Enter);
            Eq("设置 › 外观", ui.View().Overlay?.Title, "entering first category opens level-2 submenu");
            Require(ui.View().Overlay!.Items.Any(item => item.Value == "theme" && item.Label.Contains("auto")),
                "level-2 submenu shows current setting values");
            Key(ui, ConsoleKey.Escape);
            Eq("设置", ui.View().Overlay?.Title, "Esc in level-2 submenu returns to settings hub");

            // Typing directly in level-1 hub immediately switches to global flat search across all categories.
            Type(ui, "主题");
            Eq("theme", ui.View().Overlay!.Items[ui.View().Overlay!.Selected].Value, "global search finds the theme");
            Key(ui, ConsoleKey.Enter);
            Eq("dark", store.Current.Theme, "settings center cycles and persists the theme");
            Eq("dark", ui.View().Theme, "settings change reaches the view immediately");
            Eq("设置", ui.View().Overlay?.Title, "settings center reopens after a change");

            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "工具卡片");
            Key(ui, ConsoleKey.Enter);
            Eq(true, store.Current.ExpandTools, "toggle setting persists true");
            Eq(true, ui.View().ExpandTools, "toggle setting reaches transcript immediately");

            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "状态分段");
            Key(ui, ConsoleKey.Enter);
            Eq("设置 · 状态分段", ui.View().Overlay?.Title, "multi-select opens its own toggle list");
            Eq(4, ui.View().Overlay!.Items.Count, "all status segments are offered from the registry");
            Key(ui, ConsoleKey.Enter);
            Require(!store.Current.StatusSegments.Contains("model"), "status segment toggles off through settings center");
            Eq("设置 · 状态分段", ui.View().Overlay?.Title, "status picker stays open for multiple toggles");

            Key(ui, ConsoleKey.Escape);
            Type(ui, "/settings");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "Emoji");
            Key(ui, ConsoleKey.Enter);
            Eq("off", store.Current.EmojiAutocomplete, "emoji completion toggles through settings center");
            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "Vim");
            Key(ui, ConsoleKey.Enter);
            Eq(true, store.Current.VimMode, "Vim mode toggles through settings center");
            Eq("INSERT", ui.View().EditorMode, "Vim mode reaches the composer immediately");
        }
        finally { root.Delete(true); }
    }

    private static void ThemeAndPresentation()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var ui = new TuiController(new Session(), CancellationToken.None, root.FullName, store);
            Type(ui, "/settings theme");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("主题", ui.View().Overlay?.Title, "theme quick panel");
            Type(ui, "light");
            Key(ui, ConsoleKey.Enter);
            Eq("light", store.Current.Theme, "theme quick panel persists");
            Eq("light", ui.View().Theme, "theme quick panel applies immediately");

            Type(ui, "/settings");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "紧凑卡片");
            Key(ui, ConsoleKey.Enter);
            Eq(false, store.Current.CompactCards, "compact cards setting persists");
            Eq(false, ui.View().CompactCards, "compact cards setting reaches the view");
            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "鼠标滚轮");
            Key(ui, ConsoleKey.Enter);
            Eq(false, store.Current.MouseWheel, "mouse wheel setting persists");
            Eq(false, ui.View().MouseWheel, "mouse wheel setting reaches the view");
            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "输入框");
            Key(ui, ConsoleKey.Enter);
            Eq("band", store.Current.ComposerShape, "composer shape setting persists");
            Eq("band", ui.View().ComposerShape, "composer shape reaches the view");
            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "欢迎");
            Key(ui, ConsoleKey.Enter);
            Eq(false, store.Current.ShowWelcome, "welcome visibility toggles through settings");
            Eq(false, ui.View().ShowWelcome, "welcome visibility reaches the view");
            ui.Mouse(new MouseEvent(64, 0, 0, false, MouseWheel.Up, false, false), 24, 100, 12, MouseHit.None);
            Eq(0, ui.View().Scroll, "disabled mouse wheel cannot scroll through the direct route");
            var plain = new TerminalLayout().Arrange(ui.View() with
            {
                Lines = [new("user", "hello")]
            }, 80, 12);
            Require(!plain.Rows.Any(row => row.Text.StartsWith("▌ hello", StringComparison.Ordinal) ||
                                           row.Text.StartsWith("▌ 你", StringComparison.Ordinal) ||
                                           row.Text.StartsWith("◆ FUMO", StringComparison.Ordinal)),
                "disabled cards render messages without role bands");
        }
        finally { root.Delete(true); }
    }

    private static void StatusSegments()
    {
        var settings = FuiSettings.Default with { StatusSegments = ["model", "project", "queue"] };
        var rendered = FuiStatusLine.Segments(settings, new("fui", "model-a", "FUMO", 2, null));
        Eq("⬢ model-a · ▸ fui · ⇥ 2", rendered, "status segment registry render");
        Require(!rendered.Contains("FUMO", StringComparison.Ordinal),
            "disabled status segments are absent");

        settings = FuiStatusSegmentCatalog.Toggle(settings, "queue");
        Require(!settings.StatusSegments.Contains("queue"), "status segment toggle disables");
        settings = FuiStatusSegmentCatalog.Toggle(settings, "runtime");
        Require(settings.StatusSegments.Contains("runtime"), "status segment toggle enables");

        var all = FuiSettings.Default;
        var text = FuiStatusLine.Segments(all, new("fui", "m", "FUMO", 1, null));
        Require(text.Contains("FUMO", StringComparison.Ordinal) &&
                text.Contains("⇥ 1", StringComparison.Ordinal) &&
                !text.Contains("∑", StringComparison.Ordinal) &&
                !text.Contains("◇", StringComparison.Ordinal),
            "legacy usage and counters are retired from status segments");

        // Unified tool badges in bottom-right (default context = used/compactionPoint, flexible format per tool, model-effort style toggle in tools-hub).
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            Eq("context", string.Join(',', store.Current.StatusTools), "default pinned status tool is context only");
            store.Update(current => current with { StatusSegments = ["model", "queue"] });
            var session = new Session { Queue = 2, Window = 1_000_000, UsedTokens = 142_300, Threshold = 0.85 };
            var ui = new TuiController(session, CancellationToken.None, root.FullName, store);
            var line = string.Join(" · ", ui.View().StatusSegments ?? []);
            Require(line.Contains("⬢ loopback", StringComparison.Ordinal) &&
                    line.Contains("⇥ 2", StringComparison.Ordinal) &&
                    !line.Contains("FUMO", StringComparison.Ordinal),
                "controller status line follows persisted selection");

            var view = ui.View();
            Eq(1, view.ToolBadges?.Count ?? 0, "default bottom-right displays only pinned context tool badge");
            Eq("142.3k/850k", view.ToolBadges![0].Text, "context badge formats used/compactionPoint without icon+name chrome");
            Eq("context", view.ToolBadges[0].Action, "context badge routes click to context tool");

            // Near/past compaction point colors warn/error.
            var warnBadge = FuiToolStatusCatalog.RenderBadge("context", new(750_000, 1_000_000, 0.85, "2.3.8", null, null, null, null, 0, 0, 0, null, false, false, null));
            Eq(Ink.ToolWarn, warnBadge.Ink, "context badge warns near compaction threshold");
            var overBadge = FuiToolStatusCatalog.RenderBadge("context", new(860_000, 1_000_000, 0.85, "2.3.8", null, null, null, null, 0, 0, 0, null, false, false, null));
            Eq(Ink.Error, overBadge.Ink, "context badge flags reaching compaction threshold");
            var emptySample = FuiToolStatusCatalog.RenderBadge("context", new(null, 1_000_000, 0.85, "2.3.8", null, null, null, null, 0, 0, 0, null, false, false, null));
            Eq("-/850k", emptySample.Text, "unmeasured first turn shows -/compactionPoint");

            // Open tools-hub, verify DetailOptions + model-effort style toggle via Right/Left arrow & DetailOption click.
            var frame0 = new TerminalLayout().Arrange(ui.View(), 120, 26);
            var toolsZone = frame0.Mouse!.ComposerToolbarZones!.First(z => z.Action == "tools-hub");
            ui.Mouse(new MouseEvent(0, toolsZone.Start, frame0.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true),
                frame0.ViewportRows, frame0.MaxScroll, frame0.PickerRows,
                MouseInput.HitTest(frame0.Mouse, new MouseEvent(0, toolsZone.Start, frame0.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true)));
            Eq("工具", ui.View().Overlay?.Title, "tools-hub opens");
            Require(ui.View().Overlay!.Items[0].DetailOptions is { Count: 2 }, "tools-hub exposes interactive detail options like model-effort");

            // Move to `plan` and toggle via RightArrow, then verify live bottom-right badge updates and persists.
            Key(ui, ConsoleKey.DownArrow);
            Key(ui, ConsoleKey.DownArrow);
            Eq("plan", ui.View().Overlay!.Items[ui.View().Overlay!.Selected].Value, "selected plan tool");
            Key(ui, ConsoleKey.RightArrow);
            Require(store.Current.StatusTools.Contains("plan"), "arrow toggles bottom-right badge for selected tool immediately");
            Require(ui.View().ToolBadges!.Any(b => b.ToolId == "plan" && b.Text == "计划 -"),
                "live view immediately reflects newly pinned plan badge format");

            // Click DetailOption `tool-badge:plan:hide` to unpin via mouse click in right detail pane.
            var hubFrame = new TerminalLayout().Arrange(ui.View(), 120, 26);
            ui.UpdateLayoutMetrics(120, 0, 0, 0, 0, hubFrame);
            var hideHit = hubFrame.Mouse!.PickerControlHits!.First(h =>
                h.Kind == PickerControlHitKind.DetailOption && h.SettingKey == "tool-badge:plan:hide");
            ui.Mouse(new MouseEvent(0, hubFrame.Mouse.ChatOffsetX + hideHit.StartCol, hideHit.Row, false, MouseWheel.None, false, true),
                hubFrame.ViewportRows, hubFrame.MaxScroll, hubFrame.PickerRows,
                MouseInput.HitTest(hubFrame.Mouse, new MouseEvent(0, hubFrame.Mouse.ChatOffsetX + hideHit.StartCol, hideHit.Row, false, MouseWheel.None, false, true)));
            Require(!store.Current.StatusTools.Contains("plan"), "clicking right-pane DetailOption unpins plan badge");
            Key(ui, ConsoleKey.Escape);

            // Legacy "usage" & "retired" in statusSegments on disk still load safely without throwing.
            File.WriteAllText(Path.Combine(root.FullName, "fui", "settings.json"),
                """{"version":2,"statusSegments":["model","usage","retired"]}""");
            var migrated = FuiSettingsStore.Load(root.FullName);
            Eq("model", string.Join(',', migrated.Current.StatusSegments), "legacy usage/retired segments load gracefully");
        }
        finally { root.Delete(true); }
    }

    private static void KeyBindings()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var ui = new TuiController(new Session(), CancellationToken.None, root.FullName, store);
            Type(ui, "/settings keys");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("按键", ui.View().Overlay?.Title, "keys panel");
            Eq(FuiKeyBindingCatalog.All.Length, ui.View().Overlay!.Items.Count, "all safe actions are exposed");
            Require(ui.View().Overlay!.Items.All(item => item.Label.Contains("ctrl+", StringComparison.Ordinal) ||
                                                          item.Label.Contains("alt+", StringComparison.Ordinal) ||
                                                          item.Label.Contains("f", StringComparison.Ordinal)),
                "keys panel shows current chords");
            var expectedLeft = OperatingSystem.IsWindows() ? "ctrl+alt+l" : "alt+l";
            var expectedRight = OperatingSystem.IsWindows() ? "ctrl+alt+r" : "alt+r";
            Require(store.Current.Keybindings[FuiKeyBindingCatalog.ToggleLeftPanel] == expectedLeft &&
                    store.Current.Keybindings[FuiKeyBindingCatalog.ToggleRightPanel] == expectedRight &&
                    store.Current.Keybindings[FuiKeyBindingCatalog.CopySelection] == "ctrl+shift+c",
                "default keybindings match platform sidebar chords and Ctrl+Shift+C copy");
            Require(FuiKeyChord.TryParse("f12", out var f12, out _) && f12.Key == ConsoleKey.F12 &&
                    FuiKeyChord.TryParse("ctrl+alt+r", out var ctrlAltR, out _) &&
                    ctrlAltR.Modifiers == (ConsoleModifiers.Control | ConsoleModifiers.Alt) &&
                    ctrlAltR.Key == ConsoleKey.R,
                "F12 and Ctrl+Alt+R parse cleanly");

            Key(ui, ConsoleKey.Enter); // choose "commands"
            Eq("等待按键", ui.View().Status, "capture mode");
            Key(ui, ConsoleKey.C, ctrl: true);
            Require(ui.View().Lines.Any(line => line.Kind == "error" &&
                line.Text.Contains("保留键", StringComparison.Ordinal)), "reserved binding is rejected");
            Eq("ctrl+p", store.Current.Keybindings[FuiKeyBindingCatalog.Commands], "rejected binding is not persisted");

            Key(ui, ConsoleKey.K, ctrl: true);
            Require(ui.View().Lines.Any(line => line.Kind == "error" &&
                line.Text.Contains("保留键", StringComparison.Ordinal)), "composer kill key is reserved");

            Key(ui, ConsoleKey.R, ctrl: true);
            Require(ui.View().Lines.Any(line => line.Kind == "error" &&
                line.Text.Contains("保留键", StringComparison.Ordinal)), "input history key is reserved");

            Key(ui, ConsoleKey.F, ctrl: true);
            Require(ui.View().Lines.Any(line => line.Kind == "error" &&
                line.Text.Contains("冲突", StringComparison.Ordinal)), "conflicting action binding is rejected");

            Key(ui, ConsoleKey.G, ctrl: true);
            Eq("ctrl+g", store.Current.Keybindings[FuiKeyBindingCatalog.Commands], "valid binding persists");
            Eq("就绪", ui.View().Status, "capture mode closes after success");
            Eq("Ctrl+G", ui.View().CommandKey, "footer hint follows the rebound command key");
            Key(ui, ConsoleKey.G, ctrl: true);
            Eq("命令", ui.View().Overlay?.Title, "rebound command palette works immediately");

            Require(FuiKeyBindingCatalog.TrySet(store.Current, FuiKeyBindingCatalog.SearchTranscript,
                new(ConsoleKey.F, ConsoleModifiers.Control), out _, out var conflict), "same action's current key is allowed");
            Require(!FuiKeyBindingCatalog.TrySet(store.Current, FuiKeyBindingCatalog.SearchTranscript,
                new(ConsoleKey.G, ConsoleModifiers.Control), out _, out conflict) &&
                conflict?.Contains("冲突", StringComparison.Ordinal) == true, "direct API rejects duplicate bindings");
            Require(!FuiKeyChord.TryParse("shift+p", out _, out var shiftOnlyError) &&
                shiftOnlyError?.Contains("Ctrl", StringComparison.Ordinal) == true,
                "shift-only letters are not safe global shortcuts");

            var conflictRoot = NewRoot();
            try
            {
                var path = Path.Combine(conflictRoot.FullName, "fui", "settings.json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, """
                    {
                      "version": 1,
                      "keybindings": {
                        "commands": "ctrl+p",
                        "search": "ctrl+p",
                        "tools": "ctrl+o",
                        "thoughts": "ctrl+t"
                      }
                    }
                    """);
                var broken = FuiSettingsStore.Load(conflictRoot.FullName);
                Require(broken.LoadIssue?.Contains("冲突", StringComparison.Ordinal) == true,
                    "conflicting key bindings are diagnosed");
                Eq("ctrl+p", broken.Current.Keybindings[FuiKeyBindingCatalog.Commands],
                    "conflicting file falls back to safe defaults");
                _ = new TuiController(new Session(), CancellationToken.None, conflictRoot.FullName, broken);
            }
            finally { conflictRoot.Delete(true); }
        }
        finally { root.Delete(true); }
    }

    private static void HandTunableConfigAndInlineEditing()
    {
        var root = NewRoot();
        try
        {
            // 1. Default copyOnSelect is false; JSONC comments & trailing commas parse cleanly for manual editing.
            var cfgPath = Path.Combine(root.FullName, "fui", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
            File.WriteAllText(cfgPath, """
                {
                  // 用户手调配置文件（支持注释与尾随逗号）
                  "version": 2,
                  "theme": "dark",
                  "copyOnSelect": false,
                  "wheelLines": 2,
                  "timelinePageSize": 20,
                  "largePasteLines": 150,
                  "maxDraftRows": 9,
                  "planDockMode": "expanded",
                  "keybindings": {
                    "panel-left": "ctrl+alt+l",
                    "panel-right": "ctrl+alt+r",
                  },
                }
                """);
            var store = FuiSettingsStore.Load(root.FullName);
            Eq(null, store.LoadIssue, "JSON with comments and trailing commas loads without issue");
            Eq(false, store.Current.CopyOnSelect, "copyOnSelect defaults/loads false");
            Eq(2, store.Current.WheelLines, "wheelLines loaded");
            Eq(20, store.Current.TimelinePageSize, "timelinePageSize loaded");
            Eq(150, store.Current.LargePasteLines, "largePasteLines loaded");
            Eq(9, store.Current.MaxDraftRows, "maxDraftRows loaded");
            Eq("expanded", store.Current.PlanDockMode, "planDockMode loaded");

            // Forward compatibility: future schema version, unknown top-level properties, and unknown status segments
            // load cleanly and survive save round-trips without data loss!
            var futureRoot = NewRoot();
            try
            {
                var futurePath = Path.Combine(futureRoot.FullName, "fui", "settings.json");
                Directory.CreateDirectory(Path.GetDirectoryName(futurePath)!);
                File.WriteAllText(futurePath, """
                    {
                      "version": 99,
                      "theme": "dark",
                      "graphicsMode": "sixel",
                      "statusSegments": ["model", "future-telemetry"],
                      "futureVoicePanel": { "enabled": true, "gain": 0.8 }
                    }
                    """);
                var futureStore = FuiSettingsStore.Load(futureRoot.FullName);
                Eq(null, futureStore.LoadIssue, "future settings schema loads cleanly without failing");
                Eq("sixel", futureStore.Current.GraphicsMode, "graphicsMode persists and loads");
                Require(futureStore.Update(s => s with { VimMode = true }).Ok, "updating future settings succeeds");
                var savedJson = File.ReadAllText(futurePath);
                Require(savedJson.Contains("\"futureVoicePanel\"", StringComparison.Ordinal) &&
                        savedJson.Contains("\"gain\": 0.8", StringComparison.Ordinal) &&
                        savedJson.Contains("\"version\": 99", StringComparison.Ordinal),
                    "unknown future JSON properties and version are preserved verbatim across saves");
            }
            finally { futureRoot.Delete(true); }

            // Rendering capabilities submenu + one-click unlock preset + live SixelSupport ApplyMode.
            var renderRoot = NewRoot();
            try
            {
                var renderStore = FuiSettingsStore.Load(renderRoot.FullName);
                var renderUi = new TuiController(new Session(), CancellationToken.None, renderRoot.FullName, renderStore);
                Type(renderUi, "/settings rendering");
                Key(renderUi, ConsoleKey.Enter, ctrl: true);
                Eq("设置 › 外观", renderUi.View().Overlay?.Title, "/settings rendering opens rendering submenu directly");
                Require(renderUi.View().Overlay!.Items.Any(i => i.Value == "render-preset:max") &&
                        renderUi.View().Overlay!.Items.Any(i => i.Value == "graphics-mode") &&
                        renderUi.View().Overlay!.Items.Any(i => i.Value == "render-probe:doctor"),
                    "rendering submenu exposes one-click preset, graphics mode, and live probe");
                var renderFrame = new TerminalLayout().Arrange(renderUi.View(), 110, 26);
                Require(renderFrame.Rows.Any(r => r.Spans is { } sp &&
                        sp.Any(s => s.Text.Contains("渲染能力一键预设", StringComparison.Ordinal) && s.Ink == Ink.GroupHeader)),
                    "non-selectable picker group headers render with warm beige Ink.GroupHeader");
                Require(TuiTheme.Resolve("dark", colorTerm: "truecolor").Style(Ink.GroupHeader)
                        .Contains("38;2;232;212;162", StringComparison.Ordinal),
                    "Ink.GroupHeader resolves to warm cream-beige (#E8D4A2) on dark theme");
                Key(renderUi, ConsoleKey.Escape);
                Key(renderUi, ConsoleKey.Escape);
                Type(renderUi, "/settings render max");
                Key(renderUi, ConsoleKey.Enter, ctrl: true);
                Require(FuiSettingCatalog.IsRenderMaxEnabled(renderStore.Current) &&
                        renderStore.Current.TikzRenderer == "auto" &&
                        renderStore.Current.InlineMathMode == "sixel" &&
                        renderStore.Current.MathColorMode == "semantic" &&
                        renderStore.Current.MarkdownTypographer &&
                        renderStore.Current.MarkdownNumberedHeadings &&
                        renderStore.Current.Hyperlinks == "on",
                    "/settings render max unlocks all rendering settings in one step");

                var liveSixel = new SixelSupport(null);
                Eq(null, liveSixel.Cell, "auto Sixel starts disabled before DA1");
                liveSixel.ApplyMode("sixel");
                Require(liveSixel.Cell is not null, "ApplyMode('sixel') enables Sixel live without restart");
                liveSixel.ApplyMode("off");
                Eq(null, liveSixel.Cell, "ApplyMode('off') disables Sixel live");
            }
            finally { renderRoot.Delete(true); }

            // 2. /settings set, export, reload, reset confirm
            var ui = new TuiController(new Session(), CancellationToken.None, root.FullName, store);
            Eq("expanded", ui.PlanDockMode, "controller initializes PlanDockMode from persisted settings");
            Eq(9, ui.View().MaxDraftRows, "controller exposes MaxDraftRows to view");

            Type(ui, "/settings set copy-on-select true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq(true, store.Current.CopyOnSelect, "/settings set updates copyOnSelect");

            Type(ui, "/settings set key.panel-left ctrl+alt+k");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("ctrl+alt+k", store.Current.Keybindings[FuiKeyBindingCatalog.ToggleLeftPanel],
                "/settings set key.<action> updates keybinding");

            Type(ui, "/settings export");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var examplePath = Path.Combine(root.FullName, "fui", "settings.example.jsonc");
            Require(File.Exists(examplePath), "/settings export creates annotated settings.example.jsonc");
            var exampleText = File.ReadAllText(examplePath);
            Require(exampleText.Contains("copyOnSelect", StringComparison.Ordinal) &&
                    exampleText.Contains("ctrl+alt+r", StringComparison.Ordinal),
                "annotated config template documents copyOnSelect and keybindings");

            // External manual edit + /settings reload hot-reloads live state.
            File.WriteAllText(cfgPath, """
                {
                  // 手动改成 light 与 4 行滚轮
                  "version": 2,
                  "theme": "light",
                  "copyOnSelect": false,
                  "wheelLines": 4,
                  "maxDraftRows": 11,
                }
                """);
            Type(ui, "/settings reload");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("light", ui.View().Theme, "/settings reload updates live theme immediately");
            Eq(false, store.Current.CopyOnSelect, "/settings reload picks up copyOnSelect=false");
            Eq(4, store.Current.WheelLines, "/settings reload picks up wheelLines=4");
            Eq(11, ui.View().MaxDraftRows, "/settings reload picks up maxDraftRows=11");

            // 3. Inline editing of numeric settings in /settings (preserves & restores prior draft!).
            Type(ui, "keep-my-draft");
            // Open /settings via Ctrl+Alt+S keybinding!
            ui.Key(new('\0', ConsoleKey.S, false, true, true), 20, 0);
            Eq("设置", ui.View().Overlay?.Title, "Ctrl+Alt+S opens /settings directly");
            Type(ui, "wheel-lines");
            Key(ui, ConsoleKey.Enter);
            Require(ui.IsInlineEditing, "selecting Number setting enters inline edit mode");
            Eq("4", ui.View().Draft, "inline edit pre-fills current numeric value");
            Key(ui, ConsoleKey.Backspace);
            Type(ui, "6");
            Key(ui, ConsoleKey.Enter);
            Eq(false, ui.IsInlineEditing, "Enter commits inline edit");
            Eq(6, store.Current.WheelLines, "inline edit persists wheelLines=6");
            Eq("设置", ui.View().Overlay?.Title, "settings reopens after inline edit");
            Key(ui, ConsoleKey.Escape);
            Eq("keep-my-draft", ui.View().Draft, "prior composer draft is restored after inline edit");

            // Percentage input for sidebar ratio ("32%" -> 0.32) + Esc cancellation preserves draft.
            ui.Key(new('\0', ConsoleKey.S, false, true, true), 20, 0);
            Type(ui, "left-panel-ratio");
            Key(ui, ConsoleKey.Enter);
            Require(ui.IsInlineEditing, "left-panel-ratio opens inline edit");
            Key(ui, ConsoleKey.A, ctrl: true);
            Type(ui, "32%");
            Key(ui, ConsoleKey.Enter);
            Require(Math.Abs(store.Current.SidePanelRatio - 0.32) < 0.001, "percentage input 32% saves as 0.32");
            Require(Math.Abs(ui.SidePanelRatio - 0.32) < 0.001, "ratio live-syncs to sidebar controller");
            Key(ui, ConsoleKey.Escape);

            // Ctrl+Alt+L / Ctrl+Alt+R (Windows) or Alt+L / Alt+R (Linux) toggle left and right sidebars directly.
            var useCtrl = OperatingSystem.IsWindows();
            ui.UpdateLayoutMetrics(130, 0, 0);
            ui.Key(new('\0', ConsoleKey.L, false, true, useCtrl), 20, 0);
            Eq(true, ui.SidePanelOpen, "left sidebar shortcut opens left sidebar");
            ui.Key(new('\0', ConsoleKey.R, false, true, useCtrl), 20, 0);
            Eq(true, ui.RightPanelOpen, "right sidebar shortcut opens right sidebar");
            ui.Key(new('\0', ConsoleKey.R, false, true, useCtrl), 20, 0);
            Eq(false, ui.RightPanelOpen, "second right sidebar shortcut closes right sidebar");
            ui.Key(new('\0', ConsoleKey.L, false, true, useCtrl), 20, 0);
            Eq(false, ui.SidePanelOpen, "second left sidebar shortcut closes left sidebar");

            // /settings reset confirm restores all defaults.
            ui.Key(new('\0', ConsoleKey.A, false, false, true), 20, 0);
            Key(ui, ConsoleKey.Backspace);
            Type(ui, "/settings reset confirm");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("auto", store.Current.Theme, "/settings reset confirm resets theme");
            Eq(0, store.Current.WheelLines, "/settings reset confirm resets wheelLines");
            Eq(false, store.Current.CopyOnSelect, "/settings reset confirm resets copyOnSelect to false");
        }
        finally { root.Delete(true); }
    }

    private static async Task NotificationsAsync()
    {
        var settings = FuiSettings.Default;
        var windows = Env(("WT_SESSION", "fixture"), ("TERM_PROGRAM", "Windows_Terminal"),
            ("TERM_PROGRAM_VERSION", "1.0"));
        var wt = FuiTerminalDetector.Detect(windows, windows: true, windowsConsole: true);
        Eq("Windows Terminal", wt.Profile.Family, "Windows Terminal family");
        Eq(true, wt.ConPty, "Windows Terminal is reported as ConPTY");
        var wtPlan = FuiNotificationFormatter.Build("FUI", "done", settings, wt, windows);
        Require(wtPlan.Enabled && wtPlan.Protocol == FuiNotifyProtocol.Osc777 &&
                wtPlan.Sequence.StartsWith("\x1b]777;notify;", StringComparison.Ordinal),
            "Windows Terminal uses OSC 777");

        var tmuxEnv = Env(("WT_SESSION", "fixture"), ("TERM_PROGRAM", "Windows_Terminal"), ("TMUX", "fixture"));
        var tmux = FuiTerminalDetector.Detect(tmuxEnv, windows: true, windowsConsole: true);
        Require(tmux.Innermost?.Id == "tmux", "tmux is detected inside Windows Terminal");
        var tmuxPlan = FuiNotificationFormatter.Build("FUI", "done", settings, tmux, tmuxEnv);
        Require(tmuxPlan.Sequence.StartsWith("\x1bPtmux;", StringComparison.Ordinal) &&
                tmuxPlan.Sequence.Contains("\x1b\x1b]777;notify;", StringComparison.Ordinal),
            "tmux notification preserves the outer terminal's OSC 777 through DCS passthrough");

        var zellijEnv = Env(("ZELLIJ", "fixture"), ("TERM_PROGRAM", "WezTerm"));
        var zellij = FuiTerminalDetector.Detect(zellijEnv, windows: false, windowsConsole: false);
        var zellijPlan = FuiNotificationFormatter.Build("FUI", "done", settings, zellij, zellijEnv);
        Require(zellijPlan.Sequence.EndsWith("\a", StringComparison.Ordinal) &&
                zellijPlan.Sequence.Contains("\x1b]9;", StringComparison.Ordinal),
            "Zellij receives OSC plus BEL fallback");

        var screenEnv = Env(("STY", "fixture"), ("TERM_PROGRAM", "WezTerm"));
        var screen = FuiTerminalDetector.Detect(screenEnv, windows: false, windowsConsole: false);
        var screenPlan = FuiNotificationFormatter.Build("FUI", "done", settings, screen, screenEnv);
        Eq(FuiNotifyProtocol.Bell, screenPlan.Protocol, "screen is downgraded to BEL");
        Eq("\a", screenPlan.Sequence, "screen receives no fake OSC toast");

        var disabled = FuiNotificationFormatter.Build("FUI", "done",
            settings with { DesktopNotifications = "off" }, wt, windows);
        Eq(false, disabled.Enabled, "setting can disable notifications");
        var envDisabled = FuiNotificationFormatter.Build("FUI", "done", settings, wt,
            Env(("WT_SESSION", "fixture"), ("FUI_NOTIFICATIONS", "off")));
        Eq(false, envDisabled.Enabled, "environment kill switch wins");

        await NotificationControllerAsync();
    }

    private static void CapabilityMatrix()
    {
        var cases = new (string Name, IReadOnlyDictionary<string, string?> Env, bool Windows, bool Console,
            string Family, string? Multiplexer, FuiNotifyProtocol Notify)[]
        {
            ("windows-terminal", Env(("WT_SESSION", "1"), ("TERM_PROGRAM", "Windows_Terminal")), true, true,
                "Windows Terminal", null, FuiNotifyProtocol.Osc777),
            ("conpty", Env(), true, true, "Windows Console", null, FuiNotifyProtocol.Bell),
            ("tmux", Env(("TMUX", "1"), ("TERM_PROGRAM", "WezTerm")), false, false,
                "WezTerm", "tmux", FuiNotifyProtocol.Osc9),
            ("zellij", Env(("ZELLIJ", "1"), ("TERM_PROGRAM", "kitty")), false, false,
                "kitty", "zellij", FuiNotifyProtocol.Osc9),
            ("screen", Env(("STY", "1"), ("TERM_PROGRAM", "WezTerm")), false, false,
                "WezTerm", "screen", FuiNotifyProtocol.Osc9),
            ("tmux-term-fallback", Env(("TERM", "tmux-256color")), false, false,
                "未知终端", "tmux", FuiNotifyProtocol.Bell),
            ("screen-term-fallback", Env(("TERM", "screen-256color")), false, false,
                "未知终端", "screen", FuiNotifyProtocol.Bell),
            ("kitty", Env(("KITTY_WINDOW_ID", "1")), false, false,
                "kitty", null, FuiNotifyProtocol.Osc9),
            ("unknown", Env(), false, false, "未知终端", null, FuiNotifyProtocol.Bell)
        };
        foreach (var item in cases)
        {
            var detection = FuiTerminalDetector.Detect(item.Env, item.Windows, item.Console);
            Eq(item.Family, detection.Profile.Family, item.Name + " family");
            Eq(item.Multiplexer, detection.Innermost?.Id, item.Name + " multiplexer");
            Eq(item.Notify, detection.Profile.Notifications, item.Name + " notification protocol");
        }

        var wtEnv = cases[0].Env;
        var wt = FuiTerminalDetector.Detect(wtEnv, true, true);
        Eq("开启（终端配置已知）", FuiTerminalDetector.HyperlinkDecision(FuiSettings.Default, wt, wtEnv),
            "Windows Terminal hyperlinks are known");
        Eq("未知（tmux 需 ≥3.4 且外层启用 hyperlinks）",
            FuiTerminalDetector.HyperlinkDecision(FuiSettings.Default,
                FuiTerminalDetector.Detect(cases[2].Env, false, false), cases[2].Env),
            "tmux hyperlinks remain conservative");
        Eq("关闭（screen 不转发 OSC 8）",
            FuiTerminalDetector.HyperlinkDecision(FuiSettings.Default,
                FuiTerminalDetector.Detect(cases[4].Env, false, false), cases[4].Env),
            "screen disables hyperlinks");

        var runtime = new FuiTerminalRuntimeState(120, 30, 936, 65001, "utf-8", true, true,
            "未知（尚未收到 DA1 应答）", TuiTheme.Resolve("dark"), @"C:\tmp\fui-data");
        var report = FuiDoctor.Format(FuiSettings.Default, wt, runtime, wtEnv);
        Require(report.Contains("Windows Terminal", StringComparison.Ordinal) &&
                report.Contains("120×30", StringComparison.Ordinal) &&
                report.Contains("code page 65001", StringComparison.Ordinal) &&
                report.Contains("未知（尚未收到 DA1 应答）", StringComparison.Ordinal) &&
                report.Contains(@"C:\tmp\fui-data", StringComparison.Ordinal) &&
                report.Contains("工作区", StringComparison.Ordinal) &&
                report.Contains("当前版本", StringComparison.Ordinal) &&
                report.Contains("最新版本", StringComparison.Ordinal) &&
                report.Contains("FUI build", StringComparison.Ordinal),
            "doctor includes runtime capability matrix, workspace status, versions, and unknown values");

        var refsStatus = FuiDoctor.FormatWorkspaceStatus(true, "ReFS Dev Drive", "Dev Drive 已启用", @"R:\Fumo\abc", null, "ReFS (R:)");
        Eq("ReFS Dev Drive · R:\\Fumo\\abc", refsStatus.DoctorValue, "ReFS doctor value");
        Eq("ReFS (R:)", refsStatus.SidebarLabel, "ReFS sidebar label");
        Require(refsStatus.IsReFS, "ReFS status sets IsReFS");
        var gitFallback = FuiDoctor.FormatWorkspaceStatus(false, "不支持：当前卷为 NTFS", "退回 git worktree：不支持：当前卷为 NTFS", @"C:\Public\Fumo\abc", null, "ReFS (C:)");
        Require(gitFallback.DoctorValue.Contains("退回 git worktree", StringComparison.Ordinal) && !gitFallback.IsReFS, "fallback doctor value");
        Eq("git worktree", gitFallback.SidebarLabel, "fallback sidebar label");
        var projectGit = FuiDoctor.FormatWorkspaceStatus(true, "ReFS Dev Drive", "Dev Drive 已启用", @"R:\Fumo\abc", "git", "ReFS (R:)");
        Require(projectGit.DoctorValue.Contains("项目指定", StringComparison.Ordinal) && !projectGit.IsReFS, "project git override");
        var projectRefsMissing = FuiDoctor.FormatWorkspaceStatus(false, "无 Dev Drive", "退回 git worktree：无 Dev Drive", @"C:\Public\Fumo\abc", "refs", "ReFS (C:)");
        Require(projectRefsMissing.DoctorValue.Contains("ReFS 不可用", StringComparison.Ordinal) && !projectRefsMissing.IsReFS, "project refs missing");
        Eq("未知", FuiDoctor.ResolveWorkspace("未知").DoctorValue, "unknown dataRoot yields unknown workspace status");
        var unknown = FuiDoctor.Format(FuiSettings.Default,
            FuiTerminalDetector.Detect(Env(), false, false),
            runtime with { Columns = 0, Rows = 0 }, Env());
        Require(unknown.Contains("尺寸", StringComparison.Ordinal) &&
                unknown.Contains("未知终端", StringComparison.Ordinal) &&
                unknown.Contains("未知", StringComparison.Ordinal), "doctor does not invent unknown capabilities");

        var forcedSixel = new SixelSupport("sixel");
        Require(forcedSixel.State.Contains("未确认", StringComparison.Ordinal), "forced Sixel starts unconfirmed");
        forcedSixel.Reply('c', "?1");
        Require(forcedSixel.State.Contains("未声明", StringComparison.Ordinal), "negative DA1 keeps forced Sixel labelled");
        var confirmedSixel = new SixelSupport("auto");
        confirmedSixel.Reply('c', "?1;4");
        Eq("已确认（DA1 声明 4）", confirmedSixel.State, "positive DA1 confirms Sixel");

        var ui = new TuiController(new Session(), CancellationToken.None, terminal: wt, terminalState: runtime);
        Type(ui, "/doctor terminal");
        Key(ui, ConsoleKey.Enter, ctrl: true);
        Eq("终端", ui.View().Overlay?.Title, "doctor terminal quick panel");
        Require(ui.View().Overlay!.Items.Any(item => item.Value == "links"), "terminal panel exposes links");
        Key(ui, ConsoleKey.Escape);
        Type(ui, "/doctor");
        Key(ui, ConsoleKey.Enter, ctrl: true);
        Require(ui.View().Lines.Any(line => line.Kind == "info" && line.Text.Contains("FUI doctor", StringComparison.Ordinal) &&
            line.Text.Contains("hyperlinks", StringComparison.Ordinal)), "doctor command prints the diagnostic matrix");

        // Full real-time live snapshot formatting + proxy credential sanitization + cross-section column alignment.
        var liveSnap = new FuiDoctorLiveSnapshot(
            CollectedAt: new DateTimeOffset(2026, 12, 7, 3, 55, 0, TimeSpan.FromHours(8)),
            ProbeElapsedMs: 142,
            ProviderName: "FixtureProvider",
            ApiProtocol: "openai-completions",
            EndpointUrl: FuiDoctor.SanitizeUrl("https://user:secretpass@api.example.com/v1"),
            EndpointProbeStatus: "可达 · 128ms · 目录返回 15 个模型 · 当前模型已命中",
            CredentialStatus: "OPENAI_API_KEY · 已解析（长度 42，明文已隐藏）",
            ModelSummary: "gpt-test · 思考 最高 (max) · 权限 完全访问 (full)",
            ContextSummary: "12,000 / 128,000 (9.4%)",
            VisionCapability: "支持（目录声明支持 · 会话已启用）",
            SessionIdentity: "测试会话 · #sess123",
            SessionActivity: "空闲 · 排队 0 · 上次结果 Succeeded",
            MessageStats: "当前分支 10 条（用户 5 · 助手 5 · 工具调用 3 · 思考块 2）· 树节点 10",
            UsageStats: "回合 5 · 助手 5 · 输入 4,000 · 输出 1,200 · 缓存读 800 · 缓存写 0 · 总计 6,000",
            SessionFileStats: "24.5 KB · 更新于 2026-12-07 03:54:00",
            TurnLockStatus: "空闲",
            DiagnosticLogStats: "4.2 KB",
            DatabaseStats: "desktop.db 1.2 MB · 3 个项目 · 12 个会话",
            ProjectTrust: "已信任（无项目级可扩展资源）",
            DiskFreeSpace: "数据卷 C: 剩余 80.0 GB / 500.0 GB (NTFS)",
            ToolSummary: "内置 18 · 扩展 2 · 当前声明 20",
            ExtensionSummary: "已启用 2 / 共 3 · 失败 1",
            ExtensionIssues: ["bad.ext：manifest missing"],
            McpSummary: "共 1 个 · 已连 1 · 在途 0 · 项目信任 关（magpie[stdio:已连]）",
            McpIssues: [],
            SkillsSummary: "已加载 4 个",
            BrowserRelayStatus: "运行中 · 127.0.0.1:54321 · 扩展未连 · 外部浏览器 关",
            DiagramAndMathStatus: "图表 1 个扩展渲染器（mermaid）· 外部 TeX：available",
            GitStatus: "main @ 3986898e · 工作区干净",
            AppProxyUrl: "http://alice:topsecret@127.0.0.1:2081",
            LatestVersionSummary: "GitHub 最新 v2.4.0（可更新 /update）");
        var localCtx = new FuiDoctorLocalContext(
            SettingsPath: @"C:\tmp\fui-data\fui\settings.json",
            SettingsLoadIssue: null,
            ClipboardStatus: "文本 有（12 字符）· 图片 无",
            TranscriptLineCount: 10,
            AttachmentCount: 1,
            BackgroundCommandCount: 0);
        var fullReport = FuiDoctor.Format(FuiSettings.Default, wt, runtime, wtEnv, @"C:\Projects\FuFuCode", liveSnap, localCtx);
        Require(fullReport.Contains("实时快照", StringComparison.Ordinal) &&
                fullReport.Contains("── 模型与连接 ──", StringComparison.Ordinal) &&
                fullReport.Contains("── 会话与存储 ──", StringComparison.Ordinal) &&
                fullReport.Contains("── 能力与扩展 ──", StringComparison.Ordinal) &&
                fullReport.Contains("── 进程与环境 ──", StringComparison.Ordinal) &&
                fullReport.Contains("── 终端与图形 ──", StringComparison.Ordinal) &&
                fullReport.Contains("可达 · 128ms", StringComparison.Ordinal) &&
                fullReport.Contains("desktop.db 1.2 MB", StringComparison.Ordinal) &&
                fullReport.Contains("bad.ext：manifest missing", StringComparison.Ordinal) &&
                fullReport.Contains("magpie[stdio:已连]", StringComparison.Ordinal) &&
                fullReport.Contains("main @ 3986898e", StringComparison.Ordinal) &&
                fullReport.Contains("GitHub 最新 v2.4.0", StringComparison.Ordinal) &&
                !fullReport.Contains("secretpass", StringComparison.Ordinal) &&
                !fullReport.Contains("topsecret", StringComparison.Ordinal),
            "full real-time doctor report includes all live sections and strips credentials from URLs");

        var fullLines = fullReport.Split('\n');
        var modelRow = fullLines.First(l => l.StartsWith("模型  ", StringComparison.Ordinal));
        var termRow = fullLines.First(l => l.StartsWith("终端  ", StringComparison.Ordinal));
        var bpRow = fullLines.First(l => l.StartsWith("bracketed paste  ", StringComparison.Ordinal));
        Eq(TerminalText.Width(modelRow.AsSpan(0, modelRow.IndexOf("gpt-test", StringComparison.Ordinal))),
            TerminalText.Width(termRow.AsSpan(0, termRow.IndexOf("Windows Terminal", StringComparison.Ordinal))),
            "live doctor aligns CJK labels across all sections");
        Eq(TerminalText.Width(bpRow.AsSpan(0, bpRow.IndexOf("已发送启用", StringComparison.Ordinal))),
            TerminalText.Width(termRow.AsSpan(0, termRow.IndexOf("Windows Terminal", StringComparison.Ordinal))),
            "live doctor aligns ASCII and CJK labels to identical column");
    }

    private static void HyperlinkRendering()
    {
        var line = new TuiLine("assistant", "[示例](https://example.com/path)");
        var layout = new TerminalLayout();
        var view = new TuiView("/demo", "S", "M", "就绪", [line], "", 0, 0, null);
        var frame = layout.Arrange(view, 80, 16);
        Require(frame.Rows.Any(row => row.Spans is { } spans &&
            spans.Any(span => span.Link == "https://example.com/path")), "link metadata is preserved outside text");
        Require(!TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark"),
                TuiHyperlinkPolicy.FromEnabled(false)).Contains("\x1b]8;;", StringComparison.Ordinal),
            "disabled hyperlinks emit no OSC 8");

        var output = TerminalSurface.Diff(null, frame, TuiTheme.Resolve("dark"),
            TuiHyperlinkPolicy.FromEnabled(true));
        Require(output.Contains("\x1b]8;;https://example.com/path\x1b\\", StringComparison.Ordinal) &&
                output.Contains("\x1b]8;;\x1b\\", StringComparison.Ordinal),
            "enabled hyperlinks emit a balanced OSC 8 sequence");

        var settings = FuiSettings.Default;
        var wtEnv = Env(("WT_SESSION", "1"));
        var wt = FuiTerminalDetector.Detect(wtEnv, true, true);
        Require(FuiTerminalDetector.HyperlinksEnabled(settings, wt, wtEnv), "auto enables known terminal links");
        Require(!FuiTerminalDetector.HyperlinksEnabled(settings with { Hyperlinks = "off" }, wt, wtEnv),
            "off disables known terminal links");
        var unknown = FuiTerminalDetector.Detect(new Dictionary<string, string?>
        {
            ["TERM"] = "xterm-256color"
        }, windows: false, windowsConsole: false);
        var forced = new Dictionary<string, string?> { ["FUI_HYPERLINKS"] = "on" };
        Require(FuiTerminalDetector.HyperlinksEnabled(FuiSettings.Default, unknown, forced),
            "FUI_HYPERLINKS=on overrides an unknown terminal");
        Require(FuiTerminalDetector.HyperlinkDecision(FuiSettings.Default, unknown, forced)
                .Contains("FUI_HYPERLINKS", StringComparison.Ordinal),
            "forced hyperlink decision names the environment override");
        Require(!FuiTerminalDetector.HyperlinksEnabled(FuiSettings.Default with { Hyperlinks = "on" }, wt,
                new Dictionary<string, string?> { ["FUI_HYPERLINKS"] = "off" }),
            "FUI_HYPERLINKS=off overrides the persisted setting");
    }

    private static async Task NotificationControllerAsync()
    {
        var session = new Session();
        var calls = new List<string>();
        var ui = new TuiController(session, CancellationToken.None, notification: (_, _, body) =>
        {
            calls.Add(body);
            throw new IOException("notifier fixture failure");
        });
        session.OnTurn(FuiTurnOutcome.Completed, null);
        ui.Update();
        Eq(1, calls.Count, "completion invokes notification once");
        Require(calls[0].Contains("回合已完成", StringComparison.Ordinal), "completion text is truthful");
        session.OnTurn(FuiTurnOutcome.Failed, "model unavailable");
        ui.Update();
        Eq(2, calls.Count, "failure invokes notification");
        Require(calls[1].Contains("回合失败", StringComparison.Ordinal) &&
                calls[1].Contains("model unavailable", StringComparison.Ordinal), "failure summary is included");
        session.OnTurn(FuiTurnOutcome.Interrupted, "stopped");
        ui.Update();
        Eq(2, calls.Count, "interrupted turns do not claim completion");
        await ui.FinishAsync();
    }

    private static void FumoSettingsProxyAndCliFlags()
    {
        var root = NewRoot();
        try
        {
            var fuiStore = FuiSettingsStore.Load(root.FullName);
            var ui = new TuiController(new Session(), CancellationToken.None, root.FullName, fuiStore);

            // Opening /settings hub exposes FUMO 内核 category without touching settings.json.
            Type(ui, "/settings");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var hub = ui.View().Overlay!;
            Require(hub.Items.Any(item => item.Value == "settings-cat:advanced" && item.Label == "高级"),
                "settings hub lists FUMO 内核 category");
            Require(!File.Exists(Path.Combine(root.FullName, "settings.json")),
                "merely viewing /settings hub does not create global settings.json");
            Key(ui, ConsoleKey.Escape);

            // Enter FUMO 内核 category and cycle 影子 Git 检查点 (auto -> on -> off).
            Type(ui, "/settings fumo");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var sub = ui.View().Overlay!;
            Eq("设置 › 高级", sub.Title, "/settings fumo opens FUMO 内核 submenu");
            var cpIdx = sub.Items.ToList().FindIndex(i => i.Value == "fumo.checkpoints");
            Require(cpIdx >= 0, "FUMO 内核 submenu contains fumo.checkpoints");
            // Move selection to fumo.checkpoints (skip back + group header -> first setting).
            Key(ui, ConsoleKey.DownArrow);
            Eq("fumo.checkpoints", ui.View().Overlay!.Items[ui.View().Overlay!.Selected].Value,
                "fumo.checkpoints is the first setting in FUMO 内核");
            Key(ui, ConsoleKey.Enter);

            var appSettingsPath = Path.Combine(root.FullName, "settings.json");
            Require(File.Exists(appSettingsPath), "changing fumo.checkpoints writes to global settings.json");
            var appStore = new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(root.FullName));
            Eq("on", appStore.Current.Fumo?.Checkpoints, "cycling fumo.checkpoints persists on to global settings.json");
            Require(!File.Exists(Path.Combine(root.FullName, "fui", "settings.json")),
                "FUMO kernel settings are never duplicated into fui/settings.json");

            // /settings set fumo.checkpoints off & /settings checkpoints auto
            Key(ui, ConsoleKey.Escape);
            Key(ui, ConsoleKey.Escape);
            Type(ui, "/settings set fumo.checkpoints off");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("off", new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(root.FullName)).Current.Fumo?.Checkpoints,
                "/settings set fumo.checkpoints off writes to global settings.json");

            Type(ui, "/settings checkpoints auto");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq(null, new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(root.FullName)).Current.Fumo,
                "resetting fumo.checkpoints back to auto clears default Fumo block in settings.json");

            Require(FuiFumoSettingsCatalog.Find("fumo.allow-command-timeout-override") is not null,
                "FUI FUMO catalog exposes fumo.allow-command-timeout-override");
            Type(ui, "/settings set fumo.allow-command-timeout-override false");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq(false, new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(root.FullName)).Current.Fumo?.AllowCommandTimeoutOverride,
                "FUI /settings set persists fumo.allow-command-timeout-override to global settings.json");
            Type(ui, "/settings set fumo.allow-command-timeout-override true");
            Key(ui, ConsoleKey.Enter, ctrl: true);

            // Team report delivery settings exposed in FUMO submenu and /settings set.
            Type(ui, "/settings fumo");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var fumoWithTeam = ui.View().Overlay!;
            Require(fumoWithTeam.Items.Any(i => i.Value == FuFuCode.Core.SettingKeys.TeamCompletionDelivery) &&
                    fumoWithTeam.Items.Any(i => i.Value == FuFuCode.Core.SettingKeys.TeamBusyOperatorSend) &&
                    fumoWithTeam.Items.Any(i => i.Value == FuFuCode.Core.SettingKeys.TeamIdleRootSend),
                "FUMO 内核 submenu exposes all three team report settings");
            Key(ui, ConsoleKey.Escape);
            Key(ui, ConsoleKey.Escape);

            Type(ui, "/settings set team.completion-delivery passive");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set team.busy-operator-send followup");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set team.idle-root-send wake");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var teamPersisted = new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(root.FullName)).Current.TeamReports;
            Eq("passive", teamPersisted?.CompletionDelivery, "FUI /settings set persists team.completion-delivery");
            Eq("followup", teamPersisted?.BusyOperatorSend, "FUI /settings set persists team.busy-operator-send");
            Eq("wake", teamPersisted?.IdleRootSend, "FUI /settings set persists team.idle-root-send");

            Type(ui, "/settings set team.completion-delivery pull");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set team.busy-operator-send in_turn");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set team.idle-root-send passive");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq(null, new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(root.FullName)).Current.TeamReports,
                "resetting team report settings to defaults clears TeamReports block");

            // Unified locks.json controls via /settings set <key>.locked & Ctrl+L inside picker
            Type(ui, "/settings set fumo.native-web-search.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set team.completion-delivery.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set security.enabled.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set session.approval.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set browser.enabled.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var unifiedLocks = new FuFuCode.Core.Backend.PermissionLockStore(root.FullName);
            Require(unifiedLocks.IsLocked("fumo.native-web-search") &&
                    unifiedLocks.IsLocked(FuFuCode.Core.SettingKeys.TeamCompletionDelivery) &&
                    unifiedLocks.IsLocked(FuFuCode.Core.Security.SecurityPolicyKeys.SecurityEnabled) &&
                    unifiedLocks.IsLocked(FuFuCode.Core.Backend.PermissionKeyRegistry.SessionApproval) &&
                    unifiedLocks.IsLocked("browser.enabled"),
                "FUI /settings set *.locked persists locks across Fumo, TeamReports, Security, SessionApproval and Browser into locks.json");

            // Unknown lock key must fail explicitly (D8)
            var beforeErrors = ui.View().Lines.Count(l => l.Kind == "error");
            Type(ui, "/settings set nonexistent.key.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Require(ui.View().Lines.Count(l => l.Kind == "error") > beforeErrors,
                "FUI /settings set rejects unknown lock key explicitly");

            Type(ui, "/settings fumo");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var lockedItem = ui.View().Overlay!.Items.First(i => i.Value == "fumo.native-web-search");
            Require(lockedItem.Label.Contains("[锁]", StringComparison.Ordinal) &&
                    (lockedItem.Detail?.Contains("已锁定", StringComparison.Ordinal) == true),
                "FUI /settings submenu renders [锁] badge and lock detail");
            Key(ui, ConsoleKey.Escape);
            Key(ui, ConsoleKey.Escape);

            Type(ui, "/settings fumo");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            while (ui.View().Overlay!.Items[ui.View().Overlay!.Selected].Value != "fumo.native-web-search")
                Key(ui, ConsoleKey.DownArrow);
            Key(ui, ConsoleKey.L, ctrl: true);
            Require(!new FuFuCode.Core.Backend.PermissionLockStore(root.FullName).IsLocked("fumo.native-web-search"),
                "Ctrl+L inside FUI /settings toggles lock state cleanly in locks.json");
            Key(ui, ConsoleKey.Escape);
            Key(ui, ConsoleKey.Escape);

            // FUI browser section, atomic browser-settings.json patch, --project locks, honest residual lock message & lock-type metadata
            var browserPath = Path.Combine(root.FullName, "browser-settings.json");
            File.WriteAllText(browserPath, """{"version":1,"browserUseEnabled":true,"userAgent":"Preserve/1.0"}""");
            Type(ui, "/settings browser");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Eq("设置 › 浏览器", ui.View().Overlay?.Title, "FUI /settings browser opens browser section");
            var browseItem = ui.View().Overlay!.Items.First(i => i.Value == "browser.default-browse");
            var enabledItem = ui.View().Overlay!.Items.First(i => i.Value == "browser.enabled");
            Require(browseItem.Detail?.Contains("开关锁 + 范围锁", StringComparison.Ordinal) == true,
                "enum browser.default-browse advertises switch + range lock");
            Require(enabledItem.Detail?.Contains("仅开关锁", StringComparison.Ordinal) == true,
                "bool browser.enabled advertises switch-only lock");
            Key(ui, ConsoleKey.Escape);
            Key(ui, ConsoleKey.Escape);

            Type(ui, "/settings set browser.enabled false");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            using (var bDoc = JsonDocument.Parse(File.ReadAllText(browserPath)))
            {
                Eq(false, bDoc.RootElement.GetProperty("browserUseEnabled").GetBoolean(), "FUI writes browser.enabled");
                Eq("Preserve/1.0", bDoc.RootElement.GetProperty("userAgent").GetString(), "FUI preserves unrelated browser-settings fields");
            }

            // Project-layer lock & honest message when clearing only one layer
            Type(ui, "/settings set fumo.command-timeout.locked true --project");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var projLockStore = new FuFuCode.Core.Backend.PermissionLockStore(root.FullName, @"C:\fixture\fui");
            Require(projLockStore.Resolve("fumo.command-timeout").Layer == "project", "--project writes project-layer lock");
            Type(ui, "/settings set fumo.command-timeout.locked true");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Type(ui, "/settings set fumo.command-timeout.locked false --project");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Require(ui.View().Lines.Any(l => l.Text.Contains("仍受", StringComparison.Ordinal)),
                "clearing project lock while global lock remains reports honestly");

            // FuiAskUserDialog parses elevations with fail-safe deny default
            const string elevPayload = """
                {
                  "elevations": [
                    {
                      "id": "e1",
                      "key": "fumo.model-grant.saveproject",
                      "title": "模型授权：保存项目配置",
                      "action": "grant",
                      "currentValue": "false",
                      "lockState": "Free",
                      "advisory": "Risky",
                      "suggestedScope": "project",
                      "allowedScopes": ["deny", "session", "project", "global"]
                    }
                  ]
                }
                """;
            FuFuCode.Core.PiExtensionUiResponse? capturedResp = null;
            var askDialog = FuiAskUserDialog.TryCreate(
                new TuiEvent.DialogRequest("req-e1", "ask_user", "提权请求", PayloadJson: elevPayload),
                r => capturedResp = r);
            Require(askDialog is not null, "FuiAskUserDialog parses elevation-only payload");
            var (_, closedElev, submitBtn, cancelledElev) =
                askDialog!.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            Require(closedElev && !cancelledElev, "FuiAskUserDialog closes on Enter submit");
            askDialog.OnSubmit?.Invoke(submitBtn ?? askDialog.PrimaryButtonId, askDialog);
            Require(capturedResp?.Value is { Length: > 0 }, "FuiAskUserDialog submits elevation response");
            using var respDoc = JsonDocument.Parse(capturedResp!.Value!);
            Eq("deny", respDoc.RootElement.GetProperty("elevationDecisions")[0].GetProperty("decision").GetString(),
                "FuiAskUserDialog defaults elevation decision to deny");

            // FUI CLI flags
            Eq("off", TuiOptions.Parse(["--no-checkpoints"]).CheckpointsMode, "fui --no-checkpoints parses off");
            Eq("on", TuiOptions.Parse(["--checkpoints", "on"]).CheckpointsMode, "fui --checkpoints on parses on");
            Eq("auto", TuiOptions.Parse(["--checkpoints=auto"]).CheckpointsMode, "fui --checkpoints=auto parses auto");
            foreach (var bad in new[]
            {
                new[] { "--checkpoints=bogus" },
                new[] { "--no-checkpoints", "--checkpoints=on" },
                new[] { "--checkpoints=" }
            })
            {
                try { TuiOptions.Parse(bad); throw new Exception("Invalid FUI checkpoint args accepted: " + string.Join(" ", bad)); }
                catch (ArgumentException) { }
            }
        }
        finally { root.Delete(true); }
    }

    private static DirectoryInfo NewRoot()
    {
        var basePath = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(basePath, "fui-settings-" + Guid.NewGuid().ToString("N")));
    }

    private static IReadOnlyDictionary<string, string?> Env(params (string Key, string Value)[] values) =>
        values.ToDictionary(item => item.Key, item => (string?)item.Value, StringComparer.OrdinalIgnoreCase);

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text)
            ui.Key(new(ch, (ConsoleKey)0, false, false, false), 24, 100, 12);
    }

    private static void Key(TuiController ui, ConsoleKey key, bool ctrl = false, bool alt = false, bool shift = false) =>
        ui.Key(new('\0', key, shift, alt, ctrl), 24, 100, 12);

    private sealed class Session : ITuiSession, IFuiStatusProvider
    {
        private readonly System.Threading.Channels.Channel<TuiEvent> _events =
            System.Threading.Channels.Channel.CreateUnbounded<TuiEvent>();

        public string Project => @"C:\fixture\fui";
        public string Id => "session";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History => [];
        public System.Threading.Channels.ChannelReader<TuiEvent> Events => _events.Reader;
        public int Queue { get; init; }
        public string? Usage { get; init; }
        public long? Window { get; init; }
        public long? UsedTokens { get; init; }
        public double? Threshold { get; init; }
        public int QueuedCount => Queue;
        public string? UsageSummary => Usage;
        public long? ContextWindow => Window;
        public long? ContextTokens => UsedTokens;
        public double? CompactionThreshold => Threshold;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void OnTurn(FuiTurnOutcome outcome, string? summary) =>
            _events.Writer.TryWrite(new TuiEvent.TurnFinished(outcome, summary));
    }

    private static void Require(bool condition, string context)
    {
        if (!condition) throw new Exception(context);
    }

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{context}: expected [{expected}], got [{actual}]");
    }
}
