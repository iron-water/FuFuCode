using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 遍历期的候选文件过滤（grep_search 与 glob_files 共用）。<see cref="Accept"/> 只看**相对检索根**的路径，
/// 与遍历顺序、索引与否无关，保证同一查询在任何起点都得到同一结果集；<see cref="MayContainAccepted"/>
/// 供目录剪枝使用，是"过滤语义"与"目录剪枝"的唯一事实源（两者分家就会出现"文件被过滤却仍在遍历"的浪费）。
/// </summary>
internal abstract class CandidateFilter
{
    /// <summary>不过滤。</summary>
    public static readonly CandidateFilter All = new AcceptAll();

    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public virtual bool Accept(string relative) => Accept(relative.AsSpan());

    public abstract bool Accept(ReadOnlySpan<char> relative);

    /// <summary>
    /// 目录前缀可达性：<paramref name="directory"/> 相对检索根、带尾 <c>/</c>。
    /// 返回 false 时整棵子树都不可能有被接受的路径，遍历不必下钻。
    /// </summary>
    public virtual bool MayContainAccepted(string directory) => MayContainAccepted(directory.AsSpan());

    public virtual bool MayContainAccepted(ReadOnlySpan<char> directory) => true;

    public virtual bool IsAcceptAll => false;

    private sealed class AcceptAll : CandidateFilter
    {
        public override bool IsAcceptAll => true;
        public override bool Accept(ReadOnlySpan<char> relative) => true;
    }
}

/// <summary>通配符模式的字面前缀：第一个通配符之前的固定部分，用于目录剪枝。</summary>
internal static class GlobPrefix
{
    /// <summary>返回 <c>*</c>、<c>?</c>、<c>[</c>、<c>{</c> 之前的字面前缀（正斜杠、无前导 <c>./</c> 或 <c>/</c>）。</summary>
    public static string Literal(string pattern)
    {
        var text = pattern.Replace('\\', '/');
        if (text.StartsWith('!')) text = text[1..];
        while (text.StartsWith("./", StringComparison.Ordinal)) text = text[2..];
        text = text.TrimStart('/');
        for (var i = 0; i < text.Length; i++)
            if (text[i] is '*' or '?' or '[' or '{') return text[..i];
        return text;
    }

    /// <summary>字面前缀是否可能与目录相交（目录是前缀的祖先，或目录在前缀之下）。</summary>
    public static bool MayReach(string prefix, ReadOnlySpan<char> directory) =>
        prefix.Length == 0 ||
        prefix.AsSpan().StartsWith(directory, CandidateFilter.PathComparison) ||
        directory.StartsWith(prefix, CandidateFilter.PathComparison);
}

/// <summary>
/// glob_files 的通配符过滤：文件名或相对检索根的路径命中即接受
/// （<c>path: "src", pattern: "app/*.cs"</c> 与 <c>"src/app/*.cs"</c> 等价）。
/// </summary>
internal sealed class WildcardCandidateFilter(GlobMatcher matcher, string prefix) : CandidateFilter
{
    private readonly string _prefix = prefix;

    public override bool Accept(ReadOnlySpan<char> relative) =>
        matcher.IsMatch(Path.GetFileName(relative)) || matcher.IsMatch(relative);

    public override bool MayContainAccepted(ReadOnlySpan<char> directory) =>
        _prefix.Length == 0 || GlobPrefix.MayReach(_prefix, directory);
}

/// <summary>多模式组合过滤：任一子过滤器命中即接受。</summary>
internal sealed class AnyCandidateFilter(CandidateFilter[] filters) : CandidateFilter
{
    public override bool Accept(ReadOnlySpan<char> relative)
    {
        foreach (var filter in filters)
            if (filter.Accept(relative))
                return true;
        return false;
    }

    public override bool MayContainAccepted(ReadOnlySpan<char> directory)
    {
        foreach (var filter in filters)
            if (filter.MayContainAccepted(directory))
                return true;
        return false;
    }
}

/// <summary>
/// grep_search 的文件过滤，语义对齐 ripgrep：<c>--glob</c> 按 gitignore 规则匹配相对检索起点的路径
/// （不含 <c>/</c> 的模式在任意深度匹配文件名，含 <c>/</c> 的模式锚定在检索起点），<c>!</c> 前缀排除，
/// 同一条模式串内后出现者覆盖前者，且存在正向模式时未命中任何正向模式的路径被排除。
/// <c>--type</c> 先按预置类型表筛扩展名，同样支持 <c>!</c> 排除与 rg 的常见别名。
/// </summary>
internal sealed class GrepCandidateFilter : CandidateFilter
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly (GlobMatcher Matcher, bool Negated)[] _globs;
    private readonly FrozenSet<string>? _includeExtSet;
    private readonly FrozenSet<string>? _excludeExtSet;
    private readonly GlobMatcher[] _includeTypes;
    private readonly GlobMatcher[] _excludeTypes;
    private readonly bool _hasPositiveIncludeType;
    private readonly bool _hasPositiveGlob;
    /// <summary>正向锚定 glob 的字面前缀；null 表示存在无法定位的形态（未锚定、或以通配符开头），不能剪枝。</summary>
    private readonly string[]? _anchoredPrefixes;

    public override bool IsAcceptAll =>
        _globs.Length == 0 && !_hasPositiveIncludeType && _excludeTypes.Length == 0 && _excludeExtSet is null;

    private GrepCandidateFilter((GlobMatcher, bool)[] globs,
        FrozenSet<string>? includeExtSet, GlobMatcher[] includeTypes,
        FrozenSet<string>? excludeExtSet, GlobMatcher[] excludeTypes,
        string[]? anchoredPrefixes)
    {
        _globs = globs;
        _includeExtSet = includeExtSet;
        _includeTypes = includeTypes;
        _excludeExtSet = excludeExtSet;
        _excludeTypes = excludeTypes;
        _hasPositiveIncludeType = includeExtSet is not null || includeTypes.Length > 0;
        _anchoredPrefixes = anchoredPrefixes;
        foreach (var (_, negated) in globs) _hasPositiveGlob |= !negated;
    }

    /// <param name="globs">
    /// <c>glob</c> 参数原文；返回 false 时 <paramref name="error"/> 是错误的模式。
    /// </param>
    /// <param name="types"><c>type</c> 参数原文（含 <c>!</c> 排除与别名）。</param>
    public static bool TryCreate(IReadOnlyList<string> globs, IReadOnlyList<string> types,
        out GrepCandidateFilter filter, out string? error)
    {
        filter = null!;
        error = null;
        var rules = new List<(GlobMatcher, bool)>(globs.Count);
        var prefixes = new List<string>(globs.Count);
        var prunable = true;
        foreach (var raw in globs)
        {
            var text = raw.Replace('\\', '/');
            var negated = text.StartsWith('!');
            if (negated) text = text[1..];
            // 锚定写法常见的前导 ./ 与 / 是同一个意思：去掉后按"是否含 /"决定锚定，不能静默零命中。
            while (text.StartsWith("./", StringComparison.Ordinal)) text = text[2..];
            text = text.TrimStart('/');
            if (text.Length == 0)
            {
                error = "glob 不能是空字符串或单独的 '!'。";
                return false;
            }
            var anchored = text.Contains('/');
            var matcher = GlobMatcher.TryParseGlob(text, anchored, OperatingSystem.IsWindows());
            if (matcher is null)
            {
                error = $"无效的 glob 模式：'{raw}'。";
                return false;
            }
            rules.Add((matcher, negated));
            if (negated) continue;
            if (!anchored) { prunable = false; continue; }
            var prefix = GlobPrefix.Literal(text);
            if (prefix.Length == 0) prunable = false;
            prefixes.Add(prefix);
        }
        // 只有"存在正向模式、且每个正向模式都能定位到字面前缀"时才能剪枝：否则任何目录都可能藏着命中。
        var anchoredPrefixes = prunable && prefixes.Count > 0 ? prefixes.ToArray() : null;

        List<string>? includeExts = null, excludeExts = null;
        var includeTypes = new List<GlobMatcher>();
        var excludeTypes = new List<GlobMatcher>();
        foreach (var raw in types)
        {
            var name = raw.Trim();
            var negated = name.StartsWith('!');
            if (negated) name = name[1..];
            if (!GrepFileTypes.TryResolve(name, out var extensions))
            {
                error = $"未知的 type '{raw}'；支持：" + string.Join('、', GrepFileTypes.Names) + "。" +
                        "（rg --type 常见别名如 rust→rs、python→py、csharp→cs 同样可用）";
                return false;
            }
            foreach (var extension in extensions)
            {
                if (TryExtractSimpleExtension(extension, out var ext))
                {
                    if (negated) (excludeExts ??= []).Add(ext);
                    else (includeExts ??= []).Add(ext);
                    continue;
                }
                var target = negated ? excludeTypes : includeTypes;
                var matcher = GlobMatcher.TryParseGlob(extension, anchored: false, ignoreCase: OperatingSystem.IsWindows());
                if (matcher is not null) target.Add(matcher);
            }
        }
        filter = new GrepCandidateFilter(
            rules.ToArray(),
            includeExts?.ToFrozenSet(PathComparer),
            includeTypes.ToArray(),
            excludeExts?.ToFrozenSet(PathComparer),
            excludeTypes.ToArray(),
            anchoredPrefixes);
        return true;
    }

    private static readonly System.Buffers.SearchValues<char> GlobMetaChars =
        System.Buffers.SearchValues.Create("*?[{/.\\");

    private static bool TryExtractSimpleExtension(string pattern, out string ext)
    {
        if (pattern.Length >= 3 && pattern[0] == '*' && pattern[1] == '.' &&
            pattern.AsSpan(2).IndexOfAny(GlobMetaChars) < 0)
        {
            ext = pattern[1..];
            return true;
        }
        ext = string.Empty;
        return false;
    }

    public override bool Accept(ReadOnlySpan<char> path)
    {
        if (_excludeExtSet is not null || _includeExtSet is not null)
        {
            var ext = ExtensionOf(path);
            if (_excludeExtSet is not null && !ext.IsEmpty &&
                _excludeExtSet.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext))
                return false;
            if (_excludeTypes.Length > 0)
            {
                foreach (var matcher in _excludeTypes)
                    if (matcher.IsMatch(path)) return false;
            }
            if (_hasPositiveIncludeType)
            {
                var typed = !ext.IsEmpty && _includeExtSet is not null &&
                            _includeExtSet.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext);
                if (!typed && _includeTypes.Length > 0)
                {
                    foreach (var matcher in _includeTypes)
                        if (matcher.IsMatch(path)) { typed = true; break; }
                }
                if (!typed) return false;
            }
        }
        else
        {
            foreach (var matcher in _excludeTypes)
                if (matcher.IsMatch(path)) return false;
            if (_includeTypes.Length > 0)
            {
                var typed = false;
                foreach (var matcher in _includeTypes)
                    if (matcher.IsMatch(path)) { typed = true; break; }
                if (!typed) return false;
            }
        }

        if (_globs.Length == 0) return true;
        // 后出现者覆盖前者：从末尾逆序匹配，首中即返回。
        for (var i = _globs.Length - 1; i >= 0; i--)
        {
            var (matcher, negated) = _globs[i];
            if (matcher.IsMatch(path)) return !negated;
        }
        return !_hasPositiveGlob;
    }

    private static ReadOnlySpan<char> ExtensionOf(ReadOnlySpan<char> path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot + 1 < name.Length ? name[dot..] : ReadOnlySpan<char>.Empty;
    }

    public override bool MayContainAccepted(ReadOnlySpan<char> directory)
    {
        if (_anchoredPrefixes is null) return true;
        foreach (var prefix in _anchoredPrefixes)
            if (GlobPrefix.MayReach(prefix, directory)) return true;
        return false;
    }
}

/// <summary>rg <c>--type</c> 的预置类型表（按本仓库与常见栈裁剪，未知名字如实报错）与常见别名。</summary>
internal static class GrepFileTypes
{
    public static readonly IReadOnlyDictionary<string, string[]> Table =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["cs"] = ["*.cs"],
            ["csproj"] = ["*.csproj"],
            ["props"] = ["*.props", "*.targets"],
            ["sln"] = ["*.sln", "*.slnx"],
            ["ts"] = ["*.ts", "*.tsx", "*.mts", "*.cts"],
            ["js"] = ["*.js", "*.jsx", "*.mjs", "*.cjs"],
            ["json"] = ["*.json", "*.jsonc", "*.jsonl"],
            ["md"] = ["*.md", "*.mdx"],
            ["xml"] = ["*.xml", "*.xsd", "*.resx", "*.plist"],
            ["xaml"] = ["*.xaml", "*.axaml"],
            ["html"] = ["*.html", "*.htm", "*.cshtml", "*.razor"],
            ["css"] = ["*.css", "*.scss", "*.sass", "*.less"],
            ["yaml"] = ["*.yml", "*.yaml"],
            ["toml"] = ["*.toml"],
            ["ini"] = ["*.ini", "*.cfg", "*.conf", "*.properties"],
            ["py"] = ["*.py", "*.pyi"],
            ["rs"] = ["*.rs"],
            ["go"] = ["*.go"],
            ["java"] = ["*.java"],
            ["kt"] = ["*.kt", "*.kts"],
            ["swift"] = ["*.swift"],
            ["rb"] = ["*.rb"],
            ["php"] = ["*.php"],
            ["dart"] = ["*.dart"],
            ["lua"] = ["*.lua"],
            ["c"] = ["*.c", "*.h"],
            ["cpp"] = ["*.cc", "*.cpp", "*.cxx", "*.hh", "*.hpp", "*.hxx"],
            ["sh"] = ["*.sh", "*.bash", "*.zsh", "*.fish"],
            ["ps1"] = ["*.ps1", "*.psm1", "*.psd1"],
            ["bat"] = ["*.bat", "*.cmd"],
            ["sql"] = ["*.sql"],
            ["proto"] = ["*.proto"],
            ["graphql"] = ["*.graphql", "*.gql"],
            ["txt"] = ["*.txt", "*.text"],
            ["log"] = ["*.log"],
            ["diff"] = ["*.diff", "*.patch"],
            ["vue"] = ["*.vue"],
            ["svelte"] = ["*.svelte"],
            ["ipynb"] = ["*.ipynb"],
        };

    /// <summary>rg 用户习惯敲的别名：与预置表键等价，避免"未知的 type 'rust'"这类纯契约摩擦。</summary>
    private static readonly IReadOnlyDictionary<string, string> Aliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["rust"] = "rs",
            ["python"] = "py",
            ["javascript"] = "js",
            ["jsx"] = "js",
            ["typescript"] = "ts",
            ["tsx"] = "ts",
            ["csharp"] = "cs",
            ["c#"] = "cs",
            ["dotnet"] = "cs",
            ["markdown"] = "md",
            ["yml"] = "yaml",
            ["c++"] = "cpp",
            ["cxx"] = "cpp",
            ["hpp"] = "cpp",
            ["golang"] = "go",
            ["shell"] = "sh",
            ["bash"] = "sh",
            ["zsh"] = "sh",
            ["powershell"] = "ps1",
            ["pwsh"] = "ps1",
            ["kotlin"] = "kt",
            ["ruby"] = "rb",
            ["protobuf"] = "proto",
            ["gql"] = "graphql",
            ["text"] = "txt",
            ["plain"] = "txt",
            ["svg"] = "xml",
            ["config"] = "ini",
            ["conf"] = "ini",
        };

    /// <summary>可用的类型名（预置表键，按字典序）：错误提示里如实列出。</summary>
    public static IReadOnlyList<string> Names { get; } =
        [.. new SortedSet<string>(Table.Keys, StringComparer.OrdinalIgnoreCase)];

    public static bool TryResolve(string name, out string[] extensions)
    {
        if (Aliases.TryGetValue(name, out var alias)) name = alias;
        if (Table.TryGetValue(name, out var found))
        {
            extensions = found;
            return true;
        }
        extensions = [];
        return false;
    }
}
