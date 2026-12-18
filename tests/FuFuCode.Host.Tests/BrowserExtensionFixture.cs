using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

// Opt-in subprocess for ext/browser-extension-src/test/real-browser.mjs. No system browser registration.
internal static class BrowserExtensionFixture
{
    public static async Task RunAsync(string browserUseDirectory)
    {
        var root = Environment.GetEnvironmentVariable("FUFUCODE_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(root) || Directory.Exists(root) ||
            Directory.GetParent(root)?.Name.StartsWith("fufucode-mv3-", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("The browser fixture needs a fresh, isolated data root.");
        var layout = new AppDataLayout(root);
        var project = Directory.CreateDirectory(Path.Combine(root, "BrowserFixture")).FullName;
        var extensions = Path.Combine(root, "fixture-extensions");
        var package = Directory.CreateDirectory(Path.Combine(extensions, "agent.browser-use")).FullName;
        foreach (var file in new[] { "manifest.json", "FuFuCode.Extensions.BrowserUse.dll" })
            File.Copy(Path.Combine(browserUseDirectory, file), Path.Combine(package, file));

        await using var model = new FakeModelServer { Chunks = ["REAL_TOOL_TURN_FINISHED"] };
        const string credential = "FUFUCODE_BROWSER_FIXTURE_MODEL";
        Environment.SetEnvironmentVariable(credential, "local-only");
        new AppSettingsStore(layout).Update(settings => settings with
        {
            Endpoint = new CompatibleEndpoint("loopback", model.BaseUrl, "main-chat-model", credential, Api: ModelApi.OpenAiCompletions)
        });
        string? desktopId = null;
        while (true)
        {
            await using var runtime = await HostRuntime.StartAsync(new(layout)
            {
                ExtensionRoots = [extensions], SchedulePollInterval = TimeSpan.Zero,
                BrowserRelayEnabled = true, BrowserRelayPort = 0
            });
            var relay = runtime.BrowserRelay ?? throw new InvalidOperationException("Browser relay did not start.");
            desktopId ??= (await runtime.Hub.CreateAsync(new HostCreateArgs(project, "Fixture desktop", Trust: true, ExecutionMode: "full"), CancellationToken.None)).Id;
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "fui") { StartHost = false, ClientId = "fixture" });
            await client.SetExtensionEnabledAsync("agent.browser-use", true);
            Reply(new { port = relay.Server.Port, code = relay.GeneratePairingCode().Code, desktop = desktopId });
            if (!await ServeAsync(runtime, client, model, desktopId)) return;
        }
    }

    private static async Task<bool> ServeAsync(HostRuntime runtime, RemoteHostClient client, FakeModelServer model, string desktopId)
    {
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var cmd = doc.RootElement;
            var sessionId = cmd.TryGetProperty("id", out var id) ? id.GetString()! : desktopId;
            var op = cmd.GetProperty("op").GetString();
            switch (op)
            {
                case "restart":
                    return true;
                case "status":
                    var live = runtime.Hub.FindLive(sessionId);
                    Reply(new
                    {
                        browsers = (await client.BrowserRelayStatusAsync()).Browsers.Count,
                        mode = live?.State.ExecutionMode,
                        subscribed = live?.HasBrowserSubscribers == true,
                        activity = live?.State.Activity.ToString(),
                        calls = model.StreamingRequests
                    });
                    break;
                case "renameDesktop":
                    var original = runtime.Hub.FindLive(desktopId) ?? throw new InvalidOperationException("Desktop session unloaded");
                    await original.RenameAsync(cmd.GetProperty("name").GetString()!, true, CancellationToken.None);
                    Reply(new { renamed = true });
                    break;
                case "messages":
                    // Return only the synthetic conversation, excluding the host system prompt.
                    using (var body = JsonDocument.Parse(model.Requests.Last()))
                        Reply(body.RootElement.GetProperty("messages").EnumerateArray()
                            .Where(m => m.GetProperty("role").GetString() is "user" or "tool"));
                    break;
                case "arm":
                case "dispatch":
                    var action = cmd.GetProperty("action").GetString();
                    if (action is not ("click" or "collect")) throw new InvalidOperationException("Unexpected fixture action.");
                    var json = JsonSerializer.Serialize(new { action, arguments = cmd.GetProperty("args") });
                    if (op == "arm")
                    {
                        model.ToolCalls.Enqueue(("external_browser_action", json));
                        Reply(new { armed = true });
                        break;
                    }
                    var (session, pin) = await runtime.Hub.AcquireAsync(sessionId, CancellationToken.None);
                    using (pin)
                    {
                        var bus = ((NativeCSharpChatSession)session.Session.Chat).CapabilityBus!;
                        var result = await bus.DispatchAsync(new(Guid.NewGuid().ToString("N"), "external_browser_action", json), CancellationToken.None);
                        Reply(new { success = result.Success, text = result.Content });
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unknown browser fixture operation {op}");
            }
        }
        return false;
    }

    private static void Reply(object value) => Console.WriteLine("E2E " + JsonSerializer.Serialize(value));
}
