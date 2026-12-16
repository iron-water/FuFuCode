using System.Runtime.InteropServices;
using System.Text;

namespace FuFuCode.Core;

/// <summary>
/// 跨平台文件系统与 POSIX 语义单一事实源（零外部依赖，位于微内核最底层）：
/// - 平台路径比较（Windows 忽略大小写，Linux/Unix 精确区分大小写）；
/// - 私有文件/目录原子创建与权限收紧（Unix 0600/0700，杜绝 0644 窗口泄漏）；
/// - 原子替换时保留工作区原文件权限（+x / 0600，屏蔽 SUID/SGID）；
/// - 支持悬空符号链接的真实路径解析（防止 link -> ~/.ssh/new 绕过安全审批）；
/// - 严格限定在锚点根目录之下的符号链接逃逸检查（兼容 Fedora Silverblue /home -> /var/home）；
/// - Linux statx(2) 架构无关非普通文件检测（拦截 FIFO/socket/设备文件永久阻塞）；
/// - 含悬空软链与目录软链的 POSIX 安全删除；
/// - POSIX 可执行位校验（PATH 探测）。
/// </summary>
public static class PlatformFs
{
    private const int MaxSymlinkHops = 40;

    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsSubPathOf(string candidate, string root)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(root)) return false;
        var normCandidate = TrimEndSeparators(Path.GetFullPath(candidate));
        var normRoot = TrimEndSeparators(Path.GetFullPath(root));
        if (string.Equals(normCandidate, normRoot, PathComparison)) return true;
        var prefix = normRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normRoot
            : normRoot + Path.DirectorySeparatorChar;
        return normCandidate.StartsWith(prefix, PathComparison);
    }

    public static string TrimEndSeparators(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

#pragma warning disable CA1416
    public static readonly UnixFileMode PrivateDirMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static readonly UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode StrippedSpecialBits = UnixFileMode.SetUser | UnixFileMode.SetGroup;
#pragma warning restore CA1416

    public static void EnsurePrivateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        if (!Directory.Exists(path))
            Directory.CreateDirectory(path, PrivateDirMode);
        try { File.SetUnixFileMode(path, PrivateDirMode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    public static void EnsurePrivateFileMode(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try { File.SetUnixFileMode(path, PrivateFileMode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    public static FileStream OpenPrivateFileForCreate(string path, FileShare share = FileShare.None)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) EnsurePrivateDirectory(parent);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = share,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFileMode;
        return new FileStream(path, options);
    }

    public static void WritePrivateBytesAtomic(string path, ReadOnlySpan<byte> content)
    {
        var fullPath = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent)) EnsurePrivateDirectory(parent);
        var tmp = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var stream = OpenPrivateFileForCreate(tmp, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: false);
            }
            if (!OperatingSystem.IsWindows())
                EnsurePrivateFileMode(tmp);
            File.Move(tmp, fullPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void WritePrivateTextAtomic(string path, string content, Encoding? encoding = null)
    {
        var bytes = (encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).GetBytes(content);
        WritePrivateBytesAtomic(path, bytes);
    }

    public static UnixFileMode? ReadPreservableMode(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null) return null;
            return File.GetUnixFileMode(path) & ~StrippedSpecialBits;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    public static void ApplyPreservedMode(string path, UnixFileMode? mode)
    {
        if (OperatingSystem.IsWindows() || mode is null) return;
        try { File.SetUnixFileMode(path, mode.Value & ~StrippedSpecialBits); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    /// <summary>
    /// 迭代展开路径中的全部符号链接（支持悬空软链与不存在的尾段路径）。
    /// 例如 workspace/link -> ~/.ssh/new_key 会解析为 /home/user/.ssh/new_key。
    /// </summary>
    public static string ResolveRealPath(string path)
    {
        var current = Path.GetFullPath(path);
        for (var hop = 0; hop < MaxSymlinkHops; hop++)
        {
            var root = Path.GetPathRoot(current) ?? string.Empty;
            var rest = current[root.Length..];
            var parts = rest.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            var prefix = root;
            var resolvedLink = false;
            for (var i = 0; i < parts.Length; i++)
            {
                prefix = Path.Combine(prefix, parts[i]);
                var linkTarget = TryReadLinkTarget(prefix);
                if (linkTarget is null) continue;

                var parentDir = Path.GetDirectoryName(prefix);
                if (string.IsNullOrEmpty(parentDir)) parentDir = root;
                var combined = Path.IsPathRooted(linkTarget)
                    ? linkTarget
                    : Path.Combine(parentDir, linkTarget);

                for (var j = i + 1; j < parts.Length; j++)
                    combined = Path.Combine(combined, parts[j]);

                current = Path.GetFullPath(combined);
                resolvedLink = true;
                break;
            }

            if (!resolvedLink) return current;
        }

        return current;
    }

    /// <summary>
    /// 检查 <paramref name="targetPath"/> 相对于 <paramref name="anchorRoot"/> 之下的每一段均不含符号链接或目录联接，
    /// 并且最终路径严格落在规范化后的 <paramref name="anchorRoot"/> 内部。
    /// 不会因为操作系统级祖先软链（如 Fedora Silverblue 的 /home -> /var/home）误报。
    /// </summary>
    public static void EnsureNoSymlinkBelowAnchor(string anchorRoot, string targetPath, string? errorContext = null)
    {
        var normAnchor = TrimEndSeparators(Path.GetFullPath(anchorRoot));
        var normTarget = TrimEndSeparators(Path.GetFullPath(targetPath));

        if (!IsSubPathOf(normTarget, normAnchor))
            throw new UnauthorizedAccessException($"{errorContext ?? "路径"} 超出允许根目录：{targetPath}");

        var relative = Path.GetRelativePath(normAnchor, normTarget);
        if (relative != ".")
        {
            var segments = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var walk = normAnchor;
            foreach (var segment in segments)
            {
                if (segment == "..")
                    throw new UnauthorizedAccessException($"{errorContext ?? "路径"} 包含越界父段：{targetPath}");
                walk = Path.Combine(walk, segment);
                if (IsSymlinkOrReparsePoint(walk))
                    throw new IOException($"{errorContext ?? "路径"} 不允许包含符号链接：{walk}");
            }
        }

        // 同时核验真实路径（兼容 OS 级祖先软链）未逃逸出真实锚点根。
        var realAnchor = TrimEndSeparators(ResolveRealPath(normAnchor));
        var realTarget = TrimEndSeparators(ResolveRealPath(normTarget));
        if (!IsSubPathOf(realTarget, realAnchor))
            throw new UnauthorizedAccessException($"{errorContext ?? "路径"} 经符号链接逃逸出根目录：{targetPath}");
    }

    public static bool IsSymlinkOrReparsePoint(string path)
    {
        if (TryReadLinkTarget(path) is not null) return true;
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    public static string? TryReadLinkTarget(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.LinkTarget is { } fileTarget) return fileTarget;
            var di = new DirectoryInfo(path);
            if (di.LinkTarget is { } dirTarget) return dirTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        return null;
    }

    /// <summary>
    /// 检测路径是否指向 FIFO 命名管道、Unix socket、字符或块设备等特殊文件（不可直接阻塞式读取）。
    /// 在 Linux 上通过架构无关的 <c>statx(2)</c> 实现，避免 <c>open(2)</c> 在 FIFO 上永久挂起。
    /// </summary>
    public static bool TryGetNonRegularFileKind(string path, out string? kind, bool followSymlinks = true)
    {
        kind = null;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            Span<byte> buf = stackalloc byte[256];
            var flags = followSymlinks ? 0 : LinuxAtSymlinkNoFollow;
            var rc = LinuxStatx(LinuxAtFdcwd, path, flags, LinuxStatxType, ref MemoryMarshal.GetReference(buf));
            if (rc != 0) return false;
            var mode = MemoryMarshal.Read<ushort>(buf.Slice(28, 2));
            var fileType = mode & 0xF000;
            kind = fileType switch
            {
                0x1000 => "FIFO 命名管道",
                0xC000 => "Unix 套接字",
                0x2000 => "字符设备",
                0x6000 => "块设备",
                _ => null
            };
            return kind is not null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>校验文件存在且在 Unix 上具有至少一个可执行位（用户/组/其他）。</summary>
    public static bool IsExecutableFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        if (TryGetNonRegularFileKind(path, out _)) return false;
        try
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode anyExec = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (mode & anyExec) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// 跨平台删除单个文件/目录/软链（解决 Linux 下悬空软链与目录软链导致 <c>File.Exists</c> 返回 false 的漏删问题，
    /// 以及只读父目录阻止 unlink 的问题）。
    /// </summary>
    public static void DeleteEntryIncludingSymlinks(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        EnsureParentWritableOnUnix(path);

        if (!OperatingSystem.IsWindows() && TryReadLinkTarget(path) is not null)
        {
            // POSIX 下所有符号链接（含目录软链和悬空软链）统一用 unlink(File.Delete)。
            File.Delete(path);
            return;
        }

        if (Directory.Exists(path))
        {
            if (IsSymlinkOrReparsePoint(path))
            {
                Directory.Delete(path, recursive: false);
                return;
            }
            MakeDirectoryWritableRecursiveOnUnix(path);
            Directory.Delete(path, recursive: true);
            return;
        }

        if (File.Exists(path))
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    File.SetAttributes(path, FileAttributes.Normal);
            }
            catch { }
            File.Delete(path);
        }
    }

    /// <summary>
    /// 校验指定 PID 在 Linux 上是否为仍指向同一可执行名（避免陈旧 PID 被无关进程复用造成探活死循环）。
    /// </summary>
    public static bool IsLinuxProcessMatchingName(int pid, string expectedNameSubstring)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0) return true;
        try
        {
            var cmdlinePath = $"/proc/{pid}/cmdline";
            if (!File.Exists(cmdlinePath)) return false;
            var raw = File.ReadAllText(cmdlinePath, Encoding.UTF8);
            if (raw.Contains(expectedNameSubstring, StringComparison.OrdinalIgnoreCase)) return true;
            var commPath = $"/proc/{pid}/comm";
            if (File.Exists(commPath) &&
                File.ReadAllText(commPath, Encoding.UTF8).Contains(expectedNameSubstring, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsureParentWritableOnUnix(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
        try
        {
            var mode = File.GetUnixFileMode(parent);
            const UnixFileMode needed = UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if ((mode & needed) != needed)
                File.SetUnixFileMode(parent, mode | needed);
        }
        catch { }
    }

    private static void MakeDirectoryWritableRecursiveOnUnix(string dir)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(dir);
            const UnixFileMode needed = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if ((mode & needed) != needed)
                File.SetUnixFileMode(dir, mode | needed);
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (TryReadLinkTarget(sub) is not null) continue;
                MakeDirectoryWritableRecursiveOnUnix(sub);
            }
        }
        catch { }
    }

    private const int LinuxAtFdcwd = -100;
    private const int LinuxAtSymlinkNoFollow = 0x100;
    private const uint LinuxStatxType = 0x1;

    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int LinuxStatx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags, uint mask, ref byte statxbuf);
}
