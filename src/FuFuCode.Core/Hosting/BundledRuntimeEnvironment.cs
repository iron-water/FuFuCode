using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FuFuCode.Core.Hosting;

/// <summary>
/// 跨平台私有共享 .NET 运行时与便携安装根契约（单一事实源）。
/// 与 Windows 原生宿主（fufucode.c / host.c）及 Linux 入口脚本（bin/fufucode、bin/fui）对齐：
/// - 向上定位便携安装根（cli/、fui/、host/、app/、bin/）；
/// - 读取可选的 &lt;installRoot&gt;/data-root.txt 作为默认 FUFUCODE_DATA_ROOT；
/// - 注入 DOTNET_ROOT + 当前架构专属 DOTNET_ROOT_X64/DOTNET_ROOT_ARM64 + DOTNET_MULTILEVEL_LOOKUP=0，
///   同时清理冲突架构变量，防止宿主机旧版 .NET 环境变量劫持私有共享运行时。
/// </summary>
public static class BundledRuntimeEnvironment
{
    public static string? ResolveInstallRoot(string? baseDirectory = null)
    {
        var start = baseDirectory ?? AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(start)) return null;
        var dir = Path.GetFullPath(start.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        for (var depth = 0; depth <= 3 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (IsInstallRoot(dir)) return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    public static bool IsInstallRoot(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;
        if (File.Exists(Path.Combine(directory, "FuFuCode.sln"))) return false;
        if (!Directory.Exists(Path.Combine(directory, "cli"))) return false;
        return File.Exists(Path.Combine(directory, "integrity-native.sha256.json")) ||
               File.Exists(Path.Combine(directory, "bin", "fufucode")) ||
               File.Exists(Path.Combine(directory, "FuFuCode.exe")) ||
               Directory.Exists(Path.Combine(directory, "cli", "dotnet"));
    }

    public static string? ResolveSharedRuntimeRoot(string? installRoot = null, string? baseDirectory = null)
    {
        var root = !string.IsNullOrWhiteSpace(installRoot) ? installRoot : ResolveInstallRoot(baseDirectory);
        if (!string.IsNullOrWhiteSpace(root))
        {
            var bundled = Path.Combine(root, "cli", "dotnet");
            if (HasHostFxr(bundled)) return Path.GetFullPath(bundled);
        }

        // 回退：沿用当前进程实际运行的 .NET 运行时根目录（要求包含 host/fxr）。
        try
        {
            var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            if (runtime.Parent?.Parent?.Parent is { } hostRoot && HasHostFxr(hostRoot.FullName))
                return hostRoot.FullName;
        }
        catch (Exception) { }

        return null;
    }

    public static string? ReadPortableDataRoot(string? installRoot)
    {
        if (string.IsNullOrWhiteSpace(installRoot)) return null;
        var marker = Path.Combine(installRoot, "data-root.txt");
        if (!File.Exists(marker)) return null;
        try
        {
            var raw = File.ReadAllText(marker).Trim().TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(installRoot, raw));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? TryResolveBundledCliLauncher(string? installRoot = null, string? baseDirectory = null)
    {
        var root = !string.IsNullOrWhiteSpace(installRoot) ? installRoot : ResolveInstallRoot(baseDirectory);
        if (string.IsNullOrWhiteSpace(root)) return null;
        if (OperatingSystem.IsWindows())
        {
            var exe = Path.Combine(root, "cli", "FuFuCode.Cli.exe");
            return File.Exists(exe) ? exe : null;
        }
        var wrapper = Path.Combine(root, "bin", "fufucode");
        if (File.Exists(wrapper)) return wrapper;
        var direct = Path.Combine(root, "cli", "FuFuCode.Cli");
        return File.Exists(direct) ? direct : null;
    }

    public static void ApplyToProcessStartInfo(ProcessStartInfo start, string? installRoot = null, string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        var root = !string.IsNullOrWhiteSpace(installRoot) ? installRoot : ResolveInstallRoot(baseDirectory);
        var runtimeRoot = ResolveSharedRuntimeRoot(root, baseDirectory);
        if (!string.IsNullOrWhiteSpace(runtimeRoot))
        {
            start.Environment["DOTNET_ROOT"] = runtimeRoot;
            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            start.Environment.Remove("DOTNET_ROOT_X64");
            start.Environment.Remove("DOTNET_ROOT_ARM64");
            start.Environment.Remove("DOTNET_ROOT_X86");
            if (ArchitectureDotnetRootVariable() is { } archVar)
                start.Environment[archVar] = runtimeRoot;
        }

        if (!start.Environment.ContainsKey(AppDataLayout.RootEnvironmentVariable) ||
            string.IsNullOrWhiteSpace(start.Environment[AppDataLayout.RootEnvironmentVariable]))
        {
            var envVal = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(envVal) && ReadPortableDataRoot(root) is { } portable)
                start.Environment[AppDataLayout.RootEnvironmentVariable] = portable;
        }
    }

    public static string? ArchitectureDotnetRootVariable() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "DOTNET_ROOT_X64",
        Architecture.Arm64 => "DOTNET_ROOT_ARM64",
        Architecture.X86 => "DOTNET_ROOT_X86",
        _ => null
    };

    private static bool HasHostFxr(string root) =>
        !string.IsNullOrWhiteSpace(root) && Directory.Exists(Path.Combine(root, "host", "fxr"));
}
