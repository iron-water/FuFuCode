using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class InteractiveAskAudioAndTitleTests
{
    internal static async Task RunAsync()
    {
        AudioSynthesizerProducesValidWavForAllPresets();
        await MultiEventNotificationsAndSoundAuditionAsync();
        DynamicTitleBarAndRenameModes();
        await EveryTurnAutoTitleAndManualAiRenameAsync();
        await AskUserPrimitiveAndTuiWidgetEndToEndAsync();
        AskUserMouseDoubleClickTests();
        AskUserHistoryScrollAndInspectionTests();
        AskUserToolCardProjection();
        MutedGrayContrastAndNoDoubleDimming();
        await HostElevationHeaderDialogAndRestartAsync();
        await SteerAndQueueGracefulDegradationAsync();
    }

    private static void AudioSynthesizerProducesValidWavForAllPresets()
    {
        foreach (var preset in FuiAudioPlayer.Presets)
        {
            if (preset.Id == FuiAudioPlayer.OffId) continue;
            var wav = FuiAudioPlayer.SynthesizeWav(preset.Id);
            Require(wav.Length > 44, $"preset {preset.Id} generates non-empty WAV");
            Require(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" &&
                    Encoding.ASCII.GetString(wav, 8, 4) == "WAVE" &&
                    Encoding.ASCII.GetString(wav, 12, 4) == "fmt " &&
                    Encoding.ASCII.GetString(wav, 36, 4) == "data",
                $"preset {preset.Id} emits valid RIFF/WAVE PCM header");
        }
        Eq("chime", FuiAudioPlayer.SoundIdFor(FuiSettings.Default, FuiNotificationEventKind.Complete), "default complete chime");
        Eq("pulse", FuiAudioPlayer.SoundIdFor(FuiSettings.Default, FuiNotificationEventKind.Attention), "default attention chime");
        Eq("alert", FuiAudioPlayer.SoundIdFor(FuiSettings.Default, FuiNotificationEventKind.Error), "default error chime");
        Eq("off", FuiAudioPlayer.SoundIdFor(FuiSettings.Default with { NotificationSound = false }, FuiNotificationEventKind.Complete),
            "master sound switch mutes all chimes");
    }

    private static async Task MultiEventNotificationsAndSoundAuditionAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-notify-audio-");
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var played = new List<(string Timbre, bool Sync)>();
            var desktopNotices = new List<string>();
            var session = new WaveDialogSession();
            var ui = new TuiController(
                session,
                CancellationToken.None,
                dataRoot: root.FullName,
                settings: store,
                notification: (_, _, body) => desktopNotices.Add(body),
                soundPlayer: (timbre, sync) => played.Add((timbre, sync)));

            // 1. Completed turn plays complete chime.
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "ok"));
            ui.Update();
            Require(played.Any(p => p.Timbre == "chime"), "completed turn triggers default complete chime");
            Require(desktopNotices.Any(n => n.Contains("回合已完成", StringComparison.Ordinal)), "completed turn emits desktop notification");

            // 2. Approval / Q&A plays distinct attention chime.
            played.Clear();
            session.Emit(new TuiEvent.Approval("ap-1", "allow run_command?"));
            ui.Update();
            Require(played.Any(p => p.Timbre == "pulse"), "approval request triggers distinct attention chime");
            session.Emit(new TuiEvent.ApprovalClosed("ap-1"));
            ui.Update();
            ui.Painted(0, true);

            // 3. Failed turn plays distinct error chime.
            played.Clear();
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Failed, "HTTP 500"));
            ui.Update();
            Require(played.Any(p => p.Timbre == "alert"), "failed turn triggers distinct error chime");

            // 4. Settings sound audition: open /settings notifications, press Enter on sound-complete, move down => immediate preview!
            played.Clear();
            Type(ui, "/settings notifications");
            Submit(ui);
            var view = ui.View();
            Require(view.Overlay is { Title: var title } && title.Contains("通知", StringComparison.Ordinal),
                $"/settings notifications opens dedicated notification & audio submenu (got overlay={view.Overlay?.Title ?? "<null>"}, draft={view.Draft})");

            // Select "sound-complete" and press Enter to open 1-click audition picker.
            var items = view.Overlay!.Items;
            var completeIdx = -1;
            for (var i = 0; i < items.Count; i++)
                if (items[i].Value == "sound-complete") { completeIdx = i; break; }
            Require(completeIdx >= 0, "sound-complete setting listed in notifications submenu");
            for (var step = 0; step < items.Count && ui.View().Overlay!.Selected != completeIdx; step++)
                ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
            ui.Update();
            Require(ui.View().Overlay is { Title: var pickTitle } && pickTitle.Contains("试听", StringComparison.Ordinal),
                "Enter on sound setting opens live audition picker");

            // Moving down to "marimba" plays live preview immediately.
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
            ui.Update();
            Require(played.Any(p => p.Timbre == "marimba"), "moving cursor in sound picker immediately auditions timbre");

            // Pressing Enter saves "marimba" to disk!
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
            ui.Update();
            Eq("marimba", FuiSettingsStore.Load(root.FullName).Current.SoundOnComplete,
                "chosen timbre persists cleanly to settings.json");
            await Task.CompletedTask;
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static void DynamicTitleBarAndRenameModes()
    {
        var baseView = new TuiView(@"C:\Projects\FuFuCode", "s1", "m", "就绪", [], "", 0, 0, null, SessionTitle: "测试标题");
        var busy0 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true }, 0);
        var busy1 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true }, 350);
        Require(busy0.StartsWith("◐ ", StringComparison.Ordinal) && busy1.StartsWith("◓ ", StringComparison.Ordinal),
            "working terminal title bar rotates live spinner glyph across ticks");

        var think0 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true, LiveThinkingLine = "正在分析" }, 0);
        var think1 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true, LiveThinkingLine = "正在分析" }, 350);
        Require(think0.StartsWith("♪ ", StringComparison.Ordinal) && think1.StartsWith("♫ ", StringComparison.Ordinal),
            "thinking terminal title bar animates musical note glyph dynamically");

        var errTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Status = "回合失败" }, 1000);
        Require(errTitle.StartsWith("× ", StringComparison.Ordinal), "failed idle state reflects × glyph in title bar");

        var intTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Status = "已中断" }, 1000);
        Require(intTitle.StartsWith("■ ", StringComparison.Ordinal), "interrupted idle state reflects ■ glyph in title bar");

        var localConfirm = new FuiDialogView("confirm:config-reset", "确认重置", null, [], [], 0, 0, 0, "", IsExtensionDialog: false);
        var localTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Dialog = localConfirm }, 0);
        Require(localTitle.StartsWith("✦ ", StringComparison.Ordinal), "local confirm dialog with colon ID does not trigger ask_user glyph");

        var extDialog = new FuiDialogView("ask_user:d1", "模型提问", null, [], [], 0, 0, 0, "", IsExtensionDialog: true);
        var askTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Dialog = extDialog }, 0);
        Require(askTitle.StartsWith("? ", StringComparison.Ordinal), "extension dialog triggers ask_user glyph in title bar");
    }

    private static async Task EveryTurnAutoTitleAndManualAiRenameAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-title-modes-");
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            store.Update(s => s with { AutoTitleMode = "every" });
            var session = new WaveDialogSession();
            var ui = new TuiController(session, CancellationToken.None, dataRoot: root.FullName, settings: store);

            // Turn 1
            session.Emit(new TuiEvent.Message("u1", "user", "第一步：修表格"));
            session.Emit(new TuiEvent.Message("a1", "assistant", "已修复表格渲染"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-1"; });
            Eq(1, session.GenerateCalls, "every-turn mode names turn 1");

            // Turn 2 updates title again because NameUserSet == false!
            session.Emit(new TuiEvent.Message("u2", "user", "第二步：加音频通知"));
            session.Emit(new TuiEvent.Message("a2", "assistant", "已实现提示音系统"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-2"; });
            Eq(2, session.GenerateCalls, "every-turn mode updates title after turn 2");

            // Manual user lock prevents automatic overwrite on turn 3
            session.UserLockedName = true;
            session.Emit(new TuiEvent.Message("u3", "user", "第三步：别改我的名字"));
            session.Emit(new TuiEvent.Message("a3", "assistant", "好的"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            ui.Update();
            await Task.Delay(80);
            ui.Update();
            Eq(2, session.GenerateCalls, "every-turn mode respects manually renamed title");

            // Human-triggered /rename auto overrides and unlocks UserLockedName so every-mode resumes!
            Type(ui, "/rename auto");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-3"; });
            Eq(3, session.GenerateCalls, "/rename auto triggers manual AI summarize & rename");
            Require(!session.UserLockedName, "/rename auto clears manual name lock");

            // Turn 4 updates again after unlock
            session.Emit(new TuiEvent.Message("u4", "user", "第四步：交回自动命名"));
            session.Emit(new TuiEvent.Message("a4", "assistant", "已交回"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-4"; });
            Eq(4, session.GenerateCalls, "every-turn mode resumes automatic rename after /rename auto unlock");

            // Bare /rename opens 2-option rename mode menu (manual vs AI) in every/first modes.
            Type(ui, "/rename");
            Submit(ui);
            Require(ui.View().Overlay is { Items.Count: 2 } menu &&
                    menu.Items.Any(c => c.Value == "manual") &&
                    menu.Items.Any(c => c.Value == "ai"),
                "bare /rename offers both manual input and AI summarize rename");
            ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);

            // Full-auto every-X-turns (X = 3): Turn 1 names immediately, Turns 2 & 3 skip, Turn 4 updates.
            store.Update(s => s with { AutoTitleMode = "every", AutoTitleInterval = 3 });
            var intervalSession = new WaveDialogSession();
            var intervalUi = new TuiController(intervalSession, CancellationToken.None, dataRoot: root.FullName, settings: store);
            intervalSession.Emit(new TuiEvent.Message("u1", "user", "第1轮任务"));
            intervalSession.Emit(new TuiEvent.Message("a1", "assistant", "第1轮完成"));
            intervalSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { intervalUi.Update(); return intervalSession.SessionTitle == "AI标题-1"; });
            Eq(1, intervalSession.GenerateCalls, "every-X-turns names untitled session immediately on turn 1");

            for (var t = 2; t <= 3; t++)
            {
                intervalSession.Emit(new TuiEvent.Message($"u{t}", "user", $"第{t}轮"));
                intervalSession.Emit(new TuiEvent.Message($"a{t}", "assistant", $"回复{t}"));
                intervalSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
                intervalUi.Update();
                await Task.Delay(60);
                intervalUi.Update();
                Eq(1, intervalSession.GenerateCalls, $"every-3-turns skips turn {t}");
            }

            intervalSession.Emit(new TuiEvent.Message("u4", "user", "第4轮总结"));
            intervalSession.Emit(new TuiEvent.Message("a4", "assistant", "完成第4轮"));
            intervalSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { intervalUi.Update(); return intervalSession.SessionTitle == "AI标题-2"; });
            Eq(2, intervalSession.GenerateCalls, "every-3-turns refreshes title after 3 additional completed turns");

            // Semi-auto ("semi"): no automatic naming on turn completion; bare /rename triggers AI summarize directly.
            store.Update(s => s with { AutoTitleMode = "semi" });
            var semiSession = new WaveDialogSession();
            var semiUi = new TuiController(semiSession, CancellationToken.None, dataRoot: root.FullName, settings: store);
            semiSession.Emit(new TuiEvent.Message("u1", "user", "半自动命名测试"));
            semiSession.Emit(new TuiEvent.Message("a1", "assistant", "收到"));
            semiSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            semiUi.Update();
            await Task.Delay(60);
            semiUi.Update();
            Eq(0, semiSession.GenerateCalls, "semi-auto mode does not auto-name after turn completion");
            Type(semiUi, "/rename");
            Submit(semiUi);
            await WaitUntilAsync(() => { semiUi.Update(); return semiSession.SessionTitle == "AI标题-1"; });
            Eq(1, semiSession.GenerateCalls, "semi-auto bare /rename directly triggers AI summarize & rename");

            // Full-manual ("off"): no automatic naming; bare /rename goes straight to inline manual edit.
            store.Update(s => s with { AutoTitleMode = "off" });
            var manualSession = new WaveDialogSession();
            var manualUi = new TuiController(manualSession, CancellationToken.None, dataRoot: root.FullName, settings: store);
            manualSession.Emit(new TuiEvent.Message("u1", "user", "全人工命名测试"));
            manualSession.Emit(new TuiEvent.Message("a1", "assistant", "收到"));
            manualSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            manualUi.Update();
            await Task.Delay(60);
            manualUi.Update();
            Eq(0, manualSession.GenerateCalls, "full-manual mode does not auto-name");
            Type(manualUi, "/rename");
            Submit(manualUi);
            Require(manualUi.View().Overlay is null && manualUi.View().InlineEditHint is not null,
                "full-manual bare /rename enters direct inline manual rename without picker");

            // Verify autoTitleInterval persists through settings JSON round-trip.
            store.Update(s => s with { AutoTitleMode = "every", AutoTitleInterval = 5 });
            var reloaded = FuiSettingsStore.Load(root.FullName).Current;
            Eq("every", reloaded.AutoTitleMode, "AutoTitleMode persists");
            Eq(5, reloaded.AutoTitleInterval, "AutoTitleInterval persists");
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static async Task AskUserPrimitiveAndTuiWidgetEndToEndAsync()
    {
        // 1. Primitive descriptor & PlanSafe verification + headless fallback + handler round-trip.
        var desc = ProductionToolDispatcher.Describe("ask_user");
        Require(desc.PlanSafe && !desc.ChangesWorkspace && desc.Source == ToolSource.Primitive,
            "ask_user is a PlanSafe FUMO kernel primitive alongside update_plan");
        Require(ProductionToolDispatcher.GetBuiltinToolDefinitions().Any(d => d.Name == "ask_user"),
            "ask_user is registered in builtin tool definitions");

        var tempDir = Directory.CreateTempSubdirectory("fui-ask-prim-");
        try
        {
            var dispatcher = new ProductionToolDispatcher(tempDir.FullName) { Mode = PermissionMode.Plan };
            const string askArgs = """
                {
                  "title": "确认实现细节",
                  "questions": [
                    {
                      "id": "arch",
                      "header": "存储方案",
                      "question": "希望使用哪种本地存储？",
                      "options": [
                        { "label": "SQLite", "description": "单文件事务安全", "recommended": true },
                        { "label": "JSONL", "description": "纯文本易查看" }
                      ]
                    },
                    {
                      "id": "features",
                      "header": "附加能力",
                      "question": "需要哪些辅助能力？",
                      "multi_select": true,
                      "options": [
                        { "label": "提示音" },
                        { "label": "桌面通知" }
                      ]
                    }
                  ]
                }
                """;

            // A bare dispatcher has neither an interactive UI nor a host inbox to suspend on.
            var noUiRes = await dispatcher.DispatchAsync(new PureToolCall("c0", "ask_user", askArgs))
                .WaitAsync(TimeSpan.FromSeconds(3));
            Require(noUiRes is { Success: false, Suspension: null } &&
                    noUiRes.Content.Contains("文字提问", StringComparison.Ordinal),
                "ask_user without a handler must suggest a text question instead of suspending or assuming consent");

            // With handler in Plan mode succeeds cleanly!
            dispatcher.AskUserHandler = (req, _) => Task.FromResult(new UserQuestionResponse(
                Cancelled: false,
                Answers:
                [
                    new UserQuestionAnswer("arch", ["SQLite"]),
                    new UserQuestionAnswer("features", ["提示音", "桌面通知"], "音量适中")
                ]));
            var okRes = await dispatcher.DispatchAsync(new PureToolCall("c1", "ask_user", askArgs));
            Require(okRes.Success &&
                    okRes.Content.Contains("\"status\":\"answered\"", StringComparison.Ordinal) &&
                    okRes.Content.Contains("SQLite", StringComparison.Ordinal) &&
                    okRes.Content.Contains("音量适中", StringComparison.Ordinal),
                "ask_user executes in Plan mode and returns structured answers JSON");

            // 2. Interactive TUI multi-question widget keyboard flow + attention chime!
            var played = new List<string>();
            var session = new WaveDialogSession();
            var ui = new TuiController(session, CancellationToken.None, soundPlayer: (t, _) => played.Add(t));
            session.Emit(new TuiEvent.DialogRequest("req-1", "ask_user", "确认实现细节", PayloadJson: askArgs));
            ui.Update();

            Require(played.Contains("pulse"), "opening ask_user Q&A dialog plays attention chime");
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.Tabs is { Count: 2 },
                "multi-question ask_user opens tabbed interactive FuiDialog");

            var frame = new TerminalLayout().Arrange(ui.View(), 100, 28);
            var text = string.Join('\n', frame.Rows.Select(r => r.Text));
            Require(text.Contains("存储方案", StringComparison.Ordinal) &&
                    text.Contains("附加能力", StringComparison.Ordinal) &&
                    text.Contains("★ 推荐", StringComparison.Ordinal) &&
                    text.Contains("单文件事务安全", StringComparison.Ordinal),
                "FuiDialogPanel renders question tabs, recommended badge, and option descriptions");

            // Question 1: press Down to choose "JSONL", then Enter advances to Question 2!
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 28, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 28, 0);
            ui.Update();
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.ActiveTabIndex == 1,
                "Enter on question 1 advances smoothly to question 2 without closing");

            // Question 2 (multi-select): Space checks option 1 ("提示音"), Down + Space checks option 2 ("桌面通知"), Enter submits!
            ui.Key(new(' ', ConsoleKey.Spacebar, false, false, false), 28, 0);
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 28, 0);
            ui.Key(new(' ', ConsoleKey.Spacebar, false, false, false), 28, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 28, 0);
            ui.Update();

            Require(ui.ActiveDialog is null, "Enter on final question submits and closes Q&A dialog");
            Require(session.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: { Length: > 0 } json } &&
                    json.Contains("JSONL", StringComparison.Ordinal) &&
                    json.Contains("提示音", StringComparison.Ordinal) &&
                    json.Contains("桌面通知", StringComparison.Ordinal),
                "submitted Q&A response carries all multi-question selections back to FUMO");
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    private static void AskUserMouseDoubleClickTests()
    {
        static void ClickRadio(TuiController ui, TerminalLayout layout, int subIndex, double timestampMs)
        {
            var frame = layout.Arrange(ui.View(), 100, 28);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, frame);
            var hitInfo = frame.Mouse!.DialogHits!
                .First(h => h.Kind == FuiDialogHitKind.RadioOption && h.SubIndex == subIndex);
            var ev = new MouseEvent(0, hitInfo.StartCol + 2, hitInfo.Row, false, MouseWheel.None, false, true, timestampMs);
            ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, ev));
            ui.Update();
        }

        // 1. Single-question ask_user: single click selects without submitting; clicking another option does not submit;
        //    double-clicking an option confirms and submits immediately.
        var singleArgs = """
            {
              "title": "选择构建方式",
              "questions": [
                {
                  "id": "build",
                  "header": "构建",
                  "question": "选择默认构建配置",
                  "allow_custom": true,
                  "options": [
                    { "label": "Debug", "description": "快速增量构建" },
                    { "label": "Release", "description": "优化发布构建", "recommended": true }
                  ]
                }
              ]
            }
            """;
        var layout = new TerminalLayout();
        var session1 = new WaveDialogSession();
        var ui1 = new TuiController(session1, CancellationToken.None);
        session1.Emit(new TuiEvent.DialogRequest("req-dbl-1", "ask_user", "选择构建方式", PayloadJson: singleArgs));
        ui1.Update();
        Require(ui1.ActiveDialog is not null, "single-question ask_user dialog opens");

        // Single click option 0 (Debug) -> selects Debug, stays open.
        ClickRadio(ui1, layout, subIndex: 0, timestampMs: 1000);
        Require(ui1.ActiveDialog is not null && ui1.ActiveDialog.FindField("choice")?.SelectedIndex == 0,
            "single click selects option 0 without closing dialog");
        Require(session1.LastDialogResponse is null, "single click does not submit response");

        // Rapid click on a DIFFERENT option (option 1: Release) -> switches selection, stays open (not double-click).
        ClickRadio(ui1, layout, subIndex: 1, timestampMs: 1120);
        Require(ui1.ActiveDialog is not null && ui1.ActiveDialog.FindField("choice")?.SelectedIndex == 1,
            "rapid click on different option switches choice without submitting");
        Require(session1.LastDialogResponse is null, "switching options does not trigger double-click submit");

        // Second click on option 1 within 650ms -> double-click confirms & submits!
        ClickRadio(ui1, layout, subIndex: 1, timestampMs: 1280);
        Require(ui1.ActiveDialog is null, "double-click on radio option submits and closes single-question ask_user dialog");
        Require(session1.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: { Length: > 0 } json1 } &&
                json1.Contains("\"Release\"", StringComparison.Ordinal),
            "double-click submit sends the double-clicked option value");

        // 2. Double-clicking "其他（自定义输入）" with empty custom text focuses the custom input instead of submitting empty.
        var sessionCustom = new WaveDialogSession();
        var uiCustom = new TuiController(sessionCustom, CancellationToken.None);
        sessionCustom.Emit(new TuiEvent.DialogRequest("req-dbl-custom", "ask_user", "选择构建方式", PayloadJson: singleArgs));
        uiCustom.Update();
        ClickRadio(uiCustom, layout, subIndex: 2, timestampMs: 2000);
        ClickRadio(uiCustom, layout, subIndex: 2, timestampMs: 2150);
        Require(uiCustom.ActiveDialog is not null && uiCustom.ActiveDialog.FocusedField?.Id == "custom",
            "double-clicking 'Other' with empty custom text focuses custom input rather than submitting empty");
        Require(sessionCustom.LastDialogResponse is null, "empty custom option double-click keeps dialog open");

        // 3. Multi-question ask_user: double-clicking Q1 option advances to Q2 and resets double-click state so
        //    clicking the same option index on Q2 right away does NOT accidentally submit Q2; a second click submits all!
        var multiArgs = """
            {
              "title": "两题确认",
              "questions": [
                {
                  "id": "q1",
                  "header": "第一题",
                  "question": "选数据库",
                  "allow_custom": false,
                  "options": [
                    { "label": "SQLite" },
                    { "label": "JSONL" }
                  ]
                },
                {
                  "id": "q2",
                  "header": "第二题",
                  "question": "选主题",
                  "allow_custom": false,
                  "options": [
                    { "label": "Dark" },
                    { "label": "Light" }
                  ]
                }
              ]
            }
            """;
        var sessionMulti = new WaveDialogSession();
        var uiMulti = new TuiController(sessionMulti, CancellationToken.None);
        sessionMulti.Emit(new TuiEvent.DialogRequest("req-dbl-multi", "ask_user", "两题确认", PayloadJson: multiArgs));
        uiMulti.Update();
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3000);
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3150);
        Require(uiMulti.ActiveDialog is not null && uiMulti.ActiveDialog.ActiveTabIndex == 1,
            "double-clicking Q1 radio option advances smoothly to Q2");
        Require(sessionMulti.LastDialogResponse is null, "Q1 double-click does not submit before Q2");

        // Immediate single click on Q2 option 1 (only 100ms after Q1 double-click!) must NOT confirm Q2 yet.
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3250);
        Require(uiMulti.ActiveDialog is not null && uiMulti.ActiveDialog.ActiveTabIndex == 1,
            "first click on Q2 option 1 does not inherit Q1 double-click state");
        Require(sessionMulti.LastDialogResponse is null, "Q2 single click keeps dialog open");

        // Second click on Q2 option 1 confirms and submits both answers.
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3420);
        Require(uiMulti.ActiveDialog is null, "double-click on final question radio submits and closes dialog");
        Require(sessionMulti.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: { Length: > 0 } jsonMulti } &&
                jsonMulti.Contains("\"JSONL\"", StringComparison.Ordinal) &&
                jsonMulti.Contains("\"Light\"", StringComparison.Ordinal),
            "multi-question double-click response contains selections from both questions");

        // 4. Extension "select" radio dialog also supports double-click confirm.
        var sessionSel = new WaveDialogSession();
        var uiSel = new TuiController(sessionSel, CancellationToken.None);
        sessionSel.Emit(new TuiEvent.DialogRequest("req-sel-1", "select", "选择目标", Options: ["Alpha", "Beta"]));
        uiSel.Update();
        ClickRadio(uiSel, layout, subIndex: 1, timestampMs: 4000);
        Require(uiSel.ActiveDialog is not null, "single click in select dialog keeps dialog open");
        ClickRadio(uiSel, layout, subIndex: 1, timestampMs: 4180);
        Require(uiSel.ActiveDialog is null &&
                sessionSel.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: "Beta" },
            "double-click in select dialog confirms chosen option");
    }

    private static void AskUserHistoryScrollAndInspectionTests()
    {
        var history = new List<TuiLine>
        {
            new("user", "第 1 轮历史提问：核对旧消息详情"),
            new("tool", "", new ToolCallSnapshot("read_file", """{"path":"src/Demo.cs"}""", ToolCallStatus.Completed,
                Output: string.Join("\n", Enumerable.Range(1, 14).Select(i => $"Tool line {i:D2}")))),
            new("assistant", string.Join("\n", Enumerable.Range(1, 28).Select(i => $"第 1 轮回复第 {i:D2} 行 · history_token_{i:D2}"))),
            new("user", "第 2 轮提问：发起问答前的上下文"),
            new("assistant", string.Join("\n", Enumerable.Range(1, 16).Select(i => $"第 2 轮回复第 {i:D2} 行")))
        };

        // 1. Non-overflowing ask_user dialog (DialogMaxScroll == 0):
        //    mouse wheel scrolls transcript above the dialog AND over the dialog, scrollbar/chrome appear,
        //    and transcript above DialogTop supports scrollbar scrub, jump-latest, pinned prompt, and drag-select + Ctrl+C!
        const string shortAskArgs = """
            {
              "title": "确认短问答",
              "questions": [
                {
                  "id": "q1",
                  "header": "选项",
                  "question": "选哪个？",
                  "options": [
                    { "label": "Alpha", "description": "方案 A" },
                    { "label": "Beta", "description": "方案 B" }
                  ]
                }
              ]
            }
            """;
        var sessionShort = new WaveDialogSession(history);
        var uiShort = new TuiController(sessionShort, CancellationToken.None);
        var layout = new TerminalLayout();
        sessionShort.Emit(new TuiEvent.DialogRequest("req-hist-short", "ask_user", "确认短问答", PayloadJson: shortAskArgs));
        uiShort.Update();
        Require(uiShort.ActiveDialog is not null, "short ask_user opens dialog");

        TerminalFrame PaintShort(int width = 100, int height = 34)
        {
            var f = layout.Arrange(uiShort.View(), width, height);
            uiShort.UpdateLayoutMetrics(width, 0, 0, 0, 0, f);
            return f;
        }

        var frameShort = PaintShort();
        Require(frameShort.MaxScroll > 6, $"short ask_user keeps scrollable upper transcript (max={frameShort.MaxScroll})");
        Require(frameShort.Mouse!.DialogTop > 2, $"dialog sits below transcript (dialogTop={frameShort.Mouse.DialogTop})");
        Eq(0, frameShort.Mouse.DialogMaxScroll, "short ask_user fits without internal dialog scrollbar");
        Require(frameShort.Mouse.TranscriptScrollbarCol >= 0,
            "overflowing transcript shows right-edge scrollbar while ask_user is open");

        // Scroll up while cursor is inside the transcript region above the dialog.
        var wheelAboveUp = new MouseEvent(64, 12, Math.Max(1, frameShort.Mouse.TranscriptTopRow + 1), false, MouseWheel.Up, false, false, TimestampMs: 100);
        uiShort.Mouse(wheelAboveUp, frameShort.ViewportRows, frameShort.MaxScroll, frameShort.PickerRows, MouseHit.None);
        Require(uiShort.View().Scroll > 0, "wheel up over transcript above ask_user scrolls history");

        // Scroll up even when cursor rests over the non-scrollable ask_user card.
        var prevScroll = uiShort.View().Scroll;
        var wheelOnShortDlgUp = new MouseEvent(64, 12, frameShort.Mouse.DialogTop + 2, false, MouseWheel.Up, false, false, TimestampMs: 400);
        uiShort.Mouse(wheelOnShortDlgUp, frameShort.ViewportRows, frameShort.MaxScroll, frameShort.PickerRows, MouseHit.None);
        Require(uiShort.View().Scroll > prevScroll, "wheel over non-scrollable ask_user falls through to transcript history");
        Eq(0, uiShort.ActiveDialog!.Scroll, "non-scrollable dialog scroll stays 0");

        // Scrolled-up frame exposes clickable PinnedPrompt, JumpLatest pill, and draggable TranscriptScrollbar.
        var scrolledShort = PaintShort();
        Require(scrolledShort.Mouse!.JumpLatestRow > 0, "scrolled ask_user view shows jump-latest bar");
        Require(scrolledShort.Mouse.TranscriptScrollbarTop >= 0, "scrolled ask_user view keeps transcript scrollbar bounds");

        var sbTopClick = new MouseEvent(0, scrolledShort.Mouse.ChatOffsetX + scrolledShort.Mouse.TranscriptScrollbarCol,
            scrolledShort.Mouse.TranscriptScrollbarTop, false, MouseWheel.None, false, true);
        var sbTopHit = MouseInput.HitTest(scrolledShort.Mouse, sbTopClick);
        Eq(MouseHitKind.TranscriptScrollbar, sbTopHit.Kind, "clicking above-dialog scrollbar hits TranscriptScrollbar");
        uiShort.Mouse(sbTopClick, scrolledShort.ViewportRows, scrolledShort.MaxScroll, scrolledShort.PickerRows, sbTopHit);
        uiShort.Mouse(new MouseEvent(0, sbTopClick.Column, sbTopClick.Row, true, MouseWheel.None, false, false),
            scrolledShort.ViewportRows, scrolledShort.MaxScroll, scrolledShort.PickerRows, MouseHit.None);
        Eq(scrolledShort.MaxScroll, uiShort.View().Scroll, "clicking top of transcript scrollbar jumps to oldest history during ask_user");

        // Clicking inside dialog still operates dialog controls, while clicking disabled composer below dialog is blocked.
        var dlgFrame = PaintShort();
        var radioHit = dlgFrame.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.RadioOption && h.SubIndex == 1);
        var radioClick = new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + radioHit.StartCol + 1, radioHit.Row, false, MouseWheel.None, false, true);
        Eq(MouseHitKind.DialogControl, MouseInput.HitTest(dlgFrame.Mouse, radioClick).Kind,
            "clicking radio option inside dialog hits DialogControl");
        if (dlgFrame.Mouse.ComposerTop > dlgFrame.Mouse.DialogBottom)
        {
            var blockedComposerClick = new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + 2, dlgFrame.Mouse.ComposerTop, false, MouseWheel.None, false, true);
            Eq(MouseHitKind.None, MouseInput.HitTest(dlgFrame.Mouse, blockedComposerClick).Kind,
                "composer under active ask_user dialog stays non-clickable");
        }

        // Tool card above active ask_user remains clickable to inspect output, and StatusRow does not expose composer resize handle.
        var toolRow = dlgFrame.Mouse.ToolRows!.First(r => r >= dlgFrame.Mouse.TranscriptTopRow && r <= dlgFrame.Mouse.TranscriptBottomRow);
        var toolClick = new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + 2, toolRow, false, MouseWheel.None, false, true);
        var toolHit = MouseInput.HitTest(dlgFrame.Mouse, toolClick);
        Eq(MouseHitKind.Tool, toolHit.Kind, "clicking tool card above ask_user hits Tool");
        if (dlgFrame.Mouse.StatusRow >= 0 && dlgFrame.Mouse.StatusRow < dlgFrame.Mouse.DialogTop)
        {
            var statusCol = Enumerable.Range(0, dlgFrame.Mouse.ChatWidth - 1)
                .Last(c => dlgFrame.Mouse.StatusZones?.All(z => c < z.Start || c >= z.End) != false);
            var statusHit = MouseInput.HitTest(dlgFrame.Mouse, new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + statusCol,
                dlgFrame.Mouse.StatusRow, false, MouseWheel.None, false, true));
            Require(statusHit.Kind != MouseHitKind.ComposerResizeHandle,
                "StatusRow empty rule above active dialog does not hit ComposerResizeHandle");
        }

        // Drag-select a transcript line above the dialog and copy with Ctrl+C without cancelling ask_user!
        var selRow = Enumerable.Range(dlgFrame.Mouse.TranscriptTopRow,
                dlgFrame.Mouse.TranscriptBottomRow - dlgFrame.Mouse.TranscriptTopRow + 1)
            .First(r => dlgFrame.Rows[r].Text.Contains("第 1 轮回复第", StringComparison.Ordinal));
        var dragDown = new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + 2, selRow, false, MouseWheel.None, false, true);
        var dragHit = MouseInput.HitTest(dlgFrame.Mouse, dragDown);
        Eq(MouseHitKind.ChatArea, dragHit.Kind, "dragging in transcript above ask_user hits ChatArea");
        uiShort.Mouse(dragDown, dlgFrame.ViewportRows, dlgFrame.MaxScroll, dlgFrame.PickerRows, dragHit);
        uiShort.Mouse(new MouseEvent(32, dlgFrame.Mouse.ChatOffsetX + 14, selRow, false, MouseWheel.None, true, false),
            dlgFrame.ViewportRows, dlgFrame.MaxScroll, dlgFrame.PickerRows, MouseHit.None);
        uiShort.Mouse(new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + 14, selRow, true, MouseWheel.None, false, false),
            dlgFrame.ViewportRows, dlgFrame.MaxScroll, dlgFrame.PickerRows, MouseHit.None);
        Require(uiShort.View().TranscriptSelection is not null, "transcript selection highlights above active ask_user");
        uiShort.Key(new('\x03', ConsoleKey.C, false, false, true), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        Require(uiShort.ActiveDialog is not null && sessionShort.LastDialogResponse is null,
            "Ctrl+C with active transcript selection copies without cancelling ask_user");
        Require(uiShort.View().TranscriptSelection is null, "Ctrl+C clears transcript selection after copy");

        // Click JumpLatest pill -> returns to bottom (scroll == 0).
        var pillCol = (dlgFrame.Mouse.JumpLatestStart + dlgFrame.Mouse.JumpLatestEnd) / 2;
        var clickLatest = new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + pillCol, dlgFrame.Mouse.JumpLatestRow, false, MouseWheel.None, false, true);
        var hitLatest = MouseInput.HitTest(dlgFrame.Mouse, clickLatest);
        Eq(MouseHitKind.JumpLatest, hitLatest.Kind, "clicking jump-latest pill above ask_user hits JumpLatest");
        uiShort.Mouse(clickLatest, dlgFrame.ViewportRows, dlgFrame.MaxScroll, dlgFrame.PickerRows, hitLatest);
        Eq(0, uiShort.View().Scroll, "clicking jump-latest above ask_user returns transcript to bottom");

        // End key in options focus returns to bottom; End key inside custom TextInput edits cursor instead of jumping!
        uiShort.Key(new('\0', ConsoleKey.PageUp, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        Require(uiShort.View().Scroll > 0, "PageUp scrolls transcript while ask_user is open");
        uiShort.Key(new('\0', ConsoleKey.End, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        Eq(0, uiShort.View().Scroll, "End while focused on radio option jumps back to latest");

        // Switch focus to custom TextInput, scroll up again, move cursor to Home, then press End -> stays in TextInput!
        uiShort.Key(new('\0', ConsoleKey.DownArrow, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll); // 方案 B
        uiShort.Key(new('\0', ConsoleKey.DownArrow, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll); // custom radio
        var customInput = uiShort.ActiveDialog!.Fields.First(f => f.Kind == FuiDialogControlKind.TextInput);
        uiShort.Key(new('\t', ConsoleKey.Tab, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        Require(uiShort.ActiveDialog.FocusedField == customInput, "Tab moves focus to custom TextInput");
        uiShort.Key(new('a', ConsoleKey.A, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        uiShort.Key(new('b', ConsoleKey.B, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        uiShort.Key(new('\0', ConsoleKey.PageUp, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        Require(uiShort.View().Scroll > 0, "PageUp scrolls transcript even while editing custom text in ask_user");
        uiShort.Key(new('\0', ConsoleKey.Home, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        uiShort.Key(new('\0', ConsoleKey.End, false, false, false), dlgFrame.ViewportRows, dlgFrame.MaxScroll);
        Require(uiShort.View().Scroll > 0 && customInput.TextCursor == 2,
            "End moves TextInput cursor to end without hijacking transcript scroll");

        // 2. Overflowing/scrollable ask_user dialog (DialogMaxScroll > 0):
        //    wheel inside DialogTop..DialogBottom scrolls dialog options, while wheel above DialogTop scrolls transcript!
        var manyOptionsJson = string.Join(",\n", Enumerable.Range(1, 14).Select(i =>
            $$$"""{ "label": "Option {{{i}}}", "description": "长选项说明第 {{{i}}} 项 · 撑满弹窗高度产生内部滚动条" }"""));
        var longAskArgs = $$$"""
            {
              "title": "长列表问答",
              "questions": [
                {
                  "id": "q_long",
                  "header": "长列表",
                  "question": "请滚动选择：",
                  "options": [
                    {{{manyOptionsJson}}}
                  ]
                }
              ]
            }
            """;
        var sessionLong = new WaveDialogSession(history);
        var uiLong = new TuiController(sessionLong, CancellationToken.None);
        sessionLong.Emit(new TuiEvent.DialogRequest("req-hist-long", "ask_user", "长列表问答", PayloadJson: longAskArgs));
        uiLong.Update();
        var longFrame = layout.Arrange(uiLong.View(), 100, 30);
        uiLong.UpdateLayoutMetrics(100, 0, 0, 0, 0, longFrame);
        Require(longFrame.Mouse!.DialogMaxScroll > 0,
            $"overflowing ask_user reports DialogMaxScroll > 0 (got {longFrame.Mouse.DialogMaxScroll})");

        // Wheel Down inside dialog bounds -> scrolls dialog downward, keeps transcript at 0.
        var wheelInDlgDown = new MouseEvent(65, 12, longFrame.Mouse.DialogTop + 3, false, MouseWheel.Down, false, false, TimestampMs: 1000);
        uiLong.Mouse(wheelInDlgDown, longFrame.ViewportRows, longFrame.MaxScroll, longFrame.PickerRows, MouseHit.None);
        Require(uiLong.ActiveDialog!.Scroll > 0 && uiLong.View().Scroll == 0,
            "wheel inside overflowing ask_user scrolls dialog content independently");

        // Wheel Up strictly above DialogTop -> scrolls transcript history upward without moving dialog scroll!
        var dlgScrollBefore = uiLong.ActiveDialog.Scroll;
        var wheelAboveLongDlgUp = new MouseEvent(64, 12, Math.Max(1, longFrame.Mouse.TranscriptTopRow), false, MouseWheel.Up, false, false, TimestampMs: 1300);
        uiLong.Mouse(wheelAboveLongDlgUp, longFrame.ViewportRows, longFrame.MaxScroll, longFrame.PickerRows, MouseHit.None);
        Require(uiLong.View().Scroll > 0 && uiLong.ActiveDialog.Scroll == dlgScrollBefore,
            "wheel above overflowing ask_user scrolls transcript history without shifting dialog scroll");
    }

    private static void AskUserToolCardProjection()
    {
        var card = ToolCallProjection.Project(new ToolCallSnapshot(
            "ask_user",
            """{"title":"架构确认","questions":[{"id":"q1","header":"方案","question":"选哪套方案？"}]}""",
            ToolCallStatus.Completed,
            Output: """{"status":"answered","answers":[{"id":"q1","header":"方案","selected":["SQLite"]}]}"""));
        Eq(ToolCardKind.AskUser, card.Kind, "ask_user classifies as ToolCardKind.AskUser");
        Eq("问答", card.Verb, "ask_user verb is 问答");
        Require(card.Sections.Any(s => s.Title == "回答" && s.Lines.Any(l => l.Text.Contains("SQLite", StringComparison.Ordinal))),
            "ask_user tool card projects structured answers cleanly");
    }

    private static void MutedGrayContrastAndNoDoubleDimming()
    {
        var dark = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var quietStyle = dark.Style(Ink.Quiet);
        Require(!quietStyle.StartsWith("\x1b[2;", StringComparison.Ordinal) &&
                !quietStyle.StartsWith("\x1b[2m", StringComparison.Ordinal) &&
                quietStyle == "\x1b[38;2;166;176;188m",
            $"TrueColor Quiet ink avoids ANSI SGR 2 double-dimming and uses crisp #A6B0BC (got {quietStyle.Replace("\x1b", "\\x1b")})");
    }

    private static async Task HostElevationHeaderDialogAndRestartAsync()
    {
        var previousOverride = HostElevation.IsElevatedOverrideForTesting;
        try
        {
            var layout = new TerminalLayout();
            var baseView = new TuiView(@"C:\Projects\FuFuCode", "s1", "m", "就绪", [], "", 0, 0, null);

            // 1. Normal client + normal host -> no elevation badge.
            var normalFrame = layout.Arrange(baseView with { ClientIsElevated = false, HostIsElevated = false }, 100, 20);
            Require(!normalFrame.Rows[0].Text.Contains("宿主", StringComparison.Ordinal) &&
                    !normalFrame.Rows[0].Text.Contains("管理员", StringComparison.Ordinal),
                "matched normal terminal + normal host shows no elevation badge");

            // 2. Admin client + normal host -> amber mismatch badge + clickable header zone.
            var adminOnUserFrame = layout.Arrange(baseView with { ClientIsElevated = true, HostIsElevated = false }, 100, 20);
            Require(adminOnUserFrame.Rows[0].Text.Contains("⚠ 宿主普通权限", StringComparison.Ordinal),
                "admin terminal connected to normal host shows mismatch badge in header");
            Require(adminOnUserFrame.Mouse?.HeaderZones?.Any(z => z.Action == "host-elevation") == true,
                "mismatch header badge exposes clickable host-elevation action");
            var adminOnUserNarrow = layout.Arrange(baseView with { ClientIsElevated = true, HostIsElevated = false }, 64, 20);
            Require(adminOnUserNarrow.Rows[0].Text.Contains("⚠ 普通宿主", StringComparison.Ordinal),
                "narrow terminal uses compact mismatch badge");

            // 3. Normal client + admin host -> red caution badge.
            var userOnAdminFrame = layout.Arrange(baseView with { ClientIsElevated = false, HostIsElevated = true }, 100, 20);
            Require(userOnAdminFrame.Rows[0].Text.Contains("⚠ 宿主管理员", StringComparison.Ordinal),
                "normal terminal connected to elevated host shows warning badge in header");

            // 4. Admin client + admin host -> matched admin badge.
            var bothAdminFrame = layout.Arrange(baseView with { ClientIsElevated = true, HostIsElevated = true }, 100, 20);
            Require(bothAdminFrame.Rows[0].Text.Contains("⚡ 管理员", StringComparison.Ordinal),
                "matched admin terminal + admin host shows active admin badge");

            // 5. TuiController startup mismatch notice (emitted once per epoch), /host dialog, and restart trigger.
            HostElevation.IsElevatedOverrideForTesting = () => true;
            var session = new WaveDialogSession { HostIsElevated = false, HostPid = 4321, HostEpoch = "epoch-a" };
            var ui = new TuiController(session, CancellationToken.None);
            var noticeCount = ui.View().Lines.Count(l => l.Kind == "info" && l.Text.Contains("FumoHost 为普通用户权限", StringComparison.Ordinal));
            Eq(1, noticeCount, "admin terminal on normal host emits one startup mismatch notice");

            // Subsequent status events for the same epoch must not duplicate the notice.
            session.Emit(new TuiEvent.Status("就绪", false));
            ui.Update();
            Eq(1, ui.View().Lines.Count(l => l.Kind == "info" && l.Text.Contains("FumoHost 为普通用户权限", StringComparison.Ordinal)),
                "same host epoch does not duplicate elevation mismatch notice");

            // /host opens dialog with live elevation snapshot and primary restart button.
            Type(ui, "/host");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return ui.ActiveDialog?.Id == "host-elevation"; });
            Require(ui.ActiveDialog!.Buttons.Any(b => b.Id == "restart" && b.Primary),
                "/host dialog promotes restart button when permissions mismatch");

            // Confirming primary button restarts host (graceful) and aligns elevation.
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
            await WaitUntilAsync(() => { ui.Update(); return session.RestartCalls == 1; });
            Eq(false, session.LastRestartForce, "primary restart button uses graceful host restart");
            Require(ui.View().Lines.Any(l => l.Text.Contains("已重启 FumoHost", StringComparison.Ordinal)),
                "host restart reports completion notice");

            // /host restart force passes force: true.
            Type(ui, "/host restart force");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return session.RestartCalls == 2; });
            Eq(true, session.LastRestartForce, "/host restart force forwards force=true");
        }
        finally
        {
            HostElevation.IsElevatedOverrideForTesting = previousOverride;
        }
    }

    private static async Task SteerAndQueueGracefulDegradationAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-steer-degrade-");
        var previousRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var credential = "FUFUCODE_STEER_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(credential, "loopback-fixture");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = cts.Token;
            var project = root.CreateSubdirectory("project").FullName;
            await using var endpoint = new RuntimeTests.Loopback
            {
                Models = """{"data":[{"id":"fixture-model","input_modalities":["text","image"]}]}"""
            };
            new AppSettingsStore(layout).Update(s => s with
            {
                Endpoint = new("fixture", endpoint.Url, "fixture-model", credential)
            });
            await using var host = await FuFuCode.Daemon.HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] }, ct);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);

            // 1. Steer on an idle session degrades cleanly to a fresh immediate turn (never throws "仅能向运行中的会话插话或排队。").
            endpoint.When("idle steer", false, RuntimeTests.Frame(new { content = "idle steer ok" }, "stop"));
            await session.SteerAsync("idle steer", ct);
            var idleSteerEvents = await RuntimeTests.Settled(session, ct);
            Require(idleSteerEvents.OfType<TuiEvent.Message>().Any(m => m.Kind == "assistant" && m.Text.Contains("idle steer ok", StringComparison.Ordinal)),
                "idle SteerAsync degrades to a normal turn and receives assistant reply");

            // 2. Queue on an idle session also degrades cleanly to a fresh immediate turn.
            endpoint.When("idle queue", false, RuntimeTests.Frame(new { content = "idle queue ok" }, "stop"));
            await session.QueueAsync("idle queue", ct);
            var idleQueueEvents = await RuntimeTests.Settled(session, ct);
            Require(idleQueueEvents.OfType<TuiEvent.Message>().Any(m => m.Kind == "assistant" && m.Text.Contains("idle queue ok", StringComparison.Ordinal)),
                "idle QueueAsync degrades to a normal turn and receives assistant reply");

            // 3. Immediate follow-up/steer right after SendAsync (before ActivityChanged(Running) propagates) succeeds without error.
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            endpoint.When("rapid first", false, RuntimeTests.Frame(new { content = "rapid-1" }), releaseFirst.Task, RuntimeTests.Frame(new { content = " done" }, "stop"));
            endpoint.When("rapid second", false, RuntimeTests.Frame(new { content = "rapid-2 ok" }, "stop"));
            await session.SendAsync("rapid first", ct);
            await session.QueueAsync("rapid second", ct);
            releaseFirst.SetResult();
            var rapidEvents = new List<TuiEvent>();
            await WaitUntilAsync(() =>
            {
                while (session.Events.TryRead(out var ev)) rapidEvents.Add(ev);
                return rapidEvents.OfType<TuiEvent.Message>().Any(m => m.Kind == "assistant" && m.Text.Contains("rapid-2 ok", StringComparison.Ordinal)) &&
                       rapidEvents.OfType<TuiEvent.Status>().LastOrDefault() is { Busy: false };
            }, timeoutMs: 8000);

            // 4. Steer submitted during host worker handoff / _settling waits for settlement and starts cleanly as a new turn.
            var live = host.Hub.FindLive(session.Id) ?? throw new InvalidOperationException("host live session missing");
            using var releaseHandoff = new ManualResetEventSlim();
            var handoffEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void HoldWorker() { handoffEntered.TrySetResult(); releaseHandoff.Wait(ct); }
            var worker = (IPromptHandledSession)live.Session.Chat;
            worker.PromptHandled += HoldWorker;
            Task handoffSteerTask;
            try
            {
                endpoint.When("handoff turn 1", false, RuntimeTests.Frame(new { content = "turn-1 done" }, "stop"));
                endpoint.When("handoff turn 2", false, RuntimeTests.Frame(new { content = "turn-2 ok" }, "stop"));
                await session.SendAsync("handoff turn 1", ct);
                await handoffEntered.Task.WaitAsync(ct);
                handoffSteerTask = session.SteerAsync("handoff turn 2", ct);
                await Task.Delay(30, ct);
                Require(!handoffSteerTask.IsFaulted, "steer during worker handoff does not fault immediately");
            }
            finally
            {
                worker.PromptHandled -= HoldWorker;
                releaseHandoff.Set();
            }
            await handoffSteerTask.WaitAsync(ct);
            var handoffEvents = new List<TuiEvent>();
            await WaitUntilAsync(() =>
            {
                while (session.Events.TryRead(out var ev)) handoffEvents.Add(ev);
                return handoffEvents.OfType<TuiEvent.Message>().Any(m => m.Kind == "assistant" && m.Text.Contains("turn-2 ok", StringComparison.Ordinal)) &&
                       handoffEvents.OfType<TuiEvent.Status>().LastOrDefault() is { Busy: false };
            }, timeoutMs: 8000);

            // 5. SteerWithImages on an idle session degrades cleanly and delivers image to model.
            endpoint.When("idle img steer", false, RuntimeTests.Frame(new { content = "img steer ok" }, "stop"));
            await session.SteerWithImagesAsync("idle img steer", [ImageAttachmentTests.Png], ct);
            var imgEvents = await RuntimeTests.Settled(session, ct);
            Require(imgEvents.OfType<TuiEvent.Message>().Any(m => m.Kind == "assistant" && m.Text.Contains("img steer ok", StringComparison.Ordinal)),
                "idle SteerWithImagesAsync degrades cleanly to immediate image send");

            // 6. TuiController: Status(Busy: false) arriving while _busyPrompt is in flight must NOT cancel it,
            //    and /steer <text> while idle executes instead of rejecting.
            var ctrlSession = new WaveDialogSession();
            var steerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrlSession.SteerGate = steerGate;
            var ui = new TuiController(ctrlSession, CancellationToken.None, dataRoot: root.FullName);
            ctrlSession.Emit(new TuiEvent.Status("运行中", true));
            ui.Update();
            Type(ui, "race steer prompt");
            ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0); // Ctrl+Enter -> Steer while busy
            ui.Update();
            // Turn 1 settles while the steer RPC is still in flight: must NOT abort _busyPrompt!
            ctrlSession.Emit(new TuiEvent.Status("已完成", false));
            ui.Update();
            steerGate.SetResult();
            await WaitUntilAsync(() => { ui.Update(); return ui.View().Draft == ""; });
            Eq("race steer prompt", ctrlSession.LastSteerText, "in-flight busy steer survives Turn 1 settling without cancellation");
            Require(!ui.View().Lines.Any(l => l.Kind == "error"), "no red error box emitted when turn settles mid-steer");

            // /steer <text> while idle executes directly instead of rejecting with "仅能向运行中的回合插话。".
            ctrlSession.ExecutedCommands.Clear();
            Type(ui, "/steer idle slash steer");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return ctrlSession.ExecutedCommands.Contains(("steer", "idle slash steer")); });
            Require(!ui.View().Lines.Any(l => l.Kind == "error"), "/steer <text> while idle succeeds cleanly without error");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, previousRoot);
            Environment.SetEnvironmentVariable(credential, null);
            try { root.Delete(true); } catch { }
        }
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text)
            ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
    }

    private static void Submit(TuiController ui) =>
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(15);
        }
        throw new InvalidOperationException("Timed out waiting for async condition.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected <{expected}>, got <{actual}>");
    }

    private sealed class WaveDialogSession(IReadOnlyList<TuiLine>? initialHistory = null) : ITuiSession, IFuiDialogSession, IFuiSessionTitleSession, IFuiSessionSyncSession, IFuiWorkbenchSession, IFuiStatusProvider, IFuiHostControlSession, IFuiBusyPromptSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        private readonly IReadOnlyList<TuiLine> _history = initialHistory ?? [];
        public string Project => @"C:\Projects\FuFuCode";
        public string Id => "wave-ask-1";
        public string? Model => "test/model";
        public IReadOnlyList<TuiLine> History => _history;
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public string? SessionTitle { get; private set; }
        public int GenerateCalls { get; private set; }
        public bool UserLockedName { get; set; }
        public bool? HostIsElevated { get; set; }
        public int? HostPid { get; set; }
        public string? HostEpoch { get; set; }
        public int RestartCalls { get; private set; }
        public bool LastRestartForce { get; private set; }
        public PiExtensionUiResponse? LastDialogResponse { get; private set; }
        public TaskCompletionSource? SteerGate { get; set; }
        public string? LastSteerText { get; private set; }
        public List<(string Command, string Argument)> ExecutedCommands { get; } = [];

        public void Emit(TuiEvent ev) => _events.Writer.TryWrite(ev);
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public async Task SteerAsync(string text, CancellationToken ct)
        {
            if (SteerGate is { } gate) await gate.Task.WaitAsync(ct);
            LastSteerText = text;
        }
        public Task QueueAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct)
        {
            LastDialogResponse = response;
            return Task.CompletedTask;
        }
        public Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply, string? preferredModel, CancellationToken ct)
        {
            GenerateCalls++;
            return Task.FromResult<string?>($"AI标题-{GenerateCalls}");
        }
        public Task RenameSessionAsync(string title, CancellationToken ct)
        {
            SessionTitle = title;
            return Task.CompletedTask;
        }
        public Task RenameSessionByAiAsync(string title, bool unlockUserSet, CancellationToken ct)
        {
            SessionTitle = title;
            if (unlockUserSet) UserLockedName = false;
            return Task.CompletedTask;
        }
        public string? LoadPersistedDraft() => null;
        public void SavePersistedDraft(string text) { }
        public bool CanAutoTitle() => !UserLockedName && GenerateCalls == 0;
        public bool IsNameUserSet => UserLockedName;
        public void MarkAutoTitleAttempted() { }
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string command, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        public Task<FuiActionResult> ExecuteAsync(string command, string argument, CancellationToken ct)
        {
            ExecutedCommands.Add((command, argument));
            return Task.FromResult(new FuiActionResult("ok"));
        }
        public Task<FuiHostElevationSnapshot> ReadHostElevationAsync(CancellationToken ct) =>
            Task.FromResult(new FuiHostElevationSnapshot(
                HostElevation.IsCurrentProcessElevated(),
                HostIsElevated ?? false,
                HostPid ?? 1000,
                HostEpoch ?? "test-epoch",
                LiveSessions: 1,
                ActiveTurns: 0,
                WaitingTurns: 0));
        public Task<HostWelcome> RestartHostAsync(bool force, CancellationToken ct)
        {
            RestartCalls++;
            LastRestartForce = force;
            var elevated = HostElevation.IsCurrentProcessElevated();
            HostIsElevated = elevated;
            HostPid = 9000 + RestartCalls;
            HostEpoch = $"epoch-restarted-{RestartCalls}";
            return Task.FromResult(new HostWelcome(HostProtocol.Version, HostEpoch, HostPid.Value, @"C:\Data", elevated));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
