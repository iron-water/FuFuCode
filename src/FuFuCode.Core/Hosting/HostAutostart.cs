using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace FuFuCode.Core.Hosting;

public sealed record HostAutostartStatus(
    bool Supported,
    bool Enabled,
    string Mechanism,
    string EntryName,
    string Location,
    string? Command);

/// <summary>
/// H8：可选的登录自启管理（默认不开启，仅在用户显式执行 <c>fufucode host autostart enable|disable</c> 时改动）。
/// Windows 使用 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>；
/// Linux 使用 <c>~/.config/systemd/user/fumohost*.service</c>。
/// </summary>
public static class HostAutostart
{
    private const string WindowsRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string EntryNameFor(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(layout.Root));
        var defaultRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppDataLayout.DefaultRoot()));
        if (string.Equals(root, defaultRoot, PlatformFs.PathComparison))
            return "FumoHost";
        var keyText = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(keyText));
        return "FumoHost." + Convert.ToHexString(digest, 0, 4).ToLowerInvariant();
    }

    public static string BuildCommandLine(string executablePath, AppDataLayout layout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(layout);
        var exe = Path.GetFullPath(executablePath);
        var root = Path.GetFullPath(layout.Root);
        return $"\"{exe}\" --app-data \"{root}\"";
    }

    public static string BuildSystemdUserUnit(string executablePath, AppDataLayout layout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(layout);
        var exe = Path.GetFullPath(executablePath);
        var root = Path.GetFullPath(layout.Root);
        static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%");
        var envLines = new StringBuilder();
        if (ResolveBundledDotnetRoot(exe) is { } bundledDotnet)
        {
            var escapedDotnet = Escape(bundledDotnet);
            envLines.Append($"\nEnvironment=\"DOTNET_ROOT={escapedDotnet}\"");
            if (BundledRuntimeEnvironment.ArchitectureDotnetRootVariable() is { } archVar)
                envLines.Append($"\nEnvironment=\"{archVar}={escapedDotnet}\"");
            envLines.Append("\nEnvironment=\"DOTNET_MULTILEVEL_LOOKUP=0\"");
        }
        return $"""
            [Unit]
            Description=FuFuCode FumoHost session daemon ({Escape(root)})
            After=network.target

            [Service]
            Type=simple{envLines}
            ExecStart="{Escape(exe)}" --app-data "{Escape(root)}"
            Restart=on-failure
            RestartSec=2

            [Install]
            WantedBy=default.target
            """;
    }

    private static string? ResolveBundledDotnetRoot(string executablePath)
    {
        var dir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var candidate = Path.GetFullPath(Path.Combine(dir, "..", "cli", "dotnet"));
        if (Directory.Exists(candidate)) return candidate;
        return BundledRuntimeEnvironment.ResolveSharedRuntimeRoot(baseDirectory: dir);
    }

    public static string SystemdUnitPath(AppDataLayout layout)
    {
        var name = EntryNameFor(layout).ToLowerInvariant().Replace('.', '-') + ".service";
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome))
            configHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(configHome, "systemd", "user", name);
    }

    private static string SystemdWantsLinkPath(string unitPath) =>
        Path.Combine(Path.GetDirectoryName(unitPath)!, "default.target.wants", Path.GetFileName(unitPath));

    public static HostAutostartStatus GetStatus(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var entry = EntryNameFor(layout);
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WindowsRunKey, writable: false);
            var cmd = key?.GetValue(entry) as string;
            return new(true, !string.IsNullOrWhiteSpace(cmd), "registry-run", entry, @"HKCU\" + WindowsRunKey, cmd);
        }
        if (OperatingSystem.IsLinux())
        {
            var unitPath = SystemdUnitPath(layout);
            var exists = File.Exists(unitPath);
            var wantsPath = SystemdWantsLinkPath(unitPath);
            var isLinked = PlatformFs.IsSymlinkOrReparsePoint(wantsPath) || File.Exists(wantsPath);
            string? execStart = null;
            if (exists)
            {
                try
                {
                    execStart = File.ReadLines(unitPath)
                        .FirstOrDefault(l => l.StartsWith("ExecStart=", StringComparison.Ordinal))?["ExecStart=".Length..];
                }
                catch { }
            }
            return new(true, exists && isLinked, "systemd-user", Path.GetFileName(unitPath), unitPath, execStart);
        }
        return new(false, false, "unsupported", entry, string.Empty, null);
    }

    public static HostAutostartStatus Enable(string executablePath, AppDataLayout layout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(layout);
        var fullExe = Path.GetFullPath(executablePath);
        if (!File.Exists(fullExe))
            throw new FileNotFoundException($"找不到 FumoHost 可执行文件：{fullExe}", fullExe);
        var entry = EntryNameFor(layout);
        if (OperatingSystem.IsWindows())
        {
            var cmd = BuildCommandLine(fullExe, layout);
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(WindowsRunKey, writable: true)
                ?? throw new InvalidOperationException(@"无法打开注册表键 HKCU\" + WindowsRunKey);
            key.SetValue(entry, cmd, Microsoft.Win32.RegistryValueKind.String);
            return new(true, true, "registry-run", entry, @"HKCU\" + WindowsRunKey, cmd);
        }
        if (OperatingSystem.IsLinux())
        {
            var unitPath = SystemdUnitPath(layout);
            var unitDir = Path.GetDirectoryName(unitPath)!;
            Directory.CreateDirectory(unitDir);
            File.WriteAllText(unitPath, BuildSystemdUserUnit(fullExe, layout) + "\n", new UTF8Encoding(false));

            var unitName = Path.GetFileName(unitPath);
            // 优先通过 systemctl --user 生效；无用户总线（容器/WSL/隔离测试环境）时直接维护标准 default.target.wants 软链。
            var enabledViaSystemctl = TryRunSystemctlUser("daemon-reload") && TryRunSystemctlUser("enable", unitName);
            var wantsPath = SystemdWantsLinkPath(unitPath);
            if (!enabledViaSystemctl || (!PlatformFs.IsSymlinkOrReparsePoint(wantsPath) && !File.Exists(wantsPath)))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(wantsPath)!);
                PlatformFs.DeleteEntryIncludingSymlinks(wantsPath);
                File.CreateSymbolicLink(wantsPath, "../" + unitName);
            }
            return GetStatus(layout);
        }
        throw new PlatformNotSupportedException("当前平台暂不支持自动配置 FumoHost 登录自启。");
    }

    public static HostAutostartStatus Disable(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var entry = EntryNameFor(layout);
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WindowsRunKey, writable: true);
            key?.DeleteValue(entry, throwOnMissingValue: false);
            return GetStatus(layout);
        }
        if (OperatingSystem.IsLinux())
        {
            var unitPath = SystemdUnitPath(layout);
            var unitName = Path.GetFileName(unitPath);
            _ = TryRunSystemctlUser("disable", unitName);
            PlatformFs.DeleteEntryIncludingSymlinks(SystemdWantsLinkPath(unitPath));
            if (File.Exists(unitPath)) File.Delete(unitPath);
            _ = TryRunSystemctlUser("daemon-reload");
            return GetStatus(layout);
        }
        return GetStatus(layout);
    }

    private static bool TryRunSystemctlUser(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("systemctl")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--user");
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(4000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
