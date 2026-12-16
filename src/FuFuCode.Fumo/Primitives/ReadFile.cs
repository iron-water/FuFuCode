using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive ReadFile = new(new(new("read_file",
            "读取文件或目录。文本支持 path:A-B / -N 行选区或 start_line/end_line、offset/limit 分页（带行号）；自动兼容 UTF-8/UTF-16/GBK，支持图片、PDF pages 与目录树。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "文件或目录路径（支持 file_path 别名；可附 :A-B、:N、:A+C、:-N 行选区）" },
                    "start_line": { "type": "integer", "description": "起始行（1 起，含）" },
                    "end_line": { "type": "integer", "description": "结束行（1 起，含）" },
                    "offset": { "type": "integer", "description": "起始行（1 起，等效 start_line）" },
                    "limit": { "type": "integer", "description": "分页行数，默认 2000，上限 5000" },
                    "pages": { "type": "string", "description": "仅 PDF：页码（如 \"1-5\"、\"2,7-9\"）" }
                },
                "required": ["path"]
            }
            """), ToolEffect.Read, PathArgument: "path", LineSelector: true),
        static (d, c, t) => d.ExecuteReadFileAsync(c, t));

    private async Task<PureToolResult> ExecuteReadFileAsync(PureToolCall call, CancellationToken ct)
    {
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
            (File.Exists(literalTarget) || Directory.Exists(literalTarget)))
        {
            relPath = rawPath;
            selector = null;
        }

        if (!ToolJsonArgs.TryGetOptionalString(root, "pages", out var pages, out var pagesErr))
            return new PureToolResult(call.Id, false, pagesErr!);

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
        // 兼容 path:A-B 与 offset/limit 并传（部分模型会同时填默认 offset=1 或重复选区）。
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

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var wasTransformed, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (!SecurityReadable(target))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");

        if (Directory.Exists(target))
            return paged
                ? new PureToolResult(call.Id, false, $"'{relPath}' 是目录；目录不支持行选区与分页。")
                : ReadDirectory(call, target, ct);
        if (PlatformFs.TryGetNonRegularFileKind(target, out var specialKind))
            return new PureToolResult(call.Id, false, $"拒绝读取特殊文件 '{relPath}'（{specialKind}），避免阻塞或设备副作用。");
        if (!File.Exists(target))
        {
            var resolvedNote = wasTransformed ? $"（解析为 '{target}'）" : string.Empty;
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'{resolvedNote}。");
        }

        var head = await ReadHeadAsync(target, ct).ConfigureAwait(false);
        var kind = ClassifyRead(target, head);
        var hasBom = TextFileEncoding.DetectBomEncoding(head) is not null;
        var isPdf = kind == ReadKind.Document && Path.GetExtension(target).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        var ignoredPagesNote = pages is not null && !isPdf
            ? "\n[注：当前文件不是 PDF，已忽略 pages 参数]"
            : null;
        var effectivePdfPages = isPdf ? pages : null;
        switch (kind)
        {
            case ReadKind.Image when paged:
                return new PureToolResult(call.Id, false, $"'{relPath}' 是图片，不支持行选区与分页。");
            case ReadKind.Image:
                return AppendOptionalReadNote(await ReadImageAsync(call, target, relPath, ct).ConfigureAwait(false), ignoredPagesNote);
            // 文档抽取的是整体内容；带行选区时按原始文本读（如 .ipynb 的 JSON 源码）。
            case ReadKind.Document when !paged:
                return AppendOptionalReadNote(await ReadDocumentAsync(call, target, relPath, effectivePdfPages, ct).ConfigureAwait(false), ignoredPagesNote);
            case ReadKind.Binary:
                return paged
                    ? new PureToolResult(call.Id, false, $"'{relPath}' 是二进制文件，不支持行选区与分页。")
                    : AppendOptionalReadNote(await ReadBinaryAsync(call, target, relPath, ct).ConfigureAwait(false), ignoredPagesNote);
        }

        if (selector is not null)
            return AppendOptionalReadNote(await ExecuteReadSelectionAsync(call, target, relPath, selector, hasBom, ct).ConfigureAwait(false), ignoredPagesNote);

        // 兼容未提供 offset/limit/start_line/end_line 时的整文件读取：小文件原样返回，大文件流式按行截断。
        if (!hasLineParams)
        {
            var fileInfo = new FileInfo(target);
            PureToolResult? wholeResult = null;
            if (!hasBom)
            {
                try
                {
                    if (fileInfo.Length <= FullReadCharLimit)
                    {
                        using var strictReader = OpenStrictText(target);
                        var whole = await strictReader.ReadToEndAsync(ct).ConfigureAwait(false);
                        wholeResult = new PureToolResult(call.Id, true, whole.Length == 0 ? "（文件为空）" : whole);
                    }
                    else
                    {
                        wholeResult = await ReadWholeBoundedFromStreamAsync(
                            call, target, OpenStrictText(target), encodingNote: null, ct).ConfigureAwait(false);
                    }
                }
                catch (DecoderFallbackException)
                {
                }
            }

            if (wholeResult is null)
            {
                var opened = await TryOpenDecodedTextAsync(call.Id, target, relPath, ct).ConfigureAwait(false);
                if (opened.Error is { } decErr) return decErr;
                using var fallbackReader = opened.Reader!;
                if (fileInfo.Length <= FullReadCharLimit)
                {
                    var whole = await fallbackReader.ReadToEndAsync(ct).ConfigureAwait(false);
                    var text = whole.Length == 0
                        ? "（文件为空）"
                        : AppendEncodingNote(whole, opened.EncodingNote);
                    wholeResult = new PureToolResult(call.Id, true, text);
                }
                else
                {
                    wholeResult = await ReadWholeBoundedFromStreamAsync(call, target, fallbackReader, opened.EncodingNote, ct).ConfigureAwait(false);
                }
            }

            return AppendOptionalReadNote(wholeResult, ignoredPagesNote);
        }

        var offset = startLine ?? explicitOffset ?? 1;
        var limit = endLine.HasValue
            ? Math.Clamp(endLine.Value - offset + 1, 1, 5000)
            : Math.Clamp(explicitLimit ?? 2000, 1, 5000);

        PureToolResult? pagedResult = null;
        if (!hasBom)
        {
            try
            {
                using var reader = OpenStrictText(target);
                pagedResult = await ReadPagedFromReaderAsync(call, reader, offset, limit, encodingNote: null, ct).ConfigureAwait(false);
            }
            catch (DecoderFallbackException)
            {
            }
        }

        if (pagedResult is null)
        {
            var opened = await TryOpenDecodedTextAsync(call.Id, target, relPath, ct).ConfigureAwait(false);
            if (opened.Error is { } decErr) return decErr;
            using var fallbackReader = opened.Reader!;
            pagedResult = await ReadPagedFromReaderAsync(call, fallbackReader, offset, limit, opened.EncodingNote, ct).ConfigureAwait(false);
        }

        return AppendOptionalReadNote(pagedResult, ignoredPagesNote);
    }

    private static bool TryUseSelectorOverOffset(string selector, int? offset) =>
        offset is null or <= 1 && !string.IsNullOrEmpty(selector);

    private static PureToolResult AppendOptionalReadNote(PureToolResult result, string? note) =>
        result.Success && !string.IsNullOrEmpty(note)
            ? result with { Content = result.Content + note }
            : result;

    private static string AppendEncodingNote(string content, string? encodingNote) =>
        string.IsNullOrEmpty(encodingNote) ? content : content.TrimEnd('\n') + "\n" + encodingNote;

    private async Task<PureToolResult> ReadWholeBoundedFromStreamAsync(
        PureToolCall call, string target, StreamReader reader, string? encodingNote, CancellationToken ct)
    {
        using (reader)
        {
            var full = new StringBuilder();
            var readLines = 0;
            var truncated = false;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (full.Length + line.Length > FullReadCharLimit)
                {
                    if (readLines == 0)
                        return new PureToolResult(call.Id, false,
                            $"第 1 行长度超过整读上限（{line.Length} 字符）。" +
                            "请使用 start_line/end_line 或 offset/limit 分页读取，或用 run_command 处理该行。");
                    truncated = true;
                    break;
                }
                full.Append(line).Append('\n');
                readLines++;
            }

            if (readLines == 0 && !truncated)
                return new PureToolResult(call.Id, true, "（文件为空）");

            if (!truncated)
                return new PureToolResult(call.Id, true, AppendEncodingNote(full.ToString(), encodingNote));

            full.Append($"\n[文件较长，已按行截断到前 {readLines} 行。使用 offset: {readLines + 1} 继续读取]");
            return new PureToolResult(call.Id, true, AppendEncodingNote(full.ToString(), encodingNote));
        }
    }

    private static async Task<PureToolResult> ReadPagedFromReaderAsync(
        PureToolCall call, StreamReader reader, int offset, int limit, string? encodingNote, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var lineNo = 0;
        var emitted = 0;
        var hasMore = false;
        var budgetHit = false;
        var tail = new Queue<(int Number, string Text)>();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lineNo++;
            if (lineNo < offset)
            {
                if (tail.Count == TailLines) tail.Dequeue();
                tail.Enqueue((lineNo, CapLine(line)));
                continue;
            }
            if (emitted >= limit)
            {
                hasMore = true;
                break;
            }
            var row = CapLine(line);
            if (emitted > 0 && sb.Length + row.Length + 8 > FullReadCharLimit)
            {
                hasMore = budgetHit = true;
                break;
            }
            emitted++;
            sb.Append(lineNo).Append('\t').Append(row).Append('\n');
        }

        if (lineNo == 0)
            return new PureToolResult(call.Id, true, "（文件为空）");
        if (emitted == 0)
        {
            var rows = tail.ToArray();
            var first = rows.Length;
            var chars = 0;
            while (first > 0 && (chars + rows[first - 1].Text.Length + 8 <= FullReadCharLimit || first == rows.Length))
                chars += rows[--first].Text.Length + 8;
            var tailSb = new StringBuilder();
            for (var i = first; i < rows.Length; i++)
                tailSb.Append(rows[i].Number).Append('\t').Append(rows[i].Text).Append('\n');
            var tailOut = $"[offset {offset} 超出文件总行数（共 {lineNo} 行），已自动返回最后 {rows.Length - first} 行：]\n" +
                          tailSb.ToString().TrimEnd('\n');
            return new PureToolResult(call.Id, true, AppendEncodingNote(tailOut, encodingNote));
        }

        var lastRead = offset + emitted - 1;
        if (hasMore)
            sb.Append(budgetHit
                ? $"\n[本页已达输出上限，读取至第 {lastRead} 行。使用 offset: {lastRead + 1} 继续查看]"
                : $"\n[已读取至第 {lastRead} 行。使用 offset: {lastRead + 1} 继续查看]");

        return new PureToolResult(call.Id, true, AppendEncodingNote(sb.ToString().TrimEnd('\n'), encodingNote));
    }

    private static async Task<(StreamReader? Reader, string? EncodingNote, PureToolResult? Error)> TryOpenDecodedTextAsync(
        string callId, string target, string relPath, CancellationToken ct)
    {
        var info = new FileInfo(target);
        if (info.Length <= 16 * 1024 * 1024)
        {
            var (bytes, tooLarge) = await ReadFileBytesBoundedAsync(target, 16 * 1024 * 1024, ct).ConfigureAwait(false);
            if (!tooLarge && bytes is not null && TextFileEncoding.TryDecode(bytes) is { } decoded)
            {
                var label = TextFileEncoding.DescribeEncodingName(decoded.Encoding);
                var note = decoded.Encoding.CodePage == 65001 && decoded.Encoding.Preamble.Length == 0
                    ? null
                    : $"[编码：{label}]";
                var ms = new MemoryStream(Encoding.UTF8.GetBytes(decoded.Text));
                return (new StreamReader(ms, TextFileEncoding.Utf8NoBomStrict, detectEncodingFromByteOrderMarks: false), note, null);
            }
        }
        else
        {
            var detected = await TextFileEncoding.DetectStreamingEncodingAsync(target, 256 * 1024, ct).ConfigureAwait(false);
            if (detected is not null)
            {
                var label = TextFileEncoding.DescribeEncodingName(detected);
                var note = detected.CodePage == 65001 && detected.Preamble.Length == 0 ? null : $"[编码：{label}]";
                var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
                if (detected.Preamble.Length > 0)
                    stream.Seek(detected.Preamble.Length, SeekOrigin.Begin);
                return (new StreamReader(stream, detected, detectEncodingFromByteOrderMarks: false), note, null);
            }
        }

        return (null, null, UnsupportedEncoding(callId, relPath));
    }

    // 越界 offset 时回退返回的末尾行数。
    private const int TailLines = 200;

    private static string CapLine(string line) => line.Length > MaxPagedLineChars
        ? line[..MaxPagedLineChars] + $" …[本行共 {line.Length} 字符，已截断]"
        : line;

    /// <summary>
    /// 严格 UTF-8（非法字节抛 <see cref="DecoderFallbackException"/>）+ BOM 识别；共享读写/删除，
    /// 正被其它进程写入的日志也能读。
    /// </summary>
    private static StreamReader OpenStrictText(string path) => new(
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024),
        new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);

    private static PureToolResult UnsupportedEncoding(string callId, string relPath) => new(callId, false,
        $"'{relPath}' 无法作为 UTF-8/UTF-16/UTF-32 或兼容文本编码（如 GB18030/GBK/Windows-1252）解码，请改用 run_command 处理。");

    // 分页读取时单行最多返回的字符数；超出部分标注截断，保证行号游标仍能前进。
    private const int MaxPagedLineChars = 8 * 1024;

    // 单次整文件读取的字符上限：按行边界截断，避免把超长文件整篇塞进上下文后
    // 再被循环层从中间切断。必须明显小于 NativeAgentLoop 的 64KiB 工具结果预算，
    // 否则工具层刚排好的行边界又会被循环层二次截断，续读提示也会被切掉。
    private const int FullReadCharLimit = 48 * 1024;

    internal static (string Path, string? Selector) SplitReadSelector(string raw) =>
        KernelPathResolver.SplitReadSelector(raw);

    private readonly record struct ReadSelectionSpec(bool IsTail, int StartOrTail, int End);

    private async Task<PureToolResult> ExecuteReadSelectionAsync(PureToolCall call, string target, string relPath,
        string selector, bool hasBom, CancellationToken ct)
    {
        if (!TryParseSelectionSpecs(selector, out var specs, out var maxTail, out var syntaxError))
            return new PureToolResult(call.Id, false, syntaxError);

        var capturedExact = new Dictionary<int, string>();
        var tailBufferCap = Math.Min(maxTail, 20_000);
        var tailQueue = tailBufferCap > 0 ? new Queue<(int LineNo, string CappedText)>(Math.Min(tailBufferCap, 1024)) : null;
        var totalLines = 0;
        long totalChars = 0;
        var bufferedExactChars = 0;
        const int maxBufferedExactChars = FullReadCharLimit * 4;

        async Task ScanReaderAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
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

        string? encodingNote = null;
        var decodedStrict = false;
        if (!hasBom)
        {
            try
            {
                using var reader = OpenStrictText(target);
                await ScanReaderAsync(reader).ConfigureAwait(false);
                decodedStrict = true;
            }
            catch (DecoderFallbackException)
            {
                capturedExact.Clear();
                tailQueue?.Clear();
                totalLines = 0;
                totalChars = 0;
                bufferedExactChars = 0;
            }
        }

        if (!decodedStrict)
        {
            var opened = await TryOpenDecodedTextAsync(call.Id, target, relPath, ct).ConfigureAwait(false);
            if (opened.Error is { } decErr) return decErr;
            encodingNote = opened.EncodingNote;
            using var fallbackReader = opened.Reader!;
            await ScanReaderAsync(fallbackReader).ConfigureAwait(false);
        }

        if (totalLines == 0) return new PureToolResult(call.Id, true, "（文件为空）");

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
                    return new PureToolResult(call.Id, false, $"选区 {spec.StartOrTail}-{spec.End} 超出文件总行数（共 {totalLines} 行）。");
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
                // 选区同样受页预算约束：在行边界停下并给出剩余选区，避免循环层折叠中段。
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
        return new PureToolResult(call.Id, true, AppendEncodingNote(sb.ToString(), encodingNote));
    }

    private static bool MatchesExactSelection(List<ReadSelectionSpec> specs, int lineNo)
    {
        foreach (var s in specs)
            if (!s.IsTail && lineNo >= s.StartOrTail && lineNo <= s.End)
                return true;
        return false;
    }

    private static bool TryParseSelectionSpecs(string selector,
        out List<ReadSelectionSpec> specs, out int maxTail, out string error)
    {
        specs = new List<ReadSelectionSpec>();
        maxTail = 0;
        error = string.Empty;
        foreach (var token in selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.StartsWith('-') && int.TryParse(token[1..], out var tail))
            {
                if (tail <= 0) { error = $"选区 '{token}' 无效：行数必须大于 0。"; return false; }
                maxTail = Math.Max(maxTail, tail);
                specs.Add(new ReadSelectionSpec(true, tail, 0));
            }
            else if (token.Contains('+', StringComparison.Ordinal))
            {
                var parts = token.Split('+');
                if (parts.Length != 2 || !int.TryParse(parts[0], out var start) ||
                    !int.TryParse(parts[1], out var extra) || start < 1 || extra < 0)
                { error = $"选区 '{token}' 无效：格式应为 A+C。"; return false; }
                specs.Add(new ReadSelectionSpec(false, start, start + extra));
            }
            else if (token.Contains('-', StringComparison.Ordinal))
            {
                var parts = token.Split('-');
                if (parts.Length != 2 || !int.TryParse(parts[0], out var start) ||
                    !int.TryParse(parts[1], out var end) || start < 1 || end < start)
                { error = $"选区 '{token}' 无效：格式应为 A-B 且 A<=B。"; return false; }
                specs.Add(new ReadSelectionSpec(false, start, end));
            }
            else if (int.TryParse(token, out var single) && single >= 1)
            {
                specs.Add(new ReadSelectionSpec(false, single, single));
            }
            else
            {
                error = $"选区 '{token}' 无效：支持 N、A-B、A+C、-N，可用逗号组合。";
                return false;
            }
        }

        if (specs.Count == 0) { error = "至少需要一个行选区。"; return false; }
        return true;
    }

    /// <summary>
    /// 批量编辑：所有锚点都先对原始文件求值，再检查替换区间是否重叠，最后从后往前应用。
    /// 这样前一条编辑不会让后一条的 old_string 失效；任何一条失败都不会写盘。
    /// </summary>
}
