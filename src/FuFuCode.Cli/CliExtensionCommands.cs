using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

/// <summary>
/// 扩展清单与启停。扩展从安装根 <c>ext/</c>（开发态 <c>out/ext/</c>）原地加载；
/// 若 <c>FumoHost</c> 正在运行则经宿主 RPC 立即收敛，否则直接写入 <c>extensions.json</c>。
/// </summary>
internal static class CliExtensionCommands
{
    public static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        var arguments = options.Arguments;
        var layout = new AppDataLayout(options.AppDataRoot);
        var catalog = ExtensionCatalog.ScanDefault();
        using var state = new ExtensionStateStore(layout.Root, watch: false);

        if (arguments.Count == 0 || string.Equals(arguments[0], "status", StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Count > 1)
                throw new ArgumentException("Usage: fufucode extensions [status] | enable <id> | disable <id> | lock <id> | unlock <id> | reset <id>");
            var rows = catalog.All.Select(package => new
            {
                package.Id,
                package.Manifest.Name,
                package.Manifest.Version,
                package.Manifest.Category,
                Enabled = state.IsEnabled(package.Manifest),
                Locked = state.IsLocked(package.Id),
                Explicit = state.Explicit(package.Id),
                Cli = package.Manifest.IsOfferedOn(ExtensionFaces.Cli),
                package.Directory,
            }).ToArray();
            if (options.Json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new { roots = catalog.Roots, extensions = rows, errors = catalog.Errors }));
                return 0;
            }
            foreach (var row in rows)
                await output.WriteLineAsync($"{row.Id,-30} {row.Name,-24} {row.Version,-8} {(row.Enabled ? "on" : "off"),-3}{(row.Explicit is null ? "" : " (explicit)")}{(row.Locked ? " [locked]" : "")}");
            foreach (var error in catalog.Errors)
                await output.WriteLineAsync($"! {error.Directory}: {error.Error}");
            return 0;
        }

        var verb = arguments[0].ToLowerInvariant();
        if (verb is "enable" or "disable" or "lock" or "unlock" or "reset")
        {
            if (arguments.Count != 2 || string.IsNullOrWhiteSpace(arguments[1]))
                throw new ArgumentException($"Usage: fufucode extensions {verb} <id>");
            var id = arguments[1];
            var package = catalog.Find(id) ?? throw new ArgumentException($"Unknown extension '{id}'.");

            bool enabledNow;
            bool lockedNow;
            var hostUpdated = false;
            if (HostEndpointFile.Read(layout) is not null)
            {
                try
                {
                    var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-ext") { StartHost = false });
                    var snap = verb switch
                    {
                        "reset" => await client.ResetExtensionAsync(package.Id, cancellationToken).ConfigureAwait(false),
                        "lock" or "unlock" => await client.SetExtensionLockedAsync(package.Id, verb == "lock", cancellationToken).ConfigureAwait(false),
                        _ => await client.SetExtensionEnabledAsync(package.Id, verb == "enable", cancellationToken).ConfigureAwait(false),
                    };
                    var updated = snap.Extensions.FirstOrDefault(e => string.Equals(e.Id, package.Id, StringComparison.OrdinalIgnoreCase));
                    enabledNow = updated?.Enabled ?? state.IsEnabled(package.Manifest);
                    lockedNow = updated?.Locked ?? (verb == "lock");
                    hostUpdated = true;
                }
                catch (HostUnavailableException)
                {
                    enabledNow = false;
                    lockedNow = false;
                }
            }
            else
            {
                enabledNow = false;
                lockedNow = false;
            }

            if (!hostUpdated)
            {
                if (verb == "reset") state.Reset(package.Id);
                else if (verb is "lock" or "unlock") new PermissionLockStore(layout.Root).SetHumanLocked("ext." + package.Id, verb == "lock");
                else state.SetEnabled(package.Id, verb == "enable");
                enabledNow = state.IsEnabled(package.Manifest);
                lockedNow = state.IsLocked(package.Id);
            }

            await output.WriteLineAsync(options.Json
                ? JsonSerializer.Serialize(new { id = package.Id, action = verb, enabled = enabledNow, locked = lockedNow, hostUpdated })
                : $"extension {package.Id}: {(enabledNow ? "on" : "off")}{(lockedNow ? " [locked]" : "")}");
            return 0;
        }

        throw new ArgumentException("Usage: fufucode extensions [status] | enable <id> | disable <id> | lock <id> | unlock <id> | reset <id>");
    }
}
