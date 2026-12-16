using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using Microsoft.Win32.SafeHandles;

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

    public static readonly GrepFileResult Empty = new();
    public static readonly GrepFileResult CountOne = new() { Count = 1 };

    public static GrepFileResult Skip() => Empty;
    public static GrepFileResult OfBinary(long size) => new() { Binary = true, Size = size };
    public static GrepFileResult OfOversize(long size) => new() { Oversize = true, Size = size };
    public static GrepFileResult OfCount(int count) => count == 0 ? Empty : count == 1 ? CountOne : new() { Count = count };
}

/// <summary>
/// 单文件扫描器：**每个文件只开一次、只读一遍**。
/// 物理文件优先走 <see cref="SafeFileHandle"/> + <see cref="RandomAccess.Read"/> + 线程复用池化缓冲，
/// 合并首 8 KiB 二进制检测与全文读取，硬件 SIMD 验证 ASCII/UTF-8，并在原始字节层执行字面量或正则预过滤；
/// 只有真实命中行才解码 UTF-16，大幅消除无命中文件与非命中行的字符串及 LOH 分配。
/// </summary>
internal static class GrepFileScanner
{
    /// <summary>工作线程可复用扫描暂存区：避免每文件分配 64 KiB + 128 KiB LOH 流缓冲。</summary>
    internal sealed class Scratch : IDisposable
    {
        public const int IoChunkSize = 256 * 1024;
        private byte[]? _io = ArrayPool<byte>.Shared.Rent(IoChunkSize);
        private char[]? _chars = ArrayPool<char>.Shared.Rent(IoChunkSize);

        public byte[] IoBuffer => _io ?? throw new ObjectDisposedException(nameof(Scratch));

        public Span<char> EnsureChars(int minLength)
        {
            var chars = _chars ?? throw new ObjectDisposedException(nameof(Scratch));
            if (chars.Length < minLength)
            {
                ArrayPool<char>.Shared.Return(chars);
                chars = ArrayPool<char>.Shared.Rent(minLength);
                _chars = chars;
            }
            return chars;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _io, null) is { } io) ArrayPool<byte>.Shared.Return(io);
            if (Interlocked.Exchange(ref _chars, null) is { } ch) ArrayPool<char>.Shared.Return(ch);
        }
    }

    public static GrepFileResult Scan(string path, GrepMatcher matcher, in GrepScanOptions options, int startAfter,
        Func<bool> stop, CancellationToken ct)
    {
        using var scratch = new Scratch();
        return Scan(path, matcher, options, startAfter, stop, ct, scratch, knownSize: -1, isReparsePoint: true);
    }

    public static GrepFileResult Scan(string path, GrepMatcher matcher, in GrepScanOptions options, int startAfter,
        Func<bool> stop, CancellationToken ct, Scratch scratch, long knownSize, bool isReparsePoint)
    {
        ct.ThrowIfCancellationRequested();
        if (stop()) return GrepFileResult.Empty;

        // 常规文件零打开快筛：已知超限直接上报错大文件，已知 0 字节直接空返回（不碰 FIFO 以外路径）。
        if (!isReparsePoint && knownSize >= 0 && !OperatingSystem.IsLinux())
        {
            if (knownSize > options.FileLimit) return GrepFileResult.OfOversize(knownSize);
            if (knownSize == 0 && startAfter == 0) return GrepFileResult.Empty;
        }

        try
        {
            if (PlatformFs.TryGetNonRegularFileKind(path, out _)) return GrepFileResult.Skip();

            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);

            var io = scratch.IoBuffer;
            var firstRead = RandomAccess.Read(handle, io, 0);
            if (firstRead < io.Length)
            {
                // 单次系统调用读完整个文件（< 256 KiB 占源码文件绝大多数）
                if (firstRead > options.FileLimit) return GrepFileResult.OfOversize(firstRead);
                if (firstRead == 0)
                    return startAfter > 0 ? new GrepFileResult { CursorInvalid = true } : GrepFileResult.Empty;

                var raw = io.AsSpan(0, firstRead);
                if (GrepMatcher.IsBinaryContent(raw[..Math.Min(8192, firstRead)]))
                    return GrepFileResult.OfBinary(firstRead);

                return ScanCompleteBuffer(io, firstRead, matcher, options, startAfter, stop, ct, scratch, path);
            }

            // >= 256 KiB 大文件：确认精确长度，校验超限与二进制后按换行对齐分块扫描
            var size = RandomAccess.GetLength(handle);
            if (size > options.FileLimit) return GrepFileResult.OfOversize(size);
            if (GrepMatcher.IsBinaryContent(io.AsSpan(0, Math.Min(8192, firstRead))))
                return GrepFileResult.OfBinary(size);

            return ScanLargeHandle(handle, path, size, io, firstRead, matcher, options, startAfter, stop, ct, scratch);
        }
        catch (IOException) { return GrepFileResult.Skip(); }
        catch (UnauthorizedAccessException) { return GrepFileResult.Skip(); }
    }

    private static GrepFileResult ScanCompleteBuffer(byte[] io, int byteLength, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct, Scratch scratch, string? pathForStreamFallback)
    {
        var raw = io.AsSpan(0, byteLength);

        // UTF-16 / UTF-32 BOM：直接包装内存流交 BOM 路径，不重开磁盘文件
        if (TextFileEncoding.HasWideBom(raw))
        {
            using var ms = new MemoryStream(io, 0, byteLength, writable: false);
            return ScanStreamCore(ms, byteLength, matcher, options, startAfter, stop, ct, strict: true);
        }

        // 剥离 UTF-8 BOM
        var bomOffset = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        var body = raw[bomOffset..];
        if (body.Length == 0)
            return startAfter > 0 ? new GrepFileResult { CursorInvalid = true } : GrepFileResult.Empty;

        var isAscii = Ascii.IsValid(body);
        var isValidUtf8 = isAscii || Utf8.IsValid(body);
        if (!isValidUtf8)
        {
            // 非 UTF-8（如 GBK/GB18030）：直接用内存中已有字节采样判定，不再第二次打开文件！
            var sampleLen = TextFileEncoding.TrimTrailingIncompleteDbcs(body.Length > 256 * 1024 ? body[..(256 * 1024)] : body);
            var detected = TextFileEncoding.TryDecodeFallbackCodePage(body[..sampleLen])?.Encoding;
            using var ms = new MemoryStream(io, 0, byteLength, writable: false);
            var nonUtf8 = ScanStreamCore(ms, byteLength, matcher, options, startAfter, stop, ct, strict: false, fallbackEncoding: detected);
            nonUtf8.NonUtf8 = true;
            return nonUtf8;
        }

        // 多行模式、续页游标、反选：可先跑零成本字节/Char 预过滤跳过 0 命中大块
        if (matcher.Multiline || matcher.Invert || startAfter > 0)
        {
            if (matcher.Multiline && !matcher.Invert && startAfter == 0 && TryQuickRejectUtf8(body, isAscii, matcher, scratch))
                return GrepFileResult.Empty;
            using var ms = new MemoryStream(io, 0, byteLength, writable: false);
            return ScanStreamDecodedText(ms, byteLength, matcher, options, startAfter, stop, ct, GrepMatcher.StrictUtf8);
        }

        // 常规单行正选（startAfter == 0）
        return ScanSingleUtf8Segment(body, isAscii, io, byteLength, matcher, options, stop, ct, scratch,
            hasStandaloneCrCheck: true);
    }

    private static GrepFileResult ScanLargeHandle(SafeFileHandle handle, string path, long totalSize,
        byte[] io, int firstRead, GrepMatcher matcher, in GrepScanOptions options, int startAfter,
        Func<bool> stop, CancellationToken ct, Scratch scratch)
    {
        // 非标准路径或需要完整整文件视图：先用全文件预筛快拒无命中大文件，再回退常规流
        if (matcher.Multiline || matcher.Invert || startAfter > 0 || options.Context > 0 || matcher.OnlyMatching)
        {
            if (!matcher.Invert && startAfter == 0 && (matcher.CanPrefilterBytes(false, out _) || matcher.Prefilter.HasCharPrefilter))
            {
                if (!ScanLargePrefilterOnly(handle, totalSize, io, firstRead, matcher, stop, ct, scratch, out var sawNonUtf8))
                {
                    if (!sawNonUtf8) return GrepFileResult.Empty;
                }
            }
            return ScanStreamWithFallback(path, matcher, options, startAfter, stop, ct);
        }

        // 大文件单行快路径：沿末尾 '\n' 对齐切块，逐块保持精确 lineBase，零跨行分裂/UTF-8 断字
        var bomSkip = firstRead >= 3 && io[0] == 0xEF && io[1] == 0xBB && io[2] == 0xBF ? 3 : 0;
        if (TextFileEncoding.HasWideBom(io.AsSpan(0, firstRead)))
            return ScanStreamWithFallback(path, matcher, options, startAfter, stop, ct);

        long offset = bomSkip;
        var baseLineNumber = 0;
        var totalHits = 0;
        var charsBudget = 0;
        var hitBlocks = 0;
        var blocks = options.Mode == GrepOutputMode.Content ? new List<GrepBlock>(16) : null;
        var lastHit = 0;
        var more = false;
        var firstIteration = true;

        while (offset < totalSize)
        {
            ct.ThrowIfCancellationRequested();
            if (stop()) break;

            int bytesRead;
            if (firstIteration)
            {
                firstIteration = false;
                bytesRead = firstRead - bomSkip;
                if (bomSkip > 0) Buffer.BlockCopy(io, bomSkip, io, 0, bytesRead);
            }
            else
            {
                bytesRead = RandomAccess.Read(handle, io, offset);
                if (bytesRead <= 0) break;
            }

            var isLastChunk = offset + bytesRead >= totalSize;
            var chunkLen = bytesRead;
            if (!isLastChunk)
            {
                var lastNl = io.AsSpan(0, bytesRead).LastIndexOf((byte)'\n');
                if (lastNl < 0)
                {
                    // 单行超过 256 KiB（极罕见压缩文件）：回退至整文件流式处理以免截断超长行
                    return ScanStreamWithFallback(path, matcher, options, startAfter, stop, ct);
                }
                chunkLen = lastNl + 1;
            }

            var chunk = io.AsSpan(0, chunkLen);
            var isAscii = Ascii.IsValid(chunk);
            if (!isAscii && !Utf8.IsValid(chunk))
                return ScanStreamFallbackNonUtf8(path, matcher, options, startAfter, stop, ct);

            if (HasStandaloneCr(chunk))
                return ScanStreamWithFallback(path, matcher, options, startAfter, stop, ct);

            if (options.Mode == GrepOutputMode.FilesWithMatches)
            {
                if (ScanChunkHasAnyHit(chunk, isAscii, matcher, scratch))
                    return GrepFileResult.CountOne;
            }
            else if (options.Mode == GrepOutputMode.Count)
            {
                totalHits += CountMatchingLinesInChunk(chunk, isAscii, matcher, ct, scratch);
            }
            else
            {
                CollectChunkContentBlocks(chunk, isAscii, baseLineNumber, matcher, options, stop, ct, scratch,
                    blocks!, ref totalHits, ref hitBlocks, ref charsBudget, ref lastHit, ref more);
                if (more) break;
            }

            if (!isLastChunk)
                baseLineNumber += chunk.Count((byte)'\n');
            offset += chunkLen;
        }

        if (options.Mode != GrepOutputMode.Content)
            return GrepFileResult.OfCount(totalHits);

        return new GrepFileResult
        {
            Blocks = blocks,
            More = more && lastHit > 0,
            ResumeAfter = lastHit,
        };
    }

    private static bool ScanLargePrefilterOnly(SafeFileHandle handle, long totalSize, byte[] io, int firstRead,
        GrepMatcher matcher, Func<bool> stop, CancellationToken ct, Scratch scratch, out bool sawNonUtf8)
    {
        sawNonUtf8 = false;
        var bomSkip = firstRead >= 3 && io[0] == 0xEF && io[1] == 0xBB && io[2] == 0xBF ? 3 : 0;
        if (TextFileEncoding.HasWideBom(io.AsSpan(0, firstRead))) { sawNonUtf8 = true; return true; }

        long offset = bomSkip;
        var first = true;
        while (offset < totalSize)
        {
            ct.ThrowIfCancellationRequested();
            if (stop()) return false;
            int bytesRead;
            if (first)
            {
                first = false;
                bytesRead = firstRead - bomSkip;
                if (bomSkip > 0) Buffer.BlockCopy(io, bomSkip, io, 0, bytesRead);
            }
            else
            {
                bytesRead = RandomAccess.Read(handle, io, offset);
                if (bytesRead <= 0) break;
            }

            var isLast = offset + bytesRead >= totalSize;
            var chunkLen = bytesRead;
            if (!isLast)
            {
                var lastNl = io.AsSpan(0, bytesRead).LastIndexOf((byte)'\n');
                if (lastNl < 0) return true; // 超长无换行行稳妥交回常规路径
                chunkLen = lastNl + 1;
            }
            var chunk = io.AsSpan(0, chunkLen);
            var isAscii = Ascii.IsValid(chunk);
            if (!isAscii && !Utf8.IsValid(chunk)) { sawNonUtf8 = true; return true; }
            if (!TryQuickRejectUtf8(chunk, isAscii, matcher, scratch)) return true;
            offset += chunkLen;
        }
        return false;
    }

    private static GrepFileResult ScanSingleUtf8Segment(ReadOnlySpan<byte> body, bool isAscii, byte[] backingArray,
        int backingLen, GrepMatcher matcher, in GrepScanOptions options, Func<bool> stop, CancellationToken ct,
        Scratch scratch, bool hasStandaloneCrCheck)
    {
        // Phase A：零解码或 SIMD Char 预过滤
        ReadOnlySpan<char> preDecodedChars = default;
        var hasDecoded = false;
        if (matcher.CanPrefilterBytes(isAscii, out _))
        {
            if (matcher.FindRawCandidate(body, isAscii) < 0) return GrepFileResult.Empty;
        }
        else if (matcher.Prefilter.PrimaryMultiChars is { } svMulti)
        {
            preDecodedChars = DecodeToScratchChars(body, isAscii, scratch);
            hasDecoded = true;
            if (preDecodedChars.IndexOfAny(svMulti) < 0) return GrepFileResult.Empty;
        }

        // 极少数仅含独立 \r 的文件回退常规流保持 ReadLine 语义
        if (hasStandaloneCrCheck && HasStandaloneCr(body))
        {
            using var ms = new MemoryStream(backingArray, 0, backingLen, writable: false);
            return ScanStreamDecodedText(ms, backingLen, matcher, options, 0, stop, ct, GrepMatcher.StrictUtf8);
        }

        // Phase B：Context > 0 或 OnlyMatching 在预过滤命中后交内存 MemoryStream 走精确边界/折叠逻辑（零二次磁盘打开）
        if (options.Mode == GrepOutputMode.Content && (options.Context > 0 || matcher.OnlyMatching))
        {
            using var ms = new MemoryStream(backingArray, 0, backingLen, writable: false);
            return ScanStreamDecodedText(ms, backingLen, matcher, options, 0, stop, ct, GrepMatcher.StrictUtf8);
        }

        if (options.Mode == GrepOutputMode.FilesWithMatches)
        {
            var any = hasDecoded
                ? ScanChunkHasAnyHitWithChars(preDecodedChars, matcher)
                : ScanChunkHasAnyHit(body, isAscii, matcher, scratch);
            return any ? GrepFileResult.CountOne : GrepFileResult.Empty;
        }

        if (options.Mode == GrepOutputMode.Count)
        {
            var hits = hasDecoded
                ? CountMatchingLinesInChunkWithChars(preDecodedChars, matcher, ct)
                : CountMatchingLinesInChunk(body, isAscii, matcher, ct, scratch);
            return GrepFileResult.OfCount(hits);
        }

        // Content (Context == 0, !OnlyMatching, !Invert, startAfter == 0)
        var blocks = new List<GrepBlock>(16);
        int totalHits = 0, hitBlocks = 0, charsBudget = 0, lastHit = 0;
        var more = false;
        if (hasDecoded)
            CollectChunkContentBlocksWithChars(preDecodedChars, 0, matcher, options, stop, ct,
                blocks, ref totalHits, ref hitBlocks, ref charsBudget, ref lastHit, ref more);
        else
            CollectChunkContentBlocks(body, isAscii, 0, matcher, options, stop, ct, scratch,
                blocks, ref totalHits, ref hitBlocks, ref charsBudget, ref lastHit, ref more);

        return new GrepFileResult
        {
            Blocks = blocks,
            More = more && lastHit > 0,
            ResumeAfter = lastHit,
        };
    }

    private static bool TryQuickRejectUtf8(ReadOnlySpan<byte> body, bool isAscii, GrepMatcher matcher, Scratch scratch)
    {
        if (matcher.CanPrefilterBytes(isAscii, out _))
            return matcher.FindRawCandidate(body, isAscii) < 0;
        if (matcher.Prefilter.PrimaryMultiChars is { } svMulti)
        {
            var chars = DecodeToScratchChars(body, isAscii, scratch);
            return chars.IndexOfAny(svMulti) < 0;
        }
        return false;
    }

    private static bool ScanChunkHasAnyHit(ReadOnlySpan<byte> body, bool isAscii, GrepMatcher matcher, Scratch scratch)
    {
        if (matcher.IsLiteralPattern && !matcher.Word && !matcher.WholeLine && matcher.CanUseRawLiteralBytes(isAscii))
            return matcher.FindNextRawHit(body, isAscii) >= 0;

        var prefilter = matcher.Prefilter;
        if (matcher.CompiledRegex is { } regex && !matcher.Word && !matcher.WholeLine && prefilter.LineBoundarySafe)
        {
            if (matcher.CanPrefilterBytes(isAscii, out _) && matcher.FindRawCandidate(body, isAscii) < 0)
                return false;
            var chars = DecodeToScratchChars(body, isAscii, scratch);
            return regex.IsMatch(chars);
        }

        if (matcher.CanPrefilterBytes(isAscii, out _))
        {
            if (matcher.FindRawCandidate(body, isAscii) < 0) return false;
            var pos = 0;
            while (pos < body.Length)
            {
                var rel = matcher.FindNextRawHit(body[pos..], isAscii);
                if (rel < 0) return false;
                var hitAt = pos + rel;
                FindLineBounds(body, hitAt, out var lineStart, out var lineEnd, out var nextOffset);
                var rawLine = TrimTrailingCr(body[lineStart..lineEnd]);
                if (matcher.PassesSecondaryAscii(rawLine, isAscii) &&
                    LineMatchesDecoded(rawLine, isAscii, matcher, scratch, out _, out _))
                    return true;
                pos = nextOffset;
            }
            return false;
        }

        var decoded = DecodeToScratchChars(body, isAscii, scratch);
        return ScanChunkHasAnyHitWithChars(decoded, matcher);
    }

    private static bool ScanChunkHasAnyHitWithChars(ReadOnlySpan<char> chars, GrepMatcher matcher)
    {
        var prefilter = matcher.Prefilter;
        if (matcher.CompiledRegex is { } regex && !matcher.Word && !matcher.WholeLine && prefilter.LineBoundarySafe)
            return regex.IsMatch(chars);

        if (prefilter.PrimaryMultiChars is { } svMulti)
        {
            var pos = 0;
            while (pos < chars.Length)
            {
                var rel = chars[pos..].IndexOfAny(svMulti);
                if (rel < 0) return false;
                var hitAt = pos + rel;
                FindCharLineBounds(chars, hitAt, out var ls, out var le, out var nextPos);
                var line = TrimTrailingCrChar(chars[ls..le]);
                if (matcher.TryFind(line, 0, out _, out _)) return true;
                pos = nextPos;
            }
            return false;
        }

        var idx = 0;
        while (idx < chars.Length)
        {
            FindCharLineBounds(chars, idx, out var ls, out var le, out var nextPos);
            var line = TrimTrailingCrChar(chars[ls..le]);
            if (matcher.TryFind(line, 0, out _, out _)) return true;
            idx = nextPos;
        }
        return false;
    }

    private static int CountMatchingLinesInChunk(ReadOnlySpan<byte> body, bool isAscii, GrepMatcher matcher,
        CancellationToken ct, Scratch scratch)
    {
        // 纯 ASCII / UTF-8 原始字节字面量且无 word/line 约束：直接跳行计次，零字符解码
        if (matcher.IsLiteralPattern && !matcher.Word && !matcher.WholeLine && matcher.CanUseRawLiteralBytes(isAscii))
        {
            var count = 0;
            var pos = 0;
            while (pos < body.Length)
            {
                ct.ThrowIfCancellationRequested();
                var rel = matcher.FindNextRawHit(body[pos..], isAscii);
                if (rel < 0) break;
                var hitAt = pos + rel;
                var lineEnd = NextNewlineOrEnd(body, hitAt);
                // 防止字面量本身以 '\n' 等边界异常，FindNextRawHit 必在单行内（!PatternHasNewline）
                count++;
                pos = lineEnd < body.Length ? lineEnd + 1 : body.Length;
            }
            return count;
        }

        if (matcher.CanPrefilterBytes(isAscii, out _))
        {
            // 若全块无主+副必含条件直接归零
            if (matcher.FindRawCandidate(body, isAscii) < 0) return 0;

            // 仅字符类范围预筛（如 [A-Z]）密度太高，若模式本身整块行安全则整块交 EnumerateMatches（比逐行调 Regex 快 7x）
            var pre = matcher.Prefilter;
            if (pre.PrimaryAscii is null && matcher.CompiledRegex is not null &&
                !matcher.Word && !matcher.WholeLine && pre.LineBoundarySafe)
            {
                var wholeChars = DecodeToScratchChars(body, isAscii, scratch);
                return CountMatchingLinesInChunkWithChars(wholeChars, matcher, ct);
            }

            var count = 0;
            var pos = 0;
            while (pos < body.Length)
            {
                ct.ThrowIfCancellationRequested();
                var rel = matcher.FindNextRawHit(body[pos..], isAscii);
                if (rel < 0) break;
                var hitAt = pos + rel;
                FindLineBounds(body, hitAt, out var ls, out var le, out var nextOffset);
                var rawLine = TrimTrailingCr(body[ls..le]);
                if (matcher.PassesSecondaryAscii(rawLine, isAscii) &&
                    LineMatchesDecoded(rawLine, isAscii, matcher, scratch, out _, out _))
                {
                    count++;
                }
                // TryFind(wholeLine, 0) 与 PassesSecondaryAscii 均已覆盖整行，无论命中与否直接跳至下一行。
                pos = nextOffset;
            }
            return count;
        }

        var chars = DecodeToScratchChars(body, isAscii, scratch);
        return CountMatchingLinesInChunkWithChars(chars, matcher, ct);
    }

    private static int CountMatchingLinesInChunkWithChars(ReadOnlySpan<char> chars,
        GrepMatcher matcher, CancellationToken ct)
    {
        // 多分支字符集预过滤跳行，只在命中行运行精确 regex
        if (matcher.Prefilter.PrimaryMultiChars is { } svMulti)
        {
            var count = 0;
            var pos = 0;
            while (pos < chars.Length)
            {
                ct.ThrowIfCancellationRequested();
                var rel = chars[pos..].IndexOfAny(svMulti);
                if (rel < 0) break;
                var hitAt = pos + rel;
                FindCharLineBounds(chars, hitAt, out var ls, out var le, out var nextPos);
                var line = TrimTrailingCrChar(chars[ls..le]);
                if (matcher.TryFind(line, 0, out _, out _))
                    count++;
                pos = nextPos;
            }
            return count;
        }

        // 无预过滤且整块行安全：直接一遍 EnumerateMatches 整缓冲枚举，按行尾边界去重计数（比逐行调 Regex 快 5–7x）
        if (matcher.CompiledRegex is { } regex && !matcher.Word && !matcher.WholeLine && matcher.Prefilter.LineBoundarySafe)
        {
            var count = 0;
            var countedUntil = -1;
            foreach (var match in regex.EnumerateMatches(chars))
            {
                ct.ThrowIfCancellationRequested();
                if (match.Index < countedUntil) continue;
                count++;
                var nlRel = chars[match.Index..].IndexOf('\n');
                countedUntil = nlRel < 0 ? int.MaxValue : match.Index + nlRel + 1;
            }
            return count;
        }

        // 兜底：无分配 Span 逐行扫描
        var hits = 0;
        var idx = 0;
        while (idx < chars.Length)
        {
            ct.ThrowIfCancellationRequested();
            FindCharLineBounds(chars, idx, out var ls, out var le, out var nextPos);
            var line = TrimTrailingCrChar(chars[ls..le]);
            if (matcher.TryFind(line, 0, out _, out _)) hits++;
            idx = nextPos;
        }
        return hits;
    }

    private static void CollectChunkContentBlocks(ReadOnlySpan<byte> body, bool isAscii, int baseLineNumber,
        GrepMatcher matcher, in GrepScanOptions options, Func<bool> stop, CancellationToken ct, Scratch scratch,
        List<GrepBlock> blocks, ref int totalHits, ref int hitBlocks, ref int charsBudget, ref int lastHit, ref bool more)
    {
        if (matcher.CanPrefilterBytes(isAscii, out _))
        {
            if (matcher.FindRawCandidate(body, isAscii) < 0) return;

            var pre = matcher.Prefilter;
            if (pre.PrimaryAscii is null && matcher.CompiledRegex is not null &&
                !matcher.Word && !matcher.WholeLine && pre.LineBoundarySafe)
            {
                var wholeChars = DecodeToScratchChars(body, isAscii, scratch);
                CollectChunkContentBlocksWithChars(wholeChars, baseLineNumber, matcher, options, stop, ct,
                    blocks, ref totalHits, ref hitBlocks, ref charsBudget, ref lastHit, ref more);
                return;
            }

            var pos = 0;
            var lineOffset = 0;
            var curLine = baseLineNumber;
            while (pos < body.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (stop()) break;
                var rel = matcher.FindNextRawHit(body[pos..], isAscii);
                if (rel < 0) break;
                var hitAt = pos + rel;
                FindLineBounds(body, hitAt, out var ls, out var le, out var nextOffset);
                var rawLine = TrimTrailingCr(body[ls..le]);
                if (!matcher.PassesSecondaryAscii(rawLine, isAscii))
                {
                    pos = nextOffset;
                    continue;
                }

                string? matchedLineStr = null;
                int matchIdx = 0, matchLen = 0;
                bool isHit;
                if (matcher.IsLiteralPattern && !matcher.Word && !matcher.WholeLine && matcher.CanUseRawLiteralBytes(isAscii) && isAscii && !matcher.IgnoreCase)
                {
                    // 纯 ASCII 区分大小写字面量：字节偏移即精确 char 偏移，直接切片无需二次搜
                    matchedLineStr = Encoding.UTF8.GetString(rawLine);
                    matchIdx = hitAt - ls;
                    matchLen = matcher.PatternUtf8.Length;
                    isHit = true;
                }
                else
                {
                    isHit = LineMatchesAndDecodeString(rawLine, isAscii, matcher, out matchedLineStr, out matchIdx, out matchLen);
                }

                if (!isHit)
                {
                    pos = nextOffset;
                    continue;
                }

                // 仅用硬件 SIMD Count('\n') 计算从上一命中至今跨过的行数
                curLine += body[lineOffset..ls].Count((byte)'\n') + 1;
                lineOffset = nextOffset;
                if (!TryEmitContentLineBlock(blocks, curLine, matchedLineStr!, matchIdx, matchLen, options,
                        hasMoreRemaining: nextOffset < body.Length, ref charsBudget, ref totalHits, ref hitBlocks,
                        ref lastHit, ref more))
                    return;
                pos = nextOffset;
            }
            return;
        }

        var chars = DecodeToScratchChars(body, isAscii, scratch);
        CollectChunkContentBlocksWithChars(chars, baseLineNumber, matcher, options, stop, ct,
            blocks, ref totalHits, ref hitBlocks, ref charsBudget, ref lastHit, ref more);
    }

    private static bool TryEmitContentLineBlock(List<GrepBlock> blocks, int curLine, string lineText, int matchIdx,
        int matchLen, in GrepScanOptions options, bool hasMoreRemaining, ref int charsBudget, ref int totalHits,
        ref int hitBlocks, ref int lastHit, ref bool more)
    {
        var block = new GrepBlock { Hit = curLine, Count = 1, ResumeLine = curLine };
        var safeIdx = Math.Clamp(matchIdx, 0, lineText.Length);
        var safeLen = Math.Clamp(matchLen, 0, lineText.Length - safeIdx);
        block.Rows.Add(new GrepRow(curLine, true, GrepMatcher.MatchExcerpt(lineText, safeIdx, safeLen)));
        if (!TryAppend(blocks, block, options, ref charsBudget)) { more = true; return false; }
        lastHit = curLine;
        totalHits++;
        hitBlocks++;
        if (hitBlocks >= options.MaxHits) { more = hasMoreRemaining; return false; }
        return true;
    }

    private static void CollectChunkContentBlocksWithChars(ReadOnlySpan<char> chars,
        int baseLineNumber, GrepMatcher matcher, in GrepScanOptions options, Func<bool> stop,
        CancellationToken ct, List<GrepBlock> blocks, ref int totalHits, ref int hitBlocks, ref int charsBudget,
        ref int lastHit, ref bool more)
    {
        if (matcher.Prefilter.PrimaryMultiChars is { } svMulti)
        {
            var pos = 0;
            var lineOffset = 0;
            var curLine = baseLineNumber;
            while (pos < chars.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (stop()) break;
                var rel = chars[pos..].IndexOfAny(svMulti);
                if (rel < 0) break;
                var hitAt = pos + rel;
                FindCharLineBounds(chars, hitAt, out var ls, out var le, out var nextPos);
                var line = TrimTrailingCrChar(chars[ls..le]);
                if (!matcher.TryFind(line, 0, out var mIdx, out var mLen))
                {
                    pos = nextPos;
                    continue;
                }
                curLine += chars[lineOffset..ls].Count('\n') + 1;
                lineOffset = nextPos;
                if (!TryEmitContentLineBlock(blocks, curLine, line.ToString(), mIdx, mLen, options,
                        hasMoreRemaining: nextPos < chars.Length, ref charsBudget, ref totalHits, ref hitBlocks,
                        ref lastHit, ref more))
                    return;
                pos = nextPos;
            }
            return;
        }

        if (matcher.CompiledRegex is { } regex && !matcher.Word && !matcher.WholeLine && matcher.Prefilter.LineBoundarySafe)
        {
            var countedUntil = 0;
            var curLine = baseLineNumber;
            foreach (var match in regex.EnumerateMatches(chars))
            {
                ct.ThrowIfCancellationRequested();
                if (stop()) break;
                if (match.Index < countedUntil || match.Index >= chars.Length) continue;
                FindCharLineBounds(chars, match.Index, out var ls, out var le, out var nextPos);
                var line = TrimTrailingCrChar(chars[ls..le]);
                curLine += chars[countedUntil..ls].Count('\n') + 1;
                countedUntil = nextPos;
                if (!TryEmitContentLineBlock(blocks, curLine, line.ToString(), match.Index - ls, match.Length, options,
                        hasMoreRemaining: countedUntil < chars.Length, ref charsBudget, ref totalHits, ref hitBlocks,
                        ref lastHit, ref more))
                    return;
            }
            return;
        }

        // 无预过滤且非整块安全：零 string 分配扫描行切片
        var idx = 0;
        var lineNum = baseLineNumber;
        while (idx < chars.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (stop()) break;
            FindCharLineBounds(chars, idx, out var ls, out var le, out var nextPos);
            lineNum++;
            var line = TrimTrailingCrChar(chars[ls..le]);
            if (matcher.TryFind(line, 0, out var mIdx, out var mLen))
            {
                if (!TryEmitContentLineBlock(blocks, lineNum, line.ToString(), mIdx, mLen, options,
                        hasMoreRemaining: nextPos < chars.Length, ref charsBudget, ref totalHits, ref hitBlocks,
                        ref lastHit, ref more))
                    return;
            }
            idx = nextPos;
        }
    }

    private static ReadOnlySpan<char> DecodeToScratchChars(ReadOnlySpan<byte> utf8, bool isAscii, Scratch scratch)
    {
        if (isAscii)
        {
            var dest = scratch.EnsureChars(utf8.Length)[..utf8.Length];
            Ascii.ToUtf16(utf8, dest, out _);
            return dest;
        }
        var maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
        var buf = scratch.EnsureChars(maxChars);
        var written = Encoding.UTF8.GetChars(utf8, buf);
        return buf[..written];
    }

    private static bool LineMatchesDecoded(ReadOnlySpan<byte> rawLine, bool isAscii, GrepMatcher matcher, Scratch scratch,
        out int index, out int length)
    {
        if (isAscii && rawLine.Length <= 512)
        {
            Span<char> stack = stackalloc char[rawLine.Length];
            Ascii.ToUtf16(rawLine, stack, out _);
            return matcher.TryFind(stack, 0, out index, out length);
        }
        var chars = DecodeToScratchChars(rawLine, isAscii, scratch);
        return matcher.TryFind(chars, 0, out index, out length);
    }

    private static bool LineMatchesAndDecodeString(ReadOnlySpan<byte> rawLine, bool isAscii, GrepMatcher matcher,
        out string? decoded, out int index, out int length)
    {
        if (rawLine.Length <= 1024)
        {
            var charLen = isAscii ? rawLine.Length : Encoding.UTF8.GetMaxCharCount(rawLine.Length);
            Span<char> stack = charLen <= 1024 ? stackalloc char[charLen] : new char[charLen];
            int written;
            if (isAscii)
            {
                Ascii.ToUtf16(rawLine, stack, out written);
            }
            else
            {
                written = Encoding.UTF8.GetChars(rawLine, stack);
            }
            var span = stack[..written];
            if (!matcher.TryFind(span, 0, out index, out length))
            {
                decoded = null;
                return false;
            }
            decoded = span.ToString();
            return true;
        }

        var rented = ArrayPool<char>.Shared.Rent(isAscii ? rawLine.Length : Encoding.UTF8.GetMaxCharCount(rawLine.Length));
        try
        {
            var written = isAscii
                ? (Ascii.ToUtf16(rawLine, rented, out var w) == OperationStatus.Done ? w : 0)
                : Encoding.UTF8.GetChars(rawLine, rented);
            var span = rented.AsSpan(0, written);
            if (!matcher.TryFind(span, 0, out index, out length))
            {
                decoded = null;
                return false;
            }
            decoded = span.ToString();
            return true;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static void FindLineBounds(ReadOnlySpan<byte> buffer, int pos, out int lineStart, out int lineEnd, out int nextOffset)
    {
        var prevNl = pos > 0 ? buffer[..pos].LastIndexOf((byte)'\n') : -1;
        lineStart = prevNl + 1;
        var nlRel = buffer[pos..].IndexOf((byte)'\n');
        lineEnd = nlRel < 0 ? buffer.Length : pos + nlRel;
        nextOffset = lineEnd < buffer.Length ? lineEnd + 1 : buffer.Length;
    }

    private static int NextNewlineOrEnd(ReadOnlySpan<byte> buffer, int pos)
    {
        var rel = buffer[pos..].IndexOf((byte)'\n');
        return rel < 0 ? buffer.Length : pos + rel;
    }

    private static ReadOnlySpan<byte> TrimTrailingCr(ReadOnlySpan<byte> line) =>
        line.Length > 0 && line[^1] == (byte)'\r' ? line[..^1] : line;

    private static void FindCharLineBounds(ReadOnlySpan<char> chars, int pos, out int lineStart, out int lineEnd, out int nextOffset)
    {
        var prevNl = pos > 0 ? chars[..pos].LastIndexOf('\n') : -1;
        lineStart = prevNl + 1;
        var nlRel = chars[pos..].IndexOf('\n');
        lineEnd = nlRel < 0 ? chars.Length : pos + nlRel;
        nextOffset = lineEnd < chars.Length ? lineEnd + 1 : chars.Length;
    }

    private static ReadOnlySpan<char> TrimTrailingCrChar(ReadOnlySpan<char> line) =>
        line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    private static bool HasStandaloneCr(ReadOnlySpan<byte> bytes)
    {
        var pos = 0;
        while (pos < bytes.Length)
        {
            var rel = bytes[pos..].IndexOf((byte)'\r');
            if (rel < 0) return false;
            var idx = pos + rel;
            if (idx + 1 >= bytes.Length || bytes[idx + 1] != (byte)'\n') return true;
            pos = idx + 2;
        }
        return false;
    }

    private static GrepFileResult ScanStreamWithFallback(string path, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct)
    {
        try
        {
            return ScanCore(path, matcher, options, startAfter, stop, ct, strict: true);
        }
        catch (DecoderFallbackException)
        {
            return ScanStreamFallbackNonUtf8(path, matcher, options, startAfter, stop, ct);
        }
    }

    private static GrepFileResult ScanStreamFallbackNonUtf8(string path, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct)
    {
        var detected = TryDetectCodePageForScan(path, ct);
        var result = ScanCore(path, matcher, options, startAfter, stop, ct, strict: false, fallbackEncoding: detected);
        result.NonUtf8 = true;
        return result;
    }

    private static Encoding? TryDetectCodePageForScan(string path, CancellationToken ct)
    {
        if (PlatformFs.TryGetNonRegularFileKind(path, out _)) return null;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = (int)Math.Min(RandomAccess.GetLength(handle), 256 * 1024);
            if (len <= 0) return null;
            var buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                var read = RandomAccess.Read(handle, buf.AsSpan(0, len), 0);
                var sample = buf.AsSpan(0, TextFileEncoding.TrimTrailingIncompleteDbcs(buf.AsSpan(0, read)));
                return TextFileEncoding.TryDecodeFallbackCodePage(sample)?.Encoding;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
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
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        return ScanStreamCore(stream, stream.Length, matcher, options, startAfter, stop, ct, strict, fallbackEncoding);
    }

    /// <summary>
    /// 单文件扫描的共用核心：物理文件与逻辑快照流（FuFuReFS）共用同一套超限/二进制判定、解码与输出块语义。
    /// 只读取可定位的流并把位置归零；严格 UTF-8 的解码异常上抛，由调用方决定兼容代码页回退策略。
    /// </summary>
    internal static GrepFileResult ScanStream(Stream stream, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct, bool strict = true, Encoding? fallbackEncoding = null)
    {
        if (!stream.CanSeek) return GrepFileResult.Skip();
        stream.Position = 0;
        var size = stream.Length;
        if (size > options.FileLimit) return GrepFileResult.OfOversize(size);
        if (size == 0 && startAfter == 0) return GrepFileResult.Empty;
        if (GrepMatcher.IsBinary(stream)) return GrepFileResult.OfBinary(size);

        // 逻辑快照 / 内存流常见大小 <= 256 KiB：直接走零 LOH 快速通道
        if (strict && fallbackEncoding is null && stream is MemoryStream ms &&
            ms.TryGetBuffer(out ArraySegment<byte> seg) && seg.Array is not null && size <= int.MaxValue)
        {
            using var scratch = new Scratch();
            var raw = seg.AsSpan(0, (int)size);
            if (!TextFileEncoding.HasWideBom(raw))
            {
                var bomOffset = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                var body = raw[bomOffset..];
                if (body.Length == 0)
                    return startAfter > 0 ? new GrepFileResult { CursorInvalid = true } : GrepFileResult.Empty;
                var isAscii = Ascii.IsValid(body);
                if (!isAscii && !Utf8.IsValid(body))
                    throw new DecoderFallbackException("Invalid UTF-8 byte sequence in logical stream.");
                if (!matcher.Multiline && !matcher.Invert && startAfter == 0)
                    return ScanSingleUtf8Segment(body, isAscii, seg.Array, (int)size, matcher, options, stop, ct, scratch,
                        hasStandaloneCrCheck: true);
            }
        }

        return ScanStreamCore(stream, size, matcher, options, startAfter, stop, ct, strict, fallbackEncoding);
    }

    private static GrepFileResult ScanStreamCore(Stream stream, long size, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct, bool strict, Encoding? fallbackEncoding = null)
    {
        if (size > options.FileLimit) return GrepFileResult.OfOversize(size);
        stream.Position = 0;
        if (GrepMatcher.IsBinary(stream)) return GrepFileResult.OfBinary(size);
        var encoding = strict ? GrepMatcher.StrictUtf8 : (fallbackEncoding ?? GrepMatcher.LaxUtf8);
        return ScanStreamDecodedText(stream, size, matcher, options, startAfter, stop, ct, encoding);
    }

    private static GrepFileResult ScanStreamDecodedText(Stream stream, long size, GrepMatcher matcher, in GrepScanOptions options,
        int startAfter, Func<bool> stop, CancellationToken ct, Encoding encoding)
    {
        stream.Position = 0;
        // 缓冲 <= 16 KiB 以保持 StreamReader char[] 低于 85 KB LOH 阈值（消除每文件 LOH 分配）
        var bufferSize = (int)Math.Clamp(size, 1024, 16 * 1024);
        using var reader = new StreamReader(stream, encoding,
            detectEncodingFromByteOrderMarks: true, bufferSize, leaveOpen: true);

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
