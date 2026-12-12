using System.Net;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Features.ExternalBrowser;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Infrastructure.Browser;
using FuFuCode.Core;

namespace FuFuCode.App.Tests;

internal static class ExternalBrowserBridgeAppTests
{
    public static async Task RunAsync(Checks checks)
    {
        var temp = Path.Combine(Path.GetTempPath(), "fufu-app-relay-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            var layout = new AppDataLayout(temp);
            await using var bridge = new ExternalBrowserBridgeServer(
                () => BrowserSettings.Default with { ExternalBrowserEnabled = true },
                "app-tok",
                "5678",
                layout);
            checks.Check(await bridge.StartAsync(0), "App ExternalBrowserBridgeServer started via BrowserRelayServer");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.Port}/") };
            using var content = new StringContent(JsonSerializer.Serialize(new { pin = "5678" }), Encoding.UTF8, "application/json");
            var pair = await http.PostAsync("/api/pair", content);
            checks.Check(pair.StatusCode == HttpStatusCode.OK, "Adapter accepts 4-digit PIN");
            var pairJson = await pair.Content.ReadAsStringAsync();
            checks.Check(pairJson.Contains("app-tok"), "Adapter returns App token");

            var extDir = ExternalBrowserExtensionInstaller.Ensure(temp, bridge.Port, "5678");
            checks.Check(File.Exists(Path.Combine(extDir, "config.json")), "App installer wrote config.json");
            checks.Check(File.Exists(Path.Combine(extDir, "manifest.json")), "App installer copied rebuilt manifest.json");
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }
    }
}
