using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FuFuCode.Fui;

internal readonly record struct FuiLinkOpenResult(bool Success, string Message);

/// <summary>
/// Recognizes local file/directory paths in Markdown prose, inline code, and explicit links,
/// normalizes them to local non-UNC <c>file:///</c> URIs (preserving optional <c>#Lline</c>
/// fragments), and opens them safely without executing runnable binaries or scripts.
/// </summary>
internal static partial class FuiFileLinks
{
    private const int ExistenceCacheCap = 512;
    private static readonly long ExistenceCacheTtlTicks = Stopwatch.Frequency * 2; // 2s TTL

    private static readonly ConcurrentDictionary<string, (bool Exists, bool IsDir, long Stamp)> ExistenceCache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly HashSet<string> RevealOnlyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".msi", ".msp", ".mst", ".vbs", ".vbe", ".wsf", ".wsh",
        ".scr", ".pif", ".cpl", ".reg", ".hta", ".lnk", ".url", ".appx", ".msix", ".appxbundle",
        ".msixbundle", ".inf", ".jar", ".dll", ".sys",
        ".desktop", ".appimage", ".run", ".bin", ".elf", ".so", ".deb", ".rpm"
    };

    private static readonly HashSet<string> ScriptShellUnsafeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".jse", ".mjs", ".cjs", ".ps1", ".psm1", ".psd1",
        ".sh", ".bash", ".zsh", ".fish", ".ksh", ".csh"
    };

    private static readonly HashSet<string> EditorFriendlyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".csproj", ".sln", ".slnx", ".props", ".targets", ".axaml", ".xaml",
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".json", ".jsonc",
        ".py", ".rs", ".go", ".java", ".kt", ".c", ".cc", ".cpp", ".cxx", ".h", ".hpp",
        ".md", ".markdown", ".txt", ".log", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf",
        ".xml", ".html", ".htm", ".css", ".scss", ".less", ".sql", ".sh", ".bash", ".zsh",
        ".ps1", ".psm1", ".psd1", ".env", ".gitignore", ".editorconfig", ".dockerfile"
    };

    private static readonly Lazy<string?> CachedVsCodeCli = new(FindVsCodeCli);

    // Matches bare file:///..., Windows drive paths (C:\... or C:/...), Unix absolute paths (/dir/file),
    // or relative paths containing a path separator (dir/file.ext) or a clear filename.ext, with optional :line[:col] or #Lline[-Lend].
    [GeneratedRegex(
        @"(?<![A-Za-z0-9_@:/\\])(?:file:///[^\s<>""'`（）【】《》」]+|[A-Za-z]:[\\/][^\s<>""'`（）【】《》」]+|(?:/[^/\s<>""'`（）【】《》」:]+){2,}(?::\d+(?::\d+)?|#L\d+(?:-L?\d+)?)?|(?:[\p{L}\p{N}_.-]+[\\/])+[\p{L}\p{N}_.\-]+(?::\d+(?::\d+)?|#L\d+(?:-L?\d+)?)?|[A-Za-z0-9_][A-Za-z0-9_.\-]*\.[A-Za-z][A-Za-z0-9]{0,9}(?::\d+(?::\d+)?|#L\d+(?:-L?\d+)?)?)",
        RegexOptions.CultureInvariant)]
    private static partial Regex BarePathCandidateRegex();

    // Matches trailing #L123, #L123-L145, #L123-145, #L123C5, :123, :123:5, :123-145
    [GeneratedRegex(
        @"^(?<base>.+?)(?:(?:#L(?<hl>\d+)(?:C(?<hc>\d+)|-L?\d+)?)|(?::(?<cl>\d+)(?::(?<cc>\d+)|-\d+)?))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineAnchorSuffixRegex();

    internal static bool IsLocalFileUri(string? target) =>
        TuiHyperlinkPolicy.IsSafeLocalFileUri(target);

    internal static bool IsShellUnsafeLocalFileUri(string? target)
    {
        if (!TryParseLocalFileUri(target, out var localPath, out _, out _))
            return false;
        var ext = Path.GetExtension(localPath);
        return ext.Length > 0 && (RevealOnlyExtensions.Contains(ext) || ScriptShellUnsafeExtensions.Contains(ext));
    }

    internal static bool MayContainFilePath(string? text, string? projectRoot)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains("file://", StringComparison.OrdinalIgnoreCase) ||
            text.Contains(":\\", StringComparison.Ordinal) ||
            text.Contains(":/", StringComparison.Ordinal))
            return true;
        if (!OperatingSystem.IsWindows() && text.Contains('/'))
            return true;
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        return text.IndexOfAny(['/', '\\', '.']) >= 0;
    }

    internal static bool TryResolveMarkdownLink(string? rawTarget, string? projectRoot, out string fileUri)
    {
        fileUri = "";
        if (string.IsNullOrWhiteSpace(rawTarget)) return false;
        var target = rawTarget.Trim().Trim('<', '>');
        if (target.Length == 0 ||
            target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith('#'))
            return false;

        if (target.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseLocalFileUri(target, out var localPath, out var line, out var col))
                return false;
            fileUri = BuildFileUri(localPath, line, col);
            return TuiHyperlinkPolicy.IsSafeLocalFileUri(fileUri);
        }

        if (TryResolveExisting(target, projectRoot, out fileUri))
            return true;

        if (target.Contains('%'))
        {
            try
            {
                var unescaped = Uri.UnescapeDataString(target);
                if (!string.Equals(unescaped, target, StringComparison.Ordinal) &&
                    TryResolveExisting(unescaped, projectRoot, out fileUri))
                    return true;
            }
            catch (UriFormatException) { }
        }

        return false;
    }

    internal static bool TryResolveExisting(string? rawToken, string? projectRoot, out string fileUri)
    {
        fileUri = "";
        if (string.IsNullOrWhiteSpace(rawToken)) return false;
        var token = rawToken.Trim();
        if (token.Length is < 2 or > 512 || token.IndexOfAny(['\r', '\n', '\0']) >= 0) return false;
        if (token.Length >= 2 &&
            ((token[0] == '"' && token[^1] == '"') ||
             (token[0] == '\'' && token[^1] == '\'') ||
             (token[0] == '<' && token[^1] == '>')))
            token = token[1..^1].Trim();
        if (token.Length < 2) return false;

        if (token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("\\\\", StringComparison.Ordinal))
            return false;

        if (token.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseLocalFileUri(token, out var uriPath, out var uLine, out var uCol))
                return false;
            if (!ProbeExists(uriPath, out _)) return false;
            fileUri = BuildFileUri(uriPath, uLine, uCol);
            return TuiHyperlinkPolicy.IsSafeLocalFileUri(fileUri);
        }

        // First try exact path before stripping line/col anchor (protects literal filenames containing '#' or ':').
        if (TryMapLocalPath(token, projectRoot, out var directFull) && ProbeExists(directFull, out _))
        {
            fileUri = BuildFileUri(directFull);
            return TuiHyperlinkPolicy.IsSafeLocalFileUri(fileUri);
        }

        var anchor = LineAnchorSuffixRegex().Match(token);
        if (anchor.Success)
        {
            var basePath = anchor.Groups["base"].Value;
            if (TryMapLocalPath(basePath, projectRoot, out var full) && ProbeExists(full, out _))
            {
                int? line = ParseOptionalPositiveInt(anchor.Groups["hl"].Success
                    ? anchor.Groups["hl"].Value
                    : anchor.Groups["cl"].Value);
                int? col = ParseOptionalPositiveInt(anchor.Groups["hc"].Success
                    ? anchor.Groups["hc"].Value
                    : anchor.Groups["cc"].Value);
                fileUri = BuildFileUri(full, line, col);
                return TuiHyperlinkPolicy.IsSafeLocalFileUri(fileUri);
            }
        }

        return false;
    }

    internal static IReadOnlyList<StyledSpan>? Annotate(string text, Ink ink, string? projectRoot)
    {
        if (!MayContainFilePath(text, projectRoot)) return null;
        var matches = BarePathCandidateRegex().Matches(text);
        if (matches.Count == 0) return null;

        List<StyledSpan>? spans = null;
        var copied = 0;
        foreach (Match match in matches)
        {
            if (match.Index < copied) continue;
            var rawEnd = TrimTrailingPunctuation(text, match.Index, match.Index + match.Length);
            if (rawEnd <= match.Index) continue;
            var candidate = text[match.Index..rawEnd];

            // Skip bare single words without path separator unless they have a realistic extension.
            if (!LooksWorthProbing(candidate, projectRoot)) continue;
            if (!TryResolveExisting(candidate, projectRoot, out var fileUri)) continue;

            spans ??= [];
            if (match.Index > copied) Add(text[copied..match.Index], ink, null);
            Add(candidate, Ink.Link, fileUri);
            copied = rawEnd;
        }
        if (spans is null || copied == 0) return null;
        if (copied < text.Length) Add(text[copied..], ink, null);
        return spans;

        void Add(string value, Ink style, string? link)
        {
            if (value.Length == 0) return;
            if (spans.Count != 0 && spans[^1].Ink == style && spans[^1].Link == link)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + value };
            else spans.Add(new(value, style, link));
        }
    }

    internal static bool TryParseLocalFileUri(string? target, out string localPath, out int? line, out int? column)
    {
        localPath = "";
        line = null;
        column = null;
        if (!TuiHyperlinkPolicy.IsSafeLocalFileUri(target)) return false;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc) return false;

        var path = uri.LocalPath;
        if (string.IsNullOrWhiteSpace(path)) return false;

        // Parse fragment #L123, #L123-L145, #L123C5
        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            var frag = uri.Fragment.TrimStart('#');
            if (frag.StartsWith('L') || frag.StartsWith('l'))
            {
                var rest = frag[1..];
                var sep = rest.IndexOfAny(['C', 'c', '-', ':']);
                var linePart = sep >= 0 ? rest[..sep] : rest;
                line = ParseOptionalPositiveInt(linePart);
                if (sep >= 0 && rest[sep] is 'C' or 'c' or ':')
                    column = ParseOptionalPositiveInt(rest[(sep + 1)..]);
            }
        }

        // Also tolerate file:///C:/foo.cs:42[:5] without '#'
        if (line is null)
        {
            var colonAnchor = LineAnchorSuffixRegex().Match(path);
            if (colonAnchor.Success)
            {
                path = colonAnchor.Groups["base"].Value;
                line = ParseOptionalPositiveInt(colonAnchor.Groups["cl"].Value);
                column = ParseOptionalPositiveInt(colonAnchor.Groups["cc"].Value);
            }
        }

        try
        {
            localPath = Path.GetFullPath(path);
            return localPath.Length > 0 && !localPath.StartsWith("\\\\", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static string BuildFileUri(string fullPath, int? line = null, int? column = null)
    {
        var normalized = Path.GetFullPath(fullPath);
        var uriBuilder = new Uri(normalized).AbsoluteUri;
        if (line is > 0)
        {
            uriBuilder += column is > 0
                ? $"#L{line.Value.ToString(CultureInfo.InvariantCulture)}C{column.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"#L{line.Value.ToString(CultureInfo.InvariantCulture)}";
        }
        return uriBuilder;
    }

    internal static string FormatForCopy(string target)
    {
        if (!TryParseLocalFileUri(target, out var localPath, out var line, out var col))
            return target;
        if (line is > 0)
            return col is > 0 ? $"{localPath}:{line.Value}:{col.Value}" : $"{localPath}:{line.Value}";
        return localPath;
    }

    internal static FuiLinkOpenResult Open(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return new(false, "链接为空");

        if (TuiHyperlinkPolicy.IsSafeUrl(target))
        {
            return TryOpenWithShellDetached(target, $"已打开链接：{TerminalText.Clip(target, 48)}", "链接");
        }

        if (!TryParseLocalFileUri(target, out var localPath, out var line, out var col))
            return new(false, "不支持的链接目标");

        var isDir = Directory.Exists(localPath);
        var isFile = !isDir && File.Exists(localPath);
        if (!isDir && !isFile)
            return new(false, $"路径不存在：{TerminalText.Clip(Path.GetFileName(localPath) is { Length: > 0 } n ? n : localPath, 48)}");

        var display = FormatShortLabel(localPath, line, col);
        try
        {
            if (isDir)
                return TryOpenWithShellDetached(localPath, $"已打开目录：{display}", "目录");

            var ext = Path.GetExtension(localPath);
            if (RevealOnlyExtensions.Contains(ext))
                return RevealInFileManager(localPath, display);

            var isShellUnsafeScript = ScriptShellUnsafeExtensions.Contains(ext);
            var preferCodeEditor = (line is > 0 && (EditorFriendlyExtensions.Contains(ext) || ext.Length == 0)) ||
                                   isShellUnsafeScript;
            if (preferCodeEditor && TryOpenInVsCode(localPath, line, col))
                return new(true, $"已在编辑器打开：{display}");

            // Never ShellExecute .js/.ps1/.sh scripts directly when no editor is available.
            if (isShellUnsafeScript)
                return RevealInFileManager(localPath, display);

            return TryOpenWithShellDetached(localPath, $"已打开文件：{display}", "文件");
        }
        catch (Exception ex)
        {
            return new(false, $"打开失败：{ex.Message}");
        }
    }

    internal static void ClearCacheForTests() => ExistenceCache.Clear();

    private static FuiLinkOpenResult RevealInFileManager(string fullPath, string display)
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = false
            });
            return new(true, $"已在资源管理器中定位：{display}");
        }
        var parent = Path.GetDirectoryName(fullPath) ?? fullPath;
        return TryOpenWithShellDetached(parent, $"已打开所在目录：{display}", "目录");
    }

    private static FuiLinkOpenResult TryOpenWithShellDetached(string target, string successMessage, string kindLabel)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true })?.Dispose();
                return new(true, successMessage);
            }
            var hasDisplay = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) ||
                             !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            if (!OperatingSystem.IsMacOS() && !hasDisplay)
            {
                // SSH / 无头 / Chrix 环境下调用 xdg-open 可能拉起 vi/less/lynx 劫持 FUI TTY，直接拒绝并回显目标。
                return new(false, $"无图形会话，未调用 xdg-open；请手动打开{kindLabel}：{target}");
            }
            var opener = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            var psi = new ProcessStartInfo(opener)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(target);
            var proc = Process.Start(psi);
            if (proc is null) return new(false, $"无法启动 {opener} 打开{kindLabel}。");
            try { proc.StandardInput.Close(); } catch { }
            proc.Dispose();
            return new(true, successMessage);
        }
        catch (Exception ex)
        {
            return new(false, $"打开{kindLabel}失败：{ex.Message}");
        }
    }

    private static bool TryOpenInVsCode(string fullPath, int? line, int? col)
    {
        var cli = CachedVsCodeCli.Value;
        if (string.IsNullOrEmpty(cli)) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cli,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (line is > 0)
            {
                psi.ArgumentList.Add("--goto");
                var spec = col is > 0
                    ? $"{fullPath}:{line.Value.ToString(CultureInfo.InvariantCulture)}:{col.Value.ToString(CultureInfo.InvariantCulture)}"
                    : $"{fullPath}:{line.Value.ToString(CultureInfo.InvariantCulture)}";
                psi.ArgumentList.Add(spec);
            }
            else
            {
                psi.ArgumentList.Add(fullPath);
            }
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindVsCodeCli()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        string[] names = OperatingSystem.IsWindows() ? ["code.cmd", "code.exe"] : ["code", "cursor", "codium"];
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (dir.Length == 0) continue;
            foreach (var name in names)
            {
                try
                {
                    var full = Path.Combine(dir, name);
                    if (FuFuCode.Core.PlatformFs.IsExecutableFile(full)) return full;
                }
                catch { }
            }
        }
        return null;
    }

    private static string FormatShortLabel(string fullPath, int? line, int? col)
    {
        var leaf = Path.GetFileName(fullPath.TrimEnd('/', '\\'));
        var name = string.IsNullOrEmpty(leaf) ? fullPath : leaf;
        if (line is > 0)
            name += col is > 0 ? $":{line.Value}:{col.Value}" : $":{line.Value}";
        return TerminalText.Clip(name, 48);
    }

    private static bool TryMapLocalPath(string raw, string? projectRoot, out string fullPath)
    {
        fullPath = "";
        var path = raw.Trim();
        if (path.Length == 0 || path.IndexOfAny(['\0', '\r', '\n', '*', '?', '<', '>', '|']) >= 0)
            return false;
        if (path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return false;
            path = Path.Combine(home, path[2..]);
        }
        else if (OperatingSystem.IsWindows())
        {
            path = FuFuCode.Core.Backend.KernelPathResolver.ConvertWindowsForeignPath(path, projectRoot);
            if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is not ('\\' or '/'))
                return false;
        }

        try
        {
            var isRooted = Path.IsPathRooted(path);
            if (OperatingSystem.IsWindows() && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal))
                return false;
            if (isRooted)
            {
                var trimmed = path.TrimEnd('/', '\\');
                if (trimmed.Length <= 2 && trimmed.EndsWith(':')) return false; // ignore bare "C:\"
                fullPath = Path.GetFullPath(path);
                return !fullPath.StartsWith("\\\\", StringComparison.Ordinal);
            }
            if (string.IsNullOrWhiteSpace(projectRoot)) return false;
            var cleanRel = path.TrimEnd('/', '\\');
            if (cleanRel is "" or "." or "..") return false;
            var combined = Path.GetFullPath(path, projectRoot);
            // Relative path links must stay inside projectRoot (explicit absolute paths still allowed).
            var rootFull = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!combined.Equals(rootFull, cmp) &&
                !combined.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp))
                return false;
            fullPath = combined;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool ProbeExists(string fullPath, out bool isDirectory)
    {
        var now = Stopwatch.GetTimestamp();
        if (ExistenceCache.TryGetValue(fullPath, out var cached) && now - cached.Stamp <= ExistenceCacheTtlTicks)
        {
            isDirectory = cached.IsDir;
            return cached.Exists;
        }

        var exists = false;
        isDirectory = false;
        try
        {
            if (File.Exists(fullPath))
            {
                exists = true;
            }
            else if (Directory.Exists(fullPath))
            {
                exists = true;
                isDirectory = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            exists = false;
        }

        if (ExistenceCache.Count >= ExistenceCacheCap)
            ExistenceCache.Clear();
        ExistenceCache[fullPath] = (exists, isDirectory, now);
        return exists;
    }

    private static bool LooksWorthProbing(string candidate, string? projectRoot)
    {
        if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return true;
        if (candidate.Length >= 3 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':' && candidate[2] is '\\' or '/')
            return true;
        if (!OperatingSystem.IsWindows() && candidate.Length >= 3 && candidate[0] == '/' && candidate.IndexOf('/', 1) > 0)
            return true;
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        if (candidate.IndexOfAny(['/', '\\']) >= 0) return true;
        // Bare filename.ext (e.g. README.md): skip numeric versions (1.0, 2.3.20) and short non-files.
        var dot = candidate.LastIndexOf('.');
        if (dot <= 0 || dot + 1 >= candidate.Length) return false;
        if (char.IsDigit(candidate[0]) && candidate[..dot].All(c => char.IsDigit(c) || c == '.'))
            return false;
        return true;
    }

    private static int TrimTrailingPunctuation(string text, int start, int end)
    {
        while (end > start && text[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ']' or '}' or ')' or '。' or '，' or '、' or '；' or '：' or '！' or '？' or '）' or '】' or '》' or '」')
        {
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

    private static int? ParseOptionalPositiveInt(string? raw) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}
