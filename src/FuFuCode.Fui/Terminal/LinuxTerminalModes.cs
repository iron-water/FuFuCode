using System.Runtime.InteropServices;

namespace FuFuCode.Fui;

internal enum StdinPollResult
{
    Timeout,
    Ready,
    Closed
}

/// <summary>
/// Linux 原生 POSIX 终端辅助层（ABI 偏移已在 WSL x86_64/arm64 asm-generic 实测核验，严格受 OperatingSystem.IsLinux() 守卫）：
/// - 保存/恢复 termios，关闭 IXON/IXOFF（防止 Ctrl+S 冻屏）与 IEXTEN（防止 Ctrl+V 被行规程吞掉）；
/// - 提供可中断 poll(2) 轮询，彻底避免 Console.ReadKey(true) 退出时永久阻塞并与 /update relaunch 争抢 TTY fd 0；
/// - 提供 execv(3) 原位替换进程映像，实现无父子抢 TTY 的平滑重启。
/// </summary>
internal sealed class LinuxTerminalModes
{
    private const int StdinFd = 0;
    private const int TermiosSize = 60;
    private const int OffsetIFlag = 0;
    private const int OffsetLFlag = 12;
    private const int TcsaNow = 0;
    private const uint Ixon = 0x0400;
    private const uint Ixoff = 0x1000;
    private const uint Iexten = 0x8000;

    private const short PollIn = 0x0001;
    private const short PollErr = 0x0008;
    private const short PollHup = 0x0010;
    private const short PollNval = 0x0020;

    private readonly byte[] _saved = new byte[TermiosSize];
    private bool _hasSaved;

    public void Enable()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var current = new byte[TermiosSize];
            if (TcGetAttr(StdinFd, current) != 0) return;
            if (!_hasSaved)
            {
                Buffer.BlockCopy(current, 0, _saved, 0, TermiosSize);
                _hasSaved = true;
            }
            var iflag = MemoryMarshal.Read<uint>(current.AsSpan(OffsetIFlag, 4));
            var lflag = MemoryMarshal.Read<uint>(current.AsSpan(OffsetLFlag, 4));
            iflag &= ~(Ixon | Ixoff);
            lflag &= ~Iexten;
            MemoryMarshal.Write(current.AsSpan(OffsetIFlag, 4), in iflag);
            MemoryMarshal.Write(current.AsSpan(OffsetLFlag, 4), in lflag);
            _ = TcSetAttr(StdinFd, TcsaNow, current);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public void Restore()
    {
        if (!OperatingSystem.IsLinux() || !_hasSaved) return;
        try
        {
            _ = TcSetAttr(StdinFd, TcsaNow, _saved);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static StdinPollResult PollStdin(int timeoutMs)
    {
        if (!OperatingSystem.IsLinux()) return StdinPollResult.Ready;
        try
        {
            var pfd = new PollFd { Fd = StdinFd, Events = PollIn, Revents = 0 };
            var rc = Poll(ref pfd, 1, timeoutMs);
            if (rc <= 0) return StdinPollResult.Timeout;
            if ((pfd.Revents & PollIn) != 0) return StdinPollResult.Ready;
            if ((pfd.Revents & (PollHup | PollErr | PollNval)) != 0) return StdinPollResult.Closed;
            return StdinPollResult.Timeout;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return StdinPollResult.Ready;
        }
    }

    /// <summary>在 Unix 上以 execv 原位替换当前进程，避免父进程残留线程争抢 TTY fd 0。</summary>
    public static bool TryExecReplace(string executablePath, IReadOnlyList<string> arguments)
    {
        if (OperatingSystem.IsWindows()) return false;
        var ptrs = new nint[arguments.Count + 2];
        try
        {
            Console.Out.Flush();
            Console.Error.Flush();
            ptrs[0] = Marshal.StringToCoTaskMemUTF8(executablePath);
            for (var i = 0; i < arguments.Count; i++)
                ptrs[i + 1] = Marshal.StringToCoTaskMemUTF8(arguments[i]);
            ptrs[^1] = 0;
            _ = ExecV(executablePath, ptrs);
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            foreach (var p in ptrs)
            {
                if (p != 0) Marshal.ZeroFreeCoTaskMemUTF8(p);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", EntryPoint = "tcgetattr", SetLastError = true)]
    private static extern int TcGetAttr(int fd, [Out] byte[] termios);

    [DllImport("libc", EntryPoint = "tcsetattr", SetLastError = true)]
    private static extern int TcSetAttr(int fd, int optionalActions, [In] byte[] termios);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fds, nuint nfds, int timeout);

    [DllImport("libc", EntryPoint = "execv", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int ExecV([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, [In] nint[] argv);
}
