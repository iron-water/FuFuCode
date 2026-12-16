using System.Diagnostics;
using System.Text.Json;

namespace FuFuCode.Core.Hosting;

/// <summary>正在运行的宿主写在数据根里的连接信息；令牌只在本用户可读的数据根里出现。</summary>
public sealed record HostEndpointInfo(int Pid, int Port, string Token, int Protocol, string Epoch, DateTimeOffset StartedAtUtc);

/// <summary>
/// 宿主按数据根划分：一个数据根至多一个宿主，开发用的隔离数据根自然连不到真实会话。
/// 布局：&lt;数据根&gt;/host/endpoint.json 与 host.lock。
/// </summary>
public static class HostEndpointFile
{
    public static string DirectoryOf(AppDataLayout layout) => Path.Combine(layout.Root, "host");

    public static string PathOf(AppDataLayout layout) => Path.Combine(DirectoryOf(layout), "endpoint.json");

    public static string LockPathOf(AppDataLayout layout) => Path.Combine(DirectoryOf(layout), "host.lock");

    public static void Write(AppDataLayout layout, HostEndpointInfo info)
    {
        var directory = EnsureHostDirectory(layout);
        var temp = Path.Combine(directory, $".endpoint.{Guid.NewGuid():N}.tmp");
        var payload = JsonSerializer.SerializeToUtf8Bytes(info, HostProtocol.Json);
        if (!OperatingSystem.IsWindows())
        {
            using var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            stream.Write(payload);
        }
        else
        {
            File.WriteAllBytes(temp, payload);
        }
        File.Move(temp, PathOf(layout), overwrite: true);
    }

    internal static string EnsureHostDirectory(AppDataLayout layout)
    {
        var directory = Directory.CreateDirectory(DirectoryOf(layout)).FullName;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
        return directory;
    }

    /// <summary>读取活着的宿主；文件缺失、损坏或进程已退出时返回 null。</summary>
    public static HostEndpointInfo? Read(AppDataLayout layout)
    {
        HostEndpointInfo? info;
        try { info = JsonSerializer.Deserialize<HostEndpointInfo>(File.ReadAllBytes(PathOf(layout)), HostProtocol.Json); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        if (info is null || info.Port <= 0 || string.IsNullOrEmpty(info.Token) || !IsAlive(info)) return null;
        return info;
    }

    /// <summary>只删自己写的那份，避免误删接替者的端点。</summary>
    public static void Delete(AppDataLayout layout, string epoch)
    {
        try
        {
            var path = PathOf(layout);
            var current = JsonSerializer.Deserialize<HostEndpointInfo>(File.ReadAllBytes(path), HostProtocol.Json);
            if (current?.Epoch == epoch) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static bool IsAlive(HostEndpointInfo info)
    {
        if (info.Pid <= 0) return false;
        if (info.Pid == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(info.Pid);
            if (process.HasExited) return false;
            if (OperatingSystem.IsLinux())
            {
                // 独立守护进程为 FumoHost / dotnet，进程内嵌入式宿主（如 CLI / App / 测试可执行文件）为 FuFuCode*；
                // 同时结合启动时间，防止内核 PID 复用把无关进程误判为旧宿主。
                var nameMatches =
                    PlatformFs.IsLinuxProcessMatchingName(info.Pid, "FumoHost") ||
                    PlatformFs.IsLinuxProcessMatchingName(info.Pid, "FuFuCode") ||
                    PlatformFs.IsLinuxProcessMatchingName(info.Pid, "dotnet");
                if (!nameMatches) return false;
                if (info.StartedAtUtc != default)
                {
                    try
                    {
                        if (process.StartTime.ToUniversalTime() > info.StartedAtUtc.AddSeconds(5))
                            return false;
                    }
                    catch (Exception e) when (e is IOException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
                }
            }
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }
}

/// <summary>数据根级单实例锁：独占打开锁文件，进程退出时操作系统自动释放。</summary>
public sealed class HostInstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private HostInstanceLock(FileStream stream) => _stream = stream;

    public static HostInstanceLock? TryAcquire(AppDataLayout layout)
    {
        HostEndpointFile.EnsureHostDirectory(layout);
        try
        {
            return new(new FileStream(HostEndpointFile.LockPathOf(layout), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.None));
        }
        catch (IOException) { return null; }
    }

    public void Dispose() => _stream.Dispose();
}
