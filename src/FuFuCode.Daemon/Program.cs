using System.Runtime.InteropServices;
using FuFuCode.Core;
using FuFuCode.Core.Runtimes;
using FuFuCode.Daemon;

// FumoHost：按数据根常驻的会话宿主。
// 用法：FumoHost [--app-data <dir>] [--port <n>] [--idle-minutes <n>] [--max-turns <n>] [--token-budget <n>]
//                [--browser-relay-port <n>] [--browser-relay-bind <ip>] [--no-browser-relay] [--browser-relay-auto-approve]
//                [--background] [--version] [--help]
// 退出码：0 正常退出；2 参数错误；3 该数据根已有宿主在运行；1 启动失败（详见 <数据根>/host/host.log）。
const string usage = "用法：FumoHost [--app-data <dir>] [--port <n>] [--idle-minutes <n>] [--max-turns <n>] [--token-budget <n>] [--browser-relay-port <n>] [--browser-relay-bind <ip>] [--no-browser-relay] [--browser-relay-auto-approve] [--background] [--version] [--help]";
string? dataRoot = null;
var port = 0;
var idle = TimeSpan.FromMinutes(5);
int? maxTurns = null;
long? tokenBudget = null;
var browserRelayEnabled = true;
int? browserRelayPort = null;
string? browserRelayBind = null;
var browserRelayAutoApprove = false;
var background = false;
for (var i = 0; i < args.Length; i++)
{
    var value = i + 1 < args.Length ? args[i + 1] : null;
    switch (args[i])
    {
        case "--help" or "-h":
            Console.WriteLine(usage);
            return 0;
        case "--version":
        {
            var version = typeof(HostRuntime).Assembly.GetName().Version?.ToString() ?? "0.0.0";
            Console.WriteLine($"FumoHost {version} (protocol v{FuFuCode.Core.Hosting.HostProtocol.Version})");
            return 0;
        }
        case "--app-data" or "--data-root" when value is not null:
            dataRoot = value;
            i++;
            break;
        case "--port" when int.TryParse(value, out var parsed) && parsed is >= 0 and <= 65535:
            port = parsed;
            i++;
            break;
        case "--idle-minutes" when double.TryParse(value, out var minutes) && minutes > 0:
            idle = TimeSpan.FromMinutes(minutes);
            i++;
            break;
        case "--max-turns" when int.TryParse(value, out var parsedTurns) && parsedTurns > 0:
            maxTurns = parsedTurns;
            i++;
            break;
        case "--token-budget" when long.TryParse(value, out var parsedBudget) && parsedBudget > 0:
            tokenBudget = parsedBudget;
            i++;
            break;
        case "--browser-relay-port" when int.TryParse(value, out var relayPort) && relayPort is >= 0 and <= 65535:
            browserRelayPort = relayPort;
            i++;
            break;
        case "--browser-relay-bind" when value is not null && System.Net.IPAddress.TryParse(value.Trim(), out _):
            browserRelayBind = value.Trim();
            i++;
            break;
        case "--no-browser-relay":
            browserRelayEnabled = false;
            break;
        case "--browser-relay-auto-approve":
            browserRelayAutoApprove = true;
            break;
        case "--background":
            background = true;
            break;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}

using var sighupRegistration = background && !OperatingSystem.IsWindows()
    ? PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => ctx.Cancel = true)
    : null;
if (background)
{
    Console.SetOut(TextWriter.Null);
    Console.SetError(TextWriter.Null);
    if (!OperatingSystem.IsWindows())
        UnixBackgroundStdio.RedirectToDevNull();
}

var layout = new AppDataLayout(dataRoot);
// 与 CLI 一致：工具进程继承宿主环境，先把用户安装的工具链目录加进 PATH。
ToolchainEnvironment.ApplyToProcess(layout);

HostRuntime runtime;
try
{
    runtime = await HostRuntime.StartAsync(new(layout)
    {
        Port = port,
        IdleGrace = idle,
        MaxConcurrentTurns = maxTurns,
        TokenBudget = tokenBudget,
        BrowserRelayEnabled = browserRelayEnabled,
        BrowserRelayPort = browserRelayPort,
        BrowserRelayBind = browserRelayBind,
        BrowserRelayAutoApprove = browserRelayAutoApprove,
    });
}
catch (HostAlreadyRunningException e)
{
    if (!background) Console.Error.WriteLine(e.Message);
    return 3;
}
catch (Exception e)
{
    if (!background) Console.Error.WriteLine("FumoHost 启动失败：" + e.Message);
    return 1;
}

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    runtime.Log.Write($"unhandled (terminating={e.IsTerminating}): {e.ExceptionObject}");
};
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    runtime.Log.Write($"unobserved task exception: {e.Exception}");
    e.SetObserved();
};

if (!background)
{
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        runtime.RequestShutdown(force: true);
    };
}
using var sigintBackgroundGuard = background && !OperatingSystem.IsWindows()
    ? PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => ctx.Cancel = true)
    : null;
using var sigtermRegistration = !OperatingSystem.IsWindows()
    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
    {
        ctx.Cancel = true;
        runtime.RequestShutdown(force: true);
    })
    : null;
AppDomain.CurrentDomain.ProcessExit += (_, _) => runtime.RequestShutdown(force: true);
if (!background)
    Console.WriteLine($"FumoHost {runtime.Epoch} listening on 127.0.0.1:{runtime.Port} ({layout.Root})");

// 常驻宿主顺带做历史版本清理：启动一次，之后每 30 分钟一次。
// FUI/App 退出后它们占用的版本目录会随之解锁，这里就能收掉，不必等下一次部署。
_ = Task.Run(async () =>
{
    var installRoot = FuFuCode.Core.Updates.SelfUpdateInstaller.ResolveInstallRoot();
    if (string.IsNullOrWhiteSpace(installRoot)) return;
    void Sweep()
    {
        try
        {
            var pruned = FuFuCode.Core.Updates.SelfUpdateInstaller.PruneStaleVersions(installRoot);
            if (pruned.Changed)
                runtime.Log.Write($"版本清理：删除 {string.Join(", ", pruned.Removed.Concat(pruned.TrashRemoved))}");
        }
        catch (Exception e)
        {
            runtime.Log.Write("版本清理失败：" + e.Message);
        }
    }
    Sweep();
    using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
    while (await timer.WaitForNextTickAsync())
    {
        if (runtime.StopRequested.IsCompleted) break;
        Sweep();
    }
});

await runtime.StopRequested;
await runtime.DisposeAsync();
return 0;

file static class UnixBackgroundStdio
{
    private const int Eintr = 4;

    [DllImport("libc", EntryPoint = "dup2", SetLastError = true)]
    private static extern int Dup2(int oldfd, int newfd);

    [DllImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static extern int SetSid();

    public static void RedirectToDevNull()
    {
        try
        {
            // 若父进程未通过 setsid 命令启动（例如 NixOS 或最小容器），尽力自行脱离控制终端会话。
            _ = SetSid();

            using var nullHandle = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var fd = (int)nullHandle.DangerousGetHandle();
            if (fd < 0) return;

            for (var target = 0; target <= 2; target++)
            {
                if (target == fd) continue;
                while (Dup2(fd, target) < 0 && Marshal.GetLastPInvokeError() == Eintr) { }
            }

            // 关键：若父进程此前关闭了 fd 0/1/2，OpenHandle 拿到的 fd 本身就落在 0..2。
            // 此时绝不能让 SafeFileHandle.Dispose() 把它 close() 掉，否则后续打开的 SQLite/锁/socket 会复用标准 FD。
            if (fd <= 2)
                nullHandle.SetHandleAsInvalid();
        }
        catch
        {
            // Best-effort detachment from parent PTY/pipes; Console.SetOut/SetError already silenced.
        }
    }
}
