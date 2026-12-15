using System.Diagnostics;
using FuFuCode.Core;

namespace FuFuCode.Fui;

internal sealed record FuiTerminalLaunchRequest(
    string WorkingDirectory,
    string? SessionId,
    string? Title,
    string? DataRoot,
    string? CheckpointsMode,
    string? ExecutablePath = null,
    string? EntryAssemblyPath = null);

internal sealed record FuiTerminalLaunchPlan(
    string TerminalKind,
    string FileName,
    string[] Arguments,
    string Summary);

internal sealed record FuiTerminalLaunchResult(
    bool Launched,
    bool Supported,
    string? TerminalKind,
    string? Message);

/// <summary>
/// 在当前终端宿主（Windows Terminal / WezTerm / tmux）中直接新开标签页并启动 FUI，
/// 复用后台同一 <c>FumoHost</c> 与数据根目录。
/// </summary>
internal static class FuiTerminalSpawner
{
    /// <summary>测试接缝：拦截实际进程拉起，便于单测校验构造出的终端参数而不弹出真实窗口。</summary>
    internal static Func<FuiTerminalLaunchPlan, (bool Ok, string? Error)>? TestLauncher { get; set; }

    internal static FuiTerminalLaunchPlan? BuildPlan(
        FuiTerminalLaunchRequest request,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.WorkingDirectory)) return null;

        var environment = env ?? FuiTerminalDetector.EnvironmentDictionary();
        var workingDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.WorkingDirectory));
        var fuiCommand = BuildFuiCommand(request, workingDir);
        if (fuiCommand.Count == 0) return null;

        var title = SanitizeTitle(request.Title, workingDir);

        // 1. Windows Terminal (WT_SESSION present in WT tabs)
        if (OperatingSystem.IsWindows() && HasEnv(environment, "WT_SESSION"))
        {
            var args = new List<string>(fuiCommand.Count + 8)
            {
                "-w", "0", "new-tab",
                "-d", EscapeWt(workingDir)
            };
            if (!string.IsNullOrEmpty(title))
            {
                args.Add("--title");
                args.Add(EscapeWt(title));
            }
            args.Add("--");
            foreach (var part in fuiCommand)
                args.Add(EscapeWt(part));
            var wtExe = ResolveWindowsTerminalExecutable(environment);
            return new("windows-terminal", wtExe, args.ToArray(), $"Windows Terminal 新标签页 · {title}");
        }

        // 2. WezTerm (WEZTERM_PANE present)
        if (HasEnv(environment, "WEZTERM_PANE"))
        {
            var args = new List<string>(fuiCommand.Count + 5)
            {
                "cli", "spawn", "--cwd", workingDir, "--"
            };
            args.AddRange(fuiCommand);
            return new("wezterm", "wezterm", args.ToArray(), $"WezTerm 新标签页 · {title}");
        }

        // 3. tmux (TMUX present)
        if (HasEnv(environment, "TMUX"))
        {
            var args = new List<string>(fuiCommand.Count + 6)
            {
                "new-window", "-c", workingDir
            };
            if (!string.IsNullOrEmpty(title))
            {
                args.Add("-n");
                args.Add(title);
            }
            args.AddRange(fuiCommand);
            return new("tmux", "tmux", args.ToArray(), $"tmux 新窗口 · {title}");
        }

        return null;
    }

    internal static FuiTerminalLaunchResult Launch(
        FuiTerminalLaunchRequest request,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        var plan = BuildPlan(request, env);
        if (plan is null)
            return new(Launched: false, Supported: false, TerminalKind: null,
                Message: "当前终端不支持原生新开标签页");

        if (TestLauncher is { } launcher)
        {
            var (ok, err) = launcher(plan);
            return new(ok, Supported: true, plan.TerminalKind, ok ? plan.Summary : (err ?? "拉起终端标签页失败"));
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = plan.FileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(request.WorkingDirectory)
                    ? request.WorkingDirectory
                    : Environment.CurrentDirectory
            };
            foreach (var arg in plan.Arguments)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null)
                return new(Launched: false, Supported: true, plan.TerminalKind, $"无法启动 {plan.FileName}");
            return new(Launched: true, Supported: true, plan.TerminalKind, plan.Summary);
        }
        catch (Exception ex)
        {
            return new(Launched: false, Supported: true, plan.TerminalKind,
                $"新开终端标签页失败：{ex.GetBaseException().Message}");
        }
    }

    private static List<string> BuildFuiCommand(FuiTerminalLaunchRequest request, string workingDir)
    {
        var exe = string.IsNullOrWhiteSpace(request.ExecutablePath)
            ? Environment.ProcessPath
            : request.ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe)) return [];

        var parts = new List<string>(10) { exe };
        var exeName = Path.GetFileNameWithoutExtension(exe);
        if (string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = string.IsNullOrWhiteSpace(request.EntryAssemblyPath)
                ? typeof(FuiTerminalSpawner).Assembly.Location
                : request.EntryAssemblyPath;
            if (!string.IsNullOrWhiteSpace(entryDll))
                parts.Add(entryDll);
        }

        parts.Add("--project");
        parts.Add(workingDir);

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            parts.Add("--session");
            parts.Add(request.SessionId.Trim());
        }

        if (ShouldPassAppData(request.DataRoot))
        {
            parts.Add("--app-data");
            parts.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.DataRoot!)));
        }

        if (!string.IsNullOrWhiteSpace(request.CheckpointsMode))
        {
            parts.Add("--checkpoints=" + request.CheckpointsMode.Trim());
        }

        return parts;
    }

    private static bool ShouldPassAppData(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return false;
        try
        {
            var actual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
            var defaultRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(new AppDataLayout().Root));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return !string.Equals(actual, defaultRoot, cmp);
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveWindowsTerminalExecutable(IReadOnlyDictionary<string, string?> env)
    {
        if (env.TryGetValue("LOCALAPPDATA", out var localAppData) && !string.IsNullOrWhiteSpace(localAppData))
        {
            var candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return "wt.exe";
    }

    private static string SanitizeTitle(string? rawTitle, string workingDir)
    {
        var fallback = Path.GetFileName(workingDir);
        if (string.IsNullOrWhiteSpace(fallback)) fallback = "FUI";
        var source = string.IsNullOrWhiteSpace(rawTitle) ? fallback : rawTitle;
        var clean = TerminalText.SingleLine(source).Trim();
        if (clean.Length == 0) clean = fallback;
        return clean.Length <= 48 ? clean : clean[..47].TrimEnd() + "…";
    }

    // Windows Terminal treats ';' as a subcommand delimiter even inside quoted arguments.
    internal static string EscapeWt(string value) =>
        value.Contains(';', StringComparison.Ordinal)
            ? value.Replace(";", "\\;", StringComparison.Ordinal)
            : value;

    private static bool HasEnv(IReadOnlyDictionary<string, string?> env, string name) =>
        env.TryGetValue(name, out var val) && !string.IsNullOrWhiteSpace(val);
}
