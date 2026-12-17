using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.Core.Reading;

namespace FuFuCode.Fui;

internal enum PasteSegmentKind
{
    Text,
    LocalPath,
    DataImage
}

internal sealed record PasteSegment(
    PasteSegmentKind Kind,
    string RawText,
    string? ResolvedPath = null,
    bool IsDirectory = false,
    string? LineSelector = null,
    string? PageSelector = null,
    string? DataMimeType = null,
    string? Base64Data = null);

internal sealed record SmartPasteAnalysis(
    string SanitizedText,
    IReadOnlyList<PasteSegment> Segments,
    int StrippedInvisibleCount,
    bool HasEntities,
    string FormatBadge);

internal sealed record HtmlPasteResult(
    string Markdown,
    bool ShouldPreferOverPlainText,
    int InlineImageCount);

/// <summary>
/// Smart ingestion pipeline modeled on OMP (html-paste + typed mentions), Claude Code
/// (invisible-char spoofing strip + paste-kind classification), and Pi (path normalization).
/// Extracts local files, directories, line/page slices, Markdown local images, and inline
/// <c>data:image/...;base64,...</c> payloads <em>in place</em> inside mixed prose instead of
/// falling back to raw address strings whenever text surrounds a path.
/// </summary>
internal static partial class SmartPasteRouter
{
    private const int MaxDataImageBase64Chars = 14 * 1024 * 1024;

    private static readonly HashSet<string> NonAutoAttachBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".msp", ".mst", ".com", ".scr", ".cpl", ".drv", ".ocx",
        ".mui", ".cat", ".lnk", ".appx", ".msix", ".appxbundle", ".msixbundle",
        ".so", ".dylib", ".elf", ".pdb", ".obj", ".lib", ".a", ".o"
    };

    internal static bool IsNonAutoAttachablePath(string fullPath, bool isDirectory)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(fullPath)) return false;
        if (OperatingSystem.IsWindows() &&
            fullPath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            return true;
        var ext = Path.GetExtension(fullPath);
        return ext.Length > 0 && NonAutoAttachBinaryExtensions.Contains(ext);
    }

    [GeneratedRegex(@"!\[([^\]]*)\]\(([^)\r\n]+)\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex(@"data:image/(png|jpeg|jpg|webp|gif|bmp|tiff|avif|heic|heif|x-icon|svg\+xml);base64,([A-Za-z0-9+/=\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DataImageUriRegex();

    [GeneratedRegex(@"file:///[A-Za-z]:[/\\][^\s""'<>（）【】《》」]+|file://[^\s""'<>（）【】《》」]+", RegexOptions.IgnoreCase)]
    private static partial Regex FileUriRegex();

    // Matches Windows drive paths (C:\... or C:/...) or UNC paths (\\server\share\...).
    [GeneratedRegex(@"(?:[A-Za-z]:[\\/]|\\\\[^\\\s""'<>（）【】《》」]+[\\/])[^\s""'<>（）【】《》」\r\n]+")]
    private static partial Regex WindowsRootedPathRegex();

    // Matches WSL (/mnt/c/...) or MSYS/Git Bash (/c/...) paths on Windows.
    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])/(?:mnt/[a-zA-Z]|[a-zA-Z])/[^\s""'<>（）【】《》」\r\n]+")]
    private static partial Regex UnixDrivePathRegex();

    // Matches POSIX absolute (/dir/file) or home-relative (~/file) paths in prose on Linux/macOS.
    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])(?:~/|/[^\s/""'<>（）【】《》」]+/)[^\s""'<>（）【】《》」\r\n]*")]
    private static partial Regex PosixProsePathRegex();

    // Matches PowerShell call syntax dropped by Windows Terminal: & 'C:\path with spaces\a.png' or & "C:\..."
    [GeneratedRegex(@"(?:^|(?<=[\s,;(（【《「]))&\s*(?:""([^""\r\n]+)""|'([^'\r\n]+)')")]
    private static partial Regex PowerShellDropRegex();

    // Matches explicit quoted strings: "...", '...', <...>, “...”, ‘...’
    [GeneratedRegex(@"""([^""\r\n]{2,1024})""|'([^'\r\n]{2,1024})'|<([^<>\r\n]{2,1024})>|\u201c([^\u201c\u201d\r\n]{2,1024})\u201d|\u2018([^\u2018\u2019\r\n]{2,1024})\u2019")]
    private static partial Regex QuotedTokenRegex();

    // Line range suffix: :42, :10-30, :10+5, :-20, :1-3,8, #L42, #L10-L30, #L10-30
    [GeneratedRegex(@"^(?<base>.+?)(?<sel>(?::(?:\d+(?:-\d+|\+\d+)?(?:,\d+(?:-\d+|\+\d+)?)*|-\d+))|(?:#L\d+(?:-L?\d+)?))$", RegexOptions.IgnoreCase)]
    private static partial Regex LineSelectorRegex();

    // PDF page selector suffix: ?pages=1-5, ?page=3, #page=3, :p1-5
    [GeneratedRegex(@"^(?<base>.+?\.pdf)(?<sel>(?:\?pages?=\d+(?:-\d+)?(?:,\d+(?:-\d+)?)*)|(?:#page=\d+)|(?::p\d+(?:-\d+)?(?:,\d+(?:-\d+)?)*))$", RegexOptions.IgnoreCase)]
    private static partial Regex PdfPageSelectorRegex();

    [GeneratedRegex(@"^(?:\d{4}[-/]\d{2}[-/]\d{2}[T ]\d{2}:\d{2}:\d{2}|\[(?:ERROR|WARN|INFO|DEBUG|TRACE|FATAL)\]|Traceback \(most recent call last\):|\s+at\s+[\w.$<>]+\(|(?:Start|End)\s+Time\s*:|Executing process\b|Process return value\s*:|Exit\s*Code\s*:|0x[0-9A-Fa-f]{8}\s*:|\s*-\s*(?:FileName|Arguments)\s*:)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex LogLineRegex();

    [GeneratedRegex(@"\b(?:SELECT|INSERT\s+INTO|UPDATE\s+\w+\s+SET|DELETE\s+FROM|CREATE\s+TABLE|ALTER\s+TABLE|WITH\s+\w+\s+AS)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlKeywordRegex();

    [GeneratedRegex(@"<script\b[^>]*>[\s\S]*?</script>|<style\b[^>]*>[\s\S]*?</style>|<noscript\b[^>]*>[\s\S]*?</noscript>|<template\b[^>]*>[\s\S]*?</template>", RegexOptions.IgnoreCase)]
    private static partial Regex IgnoredHtmlBlocksRegex();

    [GeneratedRegex(@"<!--[\s\S]*?-->")]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*(?:""([^""]+)""|'([^']+)')[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlImgRegex();

    [GeneratedRegex(@"<a\b[^>]*\bhref\s*=\s*(?:""([^""]+)""|'([^']+)')[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAnchorRegex();

    [GeneratedRegex(@"<h([1-6])\b[^>]*>([\s\S]*?)</h\1>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlHeadingRegex();

    [GeneratedRegex(@"<pre\b[^>]*>([\s\S]*?)</pre>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlPreRegex();

    [GeneratedRegex(@"<code\b[^>]*>([\s\S]*?)</code>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlCodeRegex();

    [GeneratedRegex(@"<(?:strong|b)\b[^>]*>([\s\S]*?)</(?:strong|b)>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBoldRegex();

    [GeneratedRegex(@"<(?:em|i)\b[^>]*>([\s\S]*?)</(?:em|i)>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlItalicRegex();

    [GeneratedRegex(@"<(?:del|s|strike)\b[^>]*>([\s\S]*?)</(?:del|s|strike)>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlStrikeRegex();

    [GeneratedRegex(@"<blockquote\b[^>]*>([\s\S]*?)</blockquote>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlQuoteRegex();

    [GeneratedRegex(@"<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTableRegex();

    [GeneratedRegex(@"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTrRegex();

    [GeneratedRegex(@"<t[hd]\b[^>]*>([\s\S]*?)</t[hd]>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlCellRegex();

    [GeneratedRegex(@"<li\b[^>]*>([\s\S]*?)</li>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLiRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBrRegex();

    [GeneratedRegex(@"</?(?:p|div|section|article|header|footer|ul|ol|hr|figure|figcaption)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockTagRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyHtmlTagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessNewlinesRegex();

    /// <summary>
    /// Strips invisible prompt-injection characters (Unicode bidi overrides/isolates, zero-width
    /// invisibles outside emoji ZWJ sequences, soft hyphens, BOM, and Unicode tag block U+E0000..U+E007F).
    /// </summary>
    internal static string StripInvisibleSpoofing(string text, out int removedCount)
    {
        removedCount = 0;
        if (string.IsNullOrEmpty(text)) return text;

        var needsClean = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsSuspiciousInvisible(rune.Value))
            {
                needsClean = true;
                break;
            }
        }
        if (!needsClean) return text;

        var runes = text.EnumerateRunes().ToArray();
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < runes.Length; i++)
        {
            var cp = runes[i].Value;
            if (cp == 0x200D) // ZWJ: keep inside compound emoji sequences (e.g. 👩‍💻)
            {
                var betweenEmoji = i > 0 && i + 1 < runes.Length &&
                                   IsLikelyEmoji(runes[i - 1].Value) && IsLikelyEmoji(runes[i + 1].Value);
                if (betweenEmoji)
                {
                    sb.Append(runes[i]);
                    continue;
                }
                removedCount++;
                continue;
            }
            if (IsSuspiciousInvisible(cp))
            {
                removedCount++;
                continue;
            }
            sb.Append(runes[i]);
        }
        return sb.ToString();
    }

    private static bool IsSuspiciousInvisible(int cp) =>
        cp is 0x00AD or 0x061C or 0x180E or 0x200B or 0x200C or 0x200D or 0x200E or 0x200F
            or (>= 0x202A and <= 0x202E)
            or 0x2060 or 0x2061 or 0x2062 or 0x2063 or 0x2064
            or (>= 0x2066 and <= 0x206F)
            or 0xFEFF
            or (>= 0xE0000 and <= 0xE007F);

    private static bool IsLikelyEmoji(int cp) =>
        cp >= 0x1F000 || cp is (>= 0x2600 and <= 0x27BF) or 0xFE0F;

    /// <summary>
    /// Returns true if the clipboard's plain text is empty or merely a trivial image filename / URL fallback
    /// produced alongside a real clipboard bitmap (e.g. copying an image in a browser or chat app).
    /// </summary>
    internal static bool IsTrivialImageTextCompanion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Length > 300) return false;
        if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return true;
        if ((trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            !trimmed.Contains(' '))
        {
            var q = trimmed.IndexOfAny(['?', '#']);
            var pathPart = q >= 0 ? trimmed[..q] : trimmed;
            return ImageFormats.MimeForPath(pathPart) is not null;
        }
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            TryParseFileUri(trimmed, out var uriLocalPath))
            return ImageFormats.MimeForPath(uriLocalPath) is not null;
        var unquoted = trimmed.Trim('"', '\'', '<', '>');
        return ImageFormats.MimeForPath(unquoted) is not null && !File.Exists(unquoted);
    }

    /// <summary>
    /// Converts a Windows <c>CF_HTML</c> fragment to clean Markdown while preserving inline
    /// <c>data:image/...;base64,...</c> URIs so <see cref="AnalyzePaste"/> turns them into image chips.
    /// Returns <see cref="HtmlPasteResult.ShouldPreferOverPlainText"/> = false for plain IDE code copies
    /// so exact indentation from <c>CF_UNICODETEXT</c> wins.
    /// </summary>
    internal static HtmlPasteResult ConvertHtmlClipboard(FuiClipboardHtml clip)
    {
        var raw = clip.Html;
        if (string.IsNullOrWhiteSpace(raw)) return new("", false, 0);

        var html = IgnoredHtmlBlocksRegex().Replace(raw, "");
        html = HtmlCommentRegex().Replace(html, "");

        var inlineImages = 0;
        var hasRichMarkup = false;

        // Detect semantic rich elements (tables, headings, lists, links, blockquotes, inline data images).
        if (HtmlTableRegex().IsMatch(html) || HtmlHeadingRegex().IsMatch(html) ||
            HtmlLiRegex().IsMatch(html) || HtmlQuoteRegex().IsMatch(html))
            hasRichMarkup = true;

        var preBlocks = new List<string>();
        html = HtmlPreRegex().Replace(html, m =>
        {
            var inner = HtmlBrRegex().Replace(m.Groups[1].Value, "\n");
            inner = WebUtility.HtmlDecode(AnyHtmlTagRegex().Replace(inner, ""));
            var idx = preBlocks.Count;
            preBlocks.Add($"\n```\n{inner.Trim('\r', '\n')}\n```\n");
            return $"\u0001PRE{idx}\u0002";
        });

        html = HtmlImgRegex().Replace(html, m =>
        {
            var src = WebUtility.HtmlDecode((m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim());
            if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && src.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
            {
                inlineImages++;
                hasRichMarkup = true;
                return $"\n{src}\n";
            }
            if (src.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseFileUri(src, out var localImg) && File.Exists(localImg))
                {
                    hasRichMarkup = true;
                    return $"\n{src}\n";
                }
                return "";
            }
            return "";
        });

        html = HtmlTableRegex().Replace(html, m =>
        {
            var rows = new List<string[]>();
            foreach (Match tr in HtmlTrRegex().Matches(m.Groups[1].Value))
            {
                var cells = new List<string>();
                foreach (Match td in HtmlCellRegex().Matches(tr.Groups[1].Value))
                {
                    var text = CollapseInlineWhitespace(WebUtility.HtmlDecode(AnyHtmlTagRegex().Replace(
                        HtmlBrRegex().Replace(td.Groups[1].Value, " "), "")));
                    cells.Add(text.Replace("|", "\\|", StringComparison.Ordinal));
                }
                if (cells.Count > 0) rows.Add([.. cells]);
            }
            if (rows.Count == 0) return "";
            var cols = rows.Max(r => r.Length);
            var sb = new StringBuilder("\n");
            for (var r = 0; r < rows.Count; r++)
            {
                sb.Append('|');
                for (var c = 0; c < cols; c++)
                    sb.Append(' ').Append(c < rows[r].Length ? rows[r][c] : "").Append(" |");
                sb.Append('\n');
                if (r == 0)
                {
                    sb.Append('|');
                    for (var c = 0; c < cols; c++) sb.Append(" --- |");
                    sb.Append('\n');
                }
            }
            return sb.Append('\n').ToString();
        });

        html = HtmlHeadingRegex().Replace(html, m =>
        {
            var level = Math.Clamp(m.Groups[1].Value[0] - '0', 1, 6);
            var inner = CollapseInlineWhitespace(StripTagsAndDecode(m.Groups[2].Value));
            return inner.Length == 0 ? "" : $"\n{new string('#', level)} {inner}\n\n";
        });

        html = HtmlAnchorRegex().Replace(html, m =>
        {
            var href = WebUtility.HtmlDecode((m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim());
            var label = CollapseInlineWhitespace(StripTagsAndDecode(m.Groups[3].Value));
            if (string.IsNullOrEmpty(label)) return href;
            if (string.IsNullOrEmpty(href) || href.StartsWith('#') ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(label, href, StringComparison.OrdinalIgnoreCase))
                return label;
            hasRichMarkup = true;
            return $"[{label}]({href})";
        });

        html = HtmlCodeRegex().Replace(html, m =>
        {
            var inner = WebUtility.HtmlDecode(AnyHtmlTagRegex().Replace(m.Groups[1].Value, ""));
            return inner.Contains('\n') ? $"\n```\n{inner}\n```\n" : $"`{inner}`";
        });

        html = HtmlBoldRegex().Replace(html, m =>
        {
            var inner = StripTagsAndDecode(m.Groups[1].Value).Trim();
            return inner.Length == 0 ? "" : $"**{inner}**";
        });
        html = HtmlItalicRegex().Replace(html, m =>
        {
            var inner = StripTagsAndDecode(m.Groups[1].Value).Trim();
            return inner.Length == 0 ? "" : $"*{inner}*";
        });
        html = HtmlStrikeRegex().Replace(html, m =>
        {
            var inner = StripTagsAndDecode(m.Groups[1].Value).Trim();
            return inner.Length == 0 ? "" : $"~~{inner}~~";
        });
        html = HtmlQuoteRegex().Replace(html, m =>
        {
            var inner = StripTagsAndDecode(HtmlBrRegex().Replace(m.Groups[1].Value, "\n")).Trim();
            if (inner.Length == 0) return "";
            var quoted = string.Join('\n', inner.Split('\n').Select(l => "> " + l.Trim()));
            return $"\n{quoted}\n\n";
        });
        html = HtmlLiRegex().Replace(html, m =>
        {
            var inner = CollapseInlineWhitespace(StripTagsAndDecode(HtmlBrRegex().Replace(m.Groups[1].Value, " ")));
            return inner.Length == 0 ? "" : $"\n- {inner}";
        });
        html = HtmlBrRegex().Replace(html, "\n");
        html = HtmlBlockTagRegex().Replace(html, "\n");
        html = WebUtility.HtmlDecode(AnyHtmlTagRegex().Replace(html, ""));

        for (var i = 0; i < preBlocks.Count; i++)
            html = html.Replace($"\u0001PRE{i}\u0002", preBlocks[i], StringComparison.Ordinal);

        html = html.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        html = ExcessNewlinesRegex().Replace(html, "\n\n").Trim();

        // Only prefer CF_HTML over CF_UNICODETEXT when it actually adds images or rich structure.
        // Plain IDE syntax-colored <div><span> code snippets have neither, so plain text keeps fidelity.
        var prefer = html.Length > 0 && (inlineImages > 0 || hasRichMarkup);
        return new(html, prefer, inlineImages);
    }

    private static string StripTagsAndDecode(string s) =>
        WebUtility.HtmlDecode(AnyHtmlTagRegex().Replace(s, ""));

    private static string CollapseInlineWhitespace(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        var inWs = false;
        foreach (var ch in s.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWs) { sb.Append(' '); inWs = true; }
            }
            else
            {
                sb.Append(ch);
                inWs = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Normalizes a single candidate local path token (stripping quotes, angle brackets, PowerShell
    /// <c>&amp;</c>, <c>file://</c>, <c>~</c>, WSL <c>/mnt/c/</c>, MSYS <c>/c/</c>, backslash-escaped spaces,
    /// and optional line/page range suffixes). Returns true only when the resolved file or directory exists.
    /// </summary>
    internal static bool TryResolveLocalReference(
        string raw,
        string projectRoot,
        out string fullPath,
        out bool isDirectory,
        out string? lineSelector,
        out string? pageSelector,
        bool allowRelative = true)
    {
        fullPath = "";
        isDirectory = false;
        lineSelector = null;
        pageSelector = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var candidate = raw.Trim();
        for (var pass = 0; pass < 2 && candidate.Length > 0; pass++)
        {
            var unwrapped = false;
            if (candidate.StartsWith('&') && candidate.Length > 1 &&
                (char.IsWhiteSpace(candidate[1]) || candidate[1] is '\'' or '"' or '\u2018' or '\u201c'))
            {
                candidate = candidate[1..].TrimStart();
                unwrapped = true;
            }
            if (candidate.Length >= 2 &&
                ((candidate[0] == '"' && candidate[^1] == '"') ||
                 (candidate[0] == '\'' && candidate[^1] == '\'') ||
                 (candidate[0] == '<' && candidate[^1] == '>') ||
                 (candidate[0] == '`' && candidate[^1] == '`') ||
                 (candidate[0] == '\u201c' && candidate[^1] == '\u201d') ||
                 (candidate[0] == '\u2018' && candidate[^1] == '\u2019')))
            {
                candidate = candidate[1..^1].Trim();
                unwrapped = true;
            }
            if (!unwrapped) break;
        }
        if (candidate.Length == 0) return false;
        if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        // First try resolving the exact path before splitting optional suffixes (protects literal ':'/'#' names).
        if (TryMapExisting(candidate, projectRoot, allowRelative, out fullPath, out isDirectory))
            return true;

        // Try splitting PDF page selector (?pages=1-5, #page=3, :p1-5).
        var pdfMatch = PdfPageSelectorRegex().Match(candidate);
        if (pdfMatch.Success &&
            TryMapExisting(pdfMatch.Groups["base"].Value, projectRoot, allowRelative, out fullPath, out isDirectory) &&
            !isDirectory)
        {
            pageSelector = NormalizePageSelector(pdfMatch.Groups["sel"].Value);
            return true;
        }

        // Try splitting line selector (:42, :10-30, :10+5, :-20, :1-3,8, #L10-L30).
        var lineMatch = LineSelectorRegex().Match(candidate);
        if (lineMatch.Success &&
            TryMapExisting(lineMatch.Groups["base"].Value, projectRoot, allowRelative, out fullPath, out isDirectory) &&
            !isDirectory)
        {
            lineSelector = NormalizeLineSelector(lineMatch.Groups["sel"].Value);
            return true;
        }

        return false;
    }

    internal static string NormalizeLineSelector(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("#L", StringComparison.OrdinalIgnoreCase))
        {
            var body = s[2..].Replace("-L", "-", StringComparison.OrdinalIgnoreCase);
            return ":" + body;
        }
        return s.StartsWith(':') ? s : ":" + s;
    }

    internal static string NormalizePageSelector(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("?pages=", StringComparison.OrdinalIgnoreCase)) return "?pages=" + s[7..];
        if (s.StartsWith("?page=", StringComparison.OrdinalIgnoreCase)) return "?pages=" + s[6..];
        if (s.StartsWith("#page=", StringComparison.OrdinalIgnoreCase)) return "?pages=" + s[6..];
        if (s.StartsWith(":p", StringComparison.OrdinalIgnoreCase)) return "?pages=" + s[2..];
        return s;
    }

    private static bool TryMapExisting(string raw, string projectRoot, bool allowRelative,
        out string fullPath, out bool isDirectory)
    {
        fullPath = "";
        isDirectory = false;
        var val = raw.Trim();
        if (val.Length == 0 || val.IndexOfAny(['\0', '\r', '\n']) >= 0) return false;

        // Ignore slash/bang commands unless it's a valid drive/WSL/MSYS path or exists as directory/file.
        if (val.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseFileUri(val, out var parsedUriPath)) return false;
            val = parsedUriPath;
        }
        else if (val == "~" || val.StartsWith("~/", StringComparison.Ordinal) || val.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return false;
            val = val.Length == 1
                ? home
                : Path.Combine(home, val[2..]
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar));
        }
        else if (OperatingSystem.IsWindows())
        {
            if (val.StartsWith('/') && val.Contains('\\'))
                val = UnescapePosixShellPath(val);
            val = ConvertWindowsForeignPath(val);
        }

        if (OperatingSystem.IsWindows() && val.Length == 2 && char.IsAsciiLetter(val[0]) && val[1] == ':')
            val += '\\';

        if (TryProbeFs(val, projectRoot, allowRelative, out fullPath, out isDirectory))
            return true;

        // Handle shell backslash-escaped characters from terminal drag-and-drop (e.g. /tmp/my\ file\ \(1\).png).
        if (val.Contains('\\'))
        {
            var unescaped = OperatingSystem.IsWindows()
                ? val.Replace("\\ ", " ", StringComparison.Ordinal)
                : UnescapePosixShellPath(val);
            if (!string.Equals(unescaped, val, StringComparison.Ordinal) &&
                TryProbeFs(unescaped, projectRoot, allowRelative, out fullPath, out isDirectory))
                return true;
        }

        // Handle percent-encoded paths pasted outside file://.
        if (val.Contains('%'))
        {
            try
            {
                var decoded = Uri.UnescapeDataString(val);
                if (!string.Equals(decoded, val, StringComparison.Ordinal) &&
                    TryProbeFs(decoded, projectRoot, allowRelative, out fullPath, out isDirectory))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException) { }
        }

        return false;
    }

    private static string UnescapePosixShellPath(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[i + 1];
                if (next is ' ' or '\'' or '"' or '\\' or '(' or ')' or '[' or ']' or '{' or '}' or '&' or ';' or '$' or '#' or '~' or '*' or '?' or '!')
                {
                    sb.Append(next);
                    i++;
                    continue;
                }
            }
            sb.Append(value[i]);
        }
        return sb.ToString();
    }

    internal static string ConvertWindowsForeignPath(string value) =>
        FuFuCode.Core.Backend.KernelPathResolver.ConvertWindowsForeignPath(value);

    /// <summary>
    /// Parses RFC 8089 and real-world <c>file://</c> URIs from CopyQ, Qt, browsers, PixPin, and Explorer:
    /// <c>file:///C:/path/a.png</c>, <c>file:///C:\path\a.png</c>, <c>file://localhost/C:/a.png</c>,
    /// malformed 2-slash <c>file://C:/a.png</c>, UNC <c>file://server/share/a.png</c>, percent-encoded UTF-8,
    /// and trailing <c>?query</c>/<c>#fragment</c>.
    /// </summary>
    internal static bool TryParseFileUri(string raw, out string localPath)
    {
        localPath = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim().Trim('"', '\'', '<', '>');
        if (!s.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return false;

        // Strip trailing query/fragment unless a literal file with that name exists.
        var qIdx = s.IndexOfAny(['?', '#']);
        if (qIdx >= 0) s = s[..qIdx];

        // Normalize Windows drive paths encoded with backslashes or only two slashes:
        // "file://C:/foo" or "file:///C:\foo" -> "file:///C:/foo".
        var afterScheme = s[7..];
        if (afterScheme.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
            afterScheme = afterScheme[9..]; // keep leading '/'
        if (OperatingSystem.IsWindows())
        {
            if (afterScheme.Length >= 2 && char.IsAsciiLetter(afterScheme[0]) && afterScheme[1] == ':')
                s = "file:///" + afterScheme.Replace('\\', '/');
            else if (afterScheme.Length >= 3 && afterScheme[0] == '/' && char.IsAsciiLetter(afterScheme[1]) && afterScheme[2] == ':')
                s = "file://" + afterScheme.Replace('\\', '/');
        }

        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            var path = uri.LocalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                localPath = path;
                return true;
            }
        }

        // Fallback for unescaped characters (e.g. unencoded brackets/spaces/CJK in Qt/CopyQ URIs).
        try
        {
            var decoded = Uri.UnescapeDataString(afterScheme);
            if (OperatingSystem.IsWindows())
            {
                if (decoded.Length >= 3 && decoded[0] == '/' && char.IsAsciiLetter(decoded[1]) && decoded[2] == ':')
                    decoded = decoded[1..];
                else if (!decoded.StartsWith("//", StringComparison.Ordinal) &&
                         decoded.Length >= 2 && !(char.IsAsciiLetter(decoded[0]) && decoded[1] == ':') &&
                         !decoded.StartsWith('/'))
                    decoded = @"\\" + decoded;
                decoded = decoded.Replace('/', '\\');
            }
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                localPath = decoded;
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException) { }

        return false;
    }

    /// <summary>
    /// Parses clipboard <c>text/uri-list</c>, <c>x-special/gnome-copied-files</c>, or <c>UniformResourceLocator</c>
    /// payloads into local file/directory paths. Skips comments (<c>#</c>), GNOME <c>copy</c>/<c>cut</c> headers,
    /// and non-file URLs (<c>http://</c>/<c>https://</c>).
    /// </summary>
    internal static List<string> ParseFileUriList(string text, int maxEntries)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text) || maxEntries <= 0) return result;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var firstLine = true;
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimEnd('\0');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (firstLine && (line.Equals("copy", StringComparison.OrdinalIgnoreCase) ||
                              line.Equals("cut", StringComparison.OrdinalIgnoreCase)))
            {
                firstLine = false;
                continue;
            }
            firstLine = false;

            string? path = null;
            if (TryParseFileUri(line, out var uriPath))
                path = uriPath;
            else if (Path.IsPathFullyQualified(line))
                path = line;

            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                result.Add(path);
                if (result.Count >= maxEntries) break;
            }
        }
        return result;
    }

    private static bool TryProbeFs(string path, string projectRoot, bool allowRelative,
        out string fullPath, out bool isDirectory)
    {
        fullPath = "";
        isDirectory = false;
        try
        {
            if (OperatingSystem.IsWindows() && path.Length >= 3 &&
                char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is not ('\\' or '/'))
                return false;
            var isRooted = Path.IsPathRooted(path);
            if (!isRooted && !allowRelative) return false;
            // On Windows, a bare "/help" has IsPathRooted == true (drive-relative root) — ignore single slash commands.
            if (OperatingSystem.IsWindows() && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal))
                return false;
            var candidate = isRooted
                ? Path.GetFullPath(path)
                : string.IsNullOrWhiteSpace(projectRoot)
                    ? ""
                    : Path.GetFullPath(path, projectRoot);
            if (candidate.Length == 0) return false;
            if (File.Exists(candidate))
            {
                // Reject unreadable NTFS reparse points such as Windows Store App Execution Aliases
                // (e.g. WindowsApps\winget.exe, IO_REPARSE_TAG_APPEXECLINK) or broken symlinks up front.
                if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                {
                    using var _ = File.Open(candidate, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                }
                fullPath = candidate;
                isDirectory = false;
                return true;
            }
            if (Directory.Exists(candidate))
            {
                // Avoid turning bare ".", "..", "/", "C:\", or bare UserProfile home into accidental auto-attachments.
                var trimmed = path.Trim().TrimEnd('/', '\\');
                if (trimmed is "" or "." or ".." or "~" || (trimmed.Length == 2 && trimmed[1] == ':'))
                    return false;
                var trimmedCand = Path.TrimEndingDirectorySeparator(candidate);
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home) &&
                    trimmedCand.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                    trimmed == "~")
                    return false;
                fullPath = candidate;
                isDirectory = true;
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Analyzes pasted text and splits it into plain-text runs and in-place attachable entities
    /// (files, directories, sliced code files, PDF page slices, Markdown local images, and inline
    /// <c>data:image/...;base64,...</c> blobs). Ignores fenced and inline code spans.
    /// </summary>
    internal static SmartPasteAnalysis AnalyzePaste(string rawText, string projectRoot, int maxEntities = ProjectFiles.MaxAttachments)
    {
        var sanitized = StripInvisibleSpoofing(rawText, out var stripped);
        var normalized = sanitized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var formatBadge = DetectPasteFormat(normalized);
        var trimmed = normalized.Trim();
        if (trimmed.Length == 0 || maxEntities <= 0)
            return new(normalized, [new(PasteSegmentKind.Text, normalized)], stripped, false, formatBadge);

        // Do not auto-hijack explicit slash/shell commands entered cleanly as whole pastes.
        // On Linux/macOS, absolute paths like /home/user/a.png contain a second '/' (or exist on disk) and must NOT be treated as slash commands.
        if ((trimmed.StartsWith('!') && !trimmed.StartsWith("![", StringComparison.Ordinal)) ||
            LooksLikeSlashCommandPaste(trimmed))
        {
            return new(normalized, [new(PasteSegmentKind.Text, normalized)], stripped, false, formatBadge);
        }

        // Fast path: whole paste is a single unquoted path containing spaces (e.g. "C:\My Docs\shot 1.png:10-20")
        // or newline-separated list of file/directory paths from Explorer "Copy as path".
        if (TryAnalyzePurePathLines(normalized, projectRoot, maxEntities, out var pureSegments))
            return new(normalized, pureSegments, stripped, true, formatBadge);

        // Skip mixed-prose path scanning inside huge log dumps / diffs to avoid randomly attaching every
        // stack-trace frame when the user pastes a 500-line error log (except inline data:image URIs!).
        var lineCount = CountLines(normalized);
        var allowProsePaths = normalized.Length <= 4096 && lineCount <= 20 && formatBadge is not ("Diff" or "Log" or "JSON");

        var codeSpans = FindCodeRanges(normalized);
        var matches = new List<(int Start, int End, PasteSegment Segment)>();

        bool Overlaps(int start, int end)
        {
            foreach (var (cs, ce) in codeSpans)
                if (start < ce && end > cs) return true;
            foreach (var m in matches)
                if (start < m.End && end > m.Start) return true;
            return false;
        }

        // 1. Inline data:image/...;base64,... URIs (always recognized outside code blocks, including HTML-paste output).
        if (normalized.Contains("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in DataImageUriRegex().Matches(normalized))
            {
                if (matches.Count >= maxEntities) break;
                if (Overlaps(m.Index, m.Index + m.Length)) continue;
                var rawB64 = m.Groups[2].Value.Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
                if (rawB64.Length is < 16 or > MaxDataImageBase64Chars) continue;
                var subtype = m.Groups[1].Value.ToLowerInvariant();
                var mime = subtype == "jpg" ? "image/jpeg" : $"image/{subtype}";
                matches.Add((m.Index, m.Index + m.Length, new(
                    PasteSegmentKind.DataImage, m.Value, DataMimeType: mime, Base64Data: rawB64)));
            }
        }

        if (allowProsePaths && matches.Count < maxEntities)
        {
            // 2. Markdown images ![alt](localPath)
            if (normalized.Contains("![", StringComparison.Ordinal))
            {
                foreach (Match m in MarkdownImageRegex().Matches(normalized))
                {
                    if (matches.Count >= maxEntities) break;
                    if (Overlaps(m.Index, m.Index + m.Length)) continue;
                    var target = m.Groups[2].Value.Trim();
                    if (TryResolveLocalReference(target, projectRoot, out var full, out var isDir, out var lSel, out var pSel) &&
                        !isDir && !IsNonAutoAttachablePath(full, isDir))
                    {
                        matches.Add((m.Index, m.Index + m.Length, new(
                            PasteSegmentKind.LocalPath, m.Value, full, false, lSel, pSel)));
                    }
                }
            }

            // 3. PowerShell dropped syntax: & 'C:\path with spaces\file.png'
            if (normalized.Contains('&'))
            {
                foreach (Match m in PowerShellDropRegex().Matches(normalized))
                {
                    if (matches.Count >= maxEntities) break;
                    if (Overlaps(m.Index, m.Index + m.Length)) continue;
                    var inner = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (TryResolveLocalReference(inner, projectRoot, out var full, out var isDir, out var lSel, out var pSel) &&
                        !IsNonAutoAttachablePath(full, isDir))
                    {
                        matches.Add((m.Index, m.Index + m.Length, new(
                            PasteSegmentKind.LocalPath, m.Value, full, isDir, lSel, pSel)));
                    }
                }
            }

            // 4. Quoted or angle-bracketed paths (supports spaces inside paths inside mixed sentences, plus smart quotes!)
            if (normalized.IndexOfAny(['"', '\'', '<', '\u201c', '\u2018']) >= 0)
            {
                foreach (Match m in QuotedTokenRegex().Matches(normalized))
                {
                    if (matches.Count >= maxEntities) break;
                    var start = m.Index;
                    // Include optional leading '@' (e.g. @"C:\My Docs\a.png" or @'notes.txt:1-10')
                    if (start > 0 && normalized[start - 1] == '@' && CanPrecededAtMention(normalized, start - 1))
                        start--;
                    if (Overlaps(start, m.Index + m.Length)) continue;
                    var inner = "";
                    for (var g = 1; g < m.Groups.Count; g++)
                    {
                        if (m.Groups[g].Success)
                        {
                            inner = m.Groups[g].Value;
                            break;
                        }
                    }
                    var allowRel = start < m.Index || inner.Contains('/') || inner.Contains('\\') || inner.Contains('.');
                    if (TryResolveLocalReference(inner, projectRoot, out var full, out var isDir, out var lSel, out var pSel, allowRel) &&
                        !IsNonAutoAttachablePath(full, isDir))
                    {
                        matches.Add((start, m.Index + m.Length, new(
                            PasteSegmentKind.LocalPath, normalized[start..(m.Index + m.Length)], full, isDir, lSel, pSel)));
                    }
                }
            }

            // 5. file:///... URIs inside prose
            if (normalized.Contains("file://", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Match m in FileUriRegex().Matches(normalized))
                {
                    if (matches.Count >= maxEntities) break;
                    var end = TrimTrailingPathPunctuation(normalized, m.Index, m.Index + m.Length);
                    if (Overlaps(m.Index, end)) continue;
                    var tok = normalized[m.Index..end];
                    if (TryResolveLocalReference(tok, projectRoot, out var full, out var isDir, out var lSel, out var pSel, allowRelative: false) &&
                        !IsNonAutoAttachablePath(full, isDir))
                    {
                        matches.Add((m.Index, end, new(PasteSegmentKind.LocalPath, tok, full, isDir, lSel, pSel)));
                    }
                }
            }

            // 6. Unquoted Windows rooted / UNC paths inside prose (including spaces, parens, and adjacent CJK!)
            if (normalized.Contains(":\\", StringComparison.Ordinal) ||
                normalized.Contains(":/", StringComparison.Ordinal) ||
                normalized.Contains("\\\\", StringComparison.Ordinal))
            {
                foreach (Match m in WindowsRootedPathRegex().Matches(normalized))
                {
                    if (matches.Count >= maxEntities) break;
                    var start = m.Index;
                    if (start > 0 && normalized[start - 1] == '@' && CanPrecededAtMention(normalized, start - 1))
                        start--;
                    if (TryResolveProsePathCandidate(normalized, m.Index, m.Index + m.Length, projectRoot,
                            out var matchedEnd, out var full, out var isDir, out var lSel, out var pSel) &&
                        !IsNonAutoAttachablePath(full, isDir))
                    {
                        if (Overlaps(start, matchedEnd)) continue;
                        matches.Add((start, matchedEnd, new(
                            PasteSegmentKind.LocalPath, normalized[start..matchedEnd], full, isDir, lSel, pSel)));
                    }
                }
            }

            // 7. WSL (/mnt/c/...) & MSYS (/c/...) paths on Windows; POSIX (/dir/file, ~/file) paths on Linux/macOS.
            if (normalized.Contains('/'))
            {
                var unixRegex = OperatingSystem.IsWindows() ? UnixDrivePathRegex() : PosixProsePathRegex();
                foreach (Match m in unixRegex.Matches(normalized))
                {
                    if (matches.Count >= maxEntities) break;
                    if (TryResolveProsePathCandidate(normalized, m.Index, m.Index + m.Length, projectRoot,
                            out var matchedEnd, out var full, out var isDir, out var lSel, out var pSel) &&
                        !IsNonAutoAttachablePath(full, isDir))
                    {
                        if (Overlaps(m.Index, matchedEnd)) continue;
                        matches.Add((m.Index, matchedEnd, new(
                            PasteSegmentKind.LocalPath, normalized[m.Index..matchedEnd], full, isDir, lSel, pSel)));
                    }
                }
            }
        }

        if (matches.Count == 0)
            return new(normalized, [new(PasteSegmentKind.Text, normalized)], stripped, false, formatBadge);

        matches.Sort((a, b) => a.Start.CompareTo(b.Start));
        var segments = new List<PasteSegment>(matches.Count * 2 + 1);
        var cursor = 0;
        foreach (var (start, end, seg) in matches)
        {
            if (start < cursor) continue;
            if (start > cursor)
                segments.Add(new(PasteSegmentKind.Text, normalized[cursor..start]));
            segments.Add(seg);
            cursor = end;
        }
        if (cursor < normalized.Length)
            segments.Add(new(PasteSegmentKind.Text, normalized[cursor..]));

        return new(normalized, segments, stripped, true, formatBadge);
    }

    private static bool TryAnalyzePurePathLines(string text, string projectRoot, int maxEntities, out List<PasteSegment> segments)
    {
        segments = [];
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 4096) return false;

        // Single line whole path (may contain unquoted spaces on Windows!)
        if (!trimmed.Contains('\n') &&
            TryResolveLocalReference(trimmed, projectRoot, out var singleFull, out var singleDir, out var singleLine, out var singlePage) &&
            !IsNonAutoAttachablePath(singleFull, singleDir))
        {
            segments.Add(new(PasteSegmentKind.LocalPath, trimmed, singleFull, singleDir, singleLine, singlePage));
            return true;
        }

        // Split by lines; if every non-empty line is one or more valid paths (quoted or space-separated), emit pure chips.
        var lines = trimmed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines.Length > maxEntities) return false;

        var parsed = new List<PasteSegment>(lines.Length);
        foreach (var line in lines)
        {
            if (parsed.Count >= maxEntities) return false;
            if (TryResolveLocalReference(line, projectRoot, out var full, out var isDir, out var lSel, out var pSel))
            {
                if (IsNonAutoAttachablePath(full, isDir)) return false;
                parsed.Add(new(PasteSegmentKind.LocalPath, line, full, isDir, lSel, pSel));
                continue;
            }
            // Try shell-style tokenizing on this line (e.g. multiple dropped quoted paths on one line).
            if (!TrySplitQuotedPathTokens(line, maxEntities - parsed.Count, out var tokens) || tokens.Count == 0)
                return false;
            foreach (var tok in tokens)
            {
                if (!TryResolveLocalReference(tok, projectRoot, out var tf, out var td, out var tl, out var tp) ||
                    IsNonAutoAttachablePath(tf, td))
                    return false;
                parsed.Add(new(PasteSegmentKind.LocalPath, tok, tf, td, tl, tp));
            }
        }
        if (parsed.Count == 0) return false;
        segments = parsed;
        return true;
    }

    private static bool TrySplitQuotedPathTokens(string line, int maxTokens, out List<string> tokens)
    {
        tokens = [];
        var i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            if (line[i] == '&' && i + 1 < line.Length &&
                (char.IsWhiteSpace(line[i + 1]) || line[i + 1] is '\'' or '"' or '\u2018' or '\u201c'))
            {
                i++;
                continue;
            }
            if (tokens.Count >= maxTokens) return false;
            if (line[i] is '"' or '\'' or '\u201c' or '\u2018')
            {
                var closeQuote = line[i] switch
                {
                    '\u201c' => '\u201d',
                    '\u2018' => '\u2019',
                    var q => q
                };
                i++;
                var start = i;
                while (i < line.Length && line[i] != closeQuote) i++;
                if (i >= line.Length) return false;
                var val = line[start..i].Trim();
                i++;
                if (val.Length > 0) tokens.Add(val);
            }
            else
            {
                var start = i;
                while (i < line.Length && !char.IsWhiteSpace(line[i]))
                {
                    if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] == ' ') i += 2;
                    else i++;
                }
                var val = line[start..i].Trim();
                if (val.Length > 0) tokens.Add(val);
            }
        }
        return tokens.Count > 0;
    }

    private static bool TryResolveProsePathCandidate(
        string text, int start, int initialEnd, string projectRoot,
        out int matchedEnd, out string fullPath, out bool isDirectory,
        out string? lineSelector, out string? pageSelector)
    {
        var candidateEnd = TrimTrailingPathPunctuation(text, start, initialEnd);
        if (TryResolveWithTrailingCjkTrim(text, start, candidateEnd, projectRoot,
                out matchedEnd, out fullPath, out isDirectory, out lineSelector, out pageSelector))
            return true;

        // Extend across spaces on the same line for unquoted paths containing spaces or balanced parens
        // (e.g. "看下 C:\Program Files (x86)\MyApp\Kubai 这个目录"), probing bounded token boundaries longest-first.
        var lineEnd = text.IndexOf('\n', start);
        if (lineEnd < 0) lineEnd = text.Length;
        var scanLimit = Math.Min(lineEnd, start + 320);
        if (scanLimit <= initialEnd) return false;

        var cuts = new List<int>(8);
        var spacesSeen = 0;
        var i = initialEnd;
        while (i < scanLimit)
        {
            var ch = text[i];
            if (ch is '"' or '\'' or '`' or '<' or '>' or '（' or '）' or '【' or '】' or '《' or '》' or '「' or '」' or '『' or '』' or '\u201c' or '\u201d' or '\u2018' or '\u2019' or '\r')
                break;
            if (ch == ' ' || ch == '\t')
            {
                if (i > initialEnd) cuts.Add(i);
                while (i < scanLimit && text[i] is ' ' or '\t') i++;
                spacesSeen++;
                if (spacesSeen > 8 || i >= scanLimit) break;
                // Stop before a new drive/UNC/URL token starts on the same line.
                if ((text[i] is '\\' && i + 1 < scanLimit && text[i + 1] == '\\') ||
                    (char.IsAsciiLetter(text[i]) && i + 2 < scanLimit && text[i + 1] == ':' && text[i + 2] is '\\' or '/'))
                    break;
                continue;
            }
            i++;
        }
        if (i > initialEnd && (cuts.Count == 0 || cuts[^1] != i)) cuts.Add(i);

        for (var c = cuts.Count - 1; c >= 0; c--)
        {
            var rawCut = TrimTrailingPathPunctuation(text, start, cuts[c]);
            if (rawCut <= initialEnd && cuts[c] <= initialEnd) continue;
            if (TryResolveWithTrailingCjkTrim(text, start, rawCut, projectRoot,
                    out matchedEnd, out fullPath, out isDirectory, out lineSelector, out pageSelector))
                return true;
        }
        return false;
    }

    internal static bool TryResolveWithTrailingCjkTrim(
        string text, int start, int maxEnd, string projectRoot,
        out int matchedEnd, out string fullPath, out bool isDirectory,
        out string? lineSelector, out string? pageSelector,
        bool allowRelative = false)
    {
        matchedEnd = maxEnd;
        if (TryResolveLocalReference(text[start..maxEnd], projectRoot, out fullPath, out isDirectory,
                out lineSelector, out pageSelector, allowRelative))
            return true;

        // Backtrack across trailing CJK/punctuation characters in case prose immediately follows the path
        // (e.g. "看下C:\tmp\shot.png这个报错" or "@Kubai这个目录").
        var end = maxEnd;
        var steps = 0;
        while (end > start + (allowRelative ? 1 : 3) && steps < 48)
        {
            var prev = text[end - 1];
            if (!IsCjkOrFullWidth(prev) && !IsTrailingPunctuation(prev)) break;
            end--;
            steps++;
            if (TryResolveLocalReference(text[start..end], projectRoot, out fullPath, out isDirectory,
                    out lineSelector, out pageSelector, allowRelative))
            {
                matchedEnd = end;
                return true;
            }
        }
        return false;
    }

    internal static bool CanPrecededAtMention(string text, int atIndex)
    {
        if (atIndex <= 0) return true;
        var prev = text[atIndex - 1];
        if (char.IsWhiteSpace(prev)) return true;
        // Reject email-like tokens such as foo@bar.com, a.b_c+1@host
        if (char.IsAsciiLetterOrDigit(prev) || prev is '.' or '_' or '%' or '+' or '-')
            return false;
        // Allow Chinese/CJK text and opening/CJK punctuation right before '@'
        return IsCjkOrFullWidth(prev) || prev is '(' or '[' or '{' or '<' or ',' or ';' or ':' or '"' or '\'' or '/' or '\\' or '“' or '‘';
    }

    internal static int TrimTrailingPathPunctuation(string text, int start, int end)
    {
        while (end > start && IsTrailingPunctuation(text[end - 1]) &&
               ImageFormats.MimeForPath(text[start..end]) is null)
        {
            // Keep matching ')' inside path tokens such as "C:\dir(v2)" when parens are balanced.
            if (text[end - 1] == ')')
            {
                var balance = 0;
                for (var k = start; k < end; k++)
                {
                    if (text[k] == '(') balance++;
                    else if (text[k] == ')') balance--;
                }
                if (balance >= 0) break;
            }
            end--;
        }
        return end;
    }

    internal static bool IsTrailingPunctuation(char ch) =>
        ch is ',' or ';' or '.' or ':' or '!' or '?' or ')' or ']' or '}' or '>' or '"' or '\''
            or '。' or '，' or '、' or '；' or '：' or '！' or '？' or '）' or '】' or '》' or '」' or '”' or '’';

    internal static bool IsCjkOrFullWidth(char ch) =>
        ch is (>= '\u3000' and <= '\u303F')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uF900' and <= '\uFAFF')
            or (>= '\uFF00' and <= '\uFFEF');

    internal static List<(int Start, int End)> FindCodeRanges(string text)
    {
        var ranges = new List<(int Start, int End)>();
        var i = 0;
        var lineStart = true;
        while (i < text.Length)
        {
            if (lineStart && i + 2 < text.Length && text[i] == '`' && text[i + 1] == '`' && text[i + 2] == '`')
            {
                var start = i;
                while (i < text.Length && text[i] != '\n') i++;
                if (i < text.Length) i++;
                while (i < text.Length)
                {
                    if (i + 2 < text.Length && text[i] == '`' && text[i + 1] == '`' && text[i + 2] == '`')
                    {
                        while (i < text.Length && text[i] != '\n') i++;
                        break;
                    }
                    while (i < text.Length && text[i] != '\n') i++;
                    if (i < text.Length) i++;
                }
                ranges.Add((start, i));
                lineStart = true;
                continue;
            }
            if (text[i] == '`')
            {
                var start = i;
                var ticks = 0;
                while (i < text.Length && text[i] == '`') { ticks++; i++; }
                var close = FindClosingTicks(text, i, ticks);
                if (close >= 0)
                {
                    ranges.Add((start, close + ticks));
                    i = close + ticks;
                    lineStart = false;
                    continue;
                }
                lineStart = false;
                continue;
            }
            lineStart = text[i] == '\n';
            i++;
        }
        return ranges;
    }

    private static int FindClosingTicks(string text, int from, int count)
    {
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] == '\n') return -1;
            if (text[i] != '`') continue;
            var run = 0;
            while (i + run < text.Length && text[i + run] == '`') run++;
            if (run == count) return i;
            i += run - 1;
        }
        return -1;
    }

    /// <summary>Detects a short semantic badge for a pasted text block (Diff / JSON / XML / Log / CSV / SQL / URL / 代码 / 文本).</summary>
    internal static string DetectPasteFormat(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return "文本";
        if (!trimmed.Contains('\n') &&
            (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
            !trimmed.Contains(' '))
            return "URL";

        if (trimmed.Contains("diff --git ", StringComparison.Ordinal) ||
            (trimmed.Contains("\n--- ", StringComparison.Ordinal) && trimmed.Contains("\n+++ ", StringComparison.Ordinal)) ||
            (trimmed.StartsWith("--- ", StringComparison.Ordinal) && trimmed.Contains("\n+++ ", StringComparison.Ordinal)) ||
            trimmed.Contains("\n@@ -", StringComparison.Ordinal))
            return "Diff";

        if (((trimmed[0] == '{' && trimmed[^1] == '}') || (trimmed[0] == '[' && trimmed[^1] == ']')) &&
            trimmed.Length <= 256 * 1024)
        {
            try
            {
                using var _ = JsonDocument.Parse(trimmed);
                return "JSON";
            }
            catch (JsonException) { }
        }

        if (trimmed[0] == '<' && trimmed[^1] == '>' && trimmed.Contains("</", StringComparison.Ordinal))
            return trimmed.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Contains("<div", StringComparison.OrdinalIgnoreCase)
                ? "HTML" : "XML";

        if (LogLineRegex().Matches(trimmed[..Math.Min(trimmed.Length, 4096)]).Count >= 2)
            return "Log";

        if (SqlKeywordRegex().IsMatch(trimmed[..Math.Min(trimmed.Length, 1024)]))
            return "SQL";

        var lines = trimmed.Split('\n');
        if (lines.Length >= 3)
        {
            var firstCommas = lines[0].Count(c => c == ',');
            if (firstCommas >= 2 && lines.Skip(1).Take(4).All(l => l.Length == 0 || Math.Abs(l.Count(c => c == ',') - firstCommas) <= 1))
                return "CSV";
            var firstTabs = lines[0].Count(c => c == '\t');
            if (firstTabs >= 2 && lines.Skip(1).Take(4).All(l => l.Length == 0 || l.Count(c => c == '\t') == firstTabs))
                return "TSV";
        }

        return "文本";
    }

    private static bool LooksLikeSlashCommandPaste(string trimmed)
    {
        if (!trimmed.StartsWith('/')) return false;
        if (OperatingSystem.IsWindows())
            return ConvertWindowsForeignPath(trimmed) == trimmed;
        if (trimmed.Contains('\n')) return false;
        var ws = trimmed.IndexOfAny([' ', '\t']);
        var first = ws < 0 ? trimmed : trimmed[..ws];
        if (first.IndexOf('/', 1) >= 0) return false;
        return !File.Exists(first) && !Directory.Exists(first);
    }

    private static int CountLines(string text)
    {
        var count = 1;
        foreach (var ch in text) if (ch == '\n') count++;
        return count;
    }

    /// <summary>Parses a Windows <c>CF_HTML</c> byte payload (UTF-8 headers + fragment slice).</summary>
    internal static FuiClipboardHtml? ParseCfHtmlBytes(byte[] rawBytes)
    {
        if (rawBytes.Length == 0) return null;
        var full = Encoding.UTF8.GetString(rawBytes);
        var headerEnd = Math.Min(full.Length, 512);
        var header = full[..headerEnd];
        int startFrag = ParseCfHtmlOffset(header, "StartFragment:");
        int endFrag = ParseCfHtmlOffset(header, "EndFragment:");
        string? sourceUrl = ParseCfHtmlValue(header, "SourceURL:");

        if (startFrag >= 0 && endFrag > startFrag && endFrag <= rawBytes.Length)
        {
            var fragment = Encoding.UTF8.GetString(rawBytes, startFrag, endFrag - startFrag);
            return new(fragment, sourceUrl);
        }
        var markerStart = full.IndexOf("<!--StartFragment-->", StringComparison.OrdinalIgnoreCase);
        var markerEnd = full.IndexOf("<!--EndFragment-->", StringComparison.OrdinalIgnoreCase);
        if (markerStart >= 0 && markerEnd > markerStart)
        {
            var s = markerStart + "<!--StartFragment-->".Length;
            return new(full[s..markerEnd], sourceUrl);
        }
        var lt = full.IndexOf('<');
        return lt >= 0 ? new(full[lt..], sourceUrl) : null;
    }

    private static int ParseCfHtmlOffset(string header, string key)
    {
        var value = ParseCfHtmlValue(header, key);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
    }

    private static string? ParseCfHtmlValue(string header, string key)
    {
        var idx = header.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var start = idx + key.Length;
        var end = header.IndexOfAny(['\r', '\n'], start);
        var raw = (end < 0 ? header[start..] : header[start..end]).Trim();
        return raw.Length == 0 ? null : raw;
    }
}
