using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        TuiOptions options;
        try { options = TuiOptions.Parse(args); }
        catch (ArgumentException error) { return Fail(error.Message, 2); }
        if (options.Help) { Console.WriteLine(TuiOptions.Usage); return 0; }
        if (!TerminalSurface.IsSupported)
            return Fail("FUI 需要交互终端；脚本和管道请使用 fufucode（CLI）。", 2);

        // 启动后台清理历史版本目录（当前 + 上一版保留）：别的实例退出后遗留的版本目录不必等下次部署。
        _ = Task.Run(() =>
        {
            try { FuFuCode.Core.Updates.SelfUpdateInstaller.PruneStaleVersions(FuFuCode.Core.Updates.SelfUpdateInstaller.ResolveInstallRoot()); }
            catch (Exception) { }
        });

        using var lifetime = new CancellationTokenSource();
        using var wakeSignal = new SemaphoreSlim(0, 1);
        var wakePending = 0;
        void SignalWake()
        {
            if (Interlocked.Exchange(ref wakePending, 1) == 0)
            {
                try { wakeSignal.Release(); }
                catch (ObjectDisposedException) { }
                catch (SemaphoreFullException) { }
            }
        }

        FuiSettingsStore? loadedSettings = null;
        FuiRelaunchRequest? relaunch = null;
        FuiExitResumeInfo? exitResume = null;
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        using var sigterm = !OperatingSystem.IsWindows()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; lifetime.Cancel(); })
            : null;
        using var sighup = !OperatingSystem.IsWindows()
            ? PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; lifetime.Cancel(); })
            : null;
        try
        {
            var layout = new AppDataLayout(options.AppData);
            // Also isolate tools which consult the process environment rather than the session's layout.
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
            var settings = FuiSettingsStore.Load(layout.Root);
            loadedSettings = settings;
            var terminal = FuiTerminalDetector.DetectCurrent();
            // 信任闸门跑在整屏接管之前：项目里还有未决的受保护资源时，人类先在这里决定，
            // 决定直接写 desktop.db（与 App / CLI 同一份），宿主下一回合就读到，不用先重启宿主。
            var metadata = new DesktopMetadataStore(layout);
            var allowOtherProjects = options.SessionId is not null && !options.ExplicitProject;
            var trustProject = allowOtherProjects
                ? FumoTuiSession.TryResolveSessionProject(metadata, options.Project, options.SessionId!) ?? options.Project
                : options.Project;
            if (FuiProjectTrust.Ensure(metadata, layout.Root, trustProject) == FuiTrustGate.Quit) return 0;
            // 闸门期间 Ctrl+C 走默认终止（终端里 ReadKey 不能被取消）；进整屏之后再接管它。
            Console.CancelKeyPress += cancel;
            using (var surface = new TerminalSurface(settings.Current.Theme, terminal, onInput: SignalWake,
                borderColor: settings.Current.BorderColor,
                keyboardProtocol: settings.Current.KeyboardProtocol,
                terminalProgress: settings.Current.TerminalProgress))
            {
                var session = await FumoTuiSession.OpenAsync(options.Project, layout.Root, options.SessionId, options.Continue,
                    lifetime.Token, checkpointsMode: options.CheckpointsMode, allowOtherProjects: allowOtherProjects);
                var controller = new TuiController(session, lifetime.Token, layout.Root, settings: settings,
                    terminal: terminal, terminalState: surface.DiagnosticsState(layout.Root),
                    notification: (current, title, body) => surface.Notify(current, title, body),
                    osc52Copy: surface.WriteOsc52Copy,
                    wake: SignalWake,
                    soundPlayer: (timbre, sync) => FuiAudioPlayer.Play(timbre, synchronous: sync),
                    checkpointsMode: options.CheckpointsMode,
                    terminalStateProvider: () => surface.DiagnosticsState(layout.Root));
                try
                {
                    var lastAnimBucket = -1L;
                    var eventWatchers = new Dictionary<ChannelReader<TuiEvent>, Task>(ReferenceEqualityComparer.Instance);
                    void EnsureEventWatchers(IReadOnlyList<ChannelReader<TuiEvent>> readers)
                    {
                        if (eventWatchers.Count > readers.Count)
                        {
                            var stale = eventWatchers.Keys.Where(r => !readers.Contains(r)).ToArray();
                            foreach (var r in stale) eventWatchers.Remove(r);
                        }
                        foreach (var reader in readers)
                        {
                            if (eventWatchers.TryGetValue(reader, out var existing) && !existing.IsCompleted)
                                continue;
                            eventWatchers[reader] = WatchChannelAsync(reader, SignalWake, lifetime.Token);
                        }
                    }

                    while (!controller.Exiting)
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        controller.Update();
                        if (surface.SizeChanged) controller.InvalidateApprovalFrame();
                        if (surface.ConsumeFocusGained()) controller.NotifyTerminalFocusGained();
                        for (var n = 0; n < 128 && !controller.Exiting; n++)
                        {
                            var key = surface.PollKey(out var pasted);
                            if (pasted is not null)
                            {
                                if (pasted.Length == 0) controller.HandleEmptyBracketedPaste();
                                else controller.PasteText(pasted);
                            }
                            else if (key is { } k) controller.Key(k, surface.ViewportRows, surface.MaxScroll, surface.PickerRows);
                            else break;
                        }
                        var animBucket = Environment.TickCount64 / 80;
                        var animTickDue = controller.NeedsAnimation && animBucket != lastAnimBucket;
                        if (controller.Dirty || animTickDue || surface.NeedsRedraw)
                        {
                            var preserveAnchor = controller.TakeScrollAnchorRequest(out var anchorRow);
                            surface.Draw(controller.View(),
                                preserveAnchorRow: preserveAnchor ? anchorRow : null,
                                applyAnchoredScroll: preserveAnchor ? controller.ScrollTo : null);
                            controller.UpdateLayoutMetrics(surface.TerminalColumns, surface.SidebarWidth, surface.SidebarMaxScroll,
                                surface.RightSidebarWidth, surface.RightSidebarMaxScroll, surface.LastFrame);
                            if (controller.TakeScrollTarget() is { } target)
                            {
                                controller.ScrollTo(surface.ScrollToLine(target));
                                surface.Draw(controller.View());
                                controller.UpdateLayoutMetrics(surface.TerminalColumns, surface.SidebarWidth, surface.SidebarMaxScroll,
                                    surface.RightSidebarWidth, surface.RightSidebarMaxScroll, surface.LastFrame);
                            }
                            controller.Painted(surface.MaxScroll, surface.CanApprove);
                            lastAnimBucket = animBucket;
                        }
                        if (controller.Exiting) break;
                        if (controller.Dirty || surface.HasBufferedInput || controller.HasPendingSessionEvents || surface.SizeChanged)
                            continue;

                        var waitMs = controller.HasPendingBackgroundWork ? 16 : 250;
                        if (controller.NeedsAnimation)
                        {
                            var untilAnim = 80 - (int)(Environment.TickCount64 % 80);
                            waitMs = Math.Min(waitMs, Math.Clamp(untilAnim, 1, 80));
                        }
                        var flushDelay = surface.NextInputFlushDelayMs;
                        if (flushDelay < waitMs)
                            waitMs = Math.Max(1, flushDelay);

                        EnsureEventWatchers(controller.AllSessionEvents);
                        Volatile.Write(ref wakePending, 0);
                        if (surface.HasBufferedInput || controller.HasPendingSessionEvents || controller.Dirty)
                            continue;
                        await wakeSignal.WaitAsync(waitMs, lifetime.Token);
                    }
                }
                finally
                {
                    relaunch = controller.PendingRelaunch;
                    if (relaunch is null && controller.Exiting)
                        exitResume = controller.PrepareExitResume(options.AppData);
                    lifetime.Cancel();
                    await controller.FinishAsync();
                }
            }

            if (relaunch is not null)
                return await RunRelaunchedProcessAsync(relaunch);
            if (exitResume is not null)
            {
                Console.WriteLine(exitResume.CopiedToClipboard
                    ? "恢复会话（已写入剪贴板）："
                    : "恢复会话：");
                Console.WriteLine(exitResume.Command);
            }
            return 0;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return 130; }
        catch (Exception error)
        {
            TryPlayCrashSound(loadedSettings?.Current);
            return Fail(Describe(error), 3);
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static async Task<int> RunRelaunchedProcessAsync(FuiRelaunchRequest relaunch)
    {
        var psi = new ProcessStartInfo(relaunch.ExecutablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        BundledRuntimeEnvironment.ApplyToProcessStartInfo(psi, baseDirectory: Path.GetDirectoryName(relaunch.ExecutablePath));
        foreach (var arg in relaunch.Arguments)
            psi.ArgumentList.Add(arg);

        if (!OperatingSystem.IsWindows())
        {
            foreach (var key in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X86", "DOTNET_MULTILEVEL_LOOKUP", AppDataLayout.RootEnvironmentVariable })
            {
                if (psi.Environment.TryGetValue(key, out var val))
                    Environment.SetEnvironmentVariable(key, val);
                else if (key.StartsWith("DOTNET_ROOT_", StringComparison.Ordinal))
                    Environment.SetEnvironmentVariable(key, null);
            }
            // 原位 execv 替换进程映像，彻底消除父子进程争抢 TTY fd 0 与 termios 状态。
            _ = LinuxTerminalModes.TryExecReplace(relaunch.ExecutablePath, relaunch.Arguments);
        }

        using var child = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法拉起新版 FUI：{relaunch.ExecutablePath}");
        await child.WaitForExitAsync();
        return child.ExitCode;
    }

    private static void TryPlayCrashSound(FuiSettings? settings)
    {
        try
        {
            if (settings is not null && !settings.NotificationSound) return;
            var env = FuiTerminalDetector.EnvironmentDictionary();
            if (FuiTerminalDetector.NotificationsDisabled(env)) return;
            var sound = settings?.SoundOnError ?? FuiAudioPlayer.DefaultErrorId;
            FuiAudioPlayer.Play(sound, synchronous: true);
        }
        catch
        {
            // Crash sound must never mask the actual exception or exit code.
        }
    }

    private static async Task WatchChannelAsync(ChannelReader<TuiEvent> reader, Action signal, CancellationToken ct)
    {
        try
        {
            if (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                signal();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 外层消息已经是我们写给用户的说明（例如宿主拒绝码翻译后的中文）时不再换成内部异常原文：
    /// <see cref="Exception.GetBaseException"/> 会把 <c>session.create：project-trust-required</c> 这类宿主编码直接顶到终端。
    /// 只有聚合异常才继续往里走一层。
    /// </summary>
    private static string Describe(Exception error) => error switch
    {
        AggregateException { InnerExceptions.Count: 1 } aggregate => Describe(aggregate.InnerExceptions[0]),
        _ => error.Message,
    };

    private static int Fail(string message, int code)
    {
        // Exception messages can contain a project path or other untrusted terminal text.
        Console.Error.WriteLine(TerminalText.SingleLine(message));
        return code;
    }
}

internal sealed record FuiExitResumeInfo(string SessionId, string Command, bool CopiedToClipboard);

internal sealed record TuiOptions(string Project, string? AppData, string? SessionId, bool Continue, bool Help,
    string? CheckpointsMode = null, bool ExplicitProject = false)
{
    internal const string Usage = """
        FUI · FUMO

        fui [--project <目录>] [--app-data <目录>] [--session <ID> | [<名称>] ---#<ID> | --continue] [--checkpoints <auto|on|off> | --no-checkpoints]

        默认新建 FUMO 会话；--continue 恢复本项目最近的 FUMO 会话；[<名称>] ---#<ID> 可直接按会话标记恢复。
        --no-checkpoints / --checkpoints=<auto|on|off> 仅覆写本次运行的影子 Git 检查点模式。
        Ctrl+P 打开命令面板，F1 查看按键。无界面、管道和 JSON 输出使用独立的 fufucode CLI。
        """;

    internal static string NormalizeSessionId(string raw)
    {
        var trimmed = raw.Trim();
        if (TryParseSessionTag(trimmed, out var tagged)) return tagged;
        return trimmed.TrimStart('#');
    }

    internal static bool TryParseSessionTag(string arg, out string sessionId)
    {
        sessionId = "";
        if (string.IsNullOrWhiteSpace(arg)) return false;
        var span = arg.AsSpan().Trim();
        if (span.Length < 2) return false;
        if (span[0] == '#')
        {
            var rest = span[1..];
            if (rest.Length == 0 || rest.IndexOfAny([' ', '\t', '\r', '\n']) >= 0) return false;
            sessionId = rest.ToString();
            return true;
        }
        if (span.Length >= 4 && span[0] == '-' && span[1] == '-')
        {
            var idx = 2;
            while (idx < span.Length && span[idx] == '-') idx++;
            if (idx < span.Length && span[idx] == '#')
            {
                var rest = span[(idx + 1)..];
                if (rest.Length == 0 || rest.IndexOfAny([' ', '\t', '\r', '\n']) >= 0) return false;
                sessionId = rest.ToString();
                return true;
            }
        }
        return false;
    }

    internal static string? FormatResumeCommand(string? sessionId, string? title, string? project, string? appData = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var shortId = TerminalLayout.SessionLabel(sessionId.Trim());
        if (shortId.Length == 0) return null;
        var rawLabel = !string.IsNullOrWhiteSpace(title)
            ? title
            : (!string.IsNullOrWhiteSpace(project) ? TerminalText.ProjectLabel(project) : "");
        var label = SanitizeResumeLabel(rawLabel);
        var parts = new List<string>(5) { "fui" };
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var cleanData = TerminalText.SingleLine(appData).Trim();
            if (cleanData.Length > 0)
            {
                parts.Add("--app-data");
                parts.Add(cleanData.Any(char.IsWhiteSpace) ? $"\"{cleanData.Replace("\"", "")}\"" : cleanData);
            }
        }
        if (label.Length > 0)
            parts.Add(label);
        parts.Add("---#" + shortId);
        return string.Join(' ', parts);
    }

    private static string SanitizeResumeLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var clean = TerminalText.SingleLine(raw).Trim();
        if (clean.Length == 0) return "";
        var sb = new System.Text.StringBuilder(clean.Length);
        var lastDash = false;
        foreach (var rune in clean.EnumerateRunes())
        {
            var unsafeShell = rune.Value < 128 &&
                (char.IsWhiteSpace((char)rune.Value) ||
                 "\"'`$&|;<>(){}[]*?\\/#~!=,:^%@".Contains((char)rune.Value));
            if (unsafeShell)
            {
                if (!lastDash && sb.Length > 0)
                {
                    sb.Append('-');
                    lastDash = true;
                }
            }
            else if (rune.Value == '-')
            {
                if (!lastDash && sb.Length > 0)
                {
                    sb.Append('-');
                    lastDash = true;
                }
            }
            else
            {
                sb.Append(rune.ToString());
                lastDash = false;
            }
        }
        var result = sb.ToString().Trim('-', '.');
        if (result.Length == 0) return "";
        return TerminalText.Clip(result, 28).TrimEnd('-', '.', '…');
    }

    internal static TuiOptions Parse(string[] args)
    {
        string? project = null, appData = null, session = null, checkpointsMode = null;
        bool resume = false, help = false, explicitProject = false, hasSessionTag = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var positional = new List<string>();
        void SetCheckpoints(string raw)
        {
            if (checkpointsMode is not null)
                throw new ArgumentException("--checkpoints 与 --no-checkpoints 不能重复或同时使用。");
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("--checkpoints 缺少参数值。");
            checkpointsMode = FumoSettings.NormalizeCheckpointsMode(raw);
        }
        void SetSession(string raw, bool fromTag)
        {
            var normalized = NormalizeSessionId(raw);
            if (normalized.Length == 0)
                throw new ArgumentException("--session 缺少参数值。");
            if (session is not null)
                throw new ArgumentException("不能重复指定会话标记。");
            session = normalized;
            if (fromTag) hasSessionTag = true;
        }
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryParseSessionTag(arg, out var taggedSession))
            {
                SetSession(taggedSession, fromTag: true);
                continue;
            }
            if (!arg.StartsWith("-", StringComparison.Ordinal))
            {
                positional.Add(arg);
                continue;
            }
            if (!arg.StartsWith("--checkpoints=", StringComparison.Ordinal) && !seen.Add(arg))
                throw new ArgumentException($"重复参数：{arg}");
            string Value() => i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) &&
                !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] :
                throw new ArgumentException($"{arg} 缺少参数值。");
            switch (arg)
            {
                case "--project": project = Value(); explicitProject = true; break;
                case "--app-data": appData = Value(); break;
                case "--session": SetSession(Value(), fromTag: false); break;
                case "--continue": resume = true; break;
                case "--no-checkpoints": SetCheckpoints(FumoSettings.CheckpointsOff); break;
                case "--checkpoints": SetCheckpoints(Value()); break;
                case string opt when opt.StartsWith("--checkpoints=", StringComparison.Ordinal):
                    SetCheckpoints(opt["--checkpoints=".Length..]); break;
                case "--help" or "-h": help = true; break;
                default: throw new ArgumentException($"未知参数：{arg}。使用 --help 查看用法。");
            }
        }
        if (positional.Count > 0 && !hasSessionTag)
            throw new ArgumentException($"未知参数：{positional[0]}。使用 --help 查看用法。");
        if (session is not null && resume) throw new ArgumentException("--session 与 --continue 不能同时使用。");
        return new(project ?? Environment.CurrentDirectory, appData, session, resume, help, checkpointsMode, explicitProject);
    }
}
