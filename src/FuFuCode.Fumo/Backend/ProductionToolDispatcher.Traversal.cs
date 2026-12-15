using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 遍历期的跳过统计。默认排除目录与目录符号链接以前是静默跳过，与二进制/超大/非 UTF-8 的提示口径不一致：
/// 模型看到"未找到"却不知道有一整棵子树没被检索。这里如实计数，由调用方写进页尾说明。
/// </summary>
internal sealed class TraversalNotes
{
    public int ExcludedDirectories { get; private set; }
    public int LinkedDirectories { get; private set; }

    public void NoteExcludedDirectory() => ExcludedDirectories++;
    public void NoteLinkedDirectory() => LinkedDirectories++;
}

/// <summary>grep_search 与 glob_files 共用的目录遍历与通配符匹配。</summary>
public sealed partial class ProductionToolDispatcher
{
    /// <summary>
    /// 磁盘真实枚举：每层先按序号序给文件，再按序号序深入子目录（深度优先，cursor 依赖此顺序）。
    /// 惰性产出，早停时不触碰剩余目录。所有坐标都由 <see cref="SearchScope"/> 给出——
    /// .gitignore 分层已从仓库根一路装到检索根（含起点自己那一层），不再按工作区根猜。
    /// </summary>
    private IEnumerable<(string Full, string Display)> EnumerateDirectoryCandidates(SearchScope scope,
        CandidateFilter filter, bool includeIgnored, TraversalNotes? notes, CancellationToken ct)
    {
        var pending = new Stack<(string Directory, IgnoreStack Ignore)>();
        pending.Push((scope.Root, scope.Ignore));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, ignore) = pending.Pop();
            string[] files;
            try
            {
                files = Directory.EnumerateFiles(currentDir).Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception error) when (IsTraversalFailure(error))
            {
                // 目录在遍历中被删除或权限变化：停止该目录，继续其它分支。
                continue;
            }

            // 检索根（及其祖先）的 .gitignore 已由 SearchScope 装入；更深目录在这里追加。
            if (!includeIgnored && !PathEquals(currentDir, scope.Root) &&
                files.Any(file => Path.GetFileName(file).Equals(".gitignore", StringComparison.OrdinalIgnoreCase)))
                ignore = ignore.With(SearchScope.DirectoryPath(currentDir),
                    NestedIgnoreRules(Path.Combine(currentDir, ".gitignore")));

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                // 纯字符串判定先行：被忽略或被过滤掉的文件不付安全策略查询与后续开销。
                var normalized = SearchScope.FilePath(file);
                if (ignore.IsIgnored(normalized)) continue;
                if (!filter.Accept(scope.RelativeToRoot(normalized))) continue;
                if (!SecurityReadable(file)) continue;
                yield return (file, scope.Display(normalized));
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir).Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception error) when (IsTraversalFailure(error))
            {
                continue;
            }

            // 栈后进先出：逆序压栈，保证按序号序深入。
            for (var i = subDirs.Length - 1; i >= 0; i--)
                if (TryDescend(subDirs[i], scope, ignore, includeIgnored, filter, notes))
                    pending.Push((subDirs[i], ignore));
        }
    }

    /// <summary>
    /// 是否下钻该目录：.git 与默认排除目录直接跳过（计数上报），.gitignore 命中跳过，
    /// 锚定 glob 的目录前缀不可达时整棵子树剪掉，目录符号链接/联接不跟随。
    /// </summary>
    private bool TryDescend(string subDir, SearchScope scope, IgnoreStack ignore, bool includeIgnored,
        CandidateFilter filter, TraversalNotes? notes)
    {
        try
        {
            var name = Path.GetFileName(subDir);
            if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) return false;
            if (ignore.IsIgnored(SearchScope.DirectoryPath(subDir))) return false;
            // 剪枝先于"默认排除目录"计数：整棵不可达子树不下钻，也不该被算成一次主动跳过。
            if (!filter.MayContainAccepted(scope.RelativeToRoot(subDir) + "/")) return false;
            if (!includeIgnored && ExcludedDirectories.Contains(name))
            {
                notes?.NoteExcludedDirectory();
                return false;
            }
            if (!SecurityReadable(subDir)) return false;
            // 不跟随目录符号链接/联接，避免扫描到检索范围外或形成环。
            if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                notes?.NoteLinkedDirectory();
                return false;
            }
            return true;
        }
        catch (Exception error) when (IsTraversalFailure(error))
        {
            return false;
        }
    }

    private static bool IsTraversalFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static bool PathEquals(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), PathComparison);

    internal const int MaxNestedIgnoreCacheEntries = 512;

    private readonly object _ignoreGate = new();
    private readonly Dictionary<string, (DateTime Stamp, GitIgnoreRules Rules)> _nestedIgnore = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _nestedIgnoreOrder = new();

    /// <summary>
    /// 任意一份 .gitignore / .git/info/exclude 的规则（按完整路径 + 修改时间缓存，
    /// 带容量上限防止长会话遍历大树无限增长）。
    /// </summary>
    private GitIgnoreRules NestedIgnoreRules(string path)
    {
        var stamp = StampOf(path);
        lock (_ignoreGate)
        {
            if (_nestedIgnore.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Rules;
        }
        GitIgnoreRules rules;
        try { rules = File.Exists(path) ? GitIgnoreRules.Parse(File.ReadLines(path)) : GitIgnoreRules.Empty; }
        catch (Exception error) when (IsTraversalFailure(error)) { rules = GitIgnoreRules.Empty; }
        lock (_ignoreGate)
        {
            if (!_nestedIgnore.ContainsKey(path))
            {
                while (_nestedIgnore.Count >= MaxNestedIgnoreCacheEntries && _nestedIgnoreOrder.TryDequeue(out var oldest))
                    _nestedIgnore.Remove(oldest);
                _nestedIgnoreOrder.Enqueue(path);
            }
            _nestedIgnore[path] = (stamp, rules);
        }
        return rules;
    }

    private static DateTime StampOf(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch (Exception error) when (IsTraversalFailure(error)) { return DateTime.MinValue; }
    }

    private static readonly GlobMatcher NeverMatch = GlobMatcher.NeverMatch;

    /// <summary>
    /// 预编译通配符匹配器；null 表示匹配任意路径，NeverMatch 表示模式非法。
    /// 支持 <c>**/</c>、<c>**</c>、<c>*</c>、<c>?</c>（不跨目录）、<c>{a,b}</c>（可嵌套）、<c>[abc]</c>/<c>[!abc]</c>；
    /// <c>\</c> 视为路径分隔符（相对路径统一用 <c>/</c>）。
    /// </summary>
    private static GlobMatcher? BuildWildcardMatcher(string pattern)
    {
        var normalized = pattern.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        if (normalized.Length == 0 || normalized is "*" or "**/*" or "**") return null;
        return GlobMatcher.TryParseWildcard(normalized, ignoreCase: OperatingSystem.IsWindows()) ?? NeverMatch;
    }
}
