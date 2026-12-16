using System;
using System.IO;
using System.Linq;

namespace FuFuCode.Core.Extensions;

internal static class ExtensionPathGuard
{
    public static string Segment(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 180 ||
            value.EndsWith('.') || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')))
            throw new InvalidDataException("扩展路径标识不是合法的单个名称。");
        var stem = value.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             stem[3] is >= '1' and <= '9'))
            throw new InvalidDataException("扩展路径包含保留设备名称。");
        return value;
    }

    public static string Within(string root, params string[] segments)
    {
        var fullRoot = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(new[] { fullRoot }.Concat(segments).ToArray()));
        if (!PlatformFs.IsSubPathOf(path, fullRoot))
            throw new InvalidDataException("扩展路径越出受管目录。");
        RejectLinks(fullRoot, path);
        return path;
    }

    /// <summary>
    /// 仅校验 <paramref name="anchorRoot"/> 之下的相对路径段（不向上穿越到根目录 `/`），
    /// 兼容 Fedora Silverblue（`/home -> /var/home`）等操作系统级祖先符号链接。
    /// </summary>
    public static void RejectLinks(string anchorRoot, string path)
    {
        try
        {
            PlatformFs.EnsureNoSymlinkBelowAnchor(anchorRoot, path, "扩展载荷路径");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("扩展载荷路径不能经过符号链接或目录联接。", ex);
        }
    }

    public static void RejectLinks(string path)
    {
        var full = Path.GetFullPath(path);
        if (PlatformFs.IsSymlinkOrReparsePoint(full))
            throw new InvalidDataException("扩展载荷路径不能经过符号链接或目录联接。");
    }
}
