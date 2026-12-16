using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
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
    public void Add(int excluded, int linked)
    {
        ExcludedDirectories += excluded;
        LinkedDirectories += linked;
    }
}

/// <summary>单个通过全部过滤/权限判定的候选文件元数据（供 <see cref="GrepPipeline"/> 零二次 stat/open 扫描）。</summary>
internal readonly record struct CandidateFile(string Full, string Display, long KnownSize, bool IsReparsePoint);

/// <summary>单目录单遍枚举快照（文件在前、子目录在后，均已按 Ordinal 排序）。</summary>
internal readonly record struct DirectorySnapshot(
    CandidateFile[] Files,
    DirectoryChild[] Children,
    int ExcludedDirectories,
    int LinkedDirectories);

internal readonly record struct DirectoryChild(string Full, string NormWithSlash, IgnoreStack Ignore);

/// <summary>grep_search 与 glob_files 共用的单遍目录遍历与通配符匹配。</summary>
public sealed partial class ProductionToolDispatcher
{
    private static readonly Comparison<RawDirEntry> RawNameOrdinal =
        static (a, b) => string.CompareOrdinal(a.Name, b.Name);

    private readonly record struct RawDirEntry(string Name, long Size, FileAttributes Attrs);

    /// <summary>
    /// 磁盘真实单遍枚举：每层先按序号序给文件，再按序号序深入子目录（深度优先，cursor 依赖此顺序）。
    /// 惰性产出，早停时不触碰剩余目录。
    /// </summary>
    private IEnumerable<(string Full, string Display)> EnumerateDirectoryCandidates(SearchScope scope,
        CandidateFilter filter, bool includeIgnored, TraversalNotes? notes, CancellationToken ct)
    {
        var pending = new Stack<(string Directory, string NormWithSlash, IgnoreStack Ignore)>();
        pending.Push((scope.Root, scope.RootPath, scope.Ignore));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, normWithSlash, ignore) = pending.Pop();
            var snapshot = EnumerateDirectorySinglePass(currentDir, normWithSlash, ignore, scope, filter, includeIgnored, ct);
            notes?.Add(snapshot.ExcludedDirectories, snapshot.LinkedDirectories);

            foreach (var file in snapshot.Files)
            {
                ct.ThrowIfCancellationRequested();
                yield return (file.Full, file.Display);
            }

            // 栈后进先出：逆序压栈，保证按序号序深入。
            var children = snapshot.Children;
            for (var i = children.Length - 1; i >= 0; i--)
                pending.Push((children[i].Full, children[i].NormWithSlash, children[i].Ignore));
        }
    }

    /// <summary>
    /// 单次 OS <c>FindFirstFileEx</c>/<c>readdir</c> 完成文件+子目录+属性+长度抓取，
    /// 结合栈上正斜杠路径拼接与 <see cref="System.Collections.Frozen.FrozenSet{T}"/> 规则查找，
    /// 仅对通过全部路径过滤的文件调用 <see cref="SecurityReadable"/> 并分配展示路径。
    /// 线程安全（仅内部读 <see cref="_nestedIgnore"/> 缓存与无锁 <see cref="SecurityReadable"/>），可由工作池并发调用。
    /// </summary>
    internal DirectorySnapshot EnumerateDirectorySinglePass(string currentDir, string normWithSlash, IgnoreStack ignore,
        SearchScope scope, CandidateFilter filter, bool includeIgnored, CancellationToken ct)
    {
        var rawFiles = new List<RawDirEntry>(16);
        var rawDirs = new List<RawDirEntry>(8);
        var sawGitignore = false;

        try
        {
            var enumerable = new FileSystemEnumerable<byte>(
                currentDir,
                static (ref FileSystemEntry entry) => 0,
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    if (entry.IsDirectory)
                    {
                        if (entry.FileName.Equals(".git", StringComparison.OrdinalIgnoreCase))
                            return false;
                        rawDirs.Add(new RawDirEntry(entry.FileName.ToString(), -1L, entry.Attributes));
                        return false;
                    }

                    if (!includeIgnored && entry.FileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase))
                        sawGitignore = true;
                    var attrs = entry.Attributes;
                    long len = -1;
                    // Windows 下 entry.Length 直读 WIN32_FIND_DATA 零额外系统调用；Linux 留待过滤通过后 open 时取长度，免去对被忽略文件调 stat。
                    if (OperatingSystem.IsWindows() && !attrs.HasFlag(FileAttributes.ReparsePoint))
                    {
                        try { len = entry.Length; }
                        catch (Exception err) when (IsTraversalFailure(err)) { len = -1; }
                    }
                    rawFiles.Add(new RawDirEntry(entry.FileName.ToString(), len, attrs));
                    return false;
                }
            };

            using var enumerator = enumerable.GetEnumerator();
            while (enumerator.MoveNext()) { }
        }
        catch (Exception error) when (IsTraversalFailure(error))
        {
            return new DirectorySnapshot([], [], 0, 0);
        }

        ct.ThrowIfCancellationRequested();

        if (!includeIgnored && sawGitignore && !PathEquals(currentDir, scope.Root))
            ignore = ignore.With(normWithSlash, NestedIgnoreRules(Path.Combine(currentDir, ".gitignore")));

        if (rawFiles.Count > 1) CollectionsMarshal.AsSpan(rawFiles).Sort(RawNameOrdinal);
        if (rawDirs.Count > 1) CollectionsMarshal.AsSpan(rawDirs).Sort(RawNameOrdinal);

        var dirFullWithSep = Path.EndsInDirectorySeparator(currentDir)
            ? currentDir
            : currentDir + Path.DirectorySeparatorChar;
        var rootLen = scope.RootPath.Length;
        var withinDisplay = normWithSlash.StartsWith(scope.DisplayBasePath, PathComparison);
        var displayPrefix = withinDisplay ? normWithSlash[scope.DisplayBasePath.Length..] : normWithSlash;
        var skipIgnore = ignore.IsEmpty;
        var skipFilter = filter.IsAcceptAll;
        var maxNameLen = 0;
        foreach (var f in rawFiles) if (f.Name.Length > maxNameLen) maxNameLen = f.Name.Length;
        foreach (var d in rawDirs) if (d.Name.Length > maxNameLen) maxNameLen = d.Name.Length;

        var scratchNeeded = normWithSlash.Length + maxNameLen + 1;
        char[]? rentedScratch = scratchNeeded > 1024 ? ArrayPool<char>.Shared.Rent(scratchNeeded) : null;
        Span<char> pathBuf = rentedScratch ?? stackalloc char[scratchNeeded];
        normWithSlash.AsSpan().CopyTo(pathBuf);

        try
        {
            var excludedDirs = 0;
            var linkedDirs = 0;
            List<CandidateFile>? acceptedFiles = rawFiles.Count > 0 ? new List<CandidateFile>(rawFiles.Count) : null;

            foreach (var f in rawFiles)
            {
                ct.ThrowIfCancellationRequested();
                var nameSpan = f.Name.AsSpan();
                nameSpan.CopyTo(pathBuf[normWithSlash.Length..]);
                var normLen = normWithSlash.Length + nameSpan.Length;

                if (!skipIgnore && ignore.IsIgnored(pathBuf[..normLen], isDirectory: false))
                    continue;
                if (!skipFilter && !filter.Accept(pathBuf[rootLen..normLen]))
                    continue;

                var fullPath = string.Concat(dirFullWithSep, f.Name);
                if (!SecurityReadable(fullPath)) continue;

                var displayPath = string.Concat(displayPrefix, f.Name);
                acceptedFiles!.Add(new CandidateFile(fullPath, displayPath, f.Size, f.Attrs.HasFlag(FileAttributes.ReparsePoint)));
            }

            List<DirectoryChild>? acceptedDirs = rawDirs.Count > 0 ? new List<DirectoryChild>(rawDirs.Count) : null;
            var excludedLookup = ExcludedDirectories.GetAlternateLookup<ReadOnlySpan<char>>();

            foreach (var d in rawDirs)
            {
                ct.ThrowIfCancellationRequested();
                var nameSpan = d.Name.AsSpan();
                nameSpan.CopyTo(pathBuf[normWithSlash.Length..]);
                var normLenWithoutSlash = normWithSlash.Length + nameSpan.Length;
                pathBuf[normLenWithoutSlash] = '/';
                var normLenWithSlash = normLenWithoutSlash + 1;

                if (!skipIgnore && ignore.IsIgnored(pathBuf[..normLenWithoutSlash], isDirectory: true))
                    continue;
                // 剪枝先于"默认排除目录"计数：整棵不可达子树不下钻，也不该被算成一次主动跳过。
                if (!skipFilter && !filter.MayContainAccepted(pathBuf[rootLen..normLenWithSlash]))
                    continue;
                if (!includeIgnored && excludedLookup.Contains(nameSpan))
                {
                    excludedDirs++;
                    continue;
                }

                var subDirFull = string.Concat(dirFullWithSep, d.Name);
                if (!SecurityReadable(subDirFull)) continue;

                // 不跟随目录符号链接/联接，避免扫描到检索范围外或形成环（直接复用 FindFirstFile 属性，零 stat 系统调用）。
                if (d.Attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    linkedDirs++;
                    continue;
                }

                var subDirNorm = pathBuf[..normLenWithSlash].ToString();
                acceptedDirs!.Add(new DirectoryChild(subDirFull, subDirNorm, ignore));
            }

            return new DirectorySnapshot(
                acceptedFiles is { Count: > 0 } ? acceptedFiles.ToArray() : [],
                acceptedDirs is { Count: > 0 } ? acceptedDirs.ToArray() : [],
                excludedDirs,
                linkedDirs);
        }
        finally
        {
            if (rentedScratch is not null) ArrayPool<char>.Shared.Return(rentedScratch);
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
