using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 共享文本编码检测、无损解码与 BOM/行尾保持辅助：
/// <c>read_file</c>、<c>write_file</c>、<c>edit_file</c> 与 <c>grep_search</c> 共用同一套 UTF-8/UTF-16/UTF-32/GB18030/GBK/Windows-1252 语义。
/// </summary>
internal static class TextFileEncoding
{
    private static int _codePagesRegistered;

    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    internal static readonly UTF8Encoding Utf8NoBomStrict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);
    internal static readonly UTF8Encoding Utf8BomStrict = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    internal static readonly UnicodeEncoding Utf16LeBom = new(bigEndian: false, byteOrderMark: true);
    internal static readonly UnicodeEncoding Utf16LeBomStrict = new(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    internal static readonly UnicodeEncoding Utf16BeBom = new(bigEndian: true, byteOrderMark: true);
    internal static readonly UnicodeEncoding Utf16BeBomStrict = new(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
    internal static readonly UTF32Encoding Utf32LeBom = new(bigEndian: false, byteOrderMark: true);
    internal static readonly UTF32Encoding Utf32LeBomStrict = new(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
    internal static readonly UTF32Encoding Utf32BeBom = new(bigEndian: true, byteOrderMark: true);
    internal static readonly UTF32Encoding Utf32BeBomStrict = new(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);

    internal static void EnsureCodePagesRegistered()
    {
        if (Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    internal static bool HasWideBom(ReadOnlySpan<byte> bytes) =>
        (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) ||
        (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF) ||
        (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) ||
        (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF);

    internal static Encoding? DetectBomEncoding(ReadOnlySpan<byte> bytes)
    {
        // 先检查 4 字节 UTF-32 BOM，避免 UTF-32 LE (FF FE 00 00) 被误判为 UTF-16 LE (FF FE)。
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            return Utf32LeBom;
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return Utf32BeBom;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Utf8Bom;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Utf16LeBom;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Utf16BeBom;
        return null;
    }

    internal static string DescribeEncodingName(Encoding encoding) => encoding.CodePage switch
    {
        65001 when encoding.Preamble.Length > 0 => "UTF-8 BOM",
        65001 => "UTF-8",
        1200 => "UTF-16 LE BOM",
        1201 => "UTF-16 BE BOM",
        12000 => "UTF-32 LE BOM",
        12001 => "UTF-32 BE BOM",
        54936 => "GB18030",
        936 => "GBK",
        1252 => "Windows-1252",
        _ => string.IsNullOrEmpty(encoding.WebName) ? $"CP{encoding.CodePage}" : encoding.WebName,
    };

    /// <summary>尝试将完整文件字节流无损解码为文本并识别原编码（含 BOM / UTF-8 / GB18030 / GBK / ANSI）。</summary>
    internal static (string Text, Encoding Encoding)? TryDecode(byte[] bytes)
    {
        try
        {
            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
                return (Utf32LeBomStrict.GetString(bytes, 4, bytes.Length - 4), Utf32LeBom);
            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                return (Utf32BeBomStrict.GetString(bytes, 4, bytes.Length - 4), Utf32BeBom);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return (Utf8BomStrict.GetString(bytes, 3, bytes.Length - 3), Utf8Bom);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return (Utf16LeBomStrict.GetString(bytes, 2, bytes.Length - 2), Utf16LeBom);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return (Utf16BeBomStrict.GetString(bytes, 2, bytes.Length - 2), Utf16BeBom);
            if (bytes.AsSpan().Contains((byte)0))
                return null;
            return (Utf8NoBomStrict.GetString(bytes), Utf8NoBom);
        }
        catch (DecoderFallbackException)
        {
            if (DetectBomEncoding(bytes) is not null || bytes.AsSpan().Contains((byte)0))
                return null;
            return TryDecodeFallbackCodePage(bytes);
        }
    }

    internal static (string Text, Encoding Encoding)? TryDecodeFallbackCodePage(ReadOnlySpan<byte> bytes)
    {
        EnsureCodePagesRegistered();

        var ansiCp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        var candidates = new List<int>(6);
        if (ansiCp is 932 or 949 or 950) candidates.Add(ansiCp);
        candidates.Add(54936); // GB18030（兼容 GBK 且无损覆盖全 Unicode）
        candidates.Add(936);
        if (ansiCp is > 0 and not (65001 or 1200 or 1201 or 12000 or 12001) && !candidates.Contains(ansiCp))
            candidates.Add(ansiCp);
        if (!candidates.Contains(1252))
            candidates.Add(1252);

        foreach (var cp in candidates)
        {
            Encoding strict;
            try
            {
                strict = Encoding.GetEncoding(cp, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch (ArgumentException)
            {
                continue;
            }
            catch (NotSupportedException)
            {
                continue;
            }

            if (strict.IsSingleByte && ContainsSuspiciousControlByte(bytes))
                continue;

            try
            {
                var decoded = strict.GetString(bytes);
                var roundtrip = strict.GetBytes(decoded);
                if (bytes.SequenceEqual(roundtrip))
                    return (decoded, strict);
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    internal static bool ContainsSuspiciousControlByte(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or (byte)'\v' or 0x1B))
                return true;
        }
        return false;
    }

    internal static (byte[] Bytes, Encoding ActualEncoding, bool UpgradedToUtf8) EncodeWithPreamble(
        string content, Encoding encoding, bool includePreamble = true)
    {
        var actualEncoding = encoding;
        var text = content;
        if (includePreamble && encoding.Preamble.Length > 0 && text.StartsWith('\uFEFF'))
            text = text[1..];

        byte[] preamble = includePreamble ? actualEncoding.Preamble.ToArray() : [];
        try
        {
            var bodyCount = actualEncoding.GetByteCount(text);
            var bytes = new byte[preamble.Length + bodyCount];
            if (preamble.Length > 0) preamble.CopyTo(bytes, 0);
            actualEncoding.GetBytes(text, bytes.AsSpan(preamble.Length));
            return (bytes, actualEncoding, false);
        }
        catch (EncoderFallbackException) when (encoding.CodePage != Utf8NoBom.CodePage)
        {
            var body = content.StartsWith('\uFEFF') ? content[1..] : content;
            return (Utf8NoBom.GetBytes(body), Utf8NoBom, true);
        }
    }

    internal static int TrimTrailingIncompleteUtf8(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.Length;
        if (end == 0) return 0;
        var back = Math.Min(4, end);
        for (var i = 1; i <= back; i++)
        {
            var b = bytes[end - i];
            if (b < 0x80) return end;
            if ((b & 0xC0) == 0xC0)
            {
                var expected = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2;
                return i < expected ? end - i : end;
            }
        }
        return end;
    }

    internal static int TrimTrailingIncompleteDbcs(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return 0;
        var trailingHigh = 0;
        for (var i = bytes.Length - 1; i >= 0 && bytes[i] >= 0x80; i--) trailingHigh++;
        return (trailingHigh & 1) == 1 ? bytes.Length - 1 : bytes.Length;
    }

    internal static int TrimTrailingIncompleteBomChars(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        if (encoding.CodePage == Utf8Bom.CodePage) return TrimTrailingIncompleteUtf8(bytes);
        if (encoding.CodePage is 1200 or 1201) return bytes.Length & ~1;
        if (encoding.CodePage is 12000 or 12001) return bytes.Length & ~3;
        return bytes.Length;
    }

    /// <summary>采样检测大文件流式读取使用的严格解码器；含未识别控制字节/乱码或 NUL 时返回 null。</summary>
    internal static async Task<Encoding?> DetectStreamingEncodingAsync(string path, int sampleBytesLimit, CancellationToken ct)
    {
        var buffer = new byte[sampleBytesLimit];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        var sample = buffer.AsSpan(0, read);
        if (sample.Length == 0) return Utf8NoBomStrict;

        var bom = DetectBomEncoding(sample);
        if (bom is not null)
        {
            try
            {
                var strictBom = StrictForBom(bom);
                var len = TrimTrailingIncompleteBomChars(sample, bom);
                if (len > bom.Preamble.Length)
                    strictBom.GetString(sample[bom.Preamble.Length..len]);
                return strictBom;
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        if (sample.Contains((byte)0)) return null;

        try
        {
            var utf8Len = TrimTrailingIncompleteUtf8(sample);
            Utf8NoBomStrict.GetString(sample[..utf8Len]);
            return Utf8NoBomStrict;
        }
        catch (DecoderFallbackException)
        {
            var dbcsLen = TrimTrailingIncompleteDbcs(sample);
            return TryDecodeFallbackCodePage(sample[..dbcsLen])?.Encoding;
        }
    }

    internal static Encoding StrictForBom(Encoding bomEncoding) => bomEncoding.CodePage switch
    {
        1200 => Utf16LeBomStrict,
        1201 => Utf16BeBomStrict,
        12000 => Utf32LeBomStrict,
        12001 => Utf32BeBomStrict,
        65001 => Utf8BomStrict,
        _ => Utf8NoBomStrict,
    };
}
