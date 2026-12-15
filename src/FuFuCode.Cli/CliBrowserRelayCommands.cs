using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static class CliBrowserRelayCommands
{
    public const string Usage = """
        FuFuCode browser relay commands

        Usage:
          fufucode browser-relay install [--id <extensionId>]... [--source <dir>] [--no-copy] [--no-register] [--json]
          fufucode browser-relay sync [--id <extensionId>]... [--source <dir>] [--no-copy] [--no-register] [--json]
          fufucode browser-relay status [--json]
          fufucode browser-relay pair [--json]
          fufucode browser-relay devices list [--json]
          fufucode browser-relay devices revoke <deviceId> [--json]
          fufucode browser-relay serve [--no-pair] [--json]    Use the FumoHost gateway only
          fufucode browser-relay native-host [--data-root <dir>]
        """;

    public static async Task<int> RunAsync(
        CliOptions options,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var args = options.Arguments;
        var layout = new AppDataLayout(options.AppDataRoot);
        if (args.Count == 0 || (args.Count == 1 && args[0].ToLowerInvariant() is "help" or "--help" or "-h"))
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "native-host":
            {
                ValidateNativeHostArgs(args);
                await using var host = new BrowserRelayNativeHost(layout, autoStartHost: true);
                await host.RunAsync(cancellationToken);
                return 0;
            }
            case "install" or "sync":
                return await RunInstallOrSyncAsync(layout, args.Skip(1).ToArray(), options.Json, output);
            case "status":
                if (args.Count > 1)
                    throw new ArgumentException($"未知 status 参数：{args[1]}");
                return await RunStatusAsync(layout, options.Json, output, cancellationToken);
            case "pair":
                if (args.Count > 1)
                    throw new ArgumentException($"未知 pair 参数：{args[1]}");
                return await RunPairAsync(layout, options.Json, output, cancellationToken);
            case "devices":
                return await RunDevicesAsync(layout, args.Skip(1).ToArray(), options.Json, output, cancellationToken);
            case "serve":
                return await RunServeAsync(layout, options, args.Skip(1).ToArray(), output, cancellationToken);
            default:
                throw new ArgumentException($"未知的 browser-relay 子命令：{args[0]}\n\n{Usage}");
        }
    }

    internal static void ValidateNativeHostArgs(IReadOnlyList<string> args)
    {
        // Chromium/Edge 调起 Native Messaging Host 时会附加扩展源（chrome-extension://...）及 Windows 下的 --parent-window=<hwnd>；
        // Firefox 可能传入清单路径或扩展 ID。拒绝明确非法的新标志，放行浏览器标准调用参数。
        foreach (var extra in args.Skip(1))
        {
            if (extra.StartsWith("--parent-window=", StringComparison.OrdinalIgnoreCase) ||
                extra.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                extra.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!extra.StartsWith('-')) continue;
            throw new ArgumentException($"未知 native-host 参数：{extra}");
        }
    }

    private static async Task<int> RunInstallOrSyncAsync(
        AppDataLayout layout,
        string[] args,
        bool json,
        TextWriter output)
    {
        string? source = null;
        var ids = new List<string>();
        var copy = true;
        var register = true;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--id" or "--extension-id" or "--origin":
                    ids.Add(RequireValue(args, ref i));
                    break;
                case "--source":
                    source = RequireValue(args, ref i);
                    break;
                case "--no-copy":
                    copy = false;
                    break;
                case "--no-register":
                    register = false;
                    break;
                default:
                    throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        var result = BrowserRelayInstaller.InstallOrSync(layout, new BrowserRelayInstallOptions(
            ExtensionSourcePath: source,
            AdditionalExtensionIds: ids,
            CopyExtension: copy,
            RegisterSystemBrowsers: register));

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            await output.WriteLineAsync($"FuFuCode Browser Relay 已完成安装与同步：");
            await output.WriteLineAsync($"  数据根目录：{result.DataRoot}");
            await output.WriteLineAsync($"  扩展目录：  {result.ExtensionDirectory}");
            await output.WriteLineAsync($"  宿主清单：  {result.NativeHostManifestPath}");
            await output.WriteLineAsync($"  启动脚本：  {result.NativeHostScriptPath}");
            await output.WriteLineAsync($"  允许来源：  {string.Join(", ", result.AllowedOrigins)}");
            await output.WriteLineAsync($"  已登记浏览器：{(result.RegisteredBrowsers.Count == 0 ? "(未修改系统注册表)" : string.Join(", ", result.RegisteredBrowsers))}");
            foreach (var w in result.Warnings)
                await output.WriteLineAsync($"  [警告] {w}");
            await output.WriteLineAsync();
            await output.WriteLineAsync("在 Chrome/Edge 打开 chrome://extensions，开启“开发者模式”并“加载已解压的扩展程序”选择上面的扩展目录即可。");
        }
        return 0;
    }

    private static async Task<int> RunStatusAsync(AppDataLayout layout, bool json, TextWriter output, CancellationToken ct)
    {
        HostBrowserRelayStatus? hostRelay = null;
        try
        {
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli") { StartHost = false });
            hostRelay = await client.BrowserRelayStatusAsync(ct);
        }
        catch (HostUnavailableException) { } // Status can still show the offline installation and devices.

        var endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout);
        var devices = new BrowserRelayDeviceStore(layout).ListDevices();
        var installsExists = File.Exists(BrowserRelayInstaller.InstallsJsonPath(layout));
        var manifestPath = BrowserRelayInstaller.NativeHostManifestPath(layout);

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                dataRoot = layout.Root,
                nativeHostInstalled = File.Exists(manifestPath) && installsExists,
                nativeHostManifestPath = manifestPath,
                extensionId = BrowserRelayInstaller.DefaultExtensionId,
                hostRelay,
                endpoints = endpoints.Select(e => new
                {
                    e.Pid,
                    e.HostId,
                    e.HostType,
                    e.ProjectPath,
                    e.ProjectName,
                    e.SessionId,
                    e.SessionTitle,
                    e.Port,
                    e.Capabilities,
                    e.StartedAtUtc
                }),
                devices
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            await output.WriteLineAsync($"Browser Relay 状态 ({layout.Root}):");
            await output.WriteLineAsync($"  Native Host 清单：{(File.Exists(manifestPath) ? manifestPath : "(未安装，运行 fufucode browser-relay install)")}");
            await output.WriteLineAsync($"  默认扩展 ID：     {BrowserRelayInstaller.DefaultExtensionId}");
            if (hostRelay is not null)
            {
                var summary = hostRelay.Running
                    ? $"运行中 {hostRelay.BindAddress}:{hostRelay.Port} · 浏览器 {hostRelay.Browsers.Count} 个 · 聚焦会话 {hostRelay.FocusedSessionId ?? "-"}"
                    : $"未启动{(string.IsNullOrWhiteSpace(hostRelay.LastError) ? "" : "（" + hostRelay.LastError + "）")}";
                await output.WriteLineAsync($"  FumoHost 网关：   {summary}");
                foreach (var b in hostRelay.Browsers)
                    await output.WriteLineAsync($"    - {b.BrowserId} ({b.BrowserName ?? "?"}) WS={b.WebSocketConnected} Tabs={b.TabCount} 占用={b.ClaimedByAgent ?? "-"}");
            }
            await output.WriteLineAsync($"  活跃宿主进程：    {endpoints.Count}");
            foreach (var ep in endpoints)
                await output.WriteLineAsync($"    - [{ep.HostType}] PID={ep.Pid} Port={ep.Port} 项目={ep.ProjectName} 会话={ep.SessionTitle ?? ep.SessionId ?? "-"}");
            await output.WriteLineAsync($"  已配对设备数：    {devices.Count}");
            foreach (var dev in devices)
                await output.WriteLineAsync($"    - {dev.DeviceId} ({dev.Label}) 最近活跃={dev.LastSeenUtc:u}");
        }
        return 0;
    }

    private static RemoteHostClient Gateway(AppDataLayout layout) =>
        new(new RemoteSessionOptions(layout, "cli") { StartHost = Program.StartHostForTesting });

    private static async Task<int> RunPairAsync(AppDataLayout layout, bool json, TextWriter output, CancellationToken ct)
    {
        var pair = await Gateway(layout).BrowserRelayPairAsync(ct);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new { code = pair.Code, expiresUtc = pair.ExpiresUtc, port = pair.Port }));
        }
        else
        {
            await output.WriteLineAsync($"6 位一次性配对码：{pair.Code} （有效期至 {pair.ExpiresUtc.ToLocalTime():HH:mm:ss}）");
            await output.WriteLineAsync($"目标宿主：[host] http://127.0.0.1:{pair.Port}");
        }
        return 0;
    }

    private static async Task<int> RunDevicesAsync(AppDataLayout layout, string[] args, bool json, TextWriter output, CancellationToken ct)
    {
        var remote = Gateway(layout);
        if (args.Length == 0 || (args.Length == 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase)))
        {
            var list = await remote.BrowserRelayDevicesAsync(ct);
            if (json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new { devices = list }, new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                if (list.Count == 0)
                    await output.WriteLineAsync("暂无已配对远程设备。");
                foreach (var d in list)
                    await output.WriteLineAsync($"{d.DeviceId,-14} {d.Label,-24} Created={d.CreatedUtc:u} LastSeen={d.LastSeenUtc:u}");
            }
            return 0;
        }
        if (args.Length == 2 && args[0].Equals("revoke", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(args[1]))
        {
            var removed = (await remote.BrowserRelayRevokeDeviceAsync(args[1], ct)).Ok;
            if (json)
                await output.WriteLineAsync(JsonSerializer.Serialize(new { ok = removed, deviceId = args[1] }));
            else
                await output.WriteLineAsync(removed ? $"已吊销设备：{args[1]}" : $"未找到设备：{args[1]}");
            return removed ? 0 : 1;
        }
        throw new ArgumentException("用法：fufucode browser-relay devices list | revoke <deviceId>");
    }

    private static async Task<int> RunServeAsync(
        AppDataLayout layout,
        CliOptions options,
        string[] args,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        // 网关的监听和审批参数属于宿主；不能因参数、宿主未安装或网关未启用而另起进程内会话。
        if (options.AutoApprove || args is not ([] or ["--no-pair"]))
            throw new ArgumentException("用法：fufucode browser-relay serve [--no-pair] [--json]。" +
                "请在 FumoHost 上配置监听地址、端口号和审批（--browser-relay-bind、--browser-relay-port、--browser-relay-auto-approve）。");
        var client = Gateway(layout);
        var status = await client.BrowserRelayStatusAsync(cancellationToken);
        if (!status.Running)
            throw new InvalidOperationException(status.LastError ?? "FumoHost 浏览器网关未启用。");
        var pair = args.Length == 0 ? await client.BrowserRelayPairAsync(cancellationToken) : null;
        if (options.Json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                running = true,
                managedByHost = true,
                bind = status.BindAddress,
                port = status.Port,
                url = $"http://{status.BindAddress}:{status.Port}",
                browsers = status.Browsers.Count,
                pairingCode = pair?.Code,
                pairingExpiresUtc = pair?.ExpiresUtc
            }));
        }
        else
        {
            await output.WriteLineAsync($"FumoHost 浏览器网关已运行：http://{status.BindAddress}:{status.Port}（已连 {status.Browsers.Count} 个浏览器）");
            if (pair is not null)
                await output.WriteLineAsync($"6 位一次性配对码：{pair.Code} （有效期至 {pair.ExpiresUtc.ToLocalTime():HH:mm:ss}）");
        }
        return 0;
    }

    private static string RequireValue(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"参数 {args[index]} 缺少值。");
        return args[++index];
    }
}
