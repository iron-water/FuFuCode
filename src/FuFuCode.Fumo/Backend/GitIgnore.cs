using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 轻量线性时间通配符匹配器（Thompson NFA，零 Regex / 零 BDD / 零 LOH 分配）：
/// 支持 <c>**/</c>、<c>**</c>、<c>*</c>、<c>?</c>（不跨目录）、<c>[...]</c>/<c>[!...]</c> 字符集，
/// 以及可选的 <c>{a,b}</c> 嵌套花括号与 <c>\</c> 转义。状态集合在 ≤ 64 状态时仅用单个 <c>ulong</c> 位掩码，
/// 杜绝灾难性回溯，且单条规则仅占数十至数百字节（替代每条 ~375 KB 且落入 LOH 的 NonBacktracking Regex）。
/// </summary>
internal sealed class GlobMatcher
{
    private const int MaxBraceDepth = 64;

    internal static readonly GlobMatcher NeverMatch = new([], [], 0, false);

    private enum Op : byte
    {
        Accept,
        Split,
        Literal,
        AnyNonSlash,
        AnyChar,
        CharClass,
    }

    private readonly struct State(Op op, ushort value, int out1, int out2 = -1)
    {
        public readonly Op Op = op;
        public readonly ushort Value = value;
        public readonly int Out1 = out1;
        public readonly int Out2 = out2;
    }

    private sealed class CharClassData(bool negated, (char Lo, char Hi)[] ranges)
    {
        public bool Matches(char c, bool ignoreCase)
        {
            if (c == '/') return false;
            var hit = false;
            if (!ignoreCase)
            {
                foreach (var (lo, hi) in ranges)
                    if (c >= lo && c <= hi) { hit = true; break; }
            }
            else
            {
                var upper = char.ToUpperInvariant(c);
                var lower = char.ToLowerInvariant(c);
                foreach (var (lo, hi) in ranges)
                {
                    if ((c >= lo && c <= hi) || (upper >= lo && upper <= hi) || (lower >= lo && lower <= hi))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            return negated ? !hit : hit;
        }
    }

    private readonly State[] _states;
    private readonly CharClassData[] _classes;
    private readonly int _entry;
    private readonly bool _ignoreCase;

    private GlobMatcher(State[] states, CharClassData[] classes, int entry, bool ignoreCase)
    {
        _states = states;
        _classes = classes;
        _entry = entry;
        _ignoreCase = ignoreCase;
    }

    public static GlobMatcher? TryParseGitIgnore(string pattern, bool anchored, bool ignoreCase) =>
        TryParse(pattern, ignoreCase, expandBraces: false, supportEscape: true, unanchoredPrefix: !anchored);

    /// <summary>
    /// rg <c>--glob</c> 语义：含 <c>/</c> 的模式锚定在检索起点，不含 <c>/</c> 的模式在任意深度匹配文件名；
    /// 与 gitignore 的差别是允许 <c>{a,b}</c> 花括号交替。
    /// </summary>
    public static GlobMatcher? TryParseGlob(string pattern, bool anchored, bool ignoreCase) =>
        TryParse(pattern, ignoreCase, expandBraces: true, supportEscape: true, unanchoredPrefix: !anchored);

    public static GlobMatcher? TryParseWildcard(string pattern, bool ignoreCase) =>
        TryParse(pattern, ignoreCase, expandBraces: true, supportEscape: false, unanchoredPrefix: false);

    private static GlobMatcher? TryParse(string pattern, bool ignoreCase, bool expandBraces, bool supportEscape,
        bool unanchoredPrefix)
    {
        var compiler = new Compiler(pattern, expandBraces, supportEscape);
        if (!compiler.Compile(unanchoredPrefix, out var entry)) return null;
        return new GlobMatcher(compiler.States, compiler.Classes, entry, ignoreCase);
    }

    public bool IsMatch(ReadOnlySpan<char> input)
    {
        var states = _states;
        if (states.Length == 0) return false;
        if (states.Length <= 64) return IsMatchSmall(input);
        return IsMatchLarge(input);
    }

    private bool IsMatchSmall(ReadOnlySpan<char> input)
    {
        var states = _states;
        Span<int> stack = stackalloc int[states.Length];
        var current = ClosureSmall(1UL << _entry, stack);
        var acceptBit = 1UL << (states.Length - 1);

        foreach (var c in input)
        {
            ulong stepped = 0;
            var bits = current;
            while (bits != 0)
            {
                var idx = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (MatchesState(in states[idx], c))
                    stepped |= 1UL << states[idx].Out1;
            }
            if (stepped == 0) return false;
            current = ClosureSmall(stepped, stack);
        }

        return (current & acceptBit) != 0;
    }

    private ulong ClosureSmall(ulong seeds, Span<int> stack)
    {
        var states = _states;
        var visited = seeds;
        var sp = 0;
        var bits = seeds;
        while (bits != 0)
        {
            var idx = BitOperations.TrailingZeroCount(bits);
            bits &= bits - 1;
            if (states[idx].Op == Op.Split) stack[sp++] = idx;
        }
        while (sp > 0)
        {
            var s = states[stack[--sp]];
            if (s.Out1 >= 0)
            {
                var b1 = 1UL << s.Out1;
                if ((visited & b1) == 0)
                {
                    visited |= b1;
                    if (states[s.Out1].Op == Op.Split) stack[sp++] = s.Out1;
                }
            }
            if (s.Out2 >= 0)
            {
                var b2 = 1UL << s.Out2;
                if ((visited & b2) == 0)
                {
                    visited |= b2;
                    if (states[s.Out2].Op == Op.Split) stack[sp++] = s.Out2;
                }
            }
        }
        return visited;
    }

    private bool IsMatchLarge(ReadOnlySpan<char> input)
    {
        var states = _states;
        var words = (states.Length + 63) >> 6;
        ulong[]? rentedBits = null;
        int[]? rentedStack = null;
        Span<ulong> cur = words <= 16
            ? stackalloc ulong[words]
            : (rentedBits = ArrayPool<ulong>.Shared.Rent(words * 2)).AsSpan(0, words);
        Span<ulong> next = words <= 16
            ? stackalloc ulong[words]
            : rentedBits!.AsSpan(words, words);
        Span<int> stack = states.Length <= 256
            ? stackalloc int[states.Length]
            : (rentedStack = ArrayPool<int>.Shared.Rent(states.Length)).AsSpan(0, states.Length);
        try
        {
            cur.Clear();
            SetBit(cur, _entry);
            ClosureLarge(cur, stack);

            foreach (var c in input)
            {
                next.Clear();
                var any = false;
                for (var w = 0; w < words; w++)
                {
                    var bits = cur[w];
                    while (bits != 0)
                    {
                        var idx = (w << 6) + BitOperations.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        if (MatchesState(in states[idx], c))
                        {
                            SetBit(next, states[idx].Out1);
                            any = true;
                        }
                    }
                }
                if (!any) return false;
                ClosureLarge(next, stack);
                var tmp = cur;
                cur = next;
                next = tmp;
            }

            var accept = states.Length - 1;
            return (cur[accept >> 6] & (1UL << (accept & 63))) != 0;
        }
        finally
        {
            if (rentedBits is not null) ArrayPool<ulong>.Shared.Return(rentedBits);
            if (rentedStack is not null) ArrayPool<int>.Shared.Return(rentedStack);
        }
    }

    private void ClosureLarge(Span<ulong> set, Span<int> stack)
    {
        var states = _states;
        var sp = 0;
        for (var w = 0; w < set.Length; w++)
        {
            var bits = set[w];
            while (bits != 0)
            {
                var idx = (w << 6) + BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (states[idx].Op == Op.Split) stack[sp++] = idx;
            }
        }
        while (sp > 0)
        {
            var s = states[stack[--sp]];
            if (s.Out1 >= 0 && TrySetBit(set, s.Out1) && states[s.Out1].Op == Op.Split) stack[sp++] = s.Out1;
            if (s.Out2 >= 0 && TrySetBit(set, s.Out2) && states[s.Out2].Op == Op.Split) stack[sp++] = s.Out2;
        }
    }

    private static void SetBit(Span<ulong> set, int index) =>
        set[index >> 6] |= 1UL << (index & 63);

    private static bool TrySetBit(Span<ulong> set, int index)
    {
        ref var word = ref set[index >> 6];
        var bit = 1UL << (index & 63);
        if ((word & bit) != 0) return false;
        word |= bit;
        return true;
    }

    private bool MatchesState(in State s, char c) => s.Op switch
    {
        Op.Literal => _ignoreCase
            ? char.ToUpperInvariant(c) == char.ToUpperInvariant((char)s.Value)
            : c == (char)s.Value,
        Op.AnyNonSlash => c != '/',
        Op.AnyChar => true,
        Op.CharClass => _classes[s.Value].Matches(c, _ignoreCase),
        _ => false,
    };

    private ref struct Compiler(string pattern, bool expandBraces, bool supportEscape)
    {
        private readonly List<State> _states = new(pattern.Length + 8);
        private readonly List<CharClassData> _classes = [];
        private int _pos = 0;

        public State[] States => _states.ToArray();
        public CharClassData[] Classes => _classes.Count == 0 ? [] : _classes.ToArray();

        public bool Compile(bool unanchoredPrefix, out int entry)
        {
            if (!ParseSequence(depth: 0, out var body))
            {
                entry = 0;
                return false;
            }
            if (_pos != pattern.Length)
            {
                entry = 0;
                return false;
            }

            if (unanchoredPrefix)
            {
                var prefix = EmitSlashStar();
                Link(prefix.Exit, body.Entry);
                body = (prefix.Entry, body.Exit);
            }

            var accept = Emit(new State(Op.Accept, 0, -1));
            Link(body.Exit, accept);
            entry = body.Entry;
            return true;
        }

        private bool ParseSequence(int depth, out (int Entry, int Exit) result)
        {
            var hasAny = false;
            int entry = -1, exit = -1;

            while (_pos < pattern.Length)
            {
                var c = pattern[_pos];
                if (expandBraces && depth > 0 && c is ',' or '}') break;

                switch (c)
                {
                    case '*' when _pos + 1 < pattern.Length && pattern[_pos + 1] == '*':
                        _pos += 2;
                        if (_pos < pattern.Length && pattern[_pos] == '/')
                        {
                            _pos++;
                            Append(ref hasAny, ref entry, ref exit, EmitSlashStar());
                        }
                        else
                        {
                            Append(ref hasAny, ref entry, ref exit, EmitStar(Op.AnyChar));
                        }
                        break;
                    case '*':
                        _pos++;
                        Append(ref hasAny, ref entry, ref exit, EmitStar(Op.AnyNonSlash));
                        break;
                    case '?':
                        _pos++;
                        var any = Emit(new State(Op.AnyNonSlash, 0, -1));
                        Append(ref hasAny, ref entry, ref exit, (any, any));
                        break;
                    case '\\' when supportEscape && _pos + 1 < pattern.Length:
                        _pos++;
                        var esc = Emit(new State(Op.Literal, pattern[_pos++], -1));
                        Append(ref hasAny, ref entry, ref exit, (esc, esc));
                        break;
                    case '[':
                        if (!TryParseCharClass(out var ccIndex)) { result = default; return false; }
                        var ccState = Emit(new State(Op.CharClass, (ushort)ccIndex, -1));
                        Append(ref hasAny, ref entry, ref exit, (ccState, ccState));
                        break;
                    case '{' when expandBraces:
                        if (depth >= MaxBraceDepth) { result = default; return false; }
                        if (!ParseBraceGroup(depth + 1, out var group)) { result = default; return false; }
                        Append(ref hasAny, ref entry, ref exit, group);
                        break;
                    default:
                        _pos++;
                        var lit = Emit(new State(Op.Literal, c, -1));
                        Append(ref hasAny, ref entry, ref exit, (lit, lit));
                        break;
                }
            }

            if (!hasAny)
            {
                var pass = EmitPass();
                result = (pass, pass);
            }
            else
            {
                result = (entry, exit);
            }
            return true;
        }

        private void Append(ref bool hasAny, ref int entry, ref int exit, (int Entry, int Exit) frag)
        {
            if (!hasAny)
            {
                entry = frag.Entry;
                exit = frag.Exit;
                hasAny = true;
            }
            else
            {
                Link(exit, frag.Entry);
                exit = frag.Exit;
            }
        }

        private bool ParseBraceGroup(int depth, out (int Entry, int Exit) result)
        {
            _pos++; // skip '{'
            var branches = new List<(int Entry, int Exit)>(4);
            while (true)
            {
                if (!ParseSequence(depth, out var branch)) { result = default; return false; }
                branches.Add(branch);
                if (_pos >= pattern.Length) { result = default; return false; } // unclosed '{'
                var sep = pattern[_pos++];
                if (sep == '}') break;
                if (sep != ',') { result = default; return false; }
            }

            var join = EmitPass();
            foreach (var (_, branchExit) in branches) Link(branchExit, join);

            var cur = branches[^1].Entry;
            for (var i = branches.Count - 2; i >= 0; i--)
                cur = Emit(new State(Op.Split, 0, branches[i].Entry, cur));
            result = (cur, join);
            return true;
        }

        private bool TryParseCharClass(out int classIndex)
        {
            classIndex = -1;
            var start = _pos;
            if (start + 1 >= pattern.Length) return false;
            var bodyStart = start + 1;
            var negated = pattern[bodyStart] is '!' or '^';
            if (negated) bodyStart++;
            if (bodyStart >= pattern.Length) return false;

            var searchFrom = pattern[bodyStart] == ']' ? bodyStart + 1 : bodyStart;
            var close = pattern.IndexOf(']', searchFrom);
            if (close < 0) return false;

            var set = pattern.AsSpan(bodyStart, close - bodyStart);
            if (set.Length == 0) return false;

            var ranges = new List<(char Lo, char Hi)>(set.Length);
            for (var i = 0; i < set.Length; i++)
            {
                if (i + 2 < set.Length && set[i + 1] == '-')
                {
                    var lo = set[i];
                    var hi = set[i + 2];
                    if (lo > hi) return false;
                    ranges.Add((lo, hi));
                    i += 2;
                }
                else
                {
                    ranges.Add((set[i], set[i]));
                }
            }

            if (_classes.Count >= ushort.MaxValue) return false;
            classIndex = _classes.Count;
            _classes.Add(new CharClassData(negated, ranges.ToArray()));
            _pos = close + 1;
            return true;
        }

        private (int Entry, int Exit) EmitStar(Op charOp)
        {
            var split = Emit(new State(Op.Split, 0, -1, -1));
            var body = Emit(new State(charOp, 0, split));
            var s = _states[split];
            _states[split] = new State(s.Op, s.Value, -1, body);
            return (split, split);
        }

        private (int Entry, int Exit) EmitSlashStar()
        {
            var join = EmitPass();
            var slash = Emit(new State(Op.Literal, '/', join));
            var any = Emit(new State(Op.AnyChar, 0, -1));
            var loop = Emit(new State(Op.Split, 0, slash, any));
            Link(any, loop);
            var entry = Emit(new State(Op.Split, 0, join, loop));
            return (entry, join);
        }

        private int EmitPass() => Emit(new State(Op.Split, 0, -1, -1));

        private int Emit(State state)
        {
            var id = _states.Count;
            _states.Add(state);
            return id;
        }

        private void Link(int from, int to)
        {
            var s = _states[from];
            _states[from] = new State(s.Op, s.Value, to, s.Out2);
        }
    }
}

/// <summary>
/// 一份 .gitignore（或 .git/info/exclude）的规则，按 git 语义只判断路径本身：
/// 被忽略的目录靠遍历时不下钻来排除其后代，所以显式指定被忽略目录内的路径时，其内容仍可检索（同 ripgrep）。
/// 支持注释、<c>\#</c>/<c>\!</c> 转义、取反、只对目录生效的尾 <c>/</c>、锚定（含 <c>/</c>）、
/// <c>**</c>、<c>*</c>、<c>?</c>、<c>[...]</c>。
/// 简单规则走零分配直配快路径，含通配符的规则走轻量 <see cref="GlobMatcher"/>。
/// </summary>
internal sealed class GitIgnoreRules
{
    private static readonly bool IgnoreCase = OperatingSystem.IsWindows();
    private static readonly StringComparison PathComparison =
        IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer =
        IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private enum MatchKind : byte
    {
        ExactSegment,
        SuffixSegment,
        ExactPath,
        Glob,
    }

    private readonly struct Rule(MatchKind kind, bool negate, bool directoryOnly, string? literal, GlobMatcher? matcher)
    {
        public readonly MatchKind Kind = kind;
        public readonly bool Negate = negate;
        public readonly bool DirectoryOnly = directoryOnly;
        public readonly string? Literal = literal;
        public readonly GlobMatcher? Matcher = matcher;

        public bool Matches(ReadOnlySpan<char> trimmedPath, bool isDirectory, ReadOnlySpan<char> segment)
        {
            if (DirectoryOnly && !isDirectory) return false;

            if (Kind == MatchKind.Glob)
            {
                if (!isDirectory) return Matcher!.IsMatch(trimmedPath);
                if (Matcher!.IsMatch(trimmedPath)) return true;
                // 保持与带尾 '/' 路径的兼容性（如模式以 '/' 或 '**/' 结尾）
                Span<char> withSlash = trimmedPath.Length < 1024
                    ? stackalloc char[trimmedPath.Length + 1]
                    : new char[trimmedPath.Length + 1];
                trimmedPath.CopyTo(withSlash);
                withSlash[^1] = '/';
                return Matcher.IsMatch(withSlash);
            }

            return Kind switch
            {
                MatchKind.ExactSegment => segment.Equals(Literal, PathComparison),
                MatchKind.SuffixSegment => segment.EndsWith(Literal, PathComparison),
                MatchKind.ExactPath => trimmedPath.Equals(Literal, PathComparison),
                _ => false,
            };
        }
    }

    private readonly Rule[] _rules;
    private readonly bool _hasNegation;
    // 无取反规则时的 O(1) 散列快路径（无需按顺序扫整张规则表）
    private readonly FrozenSet<string>? _exactAny;
    private readonly FrozenSet<string>? _exactDirOnly;
    private readonly FrozenSet<string>? _extAny;
    private readonly FrozenSet<string>? _extDirOnly;
    private readonly Rule[] _fastFallbackRules;

    private GitIgnoreRules(Rule[] rules)
    {
        _rules = rules;
        var hasNegation = false;
        foreach (var r in rules)
        {
            if (r.Negate) { hasNegation = true; break; }
        }
        _hasNegation = hasNegation;

        if (hasNegation || rules.Length == 0)
        {
            _fastFallbackRules = rules;
            return;
        }

        List<string>? exactAny = null, exactDir = null, extAny = null, extDir = null;
        List<Rule>? fallback = null;
        foreach (var r in rules)
        {
            if (r.Kind == MatchKind.ExactSegment && r.Literal is { } exact)
            {
                if (r.DirectoryOnly) (exactDir ??= []).Add(exact);
                else (exactAny ??= []).Add(exact);
                continue;
            }
            if (r.Kind == MatchKind.SuffixSegment && IsSingleExtensionSuffix(r.Literal, out var ext))
            {
                if (r.DirectoryOnly) (extDir ??= []).Add(ext);
                else (extAny ??= []).Add(ext);
                continue;
            }
            (fallback ??= []).Add(r);
        }

        _exactAny = exactAny?.ToFrozenSet(PathComparer);
        _exactDirOnly = exactDir?.ToFrozenSet(PathComparer);
        _extAny = extAny?.ToFrozenSet(PathComparer);
        _extDirOnly = extDir?.ToFrozenSet(PathComparer);
        _fastFallbackRules = fallback is null ? [] : fallback.ToArray();
    }

    private static bool IsSingleExtensionSuffix(string? suffix, out string extension)
    {
        if (suffix is { Length: >= 2 } && suffix[0] == '.' &&
            suffix.AsSpan(1).IndexOfAny('.', '/', '\\') < 0)
        {
            extension = suffix;
            return true;
        }
        extension = string.Empty;
        return false;
    }

    public static readonly GitIgnoreRules Empty = new([]);
    public bool IsEmpty => _rules.Length == 0;

    public static GitIgnoreRules Parse(IEnumerable<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var raw in lines)
        {
            var line = TrimTrailingSpaces(raw);
            if (line.Length == 0 || line[0] == '#') continue;
            var negate = line[0] == '!';
            if (negate) line = line[1..];
            else if (line.StartsWith(@"\!", StringComparison.Ordinal) || line.StartsWith(@"\#", StringComparison.Ordinal))
                line = line[1..];
            var directoryOnly = line.EndsWith('/');
            if (directoryOnly) line = line.TrimEnd('/');
            if (line.Length == 0) continue;
            // 开头或中间含 / 的规则相对 .gitignore 所在目录锚定；否则在任意深度匹配。
            var anchored = line.Contains('/');
            line = line.TrimStart('/');
            if (line.Length == 0) continue;

            if (TryBuildFastRule(line, anchored, negate, directoryOnly, out var fast))
            {
                rules.Add(fast);
                continue;
            }

            if (GlobMatcher.TryParseGitIgnore(line, anchored, IgnoreCase) is { } matcher)
                rules.Add(new Rule(MatchKind.Glob, negate, directoryOnly, null, matcher));
        }
        return rules.Count == 0 ? Empty : new GitIgnoreRules(rules.ToArray());
    }

    /// <summary>兼容带尾 '/' 的相对路径调用。</summary>
    public bool? Match(ReadOnlySpan<char> path)
    {
        var isDir = path.Length > 0 && path[^1] == '/';
        var trimmed = isDir ? path[..^1] : path;
        return Match(trimmed, isDir);
    }

    /// <summary>最后一条命中的规则决定结果；没有规则命中返回 null（交给外层 .gitignore）。</summary>
    public bool? Match(ReadOnlySpan<char> trimmedPath, bool isDirectory)
    {
        if (_rules.Length == 0) return null;
        var segment = SegmentOf(trimmedPath);

        if (!_hasNegation)
        {
            if (_exactAny is not null && _exactAny.GetAlternateLookup<ReadOnlySpan<char>>().Contains(segment))
                return true;
            if (isDirectory && _exactDirOnly is not null &&
                _exactDirOnly.GetAlternateLookup<ReadOnlySpan<char>>().Contains(segment))
                return true;

            if (_extAny is not null || (isDirectory && _extDirOnly is not null))
            {
                var dot = segment.LastIndexOf('.');
                if (dot >= 0 && dot + 1 < segment.Length)
                {
                    var ext = segment[dot..];
                    if (_extAny is not null && _extAny.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext))
                        return true;
                    if (isDirectory && _extDirOnly is not null &&
                        _extDirOnly.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext))
                        return true;
                }
            }

            foreach (var rule in _fastFallbackRules)
                if (rule.Matches(trimmedPath, isDirectory, segment))
                    return true;
            return null;
        }

        // 含 ! 取反时逆序匹配：最后命中的规则即决定结果，命中立即返回。
        for (var i = _rules.Length - 1; i >= 0; i--)
        {
            ref readonly var rule = ref _rules[i];
            if (rule.Matches(trimmedPath, isDirectory, segment))
                return !rule.Negate;
        }
        return null;
    }

    private static ReadOnlySpan<char> SegmentOf(ReadOnlySpan<char> path)
    {
        var slash = path.LastIndexOf('/');
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static bool TryBuildFastRule(string pattern, bool anchored, bool negate, bool directoryOnly, out Rule rule)
    {
        rule = default;
        if (!anchored && pattern.Length >= 2 && pattern[0] == '*' && pattern[1] != '*')
        {
            if (TryUnescapeLiteral(pattern.AsSpan(1), out var suffix))
            {
                rule = new Rule(MatchKind.SuffixSegment, negate, directoryOnly, suffix, null);
                return true;
            }
            return false;
        }

        if (TryUnescapeLiteral(pattern.AsSpan(), out var literal))
        {
            rule = new Rule(anchored ? MatchKind.ExactPath : MatchKind.ExactSegment, negate, directoryOnly, literal, null);
            return true;
        }

        return false;
    }

    /// <summary>不含未转义通配符（*、?、[）时还原为字面量，供快路径直接比对。</summary>
    private static bool TryUnescapeLiteral(ReadOnlySpan<char> pattern, out string literal)
    {
        var hasEscape = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) { hasEscape = true; i++; continue; }
            if (c is '*' or '?' or '[') { literal = string.Empty; return false; }
        }
        if (!hasEscape)
        {
            literal = pattern.ToString();
            return true;
        }
        var sb = new StringBuilder(pattern.Length);
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\' && i + 1 < pattern.Length) sb.Append(pattern[++i]);
            else sb.Append(pattern[i]);
        }
        literal = sb.ToString();
        return true;
    }

    private static string TrimTrailingSpaces(string line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] is ' ' or '\t' or '\r' && !(end > 1 && line[end - 2] == '\\')) end--;
        return line[..end].Replace(@"\ ", " ");
    }
}

/// <summary>
/// 从仓库根到当前目录的 .gitignore 分层（不可变，子目录在父层上追加）。
/// 深层规则覆盖浅层，层内最后命中者生效；每层只用相对该层目录的路径匹配。
///
/// 层键是**绝对路径**（正斜杠、带尾 <c>/</c>）而不是"工作区相对路径"：外部目录检索（含 WSL2 UNC 目标）
/// 根本没有工作区相对坐标可借，把层键绑死在工作区根上会让目标仓库自己的 .gitignore 与它的祖先规则全部丢失。
/// </summary>
internal sealed class IgnoreStack
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static readonly IgnoreStack None = new([]);
    private readonly (string BasePath, GitIgnoreRules Rules)[] _layers;
    private IgnoreStack((string, GitIgnoreRules)[] layers) => _layers = layers;

    public bool IsEmpty => _layers.Length == 0;

    /// <param name="basePath">该层目录的绝对路径，正斜杠、带尾 <c>/</c>。</param>
    public IgnoreStack With(string basePath, GitIgnoreRules rules)
    {
        if (rules.IsEmpty) return this;
        var layers = new (string, GitIgnoreRules)[_layers.Length + 1];
        _layers.CopyTo(layers, 0);
        layers[^1] = (basePath, rules);
        return new IgnoreStack(layers);
    }

    /// <param name="absolutePath">绝对路径，正斜杠；目录带尾 <c>/</c>。</param>
    public bool IsIgnored(string absolutePath)
    {
        if (_layers.Length == 0) return false;
        var span = absolutePath.AsSpan();
        var isDirectory = span.Length > 0 && span[^1] == '/';
        var trimmed = isDirectory ? span[..^1] : span;
        return IsIgnored(trimmed, isDirectory);
    }

    /// <summary>零分配路径判定：传入不含尾 '/' 的规范化正斜杠绝对路径与目录标志。</summary>
    public bool IsIgnored(ReadOnlySpan<char> normalizedPathWithoutTrailingSlash, bool isDirectory)
    {
        if (_layers.Length == 0) return false;
        var ignored = false;
        foreach (var (basePath, rules) in _layers)
        {
            if (!normalizedPathWithoutTrailingSlash.StartsWith(basePath, PathComparison)) continue;
            if (rules.Match(normalizedPathWithoutTrailingSlash[basePath.Length..], isDirectory) is { } decision)
                ignored = decision;
        }
        return ignored;
    }
}
