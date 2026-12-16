using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 从 .NET 正则表达式静态提取的“必要条件”预过滤计划（绝不产生假阴性）：
/// 1) 必含字面量/多分支字面量合取（例如 <c>[A-Za-z_]+Async\(</c> -> <c>["Async("]</c>，
///    <c>\b(class|record|struct|interface)\s+\w+</c> -> <c>["class","record","struct","interface"]</c>，
///    <c>\bCompute[A-Za-z]+X\b</c> -> <c>["Compute"] ∧ ["X"]</c>）；
/// 2) 无字面量但存在必含 ASCII 字符类（例如 <c>\d{4}</c> -> <c>['0'..'9']</c>）；
/// 3) 保守的“逐行整块安全”标志（不含 <c>.</c>/<c>\s</c>/<c>\W</c>/<c>\D</c>/<c>[^</c>/<c>^</c>/<c>$</c> 时
///    可直接在整段 UTF-16 缓冲上枚举匹配，与逐行 <c>ReadLine()</c> 结果数学等价）。
/// </summary>
internal sealed class RegexPrefilter
{
    internal readonly record struct AsciiLiteral(byte[] LowerOrExactUtf8, int RarestOffset, byte RarestLo, byte RarestHi, bool RarestIsLetter);

    public static readonly RegexPrefilter None = new([], null, null, null, null, lineBoundarySafe: false, allowRawAsciiIgnoreCase: false);

    /// <summary>合取中的每一组至少要命中一个字符串（通常主组 1 个，副组用于多锚点二次过滤）。</summary>
    public string[][] RequiredSets { get; }

    /// <summary>主组（或单一必含串）的原始字节描述（纯 ASCII 时可用于零解码预判）。</summary>
    public AsciiLiteral? PrimaryAscii { get; }

    /// <summary>当主组为多分支串集合（如 class|record|struct|interface）时的 AVX2 Teddy 多模式匹配器。</summary>
    public SearchValues<string>? PrimaryMultiChars { get; }

    /// <summary>除主组外的其余必含单串（纯 ASCII，逐块/逐行二次筛选用）。</summary>
    public AsciiLiteral[] SecondaryAscii { get; }

    /// <summary>当没有任何 ≥1 字符字面量、但存在必含单字节集（如 [0-9]）时的硬件预筛。</summary>
    public SearchValues<byte>? RequiredByteClass { get; }

    /// <summary>为真时模式不可能匹配或依赖 <c>\r</c>/<c>\n</c> 与行锚点，可在整块缓冲直接做正则枚举。</summary>
    public bool LineBoundarySafe { get; }

    /// <summary>在 <c>ignore_case: true</c> 下允许只扫纯 ASCII 缓冲（避开非 ASCII 字符如 Kelvin/LongS 的大小写折叠差异）。</summary>
    public bool AllowRawAsciiIgnoreCase { get; }

    public bool HasBytePrefilter => PrimaryAscii is not null || RequiredByteClass is not null;
    public bool HasCharPrefilter => PrimaryMultiChars is not null;

    private RegexPrefilter(string[][] requiredSets, AsciiLiteral? primaryAscii, SearchValues<string>? primaryMultiChars,
        AsciiLiteral[]? secondaryAscii, SearchValues<byte>? requiredByteClass, bool lineBoundarySafe, bool allowRawAsciiIgnoreCase)
    {
        RequiredSets = requiredSets;
        PrimaryAscii = primaryAscii;
        PrimaryMultiChars = primaryMultiChars;
        SecondaryAscii = secondaryAscii ?? [];
        RequiredByteClass = requiredByteClass;
        LineBoundarySafe = lineBoundarySafe;
        AllowRawAsciiIgnoreCase = allowRawAsciiIgnoreCase;
    }

    public static RegexPrefilter Build(string pattern, bool ignoreCase, bool multiline)
    {
        var lineSafe = !multiline && IsLineBoundarySafe(pattern);
        if (HasUnsupportedInlineDirectives(pattern))
            return new RegexPrefilter([], null, null, null, null, lineBoundarySafe: false, allowRawAsciiIgnoreCase: false);

        var sets = ExtractRequiredSets(pattern, ignoreCase);
        if (sets.Length == 0)
        {
            var rangeBytes = ExtractRequiredAsciiClass(pattern, ignoreCase);
            return new RegexPrefilter([], null, null, null, rangeBytes, lineSafe, allowRawAsciiIgnoreCase: true);
        }

        // 选择区分度最高的主集：单串最长者优先（且单字符排在长度 ≥2 之后），否则取最小多分支集合（多分支用 SearchValues<string>）。
        var primaryIndex = -1;
        var bestScore = int.MinValue;
        for (var i = 0; i < sets.Length; i++)
        {
            var group = sets[i];
            if (group.Length == 1 && IsAsciiString(group[0]))
            {
                var len = group[0].Length;
                var score = 1000 + Math.Min(len, 64) * 10 - (len == 1 && IsCommonAsciiByte((byte)group[0][0]) ? 500 : 0);
                if (score > bestScore) { bestScore = score; primaryIndex = i; }
            }
            else if (group.Length is >= 2 and <= 32)
            {
                var minLen = int.MaxValue;
                foreach (var s in group) if (s.Length < minLen) minLen = s.Length;
                var score = minLen >= 2 ? 500 + minLen * 8 - group.Length * 4 : 50 - group.Length;
                if (score > bestScore) { bestScore = score; primaryIndex = i; }
            }
        }

        if (primaryIndex < 0)
            return new RegexPrefilter(sets, null, null, null, ExtractRequiredAsciiClass(pattern, ignoreCase), lineSafe, allowRawAsciiIgnoreCase: true);

        var primaryGroup = sets[primaryIndex];
        AsciiLiteral? primaryAscii = null;
        SearchValues<string>? primaryMulti = null;
        if (primaryGroup.Length == 1)
        {
            primaryAscii = BuildAsciiLiteral(primaryGroup[0], ignoreCase);
        }
        else
        {
            var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            primaryMulti = SearchValues.Create(primaryGroup, cmp);
        }

        List<AsciiLiteral>? secondaries = null;
        for (var i = 0; i < sets.Length; i++)
        {
            if (i == primaryIndex) continue;
            if (sets[i].Length == 1 && IsAsciiString(sets[i][0]))
                (secondaries ??= []).Add(BuildAsciiLiteral(sets[i][0], ignoreCase));
        }

        return new RegexPrefilter(sets, primaryAscii, primaryMulti, secondaries?.ToArray(), requiredByteClass: null,
            lineSafe, allowRawAsciiIgnoreCase: true);
    }

    internal static AsciiLiteral BuildAsciiLiteral(string text, bool ignoreCase)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (ignoreCase)
        {
            for (var i = 0; i < bytes.Length; i++)
                if (bytes[i] is >= (byte)'A' and <= (byte)'Z') bytes[i] = (byte)(bytes[i] | 0x20);
        }

        var rarestOffset = 0;
        var bestRarity = int.MinValue;
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            var rarity = ByteRarityScore(b, ignoreCase);
            if (rarity > bestRarity) { bestRarity = rarity; rarestOffset = i; }
        }

        var rb = bytes[rarestOffset];
        if (ignoreCase && rb is >= (byte)'a' and <= (byte)'z')
            return new AsciiLiteral(bytes, rarestOffset, rb, (byte)(rb - 32), RarestIsLetter: true);
        return new AsciiLiteral(bytes, rarestOffset, rb, rb, RarestIsLetter: false);
    }

    internal static int IndexOfAsciiLiteral(ReadOnlySpan<byte> haystack, in AsciiLiteral needle, bool ignoreCase)
    {
        var pat = needle.LowerOrExactUtf8;
        if (!ignoreCase) return haystack.IndexOf(pat);
        if (pat.Length == 0) return 0;
        if (pat.Length > haystack.Length) return -1;

        var start = 0;
        var rarestOff = needle.RarestOffset;
        var lo = needle.RarestLo;
        var hi = needle.RarestHi;
        var patLen = pat.Length;
        while (start + patLen <= haystack.Length)
        {
            var searchStart = start + rarestOff;
            if (searchStart >= haystack.Length) return -1;
            var hit = needle.RarestIsLetter
                ? haystack[searchStart..].IndexOfAny(lo, hi)
                : haystack[searchStart..].IndexOf(lo);
            if (hit < 0) return -1;
            var candStart = searchStart + hit - rarestOff;
            if (candStart + patLen > haystack.Length) return -1;
            if (patLen == 1 || Ascii.EqualsIgnoreCase(haystack.Slice(candStart, patLen), pat))
                return candStart;
            start = candStart + 1;
        }
        return -1;
    }

    private static int ByteRarityScore(byte b, bool ignoreCase)
    {
        if (b >= 0x80) return 100;
        if (!ignoreCase && b is >= (byte)'A' and <= (byte)'Z') return 85;
        return b switch
        {
            (byte)'_' or (byte)'(' or (byte)')' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or
            (byte)'<' or (byte)'>' or (byte)':' or (byte)';' or (byte)'=' or (byte)'/' or (byte)'\\' or
            (byte)'@' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'^' or (byte)'&' or (byte)'*' => 95,
            (byte)'q' or (byte)'z' or (byte)'x' or (byte)'j' or (byte)'k' or (byte)'v' or (byte)'Q' or
            (byte)'Z' or (byte)'X' or (byte)'J' or (byte)'K' or (byte)'V' => 80,
            >= (byte)'0' and <= (byte)'9' => 70,
            (byte)' ' or (byte)'\t' or (byte)'e' or (byte)'t' or (byte)'a' or (byte)'o' or (byte)'i' or (byte)'n' or (byte)'s' => 10,
            _ => 45,
        };
    }

    private static bool IsCommonAsciiByte(byte b) =>
        b is (byte)' ' or (byte)'\t' or (byte)'e' or (byte)'t' or (byte)'a' or (byte)'o' or (byte)'i' or (byte)'n' or (byte)'s' or (byte)'r';

    internal static bool IsAsciiString(string text) => Ascii.IsValid(text);

    /// <summary>
    /// 确认模式仅在文本中无 <c>\r</c>/<c>\n</c> 语义歧义时可整体在整缓冲上枚举。
    /// 排除：<c>.</c>（CRLFs 上会吃 <c>\r</c>）、<c>\s</c>/<c>\W</c>/<c>\D</c>/<c>[^</c>（可能跨 <c>\n</c>）、<c>^</c>/<c>$</c>（CRLF 锚点差异）、环视与内联开关。
    /// </summary>
    private static bool IsLineBoundarySafe(string pattern)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\')
            {
                if (i + 1 >= pattern.Length) return false;
                var next = pattern[++i];
                if (next is 's' or 'W' or 'D' or 'n' or 'r' or 'f' or 'v' or 'p' or 'P' or 'A' or 'Z' or 'z' or 'G' or 'c')
                    return false;
                continue;
            }
            if (c == '[')
            {
                i++;
                if (i < pattern.Length && pattern[i] == '^') return false;
                if (i < pattern.Length && pattern[i] == ']') i++;
                while (i < pattern.Length && pattern[i] != ']')
                {
                    if (pattern[i] == '\\')
                    {
                        if (i + 1 >= pattern.Length) return false;
                        var esc = pattern[++i];
                        if (esc is 's' or 'W' or 'D' or 'n' or 'r' or 'f' or 'v' or 'p' or 'P' or 'c')
                            return false;
                    }
                    i++;
                }
                continue;
            }
            if (c == '(' && i + 1 < pattern.Length && pattern[i + 1] == '?') return false;
            if (c is '.' or '^' or '$') return false;
        }
        return true;
    }

    private static bool HasUnsupportedInlineDirectives(string pattern)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\') { i++; continue; }
            if (pattern[i] == '[')
            {
                i++;
                if (i < pattern.Length && pattern[i] == '^') i++;
                if (i < pattern.Length && pattern[i] == ']') i++;
                while (i < pattern.Length && pattern[i] != ']')
                {
                    if (pattern[i] == '\\') i++;
                    i++;
                }
                continue;
            }
            if (pattern[i] == '(' && i + 1 < pattern.Length && pattern[i + 1] == '?')
            {
                if (i + 2 >= pattern.Length) return true;
                var kind = pattern[i + 2];
                // 仅允许非捕获 ?:、命名 (?<name> / (?'name'、原子 (?>、注释 (?# 与环视 (?= / (?! / (?<= / (?<!
                if (kind is ':' or '>' or '#' or '=' or '!' or '<') continue;
                // (?i) / (?x) / (?m) / (?s) / (?n) 或条件 (?(...) 等改变局部上下文的指令直接稳妥回退
                return true;
            }
        }
        return false;
    }

    private static SearchValues<byte>? ExtractRequiredAsciiClass(string pattern, bool ignoreCase)
    {
        // 只在序列必含至少一次 \d 等单一窄 ASCII 字符集时提取：不追复杂分支。
        var pos = 0;
        var hasTopLevelAlt = false;
        var depth = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\') { i++; continue; }
            if (pattern[i] == '[')
            {
                i++;
                if (i < pattern.Length && pattern[i] == '^') i++;
                if (i < pattern.Length && pattern[i] == ']') i++;
                while (i < pattern.Length && pattern[i] != ']') { if (pattern[i] == '\\') i++; i++; }
                continue;
            }
            if (pattern[i] == '(') depth++;
            else if (pattern[i] == ')') depth = Math.Max(0, depth - 1);
            else if (pattern[i] == '|' && depth == 0) { hasTopLevelAlt = true; break; }
        }
        if (hasTopLevelAlt) return null;

        while (pos < pattern.Length)
        {
            if (pattern[pos] == '\\' && pos + 1 < pattern.Length && pattern[pos + 1] == 'd')
            {
                var after = pos + 2;
                if (!IsOptionalQuantifier(pattern, after))
                    return DigitsBytes;
            }
            if (pattern[pos] == '\\') pos += 2;
            else if (pattern[pos] == '[')
            {
                var start = pos + 1;
                var neg = start < pattern.Length && pattern[start] == '^';
                if (neg) start++;
                if (start < pattern.Length && pattern[start] == ']') start++;
                var close = start;
                while (close < pattern.Length && pattern[close] != ']')
                {
                    if (pattern[close] == '\\') close++;
                    close++;
                }
                if (!neg && !ignoreCase && close < pattern.Length && pattern.AsSpan(start, close - start).Equals("A-Z", StringComparison.Ordinal) &&
                    !IsOptionalQuantifier(pattern, close + 1))
                    return UpperAsciiBytes;
                pos = close + 1;
            }
            else if (pattern[pos] == '(')
            {
                // 跳过整组以免误把组内可选分支当成顶层必含
                pos++;
                var d = 1;
                while (pos < pattern.Length && d > 0)
                {
                    if (pattern[pos] == '\\') { pos += 2; continue; }
                    if (pattern[pos] == '(') d++;
                    else if (pattern[pos] == ')') d--;
                    pos++;
                }
            }
            else pos++;
        }
        return null;
    }

    private static readonly SearchValues<byte> DigitsBytes = SearchValues.Create("0123456789"u8);
    private static readonly SearchValues<byte> UpperAsciiBytes = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ"u8);

    private static string[][] ExtractRequiredSets(string pattern, bool ignoreCase)
    {
        var p = new Parser(pattern);
        var node = p.ParseAlternation();
        if (!p.AtEnd || node.Count == 0) return [];
        var list = new List<string[]>(node.Count);
        var seen = new HashSet<string>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var group in node)
        {
            if (group.Length == 0) continue;
            if (group.Length == 1 && seen.Add(group[0]))
                list.Add(group);
            else if (group.Length > 1)
                list.Add(group);
        }
        return list.ToArray();
    }

    private static bool IsOptionalQuantifier(string pattern, int pos)
    {
        if (pos >= pattern.Length) return false;
        return pattern[pos] switch
        {
            '*' or '?' => true,
            '{' => ParseBraceMinCount(pattern, pos) == 0,
            _ => false,
        };
    }

    private static int ParseBraceMinCount(string pattern, int pos)
    {
        var i = pos + 1;
        if (i >= pattern.Length || !char.IsAsciiDigit(pattern[i])) return -1;
        var val = 0;
        while (i < pattern.Length && char.IsAsciiDigit(pattern[i]))
        {
            val = Math.Min(1000, val * 10 + (pattern[i] - '0'));
            i++;
        }
        if (i < pattern.Length && pattern[i] == '}') return val;
        if (i < pattern.Length && pattern[i] == ',')
        {
            i++;
            while (i < pattern.Length && char.IsAsciiDigit(pattern[i])) i++;
            if (i < pattern.Length && pattern[i] == '}') return val;
        }
        return -1;
    }

    private struct Parser(string pattern)
    {
        private int _pos = 0;
        public readonly bool AtEnd => _pos >= pattern.Length;

        public List<string[]> ParseAlternation()
        {
            var first = ParseSequence();
            if (_pos >= pattern.Length || pattern[_pos] != '|')
                return first;

            var branches = new List<List<string[]>> { first };
            while (_pos < pattern.Length && pattern[_pos] == '|')
            {
                _pos++;
                branches.Add(ParseSequence());
            }

            // 所有分支都有至少一组必含串时，取每个分支各自最长/首选组的并集；只要有一支为空则整体无必含条件。
            var union = new List<string>(branches.Count * 2);
            var dedup = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in branches)
            {
                if (b.Count == 0) return [];
                var picked = PickBestGroup(b);
                foreach (var s in picked)
                {
                    if (union.Count >= 32) return [];
                    if (dedup.Add(s)) union.Add(s);
                }
            }
            return union.Count == 0 ? [] : [union.ToArray()];
        }

        private static string[] PickBestGroup(List<string[]> groups)
        {
            var best = groups[0];
            var bestLen = MinLen(best);
            for (var i = 1; i < groups.Count; i++)
            {
                var g = groups[i];
                var l = MinLen(g);
                if (l > bestLen || (l == bestLen && g.Length < best.Length))
                {
                    best = g;
                    bestLen = l;
                }
            }
            return best;

            static int MinLen(string[] arr)
            {
                var m = int.MaxValue;
                foreach (var s in arr) if (s.Length < m) m = s.Length;
                return m == int.MaxValue ? 0 : m;
            }
        }

        private List<string[]> ParseSequence()
        {
            var result = new List<string[]>();
            var literalRun = new StringBuilder();

            void FlushLiteral()
            {
                if (literalRun.Length > 0)
                {
                    result.Add([literalRun.ToString()]);
                    literalRun.Clear();
                }
            }

            while (_pos < pattern.Length)
            {
                var c = pattern[_pos];
                if (c is ')' or '|') break;

                // 原子要么产出单个固定字符、要么产出一组子分支必含约束、要么为“不可提纯原子”
                var hasLitChar = false;
                var litChar = '\0';
                List<string[]>? subGroups = null;
                var isZeroWidthAnchor = false;

                switch (c)
                {
                    case '\\':
                        if (!TryReadEscape(out hasLitChar, out litChar, out isZeroWidthAnchor))
                            return [];
                        break;
                    case '(':
                        if (!TryReadGroup(out subGroups, out isZeroWidthAnchor))
                            return [];
                        break;
                    case '[':
                        if (!TryReadCharClass(out hasLitChar, out litChar))
                            return [];
                        break;
                    case '^' or '$':
                        _pos++;
                        isZeroWidthAnchor = true;
                        break;
                    case '.':
                        _pos++;
                        break;
                    case '*' or '+' or '?' or '{':
                        // 孤立或非法量词前导直接中止提取以保稳妥
                        return [];
                    default:
                        _pos++;
                        if (c is '\r' or '\n')
                            break;
                        hasLitChar = true;
                        litChar = c;
                        break;
                }

                // 消费当前原子后面紧跟的量词（* / ? / + / {m,n} 及惰性 ? / 占有 + 修饰）
                var minRepeat = ConsumeQuantifier();
                if (minRepeat == 0)
                {
                    // 该原子可匹配 0 次：不能合入当前必含串，但前面已读过的固定前缀仍保留！
                    FlushLiteral();
                    continue;
                }

                if (isZeroWidthAnchor)
                {
                    FlushLiteral();
                    continue;
                }

                if (hasLitChar && minRepeat == 1)
                {
                    literalRun.Append(litChar);
                }
                else if (hasLitChar && minRepeat > 1)
                {
                    literalRun.Append(litChar);
                    FlushLiteral();
                }
                else
                {
                    FlushLiteral();
                    if (subGroups is { Count: > 0 })
                        result.AddRange(subGroups);
                }
            }

            FlushLiteral();
            return result;
        }

        private int ConsumeQuantifier()
        {
            if (_pos >= pattern.Length) return 1;
            int minRepeat;
            switch (pattern[_pos])
            {
                case '*':
                    _pos++;
                    minRepeat = 0;
                    break;
                case '?':
                    _pos++;
                    minRepeat = 0;
                    break;
                case '+':
                    _pos++;
                    minRepeat = 1;
                    break;
                case '{':
                    var parsed = ParseBraceMinCount(pattern, _pos);
                    if (parsed < 0) return 1;
                    var close = pattern.IndexOf('}', _pos + 1);
                    if (close < 0) return 1;
                    _pos = close + 1;
                    minRepeat = parsed;
                    break;
                default:
                    return 1;
            }
            // 量词后缀 ?（非贪婪）或 +（占有）
            if (_pos < pattern.Length && pattern[_pos] is '?' or '+') _pos++;
            return minRepeat;
        }

        private bool TryReadEscape(out bool hasLitChar, out char litChar, out bool isAnchor)
        {
            hasLitChar = false;
            litChar = '\0';
            isAnchor = false;
            _pos++; // skip '\'
            if (_pos >= pattern.Length) return false;
            var esc = pattern[_pos++];
            switch (esc)
            {
                case 'b' or 'B' or 'A' or 'Z' or 'z' or 'G':
                    isAnchor = true;
                    return true;
                case 'd' or 'D' or 'w' or 'W' or 's' or 'S':
                    return true; // 字符集原子：不产字面量但不中止整个序列！
                case 't':
                    hasLitChar = true; litChar = '\t'; return true;
                case 'r':
                case 'n':
                    // 多行模式会在解码后把 \r\n 归一为 \n，不把 \r/\n 并入原始字节跨行字面量，避免跳过 CRLF 命中。
                    return true;
                case 'f':
                    hasLitChar = true; litChar = '\f'; return true;
                case 'v':
                    hasLitChar = true; litChar = '\v'; return true;
                case 'a':
                    hasLitChar = true; litChar = '\a'; return true;
                case 'e':
                    hasLitChar = true; litChar = '\x1B'; return true;
                case 'x' when _pos + 2 <= pattern.Length &&
                              int.TryParse(pattern.AsSpan(_pos, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hx):
                    _pos += 2;
                    hasLitChar = true; litChar = (char)hx; return true;
                case 'u' when _pos + 4 <= pattern.Length &&
                              int.TryParse(pattern.AsSpan(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hu):
                    _pos += 4;
                    hasLitChar = true; litChar = (char)hu; return true;
                case '\\' or '.' or '^' or '$' or '|' or '?' or '*' or '+' or '(' or ')' or '[' or ']' or '{' or '}' or '/' or '-' or ' ' or ':' or ',' or '=' or '!' or '<' or '>' or '#' or '~' or '\'' or '"':
                    hasLitChar = true; litChar = esc; return true;
                case 'p' or 'P':
                    if (_pos < pattern.Length && pattern[_pos] == '{')
                    {
                        var close = pattern.IndexOf('}', _pos + 1);
                        if (close < 0) return false;
                        _pos = close + 1;
                        return true;
                    }
                    return false;
                default:
                    // 数字反向引用 \1..\99 或 \k / \c 等直接保守回退
                    if (char.IsAsciiDigit(esc) || esc is 'k' or 'c') return false;
                    hasLitChar = true; litChar = esc; return true;
            }
        }

        private bool TryReadCharClass(out bool hasLitChar, out char litChar)
        {
            hasLitChar = false;
            litChar = '\0';
            _pos++; // skip '['
            if (_pos >= pattern.Length) return false;
            var negated = pattern[_pos] == '^';
            if (negated) _pos++;
            if (_pos < pattern.Length && pattern[_pos] == ']') _pos++;
            var singleChar = '\0';
            var itemCount = 0;
            while (_pos < pattern.Length && pattern[_pos] != ']')
            {
                if (pattern[_pos] == '\\')
                {
                    _pos++;
                    if (_pos >= pattern.Length) return false;
                    singleChar = pattern[_pos++];
                    itemCount += 2; // 转义可能是类如 \d，保守视作多字符集
                    continue;
                }
                if (_pos + 2 < pattern.Length && pattern[_pos + 1] == '-' && pattern[_pos + 2] != ']')
                {
                    itemCount += 2;
                    _pos += 3;
                    continue;
                }
                singleChar = pattern[_pos++];
                itemCount++;
            }
            if (_pos >= pattern.Length || pattern[_pos] != ']') return false;
            _pos++; // skip ']'
            if (!negated && itemCount == 1)
            {
                hasLitChar = true;
                litChar = singleChar;
            }
            return true;
        }

        private bool TryReadGroup(out List<string[]>? subGroups, out bool isAnchor)
        {
            subGroups = null;
            isAnchor = false;
            _pos++; // skip '('
            if (_pos >= pattern.Length) return false;
            if (pattern[_pos] == '?')
            {
                _pos++;
                if (_pos >= pattern.Length) return false;
                var kind = pattern[_pos];
                if (kind == '#')
                {
                    var closeComment = pattern.IndexOf(')', _pos + 1);
                    if (closeComment < 0) return false;
                    _pos = closeComment + 1;
                    isAnchor = true;
                    return true;
                }
                if (kind is ':' or '>')
                {
                    _pos++;
                }
                else if (kind == '<')
                {
                    _pos++;
                    if (_pos < pattern.Length && pattern[_pos] is '=' or '!')
                    {
                        SkipGroupBody();
                        isAnchor = true;
                        return true;
                    }
                    var endName = pattern.IndexOf('>', _pos);
                    if (endName < 0) return false;
                    _pos = endName + 1;
                }
                else if (kind == '\'')
                {
                    var endName = pattern.IndexOf('\'', _pos + 1);
                    if (endName < 0) return false;
                    _pos = endName + 1;
                }
                else if (kind is '=' or '!')
                {
                    SkipGroupBody();
                    isAnchor = true;
                    return true;
                }
                else
                {
                    return false;
                }
            }

            subGroups = ParseAlternation();
            if (_pos >= pattern.Length || pattern[_pos] != ')') return false;
            _pos++; // skip ')'
            return true;
        }

        private void SkipGroupBody()
        {
            var depth = 1;
            while (_pos < pattern.Length && depth > 0)
            {
                var c = pattern[_pos++];
                if (c == '\\') { if (_pos < pattern.Length) _pos++; continue; }
                if (c == '[')
                {
                    if (_pos < pattern.Length && pattern[_pos] == '^') _pos++;
                    if (_pos < pattern.Length && pattern[_pos] == ']') _pos++;
                    while (_pos < pattern.Length && pattern[_pos] != ']')
                    {
                        if (pattern[_pos] == '\\' && _pos + 1 < pattern.Length) _pos++;
                        _pos++;
                    }
                    if (_pos < pattern.Length) _pos++;
                    continue;
                }
                if (c == '(') depth++;
                else if (c == ')') depth--;
            }
        }
    }
}
