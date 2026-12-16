using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS;
#if FUFUREFS_STORE
using FuFuReFS.Store;
#endif

namespace FuFuCode.Core.Backend;

internal static class WorkspaceFiles
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static string Key(string path) => OperatingSystem.IsWindows() ? Full(path).ToUpperInvariant() : Full(path);
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Id() => Guid.NewGuid().ToString("N")[..10];
    internal static bool ShortId(string name) => name.Length == 10 && name.All(char.IsAsciiHexDigit);
    internal static bool Within(string child, string parent) => Path.GetRelativePath(parent, child) is var r &&
        !Path.IsPathRooted(r) && r != ".." && !r.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    internal static void NoLinks(string path)
    {
        var full = Full(path);
        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 不向根目录 `/` 无限追溯，避免误杀 Fedora Silverblue（/home -> /var/home）等系统级祖先软链；
            // 仅校验路径自身是否为符号链接（含悬空软链）。
            if (PlatformFs.IsSymlinkOrReparsePoint(full))
                throw new IOException("托管路径不能经过链接：" + full);
            return;
        }
        for (var p = new DirectoryInfo(full); p is not null; p = p.Parent)
            if (p.LinkTarget is not null || (p.Exists || File.Exists(p.FullName)) && File.GetAttributes(p.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("托管路径不能经过链接：" + p.FullName);
    }
    internal static void NoLinksBelow(string anchorRoot, string path)
    {
        PlatformFs.EnsureNoSymlinkBelowAnchor(anchorRoot, path, "托管路径");
    }
    internal static void Direct(string path, string parent)
    {
        if (!Comparer.Equals(Path.GetDirectoryName(Full(path)), Full(parent)) || !ShortId(Path.GetFileName(path)))
            throw new IOException("拒绝处理非托管目录：" + path);
        NoLinksBelow(parent, path);
    }
    internal static T Read<T>(string path) { NoLinks(path); return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException(path); }
    internal static void Save<T>(string path, T value)
    {
        var tmp = path + "." + Id() + ".tmp";
        try { File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(value, Json)); File.Move(tmp, path, true); }
        finally { File.Delete(tmp); }
    }
    internal static async Task<FileStream> LockAsync(string path, CancellationToken ct)
    {
        NoLinks(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        while (true)
        {
            ct.ThrowIfCancellationRequested(); try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when ((e.HResult & 65535) is 11 or 32 or 33) { await Task.Delay(25, ct); }
        }
    }
    // Do not follow or chmod link targets (including external junctions) during reclamation.
    // Linux 下由 PlatformFs.DeleteEntryIncludingSymlinks 处理悬空软链、目录软链与只读父目录。
    internal static void DeleteTree(string path)
    {
        if (OperatingSystem.IsWindows()) ReFS.DeleteDirectory(path);
        else PlatformFs.DeleteEntryIncludingSymlinks(path);
    }

    internal static bool Clone(string source, string target, WorkspacePool pool, CancellationToken ct,
        LinkMapping? links = null, bool physical = false)
    {
        var options = new CloneOptions
        {
            Mode = physical || !pool.Support.Supported ? CloneMode.PhysicalCopy : CloneMode.Auto,
            SmallFileBytes = pool.Options.SmallFileBytes,
            Links = links
        };
#if FUFUREFS_STORE
        return WorkspaceCloner.Auto.CloneAsync(source, target, options, ct).GetAwaiter().GetResult().Saturated;
#else
        return ReFS.CloneDirectory(source, target, options, ct).ReferenceLimitFallbacks != 0;
#endif
    }
}
