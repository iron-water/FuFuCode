using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace FuFuCode.Core.Backend;

/// <summary>输出行：行号、是否命中行、文本（已按 <see cref="GrepMatcher.ExcerptChars"/> 节选）。</summary>
internal readonly record struct GrepRow(int Number, bool Match, string Text)
{
    /// <summary>渲染后的字符数：<c>行号 + 分隔符 + 文本 + 换行</c>，预算按真实长度计费。</summary>
    public int Chars => Digits(Number) + 2 + Text.Length + 1;

    private static int Digits(int value)
    {
        var digits = 1;
        while (value >= 10) { value /= 10; digits++; }
        return digits;
    }
}

/// <summary>
/// 一次原子输出：一处命中（含去重后的引导上下文行），或一段尾随上下文（<see cref="Hit"/> 为 0）。
/// 预算不足时整块不写，游标停在上一个已完整输出的命中行。
/// </summary>
internal sealed class GrepBlock
{
    /// <summary>命中行号；0 表示纯上下文块。</summary>
    public int Hit { get; init; }

    /// <summary>本块的命中处数（<c>only_matching</c> 一行多处时大于 1）。</summary>
    public int Count { get; init; } = 1;

    /// <summary>续页游标行：本块写完后从这一行之后继续，多行匹配取匹配末行。</summary>
    public int ResumeLine { get; init; }

    public List<GrepRow> Rows { get; } = [];

    /// <summary>折叠说明（多行匹配过长时只展示一段）。</summary>
    public string? Note { get; set; }

    public int Chars
    {
        get
        {
            var chars = Note is null ? 0 : Note.Length + 4;
            foreach (var row in Rows) chars += row.Chars;
            return chars;
        }
    }
}

/// <summary>单文件扫描选项：模式、上下文行数、单文件上限与产出上限。</summary>
internal readonly record struct GrepScanOptions(GrepOutputMode Mode, int Context, long FileLimit, int MaxHits, int MaxChars)
{
    /// <summary>单个文件一次最多产出的命中块数上限（超出由调用方按游标回放）。</summary>
    public const int HitCeiling = 256;

    /// <summary>单个文件一次最多产出的字符数上限：窗口内同时在飞的文件共占约 <c>窗口 × 该值</c>。</summary>
    public const int CharCeiling = 96 * 1024;
}

/// <summary>单文件扫描结论：跳过原因、聚合计数，或（有界的）输出块。</summary>
internal sealed class GrepFileResult
{
    public long Size;
    public bool Binary, Oversize, NonUtf8;

    /// <summary>游标行越过文件末尾：续页位置已失效，调用方必须报错而不是静默返回空页。</summary>
    public bool CursorInvalid;

    /// <summary>文件里还有未产出的命中，<see cref="ResumeAfter"/> 是回放起点。</summary>
    public bool More;

    /// <summary>聚合模式的精确命中数。</summary>
    public int Count;

    /// <summary>回放起点行：下一轮从这一行之后继续。</summary>
    public int ResumeAfter;

    public List<GrepBlock>? Blocks;

    public static GrepFileResult Skip() => new();
    public static GrepFileResult OfBinary(long size) => new() { Binary = true, Size = size };
    public static GrepFileResult OfOversize(long size) => new() { Oversize = true, Size = size };
    public static GrepFileResult OfCount(int count) => new() { Count = count };
}

/// <summary>
/// 单文件扫描器：**每个文件只开一次、只读一遍**。逐行模式流式读行、命中即产出输出块；
/// 多行模式整文件读入后按匹配跨度产出。二进制、超大、非 UTF-8 与游标越界都在这里判定，
/// 不再有"先并行预筛一遍、再串行重读一遍"的二次全文件读取。
/// </summary>
internal static class GrepFileScanner
{
    /// <summary>
    /// 扫描一个文件。<paramref name="startAfter"/> 之前的行不产出（游标续页与尾页回放共用）。
    /// <paramref name="stop"/> 由调用方提供：页面写满时工作线程在块边界立刻收手，不再白读剩余文件。
    /// </summary>
    public static GrepFileResult Scan(string path, GrepMatcher matcher, in GrepScanOptions options, int startAfter,
        Func<bool> stop, CancellationToken ct)
    {
        try
        {
            try
            {
                return ScanCore(path, matcher, options, startAfter, stop, ct, strict: true);
            }
            catch (DecoderFallbackException)
            {
                // 非 UTF-8（例如 GBK / GB18030）：优先尝试兼容代码页无损解码（让中文等非 ASCII 字符也能命中），否则退回 LaxUtf8。
                var detected = TryDetectCodePageForScan(path, ct);
                var result = ScanCore(path, matcher, options, startAfter, stop, ct, strict: false, fallbackEncoding: detected);
                result.NonUtf8 = true;
                return result;
            }
        }
        catch (IOException) { return GrepFileResult.Skip(); }          // 遍历中被删除/锁定
        catch (UnauthorizedAccessException) { return GrepFileResult.Skip(); }
    }

    private static Encoding? TryDetectCodePageForScan(string path, CancellationToken ct)
    {
        if (PlatformFs.TryGetNonRegularFileKind(path, out _)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            var len = (int)Math.Min(stream.Length, 256 * 1024);
            if (len <= 0) return null;
            var buf = new byte[len];
            var read = stream.ReadAtLeast(buf, len, throwOnEndOfStream: false);
            var sample = buf.AsSpan(0, TextFileEncoding.TrimTrailingIncompleteDbcs(buf.AsSpan(0, read)));
            return TextFileEncoding.TryDecodeFallbackCodePage(sample)?.Encoding;
        }
        catch
        {
            return null;
        }
    }

    private static GrepFileResult ScanCore(string path, GrepMatcher matcher, in GrepScanOptions options, int startAfter,
        Func<bool> stop, CancellationToken ct, bool strict, Encoding? fallbackEncoding = null)
    {
        if (PlatformFs.TryGetNonRegularFileKind(path, out _)) return GrepFileResult.Skip();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
        return ScanStream(stream, matcher, options, startAfter, stop, ct, strict, fallbackEncoding);
    }

    /// <summary>
    /// 单文件扫描的共用核心：物理文件与逻辑快照流共用同一套超限/二进制判定、解码与输出块语义。
    /// 只读取可定位的流并把位置归零；严格 UTF-8 的解码异常上抛，由调用方决定兼容代码页回退策略。
    /// </summary>
    internal static GrepFileResult ScanStream(Stream stream, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct, bool strict = true, Encoding? fallbackEncoding = null)
    {
        if (!stream.CanSeek) return GrepFileResult.Skip();
        stream.Position = 0;
        var size = stream.Length;
        if (size > options.FileLimit) return GrepFileResult.OfOversize(size);
        if (GrepMatcher.IsBinary(stream)) return GrepFileResult.OfBinary(size);
        stream.Position = 0;
        var encoding = strict ? GrepMatcher.StrictUtf8 : (fallbackEncoding ?? GrepMatcher.LaxUtf8);
        using var reader = new StreamReader(stream, encoding,
            detectEncodingFromByteOrderMarks: true, 64 * 1024, leaveOpen: true);

        if (options.Mode != GrepOutputMode.Content)
            return GrepFileResult.OfCount(matcher.Multiline
                ? matcher.CountMatches(GrepMatcher.NormalizeNewlines(reader.ReadToEnd()), options.Mode, ct)
                : matcher.CountLines(reader, options.Mode, ct));

        if (!matcher.Multiline) return ScanLines(reader, matcher, options, startAfter, stop, ct);

        var text = GrepMatcher.NormalizeNewlines(reader.ReadToEnd());
        return ScanMultiline(text, matcher, options, startAfter, stop, ct);
    }

    /// <summary>
    /// 逐行扫描：上下文去重与 <c>rg -C</c> 一致（命中前的引导上下文只在没有尾随上下文时补），
    /// 命中行与其引导上下文作为一块原子产出，尾随上下文单独成块，预算不够就整块不写。
    /// </summary>
    private static GrepFileResult ScanLines(TextReader reader, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct)
    {
        var blocks = new List<GrepBlock>();
        var rows = new List<string>(4);
        Queue<GrepRow>? before = null;
        int chars = 0, number = 0, after = 0, lastHit = 0, hits = 0, drain = -1;
        var more = false;

        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            number++;
            if (number <= startAfter) continue;
            if (stop()) break;

            // 命中块数已到本轮上限：只把最后一处命中的尾随上下文补完，然后交给游标续页。
            if (drain >= 0)
            {
                if (drain == 0) { more = true; break; }
                if (!TryAppend(blocks, ContextBlock(number, line), options, ref chars)) { more = true; break; }
                drain--;
                if (drain == 0) { more = true; break; }
                continue;
            }

            rows.Clear();
            matcher.CollectRows(line, rows);
            if (rows.Count > 0)
            {
                var block = new GrepBlock { Hit = number, Count = rows.Count, ResumeLine = number };
                if (before is not null)
                {
                    while (before.TryDequeue(out var row)) block.Rows.Add(row);
                    before = null;
                }
                foreach (var text in rows) block.Rows.Add(new GrepRow(number, true, text));
                if (!TryAppend(blocks, block, options, ref chars)) { more = true; break; }
                lastHit = number;
                after = options.Context;
                if (++hits >= options.MaxHits) drain = options.Context;
            }
            else if (after > 0)
            {
                if (!TryAppend(blocks, ContextBlock(number, line), options, ref chars)) { more = true; break; }
                after--;
            }
            else if (options.Context > 0)
            {
                before ??= new Queue<GrepRow>(options.Context);
                if (before.Count == options.Context) before.Dequeue();
                before.Enqueue(new GrepRow(number, false, GrepMatcher.ContextExcerpt(line)));
            }
        }

        return new GrepFileResult
        {
            Blocks = blocks,
            More = more && lastHit > startAfter,
            ResumeAfter = lastHit,
            CursorInvalid = startAfter > number,
        };
    }

    private static GrepBlock ContextBlock(int number, string line) =>
        new() { Hit = 0, Count = 0, Rows = { new GrepRow(number, false, GrepMatcher.ContextExcerpt(line)) } };

    private static bool TryAppend(List<GrepBlock> blocks, GrepBlock block, in GrepScanOptions options, ref int chars)
    {
        // 首块无论如何都要产出：否则一个超大命中会让整次检索退化成空页。
        if (blocks.Count > 0 && (chars + block.Chars > options.MaxChars || blocks.Count >= options.MaxHits * 2 + 8))
            return false;
        blocks.Add(block);
        chars += block.Chars;
        return true;
    }

    /// <summary>
    /// 多行扫描：每处匹配展示起止行（超过 <see cref="MaxSpanLines"/> 行折叠为一行说明），起点落在已展示行内的
    /// 后续匹配并入当前展示、不重复计数。折叠只把"已写出"指针推进到真正写出的那一行——把指针直接推到匹配末行
    /// 会吞掉折叠区里后续匹配的首部（正是上一版丢首行的根因）。游标是最后一处匹配的末行。
    /// </summary>
    private static GrepFileResult ScanMultiline(string text, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct)
    {
        var opts = options;
        var starts = GrepMatcher.LineStarts(text);
        var total = starts.Count;
        if (startAfter > total) return new GrepFileResult { CursorInvalid = true };

        var blocks = new List<GrepBlock>();
        var shown = startAfter;   // 已写出的最后一行
        var spanEnd = startAfter; // 最后一处匹配的末行
        var cursor = startAfter;  // 续页游标：最后写出的匹配末行
        var matches = 0;
        var more = false;
        int chars = 0;

        // 尾随上下文：最多 context 行，且不越过已写出的位置；本轮还没写过任何块时不补。
        bool FlushTo(int until)
        {
            if (blocks.Count == 0) return true;
            var limit = Math.Min(until, shown + opts.Context);
            if (limit <= shown) return true;
            var tail = new GrepBlock { Hit = 0, Count = 0 };
            for (var n = shown + 1; n <= limit; n++)
                tail.Rows.Add(new GrepRow(n, false, GrepMatcher.ContextExcerpt(GrepMatcher.LineText(text, starts, n))));
            if (!TryAppend(blocks, tail, opts, ref chars)) return false;
            shown = limit;
            return true;
        }

        foreach (var (index, length) in matcher.Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            if (stop()) break;
            var start = GrepMatcher.LineOf(starts, index);
            var end = length == 0 ? start : GrepMatcher.LineOf(starts, index + length - 1);
            if (end <= startAfter) continue;
            // 跨页匹配：上一页已经展示过它的首部，从它的末行之后继续。
            if (start <= startAfter && matches == 0) continue;

            var merged = matches > 0 && start <= spanEnd;
            if (!merged)
            {
                if (!FlushTo(start - 1)) { more = true; break; }
                // 引导上下文：从已写出的下一行开始，最多 context 行。
                var first = Math.Max(shown + 1, start - options.Context);
                if (first < start)
                {
                    var lead = new GrepBlock { Hit = 0, Count = 0 };
                    for (var n = first; n < start; n++)
                        lead.Rows.Add(new GrepRow(n, false, GrepMatcher.ContextExcerpt(GrepMatcher.LineText(text, starts, n))));
                    if (!TryAppend(blocks, lead, opts, ref chars)) { more = true; break; }
                    shown = start - 1;
                }
                matches++;
            }

            var from = Math.Max(shown + 1, start);
            if (from > end)
            {
                // 整段已经在页上：只推进匹配边界，供后续合并判定使用。
                spanEnd = Math.Max(spanEnd, end);
                cursor = Math.Max(cursor, end);
                continue;
            }
            var until = Math.Min(end, from + MaxSpanLines - 1);
            var block = new GrepBlock { Hit = start, Count = merged ? 0 : 1, ResumeLine = end };
            for (var n = from; n <= until; n++)
            {
                var line = GrepMatcher.LineText(text, starts, n);
                var offset = index - starts[n - 1];
                var row = n == start && offset >= 0 && offset <= line.Length
                    ? GrepMatcher.MatchExcerpt(line, offset, Math.Min(length, line.Length - offset))
                    : GrepMatcher.ContextExcerpt(line);
                block.Rows.Add(new GrepRow(n, true, row));
            }
            if (until < end) block.Note = $"…[本处匹配延续到第 {end} 行，中间 {end - until} 行未展示]";
            if (!TryAppend(blocks, block, opts, ref chars)) { more = true; break; }
            shown = until;
            spanEnd = Math.Max(spanEnd, end);
            cursor = Math.Max(cursor, end);
            // 命中块数已到本轮上限：补完这一处的尾随上下文就交给游标续页。
            if (matches >= opts.MaxHits)
            {
                FlushTo(shown + opts.Context);
                more = true;
                break;
            }
        }
        if (!more) FlushTo(total);

        return new GrepFileResult
        {
            Blocks = blocks,
            More = more && cursor > startAfter,
            ResumeAfter = cursor,
            CursorInvalid = false,
        };
    }

    /// <summary>多行匹配单处最多展示的行数；超出部分折叠为一行说明，游标仍指向匹配末行。</summary>
    internal const int MaxSpanLines = 30;
}
