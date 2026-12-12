using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace FuFuCode.Core.Backend;

/// <summary>grep_search 的三种输出形态：content 返回命中行；另两种只汇总文件，省 token。</summary>
internal enum GrepOutputMode { Content, FilesWithMatches, Count }

/// <summary>
/// grep_search 的匹配选项，语义对齐 ripgrep：大小写默认敏感，<c>word</c>/<c>line</c> 约束命中边界，
/// <c>invert</c> 反选，<c>onlyMatching</c> 一行多处时逐处输出。
/// </summary>
internal readonly record struct GrepQuery(string Pattern, bool IgnoreCase, bool Literal, bool Multiline,
    bool Invert = false, bool OnlyMatching = false, bool MatchWord = false, bool MatchWholeLine = false);

/// <summary>
/// 匹配核心：把 <see cref="GrepQuery"/> 编译成字面量比较或正则（<see cref="RegexOptions.NonBacktracking"/> 优先），
/// 提供逐行与整段两种命中枚举以及节选格式化。并行扫描、尾页回放与聚合计数共用同一份语义——
/// 不再有"预筛一套、正式扫描另一套"的双实现漂移（那正是只有假阳性才安全的脆弱假设）。
/// </summary>
internal sealed class GrepMatcher
{
    /// <summary>单行展示上限：超出按窗口节选，长行不会撑爆一次检索的输出预算。</summary>
    internal const int ExcerptChars = 512;

    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static readonly UTF8Encoding LaxUtf8 = new(false, false);

    private readonly string _pattern;
    private readonly StringComparison _comparison;
    private readonly Regex? _regex;
    private readonly bool _word, _wholeLine;

    public bool Invert { get; }
    public bool OnlyMatching { get; }
    public bool Multiline { get; }

    /// <exception cref="ArgumentException">正则无效。</exception>
    public GrepMatcher(GrepQuery query)
    {
        Multiline = query.Multiline;
        Invert = query.Invert;
        OnlyMatching = query.OnlyMatching;
        _word = query.MatchWord;
        _wholeLine = query.MatchWholeLine;
        // 多行模式按整文件匹配：统一换行为 \n，模式里的 \r\n 同样归一。
        _pattern = query.Multiline ? NormalizeNewlines(query.Pattern) : query.Pattern;
        _comparison = query.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!query.Literal && query.Pattern.AsSpan().IndexOfAny(@"\.^$|?*+()[]{}") >= 0)
            _regex = CreateRegex(query.Pattern, query.IgnoreCase, query.Multiline);
    }

    /// <summary>
    /// 先用 NonBacktracking（线性时间，不会灾难性回溯），模式用到它不支持的反向引用、环视等构造时回退到
    /// 回溯引擎 + 5 秒匹配超时。
    /// </summary>
    internal static Regex CreateRegex(string pattern, bool ignoreCase, bool multiline)
    {
        var options = (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant;
        if (multiline) options |= RegexOptions.Multiline | RegexOptions.Singleline;
        try
        {
            return new Regex(pattern, options | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, options, TimeSpan.FromSeconds(5));
        }
    }

    internal static string NormalizeNewlines(string text) =>
        text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;

    /// <summary>收集当前行要输出的命中行：普通模式一行一处，only_matching 一行逐处，反选输出整行。</summary>
    public void CollectRows(string line, List<string> rows)
    {
        if (Invert)
        {
            if (!TryFind(line, 0, out _, out _)) rows.Add(ContextExcerpt(line));
            return;
        }
        if (!OnlyMatching)
        {
            if (TryFind(line, 0, out var index, out var length)) rows.Add(MatchExcerpt(line, index, length));
            return;
        }
        for (var at = 0; at <= line.Length && TryFind(line, at, out var found, out var foundLength);)
        {
            rows.Add(MatchText(line, found, foundLength));
            at = found + Math.Max(foundLength, 1);
        }
    }

    /// <summary>
    /// 从 <paramref name="startAt"/> 起找第一处满足 word/line 约束的匹配（rg 的 <c>-w</c>/<c>-x</c>）。
    /// 字面量模式下不满足约束时按 +1 步进：按模式长度步进会跳过与前一处重叠的合法命中。
    /// </summary>
    public bool TryFind(ReadOnlySpan<char> line, int startAt, out int index, out int length)
    {
        index = length = 0;
        if (_regex is null)
        {
            var from = startAt;
            while (from + _pattern.Length <= line.Length)
            {
                var offset = line[from..].IndexOf(_pattern, _comparison);
                if (offset < 0) return false;
                var at = from + offset;
                if (Accept(line, at, _pattern.Length)) { index = at; length = _pattern.Length; return true; }
                from = at + 1;
            }
            return false;
        }
        foreach (var match in _regex.EnumerateMatches(line[startAt..]))
        {
            var at = startAt + match.Index;
            if (Accept(line, at, match.Length)) { index = at; length = match.Length; return true; }
        }
        return false;
    }

    private bool Accept(ReadOnlySpan<char> text, int index, int length)
    {
        if (_wholeLine && (index != 0 || length != text.Length)) return false;
        if (!_word) return true;
        if (index > 0 && IsWordChar(text[index - 1])) return false;
        var end = index + length;
        return end >= text.Length || !IsWordChar(text[end]);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// 整段文本上满足 word/line 约束的全部匹配（多行模式）。被边界拒绝的匹配按 +1 步进：
    /// 按模式长度步进会跳过与前一处重叠的合法命中。已接受的匹配按长度步进（与 rg 一样不重叠输出）。
    /// </summary>
    public IEnumerable<(int Index, int Length)> Matches(string text)
    {
        if (_regex is null)
        {
            var at = text.IndexOf(_pattern, _comparison);
            while (at >= 0)
            {
                if (Accept(text.AsSpan(), at, _pattern.Length))
                {
                    yield return (at, _pattern.Length);
                    at = Advance(text, at + _pattern.Length);
                }
                else
                {
                    at = Advance(text, at + 1);
                }
            }
            yield break;
        }
        var from = 0;
        while (from <= text.Length)
        {
            var match = _regex.Match(text, from);
            if (!match.Success) yield break;
            if (Accept(text.AsSpan(), match.Index, match.Length))
            {
                yield return (match.Index, match.Length);
                from = match.Index + Math.Max(match.Length, 1);
            }
            else
            {
                from = match.Index + 1;
            }
        }
    }

    private int Advance(string text, int from) =>
        from >= text.Length ? -1 : text.IndexOf(_pattern, from, _comparison);

    /// <summary>聚合模式：files_with_matches 首个命中即停；count 统计命中行数。</summary>
    public int CountLines(TextReader reader, GrepOutputMode mode, CancellationToken ct)
    {
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            var hit = TryFind(line, 0, out _, out _);
            if (Invert ? hit : !hit) continue;
            count++;
            if (mode == GrepOutputMode.FilesWithMatches) break;
        }
        return count;
    }

    /// <summary>多行模式计数：匹配处数（files_with_matches 首个即停）。</summary>
    public int CountMatches(string text, GrepOutputMode mode, CancellationToken ct)
    {
        var count = 0;
        foreach (var _ in Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            count++;
            if (mode == GrepOutputMode.FilesWithMatches) break;
        }
        return count;
    }

    internal static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var at = text.IndexOf('\n'); at >= 0 && at + 1 < text.Length; at = text.IndexOf('\n', at + 1))
            starts.Add(at + 1);
        return starts;
    }

    internal static int LineOf(List<int> starts, int index)
    {
        var found = starts.BinarySearch(index);
        return found >= 0 ? found + 1 : ~found;
    }

    internal static string LineText(string text, List<int> starts, int number)
    {
        var start = starts[number - 1];
        var end = number < starts.Count ? starts[number] - 1 : text.Length;
        if (end > start && end == text.Length && text[end - 1] == '\n') end--;
        return text[start..end];
    }

    internal static string ContextExcerpt(string text) => text.Length <= ExcerptChars ? text : Slice(text, 0, ExcerptChars) + "…";

    internal static string MatchExcerpt(string text, int index, int length)
    {
        if (text.Length <= ExcerptChars) return text;
        if (length > ExcerptChars)
            return Slice(text, index, ExcerptChars / 2) + "…" + Slice(text, index + length - ExcerptChars / 2, ExcerptChars / 2) + " [长匹配已节选]";
        var start = Math.Clamp(index - (ExcerptChars - length) / 2, 0, text.Length - ExcerptChars);
        return (start > 0 ? "…" : "") + Slice(text, start, ExcerptChars) + (start + ExcerptChars < text.Length ? "…" : "");
    }

    /// <summary>rg <c>-o</c> 的行文本：只给匹配本身，超长时截断并标记。</summary>
    internal static string MatchText(string text, int index, int length) =>
        length <= ExcerptChars ? text.Substring(index, length) : Slice(text, index, ExcerptChars) + "…";

    private static string Slice(string text, int start, int length)
    {
        var end = start + length;
        if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start--;
        if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end++;
        return text[start..end];
    }

    /// <summary>流首块（≤8 KiB）含 NUL 且不是 UTF-16/32 BOM 文本即二进制，与 read_file 口径一致。</summary>
    internal static bool IsBinary(FileStream stream)
    {
        Span<byte> buffer = stackalloc byte[8192];
        var read = stream.Read(buffer);
        return read > 0 && IsBinaryContent(buffer[..read]);
    }

    private static bool IsBinaryContent(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return false;
        // UTF-16 LE/BE 与 UTF-8 BOM 都是合法文本，即使后续字节含 NUL。
        if (buffer.Length >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF))) return false;
        if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) return false;
        // UTF-32 BE（00 00 FE FF）不以 UTF-16 BOM 开头，单独识别。
        if (buffer.Length >= 4 && buffer[0] == 0 && buffer[1] == 0 && buffer[2] == 0xFE && buffer[3] == 0xFF) return false;
        return buffer.IndexOf((byte)0) >= 0;
    }
}
