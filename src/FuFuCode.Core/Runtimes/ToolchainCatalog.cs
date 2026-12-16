using System;

namespace FuFuCode.Core.Runtimes;

/// <summary>
/// 一个工具链的统一描述。解析顺序对所有人相同：
/// 显式参数 → 系统安装（标准路径 + PATH）→ 用户安装到 FuFuCode 的 runtime/&lt;id&gt;。
/// </summary>
public sealed record ToolchainDescriptor(
    string Id,
    string DisplayName,
    string Description,
    // PATH 搜索名（Windows 会自动追加 .exe/.cmd）。
    IReadOnlyList<string> ExecutableNames,
    // 操作系统标准安装路径。
    IReadOnlyList<string> StandardPaths,
    // 用户安装到 runtime/<id> 后，可执行文件相对该目录的路径。
    string? ManagedExecutable,
    // 用户安装到 runtime/<id> 后，需要加入子进程 PATH 的相对目录。
    IReadOnlyList<string> ManagedPathEntries,
    // 依赖的其它工具链 id。
    IReadOnlyList<string> DependsOn);

/// <summary>统一工具链探测结果。</summary>
public sealed record ToolchainStatus(
    string Id,
    bool Available,
    bool SystemInstalled,
    bool ManagedInstalled,
    string? SystemPath,
    string? ManagedPath,
    string? Diagnostic);

/// <summary>
/// 全部可选工具链：Node、Bun、Python、Git Bash 等运行时。
/// 所有条目使用同一探测、安装、移除与 PATH 注入逻辑。
/// </summary>
public static class ToolchainCatalog
{
    public static IReadOnlyList<ToolchainDescriptor> All { get; } = Build();

    public static ToolchainDescriptor? Find(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    public static string ManagedRoot(AppDataLayout layout, string id) =>
        Path.Combine(layout.RuntimeDirectory, id);

    public static ToolchainStatus Detect(AppDataLayout layout, string id)
    {
        var descriptor = Find(id);
        if (descriptor is null)
            return new ToolchainStatus(id, false, false, false, null, null,
                $"未知工具链 '{id}'。");

        // PATH 搜索必须尊重当前进程 PATH：系统根目录的硬编码候选只在对应文件真实存在时才算命中。
        var systemExe = descriptor.StandardPaths.FirstOrDefault(File.Exists)
            ?? FindOnPath(descriptor.ExecutableNames);
        var managedRoot = ManagedRoot(layout, id);
        var managedExe = descriptor.ManagedExecutable is { } relative
            ? Path.Combine(managedRoot, relative)
            : null;
        var managedInstalled = managedExe is not null && File.Exists(managedExe);

        var availableExe = systemExe is not null || managedInstalled;
        return new ToolchainStatus(id, availableExe,
            SystemInstalled: systemExe is not null,
            ManagedInstalled: managedInstalled,
            systemExe,
            managedInstalled ? managedExe : null,
            availableExe ? null : $"未找到 {descriptor.ExecutableNames.FirstOrDefault() ?? descriptor.Id}。");
    }

    /// <summary>
    /// 把用户安装到 FuFuCode 的工具链目录加入子进程 PATH。
    /// 系统已有工具链时不需要安装；这里只补充缺失项，不覆盖系统顺序。
    /// </summary>
    public static IReadOnlyList<string> ManagedPathDirectories(AppDataLayout layout)
    {
        var directories = new List<string>();
        foreach (var descriptor in All)
        {
            var root = ManagedRoot(layout, descriptor.Id);
            if (!Directory.Exists(root)) continue;
            foreach (var entry in descriptor.ManagedPathEntries)
            {
                var directory = Path.GetFullPath(Path.Combine(root, entry));
                if (Directory.Exists(directory) && !directories.Contains(directory, PlatformFs.PathComparer))
                    directories.Add(directory);
            }
        }
        return directories;
    }

    public static string? FindOnPath(IReadOnlyList<string> executableNames)
    {
        if (executableNames.Count == 0) return null;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in executableNames)
            {
                foreach (var candidate in ExpandNames(name))
                {
                    var full = Path.Combine(directory.Trim(), candidate);
                    if (PlatformFs.IsExecutableFile(full)) return Path.GetFullPath(full);
                }
            }
        }
        return null;
    }

    private static IEnumerable<string> ExpandNames(string name)
    {
        yield return name;
        if (!OperatingSystem.IsWindows()) yield break;
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            yield return name + ".exe";
            yield return name + ".cmd";
        }
    }

    private static IReadOnlyList<ToolchainDescriptor> Build()
    {
        var isWindows = OperatingSystem.IsWindows();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        static string[] ExistingBasePaths(params (string? BaseDir, string[] Parts)[] candidates)
        {
            var list = new List<string>();
            foreach (var (baseDir, parts) in candidates)
            {
                if (string.IsNullOrWhiteSpace(baseDir)) continue;
                var all = new string[parts.Length + 1];
                all[0] = baseDir;
                Array.Copy(parts, 0, all, 1, parts.Length);
                list.Add(Path.Combine(all));
            }
            return list.ToArray();
        }

        var nodePaths = isWindows
            ? ExistingBasePaths(
                (programFiles, ["nodejs", "node.exe"]),
                (programFilesX86, ["nodejs", "node.exe"]),
                (localAppData, ["Programs", "node", "node.exe"]))
            : ExistingBasePaths(
                ("/usr/local/bin", ["node"]),
                ("/usr/bin", ["node"]),
                (userProfile, [".nvm", "current", "bin", "node"]));

        var bunPaths = ExistingBasePaths(
            (userProfile, [".bun", "bin", isWindows ? "bun.exe" : "bun"]));

        var pythonPaths = isWindows
            ? ExistingBasePaths(
                (programFiles, ["Python313", "python.exe"]),
                (programFiles, ["Python312", "python.exe"]),
                (localAppData, ["Programs", "Python", "Python313", "python.exe"]),
                (localAppData, ["Programs", "Python", "Python312", "python.exe"]))
            : ExistingBasePaths(
                ("/usr/bin", ["python3"]),
                ("/usr/local/bin", ["python3"]));

        var bashPaths = isWindows
            ? ExistingBasePaths(
                (programFiles, ["Git", "bin", "bash.exe"]),
                (programFilesX86, ["Git", "bin", "bash.exe"]),
                (localAppData, ["Programs", "Git", "bin", "bash.exe"]))
            : ExistingBasePaths(
                ("/usr/bin", ["bash"]),
                ("/bin", ["bash"]));

        return
        [
            // ── 通用运行时 ──
            new("node", "Node.js",
                "Node 工具链依赖。优先使用系统安装。",
                ["node"], nodePaths, isWindows ? "node.exe" : Path.Combine("bin", "node"),
                isWindows ? ["."] : [".", "bin"], []),
            new("bun", "Bun",
                "JavaScript 运行时与包管理器。优先使用系统安装。",
                ["bun"], bunPaths, isWindows ? "bun.exe" : "bun",
                isWindows ? ["."] : [".", "bin"], []),
            new("python", "Python",
                "扩展依赖的 Python 运行时。优先使用系统安装。",
                isWindows ? ["python", "python3"] : ["python3", "python"],
                pythonPaths,
                isWindows ? "python.exe" : Path.Combine("bin", "python3"),
                isWindows ? ["."] : [".", "bin"], []),
            new("git-bash", isWindows ? "Git Bash" : "Bash",
                "内置终端与 Git 操作使用的 POSIX shell。优先使用系统安装。",
                ["bash"],
                bashPaths,
                isWindows ? Path.Combine("bin", "bash.exe") : Path.Combine("bin", "bash"),
                isWindows ? [".", "bin", Path.Combine("usr", "bin"), Path.Combine("mingw64", "bin")] : [".", "bin"], []),
        ];
    }
}
