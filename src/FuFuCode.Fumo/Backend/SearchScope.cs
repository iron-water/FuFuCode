using System;
using System.Collections.Generic;
using System.IO;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 单次检索的独立上下文：检索根、展示基准、沿检索根向上到仓库根的 .gitignore 分层与锚定基准。
///
/// 检索坐标一律相对**本次检索根**计算，不再借用工作区根。把"工作区全局状态"与"单次检索上下文"分开，
/// 是外部目录检索丢失 .gitignore、展示路径与 glob 锚定错位这两类缺陷的根因：
/// 目标目录自己的 .gitignore（以及它所在仓库的每一层祖先规则）必须入栈，起点就是仓库根时也不例外。
/// </summary>
internal sealed class SearchScope
{
    /// <summary>向上找仓库根的最大层数：防止 UNC/网络挂载上病态深路径拖死一次检索。</summary>
    private const int MaxAncestorDepth = 256;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private SearchScope(string root, string rootPath, string displayBase, string displayBasePath, IgnoreStack ignore)
    {
        Root = root;
        RootPath = rootPath;
        DisplayBase = displayBase;
        DisplayBasePath = displayBasePath;
        Ignore = ignore;
    }

    /// <summary>检索根（绝对目录）。</summary>
    public string Root { get; }

    /// <summary>检索根的绝对路径（正斜杠、带尾 <c>/</c>）：忽略规则与相对坐标都以它为基准切分。</summary>
    public string RootPath { get; }

    /// <summary>展示基准：工作区内是工作区根，外部是目标仓库根（找不到仓库时就是检索根）。</summary>
    public string DisplayBase { get; }

    /// <summary>展示基准的绝对路径（正斜杠、带尾 <c>/</c>）。</summary>
    public string DisplayBasePath { get; }

    /// <summary>祖先 + 起点自身 .gitignore 组成的分层；<c>include_ignored</c> 时为 <see cref="IgnoreStack.None"/>。</summary>
    public IgnoreStack Ignore { get; }

    /// <summary>
    /// 建立一次检索的上下文。
    /// </summary>
    /// <param name="workspaceRoot">会话工作区根（只用来决定展示基准，不参与检索坐标）。</param>
    /// <param name="targetDirectory">本次检索的起点目录（绝对路径）。</param>
    /// <param name="includeIgnored">为真时不加载 .gitignore。</param>
    /// <param name="loadRules">按路径读取一份 .gitignore / exclude 规则（由调度器缓存）。</param>
    public static SearchScope Create(string workspaceRoot, string targetDirectory, bool includeIgnored,
        Func<string, GitIgnoreRules> loadRules)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        var rootPath = DirectoryPath(root);
        var normalizedWorkspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var repository = FindRepositoryRoot(root);
        var withinWorkspace = IsWithin(normalizedWorkspace, root);
        var displayBase = withinWorkspace ? normalizedWorkspace : repository ?? root;
        var ignoreStop = repository ?? (withinWorkspace ? normalizedWorkspace : null);
        var ignore = includeIgnored ? IgnoreStack.None : LoadIgnore(root, repository, ignoreStop, loadRules);
        return new SearchScope(root, rootPath, displayBase, DirectoryPath(displayBase), ignore);
    }

    /// <summary>路径相对检索根的坐标（正斜杠，不含前导分隔符），供 glob/type 过滤与目录剪枝使用。</summary>
    public string RelativeToRoot(string fullPath) => Slice(RootPath, FilePath(fullPath));

    /// <summary>路径的展示坐标：展示基准之内相对它，之外退回绝对路径（正斜杠）。</summary>
    public string Display(string fullPath) => Slice(DisplayBasePath, FilePath(fullPath));

    /// <summary>绝对目录 → 正斜杠、带尾 <c>/</c>（忽略规则的分层键）。</summary>
    public static string DirectoryPath(string directory)
    {
        var normalized = directory.Replace('\\', '/');
        return normalized.EndsWith('/') ? normalized : normalized + "/";
    }

    /// <summary>绝对文件路径 → 正斜杠、无尾分隔符。</summary>
    public static string FilePath(string path) => Path.TrimEndingDirectorySeparator(path).Replace('\\', '/');

    private static string Slice(string basePath, string normalizedPath) =>
        normalizedPath.StartsWith(basePath, PathComparison) ? normalizedPath[basePath.Length..] : normalizedPath;

    private static bool IsWithin(string workspaceRoot, string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        if (string.Equals(root, path, PathComparison)) return true;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    /// <summary>沿检索根向上找最近的仓库根（含 <c>.git</c> 目录或文件的目录）。</summary>
    private static string? FindRepositoryRoot(string directory)
    {
        var current = directory;
        for (var depth = 0; depth < MaxAncestorDepth; depth++)
        {
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit)) return current;
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
            if (parent is null || string.Equals(parent, current, PathComparison)) return null;
            current = parent;
        }
        return null;
    }

    /// <summary>
    /// 仓库根（或非 Git 工作区内的工作区根）→ 检索根沿途每一层 .gitignore（仓库根的 .git/info/exclude 先入栈，同层 .gitignore 覆盖它）。
    /// 工作区外且没有仓库根时只读检索根自己的 .gitignore：git 语义下不存在"无仓库却继承外部祖先规则"这回事，
    /// 但起点自己的规则以及同一工作区根的 .gitignore 无论如何都必须生效。
    /// </summary>
    private static IgnoreStack LoadIgnore(string root, string? repository, string? stopRoot, Func<string, GitIgnoreRules> loadRules)
    {
        var chain = new List<string>();
        var current = root;
        while (chain.Count < MaxAncestorDepth)
        {
            chain.Add(current);
            if (stopRoot is not null && string.Equals(current, stopRoot, PathComparison)) break;
            if (stopRoot is null) break;
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
            if (parent is null || string.Equals(parent, current, PathComparison)) break;
            current = parent;
        }
        chain.Reverse();

        var stack = IgnoreStack.None;
        foreach (var directory in chain)
        {
            if (repository is not null && string.Equals(directory, repository, PathComparison))
                stack = stack.With(DirectoryPath(directory), loadRules(Path.Combine(directory, ".git", "info", "exclude")));
            var gitignore = Path.Combine(directory, ".gitignore");
            if (File.Exists(gitignore)) stack = stack.With(DirectoryPath(directory), loadRules(gitignore));
        }
        return stack;
    }
}
