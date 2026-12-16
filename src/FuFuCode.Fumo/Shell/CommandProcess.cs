using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FuFuCode.Core.Backend;

/// <summary>启动器必须返回真实进程句柄；保持两个输出流独立，便于取消后排空和查询退出码。</summary>
public interface ICommandProcess : IDisposable
{
    int Id { get; }
    int ExitCode { get; }
    bool HasExited { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    Task WaitForExitAsync(CancellationToken token);
    void Kill();
}

public interface ISandboxExecutionService
{
    string ProviderId { get; }
    ValueTask<ICommandProcess> StartAsync(ProcessStartInfo start, CancellationToken token);
}

internal sealed class LocalCommandProcess(Process child, int processGroupId) : ICommandProcess
{
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private int _killed;

    internal static ValueTask<ICommandProcess> Start(ProcessStartInfo start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) return ValueTask.FromResult(WindowsJobProcess.Start(start));

        // POSIX 语义对齐 Windows Job Object：
        // 1. 重定向 stdin 并立即关闭（等价 /dev/null EOF），防止交互命令永久挂起或窃取 FUI 的 TTY；
        // 2. 通过 setsid（不加 --fork）在独立会话/进程组启动，使子进程 PID == PGID，
        //    超时/取消/销毁时用 kill(-pgid, SIGKILL) 连同脱离父进程的孙进程一并收割，彻底杜绝 `cmd &` 拖死 stdout 管道。
        var launch = CloneForUnix(start, out var usesSetsid);
        var process = Process.Start(launch) ?? throw new IOException("系统未返回进程句柄。");
        try
        {
            if (launch.RedirectStandardInput && !start.RedirectStandardInput)
                process.StandardInput.Close();
        }
        catch { }

        return ValueTask.FromResult<ICommandProcess>(new LocalCommandProcess(process, usesSetsid ? process.Id : 0));
    }

    private static ProcessStartInfo CloneForUnix(ProcessStartInfo original, out bool usesSetsid)
    {
        var setsid = FindSetsid();
        usesSetsid = setsid is not null;
        var clone = new ProcessStartInfo
        {
            FileName = usesSetsid ? setsid! : original.FileName,
            WorkingDirectory = original.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = original.RedirectStandardOutput,
            RedirectStandardError = original.RedirectStandardError,
            StandardOutputEncoding = original.StandardOutputEncoding,
            StandardErrorEncoding = original.StandardErrorEncoding,
            StandardInputEncoding = original.StandardInputEncoding,
        };
        if (usesSetsid)
            clone.ArgumentList.Add(original.FileName);
        foreach (var arg in original.ArgumentList)
            clone.ArgumentList.Add(arg);
        if (original.ArgumentList.Count == 0 && !string.IsNullOrEmpty(original.Arguments) && !usesSetsid)
            clone.Arguments = original.Arguments;

        clone.Environment.Clear();
        foreach (var kv in original.Environment)
        {
            if (kv.Value is not null)
                clone.Environment[kv.Key] = kv.Value;
        }
        return clone;
    }

    internal static string? FindSetsid()
    {
        foreach (var candidate in new[] { "/usr/bin/setsid", "/bin/setsid" })
        {
            if (PlatformFs.IsExecutableFile(candidate)) return candidate;
        }
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), "setsid");
                    if (PlatformFs.IsExecutableFile(full)) return full;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    internal static void KillProcessGroup(int pgid)
    {
        if (OperatingSystem.IsWindows() || pgid <= 1) return;
        try
        {
            _ = UnixKill(-pgid, SigTerm);
            _ = UnixKill(-pgid, SigKill);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public int Id => child.Id;
    public int ExitCode => child.ExitCode;
    public bool HasExited => child.HasExited;
    public StreamReader StandardOutput => child.StandardOutput;
    public StreamReader StandardError => child.StandardError;
    public Task WaitForExitAsync(CancellationToken token) => child.WaitForExitAsync(token);

    public void Kill()
    {
        Interlocked.Exchange(ref _killed, 1);
        if (processGroupId > 1)
            KillProcessGroup(processGroupId);
        try { child.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        try
        {
            if (processGroupId > 1 && (!child.HasExited || Volatile.Read(ref _killed) != 0))
                KillProcessGroup(processGroupId);
        }
        catch { }
        try { child.StandardOutput.Dispose(); } catch { }
        try { child.StandardError.Dispose(); } catch { }
        try { child.StandardInput.Dispose(); } catch { }
        child.Dispose();
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);
}
