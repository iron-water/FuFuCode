#if FUFUREFS_LOGICAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuCode.Core.Backend;

/// <summary>
/// ReFS 逻辑工作区上的工具分流：不物化工作目录，直接读 <see cref="LogicalWorkspace"/> 的快照、
/// 以 <see cref="ChangeSet"/> 事务提交变更。只做「与物理原语逐字等价可证」的那部分：
/// 参数解析、输出格式与页脚、编码/行尾规则、.gitignore 分层、默认排除目录、路径授权全部沿用宿主原语与策略；
/// 任何无法保证等价的情形（媒体与文档抽取、非 UTF-8/UTF-16 编码、符号链接、目录树读取、无法按快照加载的
/// .gitignore、工作区之外或 .git 路径、超限文件）一律返回 null，交由调用方在完整物化后
/// 执行原物理原语。写操作只在一次 <see cref="ChangeSet"/> 提交里落地：提交抛错或未发布时什么都没写，
/// 已发布后绝不回落（不存在部分提交）。
/// </summary>
public sealed partial class ProductionToolDispatcher
{
    /// <summary>逻辑读取一次性解码的字节上限；更大的文件仍走物理流式实现。</summary>
    private const int LogicalReadMaxBytes = 16 * 1024 * 1024;
    /// <summary>逻辑编辑一次性载入内存的文件上限；更大的文件仍走物理实现。</summary>
    private const long LogicalEditMaxBytes = 64L * 1024 * 1024;

    /// <summary>
    /// 在租约的逻辑视图上尝试执行一次文件类工具调用。返回 null 表示「不能保证等价，请物化后走物理原语」。
    /// 调用方必须在现有权限与审批之后调用本方法，本方法不新增任何免审批入口。
    /// </summary>
    private async ValueTask<PureToolResult?> TryLogicalAsync(WorkspaceBranch.Lease lease, PureToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(call);
        ct.ThrowIfCancellationRequested();
        if (call.Name is not ("read_file" or "list_dir" or "glob_files" or "grep_search" or "write_file" or "edit_file"))
            return null;
        var logical = lease.Logical;
        // 已物化的执行目录才是事实源：LogicalWorkspace 在物化期间也拒绝逻辑读写。
        if (logical is null || logical.ExecutionRoot is not null) return null;
        // 逻辑树以租约根为根，而工具坐标以调度器工作区根为准；两者不一致时不做任何猜测。
        if (!SameLogicalRoot(lease.Root)) return null;
        return call.Name switch
        {
            "read_file" => TryLogicalReadFile(logical, call, ct),
            "list_dir" => TryLogicalListDir(logical, call, ct),
            "glob_files" => TryLogicalGlobFiles(logical, call, ct),
            "grep_search" => TryLogicalGrepSearch(logical, call, ct),
            "write_file" => await TryLogicalWriteFileAsync(logical, call, ct).ConfigureAwait(false),
            _ => await TryLogicalEditFileAsync(logical, call, ct).ConfigureAwait(false),
        };
    }

    private bool SameLogicalRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return string.Equals(full, _workspaceRoot, PathComparison);
    }

    // ---------------------------------------------------------------- shared path helpers

    /// <summary>把工作区内的绝对路径映射为逻辑树的相对路径；工作区外、含 .git 段或形状异常一律拒绝。</summary>
    private bool TryLogicalRelative(string fullPath, out string relative)
    {
        relative = string.Empty;
        if (!IsWithinWorkspace(fullPath)) return false;
        var rel = Path.GetRelativePath(_workspaceRoot, fullPath);
        if (rel == ".") return true;
        if (Path.IsPathRooted(rel) || rel == ".." ||
            rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        foreach (var segment in rel.Split(Path.DirectorySeparatorChar))
        {
            // 快照策略把 .git 排除在树外：对这类路径不给出任何逻辑结论。
            if (segment.Length == 0 || segment is "." or ".." ||
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase)) return false;
        }
        relative = rel;
        return true;
    }

    private static string LogicalDisplay(string relative) => relative.Replace('\\', '/');

    private static TreeEntry? LogicalEntry(TreeManifest manifest, string relative)
    {
        if (relative.Length == 0) return null;
        try { return manifest.GetEntry(relative); }
        catch (ArgumentException) { return null; } // 快照无法持有的名字：按不存在处理
    }

    private static TreeEntry? LogicalStat(LogicalWorkspace logical, string relative)
    {
        if (relative.Length == 0) return null;
        try { return logical.Stat(relative); }
        catch (ArgumentException) { return null; }
    }

    private static byte[] ReadLogicalBytes(LogicalWorkspace logical, string relative, long length)
    {
        if (length < 0 || length > int.MaxValue) throw new NotSupportedException("逻辑文件长度超出数组上限。");
        var bytes = new byte[(int)length];
        using var stream = logical.OpenRead(relative);
        stream.ReadExactly(bytes, 0, bytes.Length);
        if (stream.ReadByte() != -1) throw new InvalidDataException("快照文件长度不匹配。");
        return bytes;
    }

    /// <summary>把逻辑快照中的 .gitignore 解析成与物理遍历相同的规则；返回 null 表示不能等价加载。</summary>
    private static GitIgnoreRules? ReadLogicalIgnoreRules(LogicalWorkspace logical, string relative)
    {
        try
        {
            using var stream = logical.OpenRead(relative);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return GitIgnoreRules.Parse(lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- read_file

    private PureToolResult? TryLogicalReadFile(LogicalWorkspace logical, PureToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!ToolJsonArgs.TryGetOptionalString(root, out var rawPath, out var pathErr, trim: true, "path", "file_path"))
            return new PureToolResult(call.Id, false, pathErr!);
        if (string.IsNullOrEmpty(rawPath))
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        var (relPath, selector) = SplitReadSelector(rawPath);
        if (selector is not null &&
            ResolveReadablePath(rawPath, _workspaceRoot, out _) is { } literalTarget &&
            TryLogicalRelative(literalTarget, out var literalRelative) &&
            LogicalStat(logical, literalRelative) is not null)
        {
            // 原物理检查：带选区字面量本身存在时按文件名读，不当作行选区。
            relPath = rawPath;
            selector = null;
        }

        if (!ToolJsonArgs.TryGetOptionalString(root, "pages", out var pages, out var pagesErr))
            return new PureToolResult(call.Id, false, pagesErr!);
        // pages 只对 PDF 有意义，且非 PDF 时物理实现会附一句提示：保持原样交给物理实现。
        if (!string.IsNullOrWhiteSpace(pages)) return null;

        if (!ToolJsonArgs.TryGetOptionalInt(root, out var startLineRaw, out var startLineErr, "start_line"))
            return new PureToolResult(call.Id, false, startLineErr!);
        if (!ToolJsonArgs.TryGetOptionalInt(root, out var endLineRaw, out var endLineErr, "end_line"))
            return new PureToolResult(call.Id, false, endLineErr!);
        if (!ToolJsonArgs.TryGetOptionalInt(root, out var offsetRaw, out var offsetErr, "offset"))
            return new PureToolResult(call.Id, false, offsetErr!);
        if (!ToolJsonArgs.TryGetOptionalInt(root, out var limitRaw, out var limitErr, "limit"))
            return new PureToolResult(call.Id, false, limitErr!);

        if (startLineRaw is < 0) return new PureToolResult(call.Id, false, "参数 'start_line' 必须是大于 0 的整数。");
        if (endLineRaw is < 0) return new PureToolResult(call.Id, false, "参数 'end_line' 必须是大于 0 的整数。");
        if (offsetRaw is < 0) return new PureToolResult(call.Id, false, "参数 'offset' 必须是大于 0 的整数。");
        if (limitRaw is < 0) return new PureToolResult(call.Id, false, "参数 'limit' 必须是大于 0 的整数。");

        int? startLine = startLineRaw is > 0 ? startLineRaw : null;
        int? endLine = endLineRaw is > 0 ? endLineRaw : null;
        int? explicitOffset = offsetRaw is > 0 ? offsetRaw : null;
        int? explicitLimit = limitRaw is > 0 ? limitRaw : null;

        if (startLine.HasValue && endLine.HasValue && endLine.Value < startLine.Value)
            return new PureToolResult(call.Id, false, $"end_line（{endLine.Value}）不能小于 start_line（{startLine.Value}）。");

        var hasLineParams = startLine.HasValue || endLine.HasValue || explicitOffset.HasValue || explicitLimit.HasValue;
        var hasExplicitWindow = startLine.HasValue || endLine.HasValue || explicitLimit.HasValue || explicitOffset is > 1;
        if (selector is not null && hasExplicitWindow &&
            (startLine.HasValue || endLine.HasValue || explicitLimit.HasValue || !TryUseSelectorOverOffset(selector, explicitOffset)))
        {
            if (startLine is null && explicitOffset is { } off)
                startLine = off;
            selector = null;
        }
        else if (selector is not null)
        {
            hasLineParams = false;
        }

        var paged = selector is not null || hasLineParams;

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);
        if (!TryLogicalRelative(target, out var relative)) return null;
        if (!SecurityReadable(target))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");
        // 工作区根自身是目录：目录树抽取仍交给物理实现。
        if (relative.Length == 0) return null;

        var entry = LogicalStat(logical, relative);
        if (entry is null)
        {
            if (File.Exists(target) || Directory.Exists(target)) return null;
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");
        }
        if (entry.Kind == EntryKind.Directory)
        {
            return paged
                ? new PureToolResult(call.Id, false, $"'{relPath}' 是目录；目录不支持行选区与分页。")
                : null;
        }
        // 符号链接一律不跟随；能力之外的文件仍交给物理实现。
        if (entry.Kind != EntryKind.File || entry.SnapshotOnly) return null;
        if (entry.Length > LogicalReadMaxBytes) return null;
        if (!string.Equals(entry.RelativePath, relative, StringComparison.Ordinal))
        {
            // 快照要求精确名字；换大小写等形状交给物理实现处理。
            return null;
        }

        var bytes = ReadLogicalBytes(logical, entry.RelativePath, entry.Length);
        var head = bytes.Length <= 8192 ? bytes : bytes[..8192];
        if (ClassifyRead(target, head) != ReadKind.Text) return null;

        string text;
        string? encodingNote;
        if (TextFileEncoding.DetectBomEncoding(head) is { } bom)
        {
            // 只接管 UTF-8 BOM；UTF-16/UTF-32/GBK 等由物理解码器负责。
            if (bom.CodePage != 65001) return null;
            try { text = TextFileEncoding.Utf8BomStrict.GetString(bytes, bom.Preamble.Length, bytes.Length - bom.Preamble.Length); }
            catch (DecoderFallbackException) { return null; }
            encodingNote = "[编码：" + TextFileEncoding.DescribeEncodingName(bom) + "]";
        }
        else
        {
            try { text = TextFileEncoding.Utf8NoBomStrict.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
            encodingNote = null;
        }

        if (selector is not null)
            return ExecuteLogicalReadSelection(call.Id, text, relPath, selector, encodingNote, ct);

        if (!hasLineParams)
        {
            if (bytes.Length <= FullReadCharLimit)
            {
                return new PureToolResult(call.Id, true, text.Length == 0
                    ? "（文件为空）"
                    : AppendEncodingNote(text, encodingNote));
            }
            return ReadWholeBoundedFromStreamAsync(call, target, OpenLogicalText(text), encodingNote, ct)
                .GetAwaiter().GetResult();
        }

        var offset = startLine ?? explicitOffset ?? 1;
        var limit = endLine.HasValue
            ? Math.Clamp(endLine.Value - offset + 1, 1, 5000)
            : Math.Clamp(explicitLimit ?? 2000, 1, 5000);
        return ReadPagedFromReaderAsync(call, OpenLogicalText(text), offset, limit, encodingNote, ct)
            .GetAwaiter().GetResult();
    }

    private static StreamReader OpenLogicalText(string text) => new(
        new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false),
        TextFileEncoding.Utf8NoBomStrict, detectEncodingFromByteOrderMarks: false);

    /// <summary>
    /// 与 <see cref="ExecuteReadSelectionAsync"/> 相同的选区扫描与输出，只是从已解码的逻辑文本读。
    /// </summary>
    private static PureToolResult ExecuteLogicalReadSelection(string callId, string text, string relPath,
        string selector, string? encodingNote, CancellationToken ct)
    {
        if (!TryParseSelectionSpecs(selector, out var specs, out var maxTail, out var syntaxError))
            return new PureToolResult(callId, false, syntaxError);

        var capturedExact = new Dictionary<int, string>();
        var tailBufferCap = Math.Min(maxTail, 20_000);
        var tailQueue = tailBufferCap > 0 ? new Queue<(int LineNo, string CappedText)>(Math.Min(tailBufferCap, 1024)) : null;
        var totalLines = 0;
        long totalChars = 0;
        var bufferedExactChars = 0;
        const int maxBufferedExactChars = FullReadCharLimit * 4;

        using (var reader = OpenLogicalText(text))
        {
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                totalLines++;
                totalChars += (long)line.Length + 1;
                string? capped = null;
                if (bufferedExactChars <= maxBufferedExactChars && MatchesExactSelection(specs, totalLines))
                {
                    capped = CapLine(line);
                    capturedExact[totalLines] = capped;
                    bufferedExactChars += capped.Length + 8;
                }
                if (tailQueue is not null)
                {
                    capped ??= CapLine(line);
                    if (tailQueue.Count == tailBufferCap) tailQueue.Dequeue();
                    tailQueue.Enqueue((totalLines, capped));
                }
            }
        }

        if (totalLines == 0) return new PureToolResult(callId, true, "（文件为空）");

        var ranges = new List<(int Start, int End)>(specs.Count);
        foreach (var spec in specs)
        {
            if (spec.IsTail)
            {
                var start = Math.Max(1, totalLines - spec.StartOrTail + 1);
                ranges.Add((start, totalLines));
            }
            else
            {
                if (spec.StartOrTail > totalLines)
                    return new PureToolResult(callId, false, $"选区 {spec.StartOrTail}-{spec.End} 超出文件总行数（共 {totalLines} 行）。");
                ranges.Add((spec.StartOrTail, Math.Min(spec.End, totalLines)));
            }
        }

        Dictionary<int, string>? tailMap = null;
        if (tailQueue is { Count: > 0 })
        {
            tailMap = new Dictionary<int, string>(tailQueue.Count);
            foreach (var (ln, txt) in tailQueue)
                tailMap[ln] = txt;
        }

        var sb = new StringBuilder();
        string? stopNote = null;
        foreach (var (start, end) in ranges)
        {
            if (ranges.Count > 1) sb.Append($"--- 第 {start}-{end} 行 ---\n");
            for (var lineNo = start; lineNo <= end; lineNo++)
            {
                string? row;
                if (!capturedExact.TryGetValue(lineNo, out row) && !(tailMap is not null && tailMap.TryGetValue(lineNo, out row)))
                {
                    stopNote = $"[选区输出已达上限，读取至第 {lineNo - 1} 行。继续请读 {relPath}:{lineNo}-{end}]\n";
                    break;
                }
                if (sb.Length > 0 && sb.Length + row.Length + 8 > FullReadCharLimit)
                {
                    stopNote = $"[选区输出已达上限，读取至第 {lineNo - 1} 行。继续请读 {relPath}:{lineNo}-{end}]\n";
                    break;
                }
                sb.Append(lineNo).Append('\t').Append(row).Append('\n');
            }
            if (stopNote is not null) break;
        }
        if (stopNote is not null) sb.Append(stopNote);
        sb.Append($"[文件共 {totalLines} 行，{totalChars} 字符]");
        return new PureToolResult(callId, true, AppendEncodingNote(sb.ToString(), encodingNote));
    }

    // ---------------------------------------------------------------- list_dir

    private PureToolResult? TryLogicalListDir(LogicalWorkspace logical, PureToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var relPath = ".";
        var offset = 0;
        var limit = 500;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
            if (!ToolJsonArgs.TryGetOptionalString(root, out var parsedPath, out var pathErr, trim: true, "path", "file_path"))
                return new PureToolResult(call.Id, false, pathErr!);
            if (parsedPath is not null)
                relPath = parsedPath;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var offsetRaw, out var offErr, "offset"))
                return new PureToolResult(call.Id, false, offErr!);
            if (offsetRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'offset' 必须是非负整数。");
            offset = offsetRaw ?? 0;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var limitRaw, out var limErr, "limit", "max_results"))
                return new PureToolResult(call.Id, false, limErr!);
            if (limitRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'limit' 必须是正整数。");
            if (limitRaw is > 0)
                limit = Math.Min(limitRaw.Value, 2000);
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);
        if (!TryLogicalRelative(target, out var relative)) return null;
        if (!SecurityReadable(target))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");
        if (relative.Length != 0)
        {
            var entry = LogicalStat(logical, relative);
            if (entry is null)
            {
                if (Directory.Exists(target)) return null;
                return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");
            }
            // 文件与符号链接：符号链接交给物理实现判断（链接可能指向目录）。
            if (entry.Kind != EntryKind.Directory) return entry.Kind == EntryKind.File
                ? new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'（该路径是文件而非目录；查看文件内容请改用 read_file）。")
                : null;
        }

        IReadOnlyList<TreeEntry> children;
        try { children = logical.ListDirectory(relative); }
        catch (DirectoryNotFoundException)
        {
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");
        }

        var entries = children
            .Select(child => (Entry: child, Name: Path.GetFileName(child.RelativePath)))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var lines = new List<string>(Math.Min(entries.Length, limit + 1));
        var skipped = 0;
        var hasMore = false;
        foreach (var (entry, name) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(_workspaceRoot, entry.RelativePath);
            if (!SecurityReadable(full)) continue;
            if (skipped < offset) { skipped++; continue; }
            if (lines.Count == limit) { hasMore = true; break; }
            var directory = entry.Kind is EntryKind.Directory or EntryKind.DirectoryLink or EntryKind.Junction;
            lines.Add((directory ? "[DIR]  " : "[FILE] ") + name);
        }
        if (lines.Count == 0)
        {
            return new PureToolResult(call.Id, true,
                skipped > 0 && offset > 0 ? $"（offset {offset} 超出目录条目总数 {skipped}）" : "（空目录）");
        }
        if (hasMore)
        {
            var nextOffset = offset + lines.Count;
            lines.Add($"[列表已截断，仅显示前 {lines.Count} 项{(offset > 0 ? $"（offset={offset}）" : "")}；继续翻页请传 offset: {nextOffset}]");
        }
        return new PureToolResult(call.Id, true, string.Join("\n", lines));
    }

    // ---------------------------------------------------------------- logical search scope

    /// <summary>
    /// 与 <see cref="SearchScope"/> 相同的坐标（检索根、展示基准、分层 .gitignore），规则内容全部取自快照。
    /// 工作区内的检索展示基准恒为工作区根，因此展示路径就是相对树根的正斜杠路径。
    /// </summary>
    private sealed class LogicalSearchScope
    {
        private readonly Dictionary<string, List<TreeEntry>> children = new(PathComparer);
        private bool indexed;

        public LogicalSearchScope(LogicalWorkspace logical, TreeManifest manifest, string rootRelative,
            string workspaceRoot, IgnoreStack ignore)
        {
            Logical = logical;
            Manifest = manifest;
            RootRelative = rootRelative;
            WorkspaceRoot = workspaceRoot;
            Ignore = ignore;
        }

        public LogicalWorkspace Logical { get; }
        public TreeManifest Manifest { get; }
        public string RootRelative { get; }
        public string WorkspaceRoot { get; }
        public IgnoreStack Ignore { get; }

        public string Display(string relative) => relative.Replace('\\', '/');

        public string FullPathOf(string relative) => Path.Combine(WorkspaceRoot, relative);

        /// <summary>等价于 SearchScope.RelativeToRoot：相对本次检索根的坐标。</summary>
        public string RelativeToRoot(string relative)
        {
            var display = Display(relative);
            var root = Display(RootRelative);
            if (root.Length == 0) return display;
            var prefix = root + "/";
            return display.StartsWith(prefix, CandidateFilter.PathComparison) ? display[prefix.Length..] : display;
        }

        /// <summary>忽略规则分层的键：与物理遍历同样基于工作区根的绝对坐标。</summary>
        public string DirectoryKey(string relative) => SearchScope.DirectoryPath(Path.Combine(WorkspaceRoot, relative));

        public string FileKey(string relative) => SearchScope.FilePath(Path.Combine(WorkspaceRoot, relative));

        /// <summary>直接子项（按快照的序号序）；目录不存在时返回 null。</summary>
        public List<TreeEntry>? ChildrenOf(string directory)
        {
            if (!indexed)
            {
                indexed = true;
                foreach (var entry in Manifest.Entries)
                {
                    var parent = Path.GetDirectoryName(entry.RelativePath) ?? string.Empty;
                    if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                    list.Add(entry);
                }
            }
            return children.TryGetValue(directory, out var found) ? found : null;
        }
    }

    private readonly record struct LogicalCandidate(TreeEntry Entry, string Display, string RelativeToRoot);

    /// <summary>工作区根在前，逐级到 <paramref name="rootRelative"/>（含）的目录链。</summary>
    private static List<string> AncestorDirectories(string rootRelative)
    {
        var chain = new List<string>();
        var current = rootRelative;
        while (true)
        {
            chain.Add(current);
            if (current.Length == 0) break;
            current = Path.GetDirectoryName(current) ?? string.Empty;
        }
        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// 快照内规则叠加在物理祖先的忽略规则之上。遇到链接或不可读规则文件时再物化。
    /// </summary>
    private LogicalSearchScope? CreateLogicalSearchScope(LogicalWorkspace logical, string rootRelative, bool includeIgnored)
    {
        var manifest = logical.Manifest();
        IgnoreStack ignore = IgnoreStack.None;
        if (!includeIgnored)
        {
            // The logical root doesn't exist yet. The ordinary search scope can therefore only
            // contribute actual ancestor rules, including an enclosing repository's info/exclude.
            ignore = CreateSearchScope(Path.Combine(_workspaceRoot, rootRelative), includeIgnored: false).Ignore;
            foreach (var directory in AncestorDirectories(rootRelative))
            {
                var entry = LogicalEntry(manifest, directory.Length == 0 ? ".gitignore" : Path.Combine(directory, ".gitignore"));
                if (entry is null) continue;
                if (entry.Kind != EntryKind.File || entry.SnapshotOnly) return null;
                var rules = ReadLogicalIgnoreRules(logical, entry.RelativePath);
                if (rules is null) return null;
                ignore = ignore.With(SearchScope.DirectoryPath(Path.Combine(_workspaceRoot, directory)), rules);
            }
        }
        return new LogicalSearchScope(logical, manifest, rootRelative, _workspaceRoot, ignore);
    }

    /// <summary>
    /// 与 <see cref="EnumerateDirectoryCandidates"/> 同序（每层文件在前、再按序号序深入子目录）的候选遍历：
    /// 同样的 .gitignore 分层、默认排除目录计数与安全策略过滤。返回 null 表示遍历遇到符号链接等无法等价的项。
    /// </summary>
    private List<LogicalCandidate>? CollectLogicalCandidates(LogicalSearchScope scope, CandidateFilter filter,
        bool includeIgnored, TraversalNotes? notes, CancellationToken ct)
    {
        var result = new List<LogicalCandidate>();
        var pending = new Stack<(string Directory, IgnoreStack Ignore)>();
        pending.Push((scope.RootRelative, scope.Ignore));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, ignore) = pending.Pop();
            var children = scope.ChildrenOf(currentDir);
            if (children is null) continue;
            // 物理遍历会跟随符号链接文件并深入目录链接；逻辑树不跟随，因此直接放弃本次逻辑执行。
            foreach (var child in children)
                if (child.Kind is not (EntryKind.File or EntryKind.Directory)) return null;

            var files = new List<TreeEntry>();
            var subDirs = new List<TreeEntry>();
            foreach (var child in children)
                (child.Kind == EntryKind.Directory ? subDirs : files).Add(child);

            if (!includeIgnored && !PathEquals(currentDir, scope.RootRelative))
            {
                var ignoreFile = files.FirstOrDefault(file =>
                    Path.GetFileName(file.RelativePath).Equals(".gitignore", StringComparison.OrdinalIgnoreCase));
                if (ignoreFile is not null)
                {
                    if (ignoreFile.SnapshotOnly) return null;
                    var rules = ReadLogicalIgnoreRules(scope.Logical, ignoreFile.RelativePath);
                    if (rules is null) return null;
                    ignore = ignore.With(scope.DirectoryKey(currentDir), rules);
                }
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (ignore.IsIgnored(scope.FileKey(file.RelativePath))) continue;
                var relativeToRoot = scope.RelativeToRoot(file.RelativePath);
                if (!filter.Accept(relativeToRoot)) continue;
                if (!SecurityReadable(scope.FullPathOf(file.RelativePath))) continue;
                result.Add(new(file, scope.Display(file.RelativePath), relativeToRoot));
            }

            // 栈后进先出：逆序压栈，保证按序号序深入。
            for (var i = subDirs.Count - 1; i >= 0; i--)
            {
                if (TryDescendLogical(scope, subDirs[i], ignore, includeIgnored, filter, notes))
                    pending.Push((subDirs[i].RelativePath, ignore));
            }
        }
        return result;
    }

    private bool TryDescendLogical(LogicalSearchScope scope, TreeEntry subDir, IgnoreStack ignore, bool includeIgnored,
        CandidateFilter filter, TraversalNotes? notes)
    {
        var name = Path.GetFileName(subDir.RelativePath);
        if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) return false;
        if (ignore.IsIgnored(scope.DirectoryKey(subDir.RelativePath))) return false;
        if (!filter.MayContainAccepted(scope.RelativeToRoot(subDir.RelativePath) + "/")) return false;
        if (!includeIgnored && ExcludedDirectories.Contains(name))
        {
            notes?.NoteExcludedDirectory();
            return false;
        }
        return SecurityReadable(scope.FullPathOf(subDir.RelativePath));
    }

    // ---------------------------------------------------------------- glob_files

    private PureToolResult? TryLogicalGlobFiles(LogicalWorkspace logical, PureToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var relPath = ".";
        IReadOnlyList<string> patterns = ["**/*"];
        var maxResults = 200;
        var offset = 0;
        var includeIgnored = false;

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
            if (!ToolJsonArgs.TryGetStringOrArray(root, out var parsedPatterns, out var patErr, emptyAsOmitted: true, "pattern"))
                return new PureToolResult(call.Id, false, patErr!);
            if (parsedPatterns is { Count: > 0 })
                patterns = parsedPatterns;

            if (!ToolJsonArgs.TryGetOptionalString(root, out var parsedPath, out var pathErr, trim: true, "path", "file_path"))
                return new PureToolResult(call.Id, false, pathErr!);
            if (parsedPath is not null)
                relPath = parsedPath;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var mrRaw, out var mrErr, "max_results", "limit"))
                return new PureToolResult(call.Id, false, mrErr!);
            if (mrRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'max_results' 必须是正整数。");
            if (mrRaw is > 0)
                maxResults = Math.Min(mrRaw.Value, 5000);

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var offsetRaw, out var offErr, "offset"))
                return new PureToolResult(call.Id, false, offErr!);
            if (offsetRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'offset' 必须是非负整数。");
            offset = offsetRaw ?? 0;

            if (!ToolJsonArgs.TryGetOptionalBool(root, out var iiRaw, out var iiErr, "include_ignored"))
                return new PureToolResult(call.Id, false, iiErr!);
            includeIgnored = iiRaw ?? false;
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (targetDir is null) return new PureToolResult(call.Id, false, error);
        if (!TryLogicalRelative(targetDir, out var relative)) return null;
        if (!SecurityReadable(targetDir))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");

        var dirEntry = relative.Length == 0 ? null : LogicalStat(logical, relative);
        if (dirEntry is not null && dirEntry.Kind is not (EntryKind.File or EntryKind.Directory)) return null;
        if (relative.Length != 0 && dirEntry is null)
        {
            if (Directory.Exists(targetDir)) return null;
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");
        }
        if (dirEntry is { Kind: EntryKind.File })
        {
            if (Directory.Exists(targetDir)) return null;
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'（该路径是文件而非目录）。");
        }

        CandidateFilter filter;
        if (patterns.Count == 1)
        {
            var p = patterns[0];
            var globMatcher = BuildWildcardMatcher(p);
            if (ReferenceEquals(globMatcher, NeverMatch))
                return new PureToolResult(call.Id, false, $"无效的通配符模式：'{p}'。");
            filter = globMatcher is null
                ? CandidateFilter.All
                : new WildcardCandidateFilter(globMatcher, GlobPrefix.Literal(p));
        }
        else
        {
            var filters = new List<CandidateFilter>(patterns.Count);
            var matchAll = false;
            foreach (var p in patterns)
            {
                var globMatcher = BuildWildcardMatcher(p);
                if (ReferenceEquals(globMatcher, NeverMatch))
                    return new PureToolResult(call.Id, false, $"无效的通配符模式：'{p}'。");
                if (globMatcher is null) { matchAll = true; break; }
                filters.Add(new WildcardCandidateFilter(globMatcher, GlobPrefix.Literal(p)));
            }
            filter = matchAll ? CandidateFilter.All : new AnyCandidateFilter(filters.ToArray());
        }

        var scope = CreateLogicalSearchScope(logical, dirEntry?.RelativePath ?? string.Empty, includeIgnored);
        if (scope is null) return null;
        var notes = new TraversalNotes();
        var candidates = CollectLogicalCandidates(scope, filter, includeIgnored, notes, ct);
        if (candidates is null) return null;

        var matched = new List<string>();
        var skipped = 0;
        var truncated = false;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (skipped < offset) { skipped++; continue; }
            if (matched.Count == maxResults) { truncated = true; break; }
            matched.Add(candidate.Display);
        }
        matched.Sort(StringComparer.Ordinal);

        if (matched.Count == 0)
        {
            var miss = new StringBuilder(skipped > 0 && offset > 0
                ? $"offset {offset} 已超出总匹配文件数（共 {skipped} 个）。"
                : "未找到匹配文件。");
            AppendTraversalNotes(miss, notes);
            return new PureToolResult(call.Id, true, miss.ToString());
        }

        var output = new StringBuilder(string.Join("\n", matched));
        if (truncated)
        {
            var nextOffset = offset + matched.Count;
            output.Append(
                $"\n[已达到最大数量（{maxResults} 条{(offset > 0 ? $"，offset={offset}" : "")}），列表被截断（next offset: {nextOffset}）。" +
                $"继续翻页可传 offset: {nextOffset}，或收窄 pattern/path、提高 max_results]");
        }
        AppendTraversalNotes(output, notes);
        return new PureToolResult(call.Id, true, output.ToString());
    }

    // ---------------------------------------------------------------- grep_search

    private PureToolResult? TryLogicalGrepSearch(LogicalWorkspace logical, PureToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ParseGrepRequest(call, physical: false, out var request) is { } error) return error;
        var (relPath, targetDir, includeIgnored, matcher, page, filter) = request;
        if (!TryLogicalRelative(targetDir, out var relative)) return null;
        if (!SecurityReadable(targetDir))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");

        var targetEntry = relative.Length == 0 ? null : LogicalStat(logical, relative);
        if (targetEntry is not null && targetEntry.Kind is not (EntryKind.File or EntryKind.Directory)) return null;
        var singleFile = targetEntry is { Kind: EntryKind.File };
        if (relative.Length != 0 && targetEntry is null)
        {
            if (File.Exists(targetDir) || Directory.Exists(targetDir)) return null;
            return new PureToolResult(call.Id, false, $"路径不存在：'{relPath}'。");
        }

        // 单文件与目录检索都以工作区根为展示基准；单文件的检索根是它所在的目录。
        var rootRelative = singleFile
            ? Path.GetDirectoryName(targetEntry!.RelativePath) ?? string.Empty
            : targetEntry?.RelativePath ?? string.Empty;
        var scope = CreateLogicalSearchScope(logical, rootRelative, includeIgnored);
        if (scope is null) return null;
        var notes = new TraversalNotes();
        var candidates = new List<LogicalCandidate>();
        if (singleFile)
        {
            var display = LogicalDisplay(relative);
            if (filter.Accept(display)) candidates.Add(new(targetEntry!, display, scope.RelativeToRoot(targetEntry!.RelativePath)));
        }
        else
        {
            var collected = CollectLogicalCandidates(scope, filter, includeIgnored, notes, ct);
            if (collected is null) return null;
            candidates = collected;
        }

        try
        {
            RunLogicalGrep(logical, candidates, page, matcher, ct);
        }
        catch (DecoderFallbackException)
        {
            // 非 UTF-8 文件：物理实现会尝试兼容代码页并给出跳过说明，这里不猜。
            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return new PureToolResult(call.Id, false,
                "正则匹配超时（灾难性回溯），搜索已中止。请简化正则表达式后重试。");
        }

        return FormatGrepPage(call, page, notes);
    }

    /// <summary>
    /// 候选预取的初始窗口与增长倍数：一次 <see cref="LogicalWorkspace.VisitFiles"/> 的索引校验覆盖整窗候选，
    /// 窗口按候选原序递进并几何放大，索引校验次数降到 O(log N) 而不是逐文件 O(N)。
    /// </summary>
    private const int LogicalGrepWindow = 16;
    private const int LogicalGrepWindowLimit = 4096;
    /// <summary>乱序到达的预取结果暂存字符上限：超过后本轮只预取正好轮到的候选，其余留给下一轮。</summary>
    private const long LogicalGrepPendingChars = 4L * 1024 * 1024;

    /// <summary>暂存的候选扫描结果与当时下发的扫描预算；结果为 null 表示需要按轮到时的预算重扫。</summary>
    private readonly record struct LogicalGrepPending(GrepScanOptions Options, GrepFileResult? Result);

    /// <summary>VisitFiles 回调里的提前收手信号：跳过剩余快照项，由本文件的调用点吞掉。</summary>
    private sealed class LogicalVisitStop : Exception { }

    /// <summary>
    /// 与 <see cref="GrepPipeline.Run"/> 相同的消费顺序（游标串行定位 + 按遍历序归并），
    /// 但文件读取走 <see cref="LogicalWorkspace.VisitFiles"/> 的批量流：一次索引校验流式打开一整窗候选，
    /// 不再逐文件 OpenRead 重验索引。快照按路径序回调，消费仍严格按候选原序；只有需要重扫/回放的少数候选
    /// 才单独再开一次校验。
    /// </summary>
    private static void RunLogicalGrep(LogicalWorkspace logical, IReadOnlyList<LogicalCandidate> candidates,
        GrepSearchPage page, GrepMatcher matcher, CancellationToken ct)
    {
        if (candidates.Count == 0) return;
        var indexByPath = new Dictionary<string, int>(candidates.Count, PathComparer);
        for (var i = 0; i < candidates.Count; i++) indexByPath[candidates[i].Entry.RelativePath] = i;

        // 游标定位只比较展示路径，不开文件；聚合游标跳过游标文件本身。
        var next = 0;
        var cursorIndex = -1;
        var cursorStartAfter = 0;
        if (page.CursorNotReached)
        {
            var located = false;
            while (next < candidates.Count)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = candidates[next++];
                if (!page.LocateCursor(candidate.Display, out var startAfter)) continue;
                located = true;
                if (startAfter >= 0) { cursorIndex = next - 1; cursorStartAfter = startAfter; next--; }
                break;
            }
            if (!located) return; // 游标文件不在本次遍历范围内：CursorNotReached 保持，由调用方报错
        }

        var pending = new Dictionary<int, LogicalGrepPending>();
        long pendingChars = 0;
        var window = LogicalGrepWindow;
        while (next < candidates.Count && !page.Done)
        {
            ct.ThrowIfCancellationRequested();
            // 1) 先按候选原序消费上一轮乱序暂存的结果；流已关闭，预算过期就重扫，需要回放再单独开一次校验。
            while (!page.Done && pending.Remove(next, out var cached))
            {
                if (cached.Result is not null) pendingChars -= LogicalGrepResultChars(cached.Result);
                var candidateIndex = next++;
                var candidate = candidates[candidateIndex];
                if (cached.Result is not { } result || !LogicalGrepReusable(cached.Options, page, matcher))
                {
                    var startAfter = candidateIndex == cursorIndex ? cursorStartAfter : 0;
                    if (!ScanLogicalGrepOne(logical, candidate, startAfter, page, matcher, ct)) return;
                    continue;
                }
                if (!ConsumeBufferedLogicalGrep(logical, candidate, result, page, matcher, ct)) return;
            }
            if (page.Done || next >= candidates.Count) return;

            // 2) 一次 VisitFiles 校验预取一窗候选：回调里只消费正好轮到的候选，其余按候选序号暂存。
            var windowEnd = (int)Math.Min(candidates.Count, (long)next + window);
            var stop = false;
            var paused = false;
            try
            {
                logical.VisitFiles((entry, stream) =>
                {
                    if (!indexByPath.TryGetValue(entry.RelativePath, out var idx)) return;
                    var startAfter = idx == cursorIndex ? cursorStartAfter : 0;
                    var options = page.ScanOptions();
                    GrepFileResult result;
                    try
                    {
                        result = GrepFileScanner.ScanStream(stream, matcher, options, startAfter, () => page.Done, ct);
                    }
                    catch (Exception ex) when (idx != next &&
                        (ex is DecoderFallbackException or RegexMatchTimeoutException))
                    {
                        // 预取的乱序候选触发了需要回落物理实现/报超时的条件：留到按原序轮到它时再判定，
                        // 避免页面在原序更早处已写满却因贪心预取而改变结果。
                        pending[idx] = new(options, null);
                        return;
                    }
                    if (idx != next)
                    {
                        pending[idx] = new(options, result);
                        pendingChars += LogicalGrepResultChars(result);
                        return;
                    }
                    next++;
                    if (ConsumeLogicalGrep(stream, candidates[idx], result, page, matcher, ct)) return;
                    stop = true;
                    throw new LogicalVisitStop();
                }, entry =>
                {
                    if (!indexByPath.TryGetValue(entry.RelativePath, out var idx)) return false;
                    if (idx < next || idx >= windowEnd) return false;
                    if (pending.ContainsKey(idx)) return false;
                    if (idx == next || pendingChars < LogicalGrepPendingChars) return true;
                    // 暂存预算已满：中止本轮，丢弃暂存并缩小窗口重来，避免乱序暂存继续膨胀或空转。
                    paused = true;
                    throw new LogicalVisitStop();
                }, ct);
            }
            catch (LogicalVisitStop) { }
            if (stop) return;
            if (paused)
            {
                pending.Clear();
                pendingChars = 0;
                window = Math.Max(1, window / 4);
                continue;
            }
            if (next < windowEnd && !pending.ContainsKey(next))
                throw new InvalidDataException("逻辑检索候选缺少对应的快照文件。");
            // Grow the window only after a successful pass through this range.
            if (pending.Count == 0) window = (int)Math.Min(LogicalGrepWindowLimit, (long)window * 4);
            else if (window < LogicalGrepWindowLimit) window = (int)Math.Min(LogicalGrepWindowLimit, (long)window * 2);
        }
    }

    /// <summary>暂存结果的扫描预算是否仍与当前页状态等价：相同预算直接复用；聚合计数与上下文为 0 的
    /// 逐行内容块对预算只表现为前缀截断，更宽预算扫出的结果消费结果一致。</summary>
    private static bool LogicalGrepReusable(GrepScanOptions used, GrepSearchPage page, GrepMatcher matcher)
    {
        if (used == page.ScanOptions()) return true;
        if (used.Mode != GrepOutputMode.Content) return true;
        return !matcher.Multiline && used.Context == 0;
    }

    private static long LogicalGrepResultChars(GrepFileResult result)
    {
        if (result.Blocks is not { Count: > 0 } blocks) return 0;
        long chars = 0;
        foreach (var block in blocks) chars += block.Chars;
        return chars;
    }

    /// <summary>在仍有效的流上消费一个候选并完成它的尾页回放；返回 false 表示本页到此为止。</summary>
    private static bool ConsumeLogicalGrep(Stream stream, LogicalCandidate candidate, GrepFileResult result,
        GrepSearchPage page, GrepMatcher matcher, CancellationToken ct)
    {
        if (result.CursorInvalid) { page.MarkCursorInvalid(); return false; }
        if (!page.Accept(candidate.Display, result)) return false;
        while (result.More && !page.Done)
        {
            var next = GrepFileScanner.ScanStream(stream, matcher, page.ScanOptions(), result.ResumeAfter, () => page.Done, ct);
            if (next.CursorInvalid) { page.MarkCursorInvalid(); return false; }
            if (!page.Accept(candidate.Display, next)) return false;
            if (next.More && next.ResumeAfter <= result.ResumeAfter) return !page.Done; // 防御：游标不前进就收手
            result = next;
        }
        return !page.Done;
    }

    /// <summary>消费一个流已关闭的暂存结果：按候选原序入页，余下的命中走单独一次校验回放。</summary>
    private static bool ConsumeBufferedLogicalGrep(LogicalWorkspace logical, LogicalCandidate candidate,
        GrepFileResult result, GrepSearchPage page, GrepMatcher matcher, CancellationToken ct)
    {
        if (result.CursorInvalid) { page.MarkCursorInvalid(); return false; }
        if (!page.Accept(candidate.Display, result)) return false;
        if (result.More && !page.Done &&
            !ReplayLogicalGrep(logical, candidate, result.ResumeAfter, page, matcher, ct)) return false;
        return !page.Done;
    }

    /// <summary>尾页回放：流已关闭的候选从续页行之后继续扫描，单独走一次 VisitFiles 校验。</summary>
    private static bool ReplayLogicalGrep(LogicalWorkspace logical, LogicalCandidate candidate, int startAfter,
        GrepSearchPage page, GrepMatcher matcher, CancellationToken ct)
    {
        if (page.Done) return false;
        var outcome = true;
        try
        {
            logical.VisitFiles((entry, stream) =>
            {
                var after = startAfter;
                while (!page.Done)
                {
                    var next = GrepFileScanner.ScanStream(stream, matcher, page.ScanOptions(), after, () => page.Done, ct);
                    if (next.CursorInvalid) { page.MarkCursorInvalid(); outcome = false; break; }
                    if (!page.Accept(candidate.Display, next)) { outcome = false; break; }
                    if (!next.More) break;
                    if (next.ResumeAfter <= after) { outcome = !page.Done; break; } // 防御：游标不前进就收手
                    after = next.ResumeAfter;
                }
                throw new LogicalVisitStop();
            }, entry => string.Equals(entry.RelativePath, candidate.Entry.RelativePath, PathComparison), ct);
        }
        catch (LogicalVisitStop) { }
        return outcome && !page.Done;
    }

    /// <summary>单候选按当前预算重扫并消费（暂存结果的扫描预算已被页状态推进）：一次 VisitFiles 校验内完成。</summary>
    private static bool ScanLogicalGrepOne(LogicalWorkspace logical, LogicalCandidate candidate, int startAfter,
        GrepSearchPage page, GrepMatcher matcher, CancellationToken ct)
    {
        var visited = false;
        var outcome = true;
        try
        {
            logical.VisitFiles((entry, stream) =>
            {
                visited = true;
                var result = GrepFileScanner.ScanStream(stream, matcher, page.ScanOptions(), startAfter, () => page.Done, ct);
                outcome = ConsumeLogicalGrep(stream, candidate, result, page, matcher, ct);
                throw new LogicalVisitStop();
            }, entry => string.Equals(entry.RelativePath, candidate.Entry.RelativePath, PathComparison), ct);
        }
        catch (LogicalVisitStop) { }
        return visited && outcome;
    }

    // ---------------------------------------------------------------- write_file

    private async ValueTask<PureToolResult?> TryLogicalWriteFileAsync(LogicalWorkspace logical, PureToolCall call, CancellationToken ct)
    {
        var specs = new List<WriteSpec>();
        if (ParseWriteRequests(call, specs) is { } error) return error;
        using var pathLease = await AcquirePathsAsync(specs.Select(s => s.Target), ct).ConfigureAwait(false);

        // 同一路径出现多次时，物理实现按顺序写、后一次的检查看得到前一次的结果；这里不模拟。
        if (specs.Select(s => s.WriteTarget).Distinct(PathComparer).Count() != specs.Count) return null;

        var manifest = logical.Manifest();
        var targets = new List<(WriteSpec Spec, string Relative, TreeEntry? Entry)>(specs.Count);
        foreach (var spec in specs)
        {
            if (CheckTargetWritableKind(spec.WriteTarget, spec.RelPath, "写入") is { } kindError)
                return new PureToolResult(call.Id, false, kindError);
            if (SecurityEvaluator?.FileAction(spec.Target, "write") == Security.SecurityAction.Deny ||
                (!string.Equals(spec.WriteTarget, spec.Target, PathComparison) &&
                 SecurityEvaluator?.FileAction(spec.WriteTarget, "write") == Security.SecurityAction.Deny))
                return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止写入 '{spec.RelPath}'。");
            // 磁盘上存在链接、目录或文件时以物理状态为准；逻辑树只接管磁盘上不存在对应目录的情形。
            if (!string.Equals(spec.WriteTarget, spec.Target, PathComparison)) return null;
            if (!TryLogicalRelative(spec.Target, out var relative) || relative.Length == 0) return null;
            if (File.Exists(spec.Target) || Directory.Exists(spec.Target)) return null;
            var entry = LogicalEntry(manifest, relative);
            if (entry is not null)
            {
                // 目录、链接、仅快照项（不跟踪）与不同大小写的名字都交给物理实现。
                if (entry.Kind != EntryKind.File || entry.SnapshotOnly) return null;
                if (!string.Equals(entry.RelativePath, relative, StringComparison.Ordinal)) return null;
                if (entry.Length > WriteFileFullInspectBytes) return null;
            }
            targets.Add((spec, relative, entry));
        }

        // 父目录按写盘语义逐级创建；遇到不是目录的祖先（物理 Directory.CreateDirectory 会抛错）不猜。
        var createDirs = new List<string>();
        var knownDirs = new HashSet<string>(PathComparer);
        foreach (var (_, relative, _) in targets)
        {
            var parts = relative.Split(Path.DirectorySeparatorChar);
            var prefix = string.Empty;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                prefix = i == 0 ? parts[0] : prefix + Path.DirectorySeparatorChar + parts[i];
                if (!knownDirs.Add(prefix)) continue;
                var dirEntry = LogicalEntry(manifest, prefix);
                if (dirEntry is null) { createDirs.Add(prefix); continue; }
                if (dirEntry.Kind != EntryKind.Directory || dirEntry.SnapshotOnly) return null;
                if (!string.Equals(dirEntry.RelativePath, prefix, StringComparison.Ordinal)) return null;
            }
        }

        var reports = new List<string>(specs.Count);
        var writes = new List<(string Relative, bool Append, long Offset, byte[] Bytes)>(specs.Count);
        var perFileDiffBudget = Math.Max(4 * 1024, MaxWriteDiffPreviewChars / Math.Max(1, specs.Count));
        foreach (var (spec, relative, entry) in targets)
        {
            ct.ThrowIfCancellationRequested();
            var inspect = InspectLogicalForWrite(logical, relative, entry);
            var appliedEol = inspect.Existed ? inspect.LineEnding : null;
            var preparedContent = ApplyLineEndingConvention(spec.Content, appliedEol);

            if (spec.Append)
            {
                var includePreamble = !inspect.Existed || inspect.LengthBytes == 0;
                if (!includePreamble && preparedContent.StartsWith('\uFEFF'))
                    preparedContent = preparedContent[1..];

                var (bytes, actualEncoding, upgradedToUtf8) =
                    TextFileEncoding.EncodeWithPreamble(preparedContent, inspect.Encoding, includePreamble);
                if (!includePreamble && upgradedToUtf8 && inspect.FullText is not null)
                {
                    // 原窄编码无法容纳新增字符时整文件转为无 BOM UTF-8，与物理实现一致。
                    var combined = inspect.FullText + preparedContent;
                    var (wholeBytes, _, _) = TextFileEncoding.EncodeWithPreamble(combined, Utf8NoBom, includePreamble: true);
                    writes.Add((relative, false, 0, wholeBytes));
                    var addedLines = CountTextLines(preparedContent);
                    var conv = FormatConventionsNote(inspect, Utf8NoBom, upgradedToUtf8: true,
                        preparedContent.Contains('\n') ? appliedEol : null);
                    reports.Add($"已成功追加文件 '{spec.RelPath}'（原 {inspect.PreviousLines} 行，+{addedLines} 行，整文件共 {wholeBytes.Length} 字节{conv}）。");
                    continue;
                }

                writes.Add(inspect.Existed && inspect.LengthBytes > 0
                    ? (relative, true, inspect.LengthBytes, bytes)
                    : (relative, false, 0, bytes));
                var deltaLines = CountTextLines(preparedContent);
                var eolNote = preparedContent.Contains('\n') ? appliedEol : null;
                var convAppend = FormatConventionsNote(inspect, actualEncoding, upgradedToUtf8: false, eolNote);
                var action = !inspect.Existed || inspect.LengthBytes == 0 ? "新建/写入" : "追加";
                reports.Add($"已成功{action}文件 '{spec.RelPath}'（{(inspect.Existed ? $"原 {inspect.PreviousLines?.ToString() ?? "未知"} 行，" : "")}+{deltaLines} 行，本次写入 {bytes.Length} 字节{convAppend}）。");
                continue;
            }

            var (contentBytes, contentEncoding, contentUpgraded) =
                TextFileEncoding.EncodeWithPreamble(preparedContent, inspect.Encoding, includePreamble: true);
            writes.Add((relative, false, 0, contentBytes));
            var newLines = CountTextLines(preparedContent);
            var eolForNote = preparedContent.Contains('\n') ? appliedEol : null;
            var convNote = FormatConventionsNote(inspect, contentEncoding, contentUpgraded, eolForNote);
            var summary = !inspect.Existed
                ? $"已成功写入文件 '{spec.RelPath}'（新建，{newLines} 行，{contentBytes.Length} 字节）。"
                : inspect.PreviousLines is { } oldLines
                    ? $"已成功写入文件 '{spec.RelPath}'（覆盖，原 {oldLines} 行 → {newLines} 行，{contentBytes.Length} 字节{convNote}）。"
                    : $"已成功写入文件 '{spec.RelPath}'（覆盖，{newLines} 行，{contentBytes.Length} 字节{convNote}）。";
            if (!inspect.Existed)
            {
                reports.Add(summary);
            }
            else if (inspect.BinaryOrLargeSkippedDiff || inspect.FullText is null)
            {
                reports.Add(summary + (inspect.LengthBytes > WriteFileFullInspectBytes ? "\n（原文件超过 16 MiB，已跳过覆盖 diff 预览）" : ""));
            }
            else
            {
                var diffPreview = BuildTextDiffPreview(inspect.FullText, preparedContent, perFileDiffBudget, ct);
                reports.Add(string.IsNullOrEmpty(diffPreview) ? summary : $"{summary}\n{diffPreview}");
            }
        }

        // Once the transaction starts, never replay it as ordinary filesystem writes. In particular,
        // failed verification or an I/O error is not an invitation to retry an append.
        using var batch = logical.BeginChanges();
        foreach (var directory in createDirs) batch.CreateDirectory(directory);
        foreach (var (relative, append, offset, bytes) in writes)
        {
            if (append) batch.ReplaceRange(relative, offset, 0, bytes);
            else batch.Write(relative, bytes);
        }
        var published = batch.CommitIfUnchanged(ct);
        if (!published.Published)
            return new PureToolResult(call.Id, false,
                $"工作区在写入期间被其他操作推进，未写入 {specs.Count} 个目标，请重试。");

        return specs.Count == 1
            ? new PureToolResult(call.Id, true, reports[0])
            : new PureToolResult(call.Id, true, $"已成功写入 {specs.Count} 个文件：\n" + string.Join("\n\n", reports));
    }

    /// <summary>与 InspectExistingForWriteAsync 相同口径的写前检查（文件已由调用方限制在 16 MiB 内）。</summary>
    private ExistingFileInspect InspectLogicalForWrite(LogicalWorkspace logical, string relative, TreeEntry? entry)
    {
        if (entry is null)
            return new(false, 0, Utf8NoBom, null, null, null, false);
        if (entry.Length == 0)
            return new(true, 0, Utf8NoBom, null, string.Empty, 0, false);

        var bytes = ReadLogicalBytes(logical, entry.RelativePath, entry.Length);
        if (TextFileEncoding.TryDecode(bytes) is { } decoded)
        {
            return new(true, bytes.Length, decoded.Encoding, DetectMajorityLineEnding(decoded.Text),
                decoded.Text, CountTextLines(decoded.Text), false);
        }
        return new(true, bytes.Length, TextFileEncoding.DetectBomEncoding(bytes) ?? Utf8NoBom, null, null, null, true);
    }

    // ---------------------------------------------------------------- edit_file

    private async ValueTask<PureToolResult?> TryLogicalEditFileAsync(LogicalWorkspace logical, PureToolCall call, CancellationToken ct)
    {
        var callId = call.Id;
        var requests = new List<FileEditRequest>();
        if (ParseEditRequests(call, requests) is { } error) return error;
        using var pathLease = await AcquirePathsAsync(requests.Select(r => r.Target), ct).ConfigureAwait(false);
        var manifest = logical.Manifest();

        // 先全量预检与读取，确保任一文件失败时不写任何文件。
        var buffers = new Dictionary<string, StagedEditableBuffer>(PathComparer);
        var relativeByTarget = new Dictionary<string, string>(PathComparer);
        foreach (var req in requests)
        {
            if (CheckTargetWritableKind(req.WriteTarget, req.RelPath, "编辑") is { } kindErr)
                return new PureToolResult(callId, false, $"{req.Prefix}{kindErr}");
            // 磁盘上的链接已改写目标：以物理状态为准。
            if (!string.Equals(req.WriteTarget, req.Target, PathComparison)) return null;
            if (!TryLogicalRelative(req.Target, out var relative) || relative.Length == 0) return null;
            var entry = LogicalEntry(manifest, relative);
            if (entry is null)
            {
                if (File.Exists(req.WriteTarget)) return null;
                return new PureToolResult(callId, false, $"{req.Prefix}文件不存在：'{req.RelPath}'。");
            }
            // 目录、链接、仅快照项、超大文件与不同大小写的名字都交给物理实现。
            if (entry.Kind != EntryKind.File || entry.SnapshotOnly || entry.Length > LogicalEditMaxBytes) return null;
            if (!string.Equals(entry.RelativePath, relative, StringComparison.Ordinal)) return null;
            if (SecurityEvaluator?.FileAction(req.Target, "write") == Security.SecurityAction.Deny ||
                (!string.Equals(req.WriteTarget, req.Target, PathComparison) &&
                 SecurityEvaluator?.FileAction(req.WriteTarget, "write") == Security.SecurityAction.Deny))
                return new PureToolResult(callId, false, $"{req.Prefix}访问被拒绝：安全策略禁止编辑 '{req.RelPath}'。");

            if (!buffers.ContainsKey(req.WriteTarget))
            {
                var bytes = ReadLogicalBytes(logical, entry.RelativePath, entry.Length);
                var decoded = TextFileEncoding.TryDecode(bytes);
                if (decoded is null)
                {
                    var reason = !TextFileEncoding.HasWideBom(bytes) && bytes.AsSpan().Contains((byte)0)
                        ? $"'{req.RelPath}' 包含 NUL 字节，疑似二进制文件，已拒绝编辑。"
                        : $"'{req.RelPath}' 无法作为 UTF-8/UTF-16/UTF-32 或兼容文本编码（如 GB18030/GBK/Windows-1252）无损解码，已拒绝编辑。";
                    return new PureToolResult(callId, false, $"{req.Prefix}{reason}");
                }
                buffers[req.WriteTarget] = new StagedEditableBuffer(req.RelPath, req.Target, req.WriteTarget,
                    decoded.Value.Text, decoded.Value.Encoding);
                relativeByTarget[req.WriteTarget] = entry.RelativePath;
            }
        }

        return await ApplyEditsAsync(callId, requests, buffers, ct, Commit).ConfigureAwait(false);

        PureToolResult? Commit(List<string> encodingNotes)
        {
            if (!buffers.Values.Any(b => b.Dirty)) return null;
            using var batch = logical.BeginChanges();
            foreach (var buf in buffers.Values)
            {
                var relative = relativeByTarget[buf.WriteTarget];
                if (!buf.Dirty) { batch.RequireUnchanged(relative); continue; }
                var (bytes, _, upgraded) = TextFileEncoding.EncodeWithPreamble(buf.RawContent, buf.OriginalEncoding, includePreamble: true);
                if (upgraded)
                    encodingNotes.Add($"{buf.RelPath}: 原 {DescribeEncodingName(buf.OriginalEncoding)} 无法无损容纳新增字符，已转为无 BOM UTF-8");
                batch.Write(relative, bytes);
            }
            return batch.CommitIfUnchanged(ct).Published ? null :
                new PureToolResult(callId, false, "工作区在编辑期间被其他操作推进，未应用任何变更，请重试。");
        }
    }
}
#endif
