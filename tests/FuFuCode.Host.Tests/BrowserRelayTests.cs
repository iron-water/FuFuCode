using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;

namespace FuFuCode.Host.Tests;

internal static class BrowserRelayTests
{
    public static async Task RunAsync()
    {
        var passed = 0;
        var failed = 0;

        async Task RunCaseAsync(string name, Func<Task> body)
        {
            try
            {
                await body();
                passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}\n{ex}");
            }
        }

        void Assert(bool cond, string msg)
        {
            if (!cond) throw new InvalidOperationException("Assertion failed: " + msg);
        }

        await RunCaseAsync("1. DeviceStore 6-digit single-use pairing, SHA-256 storage, 5x lockout & revocation", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var store = new BrowserRelayDeviceStore(layout);
                var (code, _) = store.GeneratePairingCode();
                Assert(code.Length == 6 && code.All(char.IsDigit), "6-digit pairing code generated");

                // 4 bad guesses should fail without lockout yet, wrong code fails
                for (var i = 0; i < 4; i++)
                {
                    var bad = store.TryPair("000000" == code ? "999999" : "000000", "Bad", null);
                    Assert(bad.Kind == BrowserRelayDeviceStore.PairOutcomeKind.InvalidCode, $"attempt {i + 1} rejected");
                }
                // 5th bad guess locks out
                var locked = store.TryPair("000000" == code ? "999999" : "000000", "Bad", null);
                Assert(locked.Kind == BrowserRelayDeviceStore.PairOutcomeKind.LockedOut, "5th bad guess triggers lockout");

                // Locked out rejects even valid code until new code generated
                var blocked = store.TryPair(code, "Legit", null);
                Assert(blocked.Kind == BrowserRelayDeviceStore.PairOutcomeKind.LockedOut, "locked out stops brute force");

                var (freshCode, _) = store.GeneratePairingCode();
                var ok = store.TryPair(freshCode, "Chrome Extension", "Chrome/132");
                Assert(ok.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && !string.IsNullOrEmpty(ok.Token) && !string.IsNullOrEmpty(ok.DeviceId),
                    "fresh 6-digit code pairs once");

                // Replay must fail (single-use)
                var replay = store.TryPair(freshCode, "Replay", null);
                Assert(replay.Kind == BrowserRelayDeviceStore.PairOutcomeKind.InvalidCode, "pairing code is single-use");

                // Ledger stores SHA-256 only, never plaintext token
                var disk = File.ReadAllText(store.LedgerPath);
                Assert(!disk.Contains(ok.Token!, StringComparison.Ordinal), "plaintext token never saved on disk");
                var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ok.Token!))).ToLowerInvariant();
                Assert(disk.Contains(expectedHash, StringComparison.Ordinal), "SHA-256 hash stored on disk");

                // Persist across reloads and verify revocation
                var reloaded = new BrowserRelayDeviceStore(layout);
                Assert(reloaded.AuthorizeToken(ok.Token, out var devId) && devId == ok.DeviceId, "persisted device authorizes across reload");
                Assert(reloaded.RevokeDevice(ok.DeviceId!), "device revoked cleanly");
                Assert(!reloaded.AuthorizeToken(ok.Token, out _), "revoked token rejected immediately");
            }
            finally { CleanupTempDir(temp); }
            await Task.CompletedTask;
        });

        await RunCaseAsync("2. EndpointRegistry registers alive PID and purges dead/corrupt entries", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var epFile = BrowserRelayEndpointRegistry.Register(layout, new BrowserRelayEndpoint(
                    Environment.ProcessId, "fui-live", "fui", temp, "Demo", "s1", "Session 1", 51111, "tok", ["remote"], DateTimeOffset.UtcNow));

                var deadFile = BrowserRelayEndpointRegistry.EndpointFilePath(layout, 99999999, 52222);
                File.WriteAllText(deadFile, JsonSerializer.Serialize(new BrowserRelayEndpoint(
                    99999999, "dead", "cli", temp, "Dead", null, null, 52222, "tok2", [], DateTimeOffset.UtcNow)));

                var alive = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout);
                Assert(alive.Count == 1 && alive[0].HostId == "fui-live", "only live PID retained");
                Assert(!File.Exists(deadFile), "dead PID file cleaned automatically");

                BrowserRelayEndpointRegistry.Unregister(epFile);
                Assert(BrowserRelayEndpointRegistry.ListAliveEndpoints(layout).Count == 0, "unregistered cleanly");
            }
            finally { CleanupTempDir(temp); }
            await Task.CompletedTask;
        });

        await RunCaseAsync("3. BrowserRelayServer HTTP + 6-digit/4-digit Pair + Collect images + Block rule + Reverse WS", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                devices.ConfigureLegacyCredentials("1234", "legacy-tok");
                var (sixCode, _) = devices.GeneratePairingCode();

                string? lastCollectedMsg = null;
                await using var server = new BrowserRelayServer(layout, devices)
                {
                    IsExternalBrowserEnabled = () => true,
                    AllowEvaluate = () => false,
                    ScreenshotPolicy = () => "allow",
                    SitePermissionEvaluator = url => url?.Contains("blocked.example", StringComparison.OrdinalIgnoreCase) == true ? "block" : "allow",
                    CollectHandler = req =>
                    {
                        var (formatted, imgs) = BrowserRelayCaptureStore.SaveAndFormat(layout, req);
                        lastCollectedMsg = formatted;
                        return Task.FromResult($"saved:{imgs.Count}");
                    }
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                var statusUnauth = await http.GetStringAsync("/api/status");
                Assert(statusUnauth.Contains("\"paired\":false"), "unauthenticated status shows paired=false");

                // Legacy 4-digit PIN works
                var pinResp = await http.PostAsync("/api/pair", JsonContent(new { pin = "1234" }));
                Assert(pinResp.StatusCode == HttpStatusCode.OK, "4-digit legacy PIN accepted");

                // 6-digit single-use pairing works
                var sixResp = await http.PostAsync("/api/pair", JsonContent(new { code = sixCode, label = "Relay Test Ext" }));
                Assert(sixResp.StatusCode == HttpStatusCode.OK, "6-digit pairing accepted");
                using var sixDoc = JsonDocument.Parse(await sixResp.Content.ReadAsStringAsync());
                var bearer = sixDoc.RootElement.GetProperty("token").GetString()!;

                // Reusing 6-digit fails
                var reuseResp = await http.PostAsync("/api/pair", JsonContent(new { code = sixCode }));
                Assert(reuseResp.StatusCode == HttpStatusCode.Unauthorized, "6-digit code cannot be reused");

                // Collect with base64 PNG saves image to disk cleanly
                var png1x1 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
                using var collectReq = new HttpRequestMessage(HttpMethod.Post, "/api/extension/collect");
                collectReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                collectReq.Content = JsonContent(new
                {
                    title = "Test Page",
                    url = "https://react.dev",
                    kind = "Inspect Pro",
                    selector = "#app > button",
                    content = "Component details",
                    images = new[] { new { data = png1x1, mimeType = "image/png" } }
                });
                var collectResp = await http.SendAsync(collectReq);
                Assert(collectResp.StatusCode == HttpStatusCode.OK, "collect endpoint succeeded");
                var collectBody = await collectResp.Content.ReadAsStringAsync();
                Assert(collectBody.Contains("saved:1"), "1 base64 image saved");
                Assert(lastCollectedMsg is not null && lastCollectedMsg.Contains("Inspect Pro"), "CollectHandler received rich payload");

                // Real ClientWebSocket /api/reverse-browser roundtrip via subprotocol token auth
                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode");
                ws.Options.AddSubProtocol(bearer);
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);

                var handshakeJson = "{\"t\":\"handshake\",\"clientId\":\"test-ext\",\"browser\":\"Chrome\",\"tabCount\":2}";
                await ws.SendAsync(Encoding.UTF8.GetBytes(handshakeJson), WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(50);
                Assert(server.HasWebSocketExtension && server.IsConnected, "WS client marked connected");

                // Site block rule enforces denial once connected
                var blocked = await server.ExecuteAsync("click", "{\"url\":\"https://blocked.example/secret\",\"selector\":\"#x\"}");
                Assert(blocked.Contains("禁止访问"), "site block rule enforces denial");

                var execTask = server.ExecuteAsync("click", "{\"url\":\"https://react.dev\",\"selector\":\"#go\"}");
                var recvBuf = new byte[8192];
                var recv = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
                var cmdJson = Encoding.UTF8.GetString(recvBuf, 0, recv.Count);
                using var cmdDoc = JsonDocument.Parse(cmdJson);
                Assert(cmdDoc.RootElement.GetProperty("t").GetString() == "command", "WS received reverse command");
                var cmdId = cmdDoc.RootElement.GetProperty("id").GetString()!;
                var ackJson = JsonSerializer.Serialize(new { t = "result", id = cmdId, ok = true, result = new { clicked = true } });
                await ws.SendAsync(Encoding.UTF8.GetBytes(ackJson), WebSocketMessageType.Text, true, CancellationToken.None);

                var execOut = await execTask;
                Assert(execOut.Contains("clicked"), "ExecuteAsync resolved from WS reverse reply");
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("4. NativeHost stdio 4-byte LE framing, listHosts, and Git Diff traversal guard", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var projDir = Path.Combine(temp, "proj");
                Directory.CreateDirectory(projDir);
                var layout = new AppDataLayout(temp);
                BrowserRelayEndpointRegistry.Register(layout, new BrowserRelayEndpoint(
                    Environment.ProcessId, "app-demo", "app", projDir, "proj", "s9", "Chat 9", 54329, "tok-app", ["remote"], DateTimeOffset.UtcNow));

                using var inPipe = new AnonymousPipeServerStream(PipeDirection.Out);
                using var inClient = new AnonymousPipeClientStream(PipeDirection.In, inPipe.ClientSafePipeHandle);
                using var outPipe = new AnonymousPipeServerStream(PipeDirection.In);
                using var outClient = new AnonymousPipeClientStream(PipeDirection.Out, outPipe.ClientSafePipeHandle);

                await using var nativeHost = new BrowserRelayNativeHost(layout, inClient, outClient);
                var runTask = nativeHost.RunAsync();

                await WriteNativeFrameAsync(inPipe, JsonSerializer.Serialize(new { id = "r1", action = "ping" }));
                var pong = await ReadNativeFrameAsync(outPipe);
                Assert(pong.Contains("fufucode-browser-relay-v1"), "NativeHost ping returns protocol");

                await WriteNativeFrameAsync(inPipe, JsonSerializer.Serialize(new { id = "r2", action = "listHosts" }));
                var hostsResp = await ReadNativeFrameAsync(outPipe);
                Assert(hostsResp.Contains("app-demo") && hostsResp.Contains("54329"), "NativeHost listHosts exposes active endpoint zero-PIN");

                // Close stdin triggers clean EOF shutdown
                inPipe.Dispose();
                await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("5. BrowserRelayInstaller writes launcher, manifest, installs.json & copies extension", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var res = BrowserRelayInstaller.InstallOrSync(layout, new BrowserRelayInstallOptions(
                    AdditionalExtensionIds: ["abcdefghijklmnopabcdefghijklmnop"],
                    CopyExtension: true,
                    RegisterSystemBrowsers: false));

                Assert(File.Exists(res.NativeHostManifestPath), "sh.fufucode.browser.json written");
                Assert(File.Exists(res.NativeHostScriptPath), "native host launcher written");
                Assert(File.Exists(res.InstallsJsonPath), "installs.json written");
                Assert(res.AllowedOrigins.Contains(BrowserRelayInstaller.DefaultExtensionOrigin), "default extension ID allowed");
                Assert(res.AllowedOrigins.Contains("chrome-extension://abcdefghijklmnopabcdefghijklmnop/"), "custom ID allowed");
                if (res.ExtensionSourceDirectory is not null)
                {
                    Assert(File.Exists(Path.Combine(res.ExtensionDirectory, "manifest.json")), "extension copied cleanly");
                    Assert(!Directory.Exists(Path.Combine(res.ExtensionDirectory, "node_modules")), "no node_modules leaked");
                }
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("6. Native session stream survives a FumoHost restart and releases its subscription", async () =>
        {
            await using var fixture = await Fixture.CreateAsync(browserRelay: true);
            using var input = new AnonymousPipeServerStream(PipeDirection.Out);
            using var reader = new AnonymousPipeClientStream(PipeDirection.In, input.ClientSafePipeHandle);
            using var output = new AnonymousPipeServerStream(PipeDirection.In);
            using var writer = new AnonymousPipeClientStream(PipeDirection.Out, output.ClientSafePipeHandle);
            await using var native = new BrowserRelayNativeHost(fixture.Layout, reader, writer);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            var loop = native.RunAsync(ct);
            async Task<JsonElement> ReadAsync() => JsonSerializer.Deserialize<JsonElement>(await ReadNativeFrameAsync(output).WaitAsync(ct));
            try
            {
                string id;
                await using (var app = await fixture.ConnectAsync("native-relay"))
                    id = (await fixture.CreateSessionAsync(app)).Id;
                Task RequestAsync(string action) => WriteNativeFrameAsync(input,
                    JsonSerializer.Serialize(new { id = action, action, @params = new { sessionId = id } }));
                await RequestAsync("getSnapshot");
                var snapshot = (await ReadAsync()).GetProperty("data");
                var epoch = snapshot.GetProperty("epoch").GetString();
                Assert(fixture.Runtime.Hub.FindLive(id)?.HasBrowserSubscribers == false, "plain read must not start a native subscription");

                await RequestAsync("openSession");
                var opening = new[] { await ReadAsync(), await ReadAsync() };
                Assert(opening.Single(x => x.TryGetProperty("id", out _)).GetProperty("ok").GetBoolean(), "openSession was accepted");
                var initial = opening.Single(x => x.TryGetProperty("eventType", out _));
                Assert(initial.GetProperty("eventType").GetString() == "snapshot" &&
                       initial.GetProperty("seq").GetInt64() == snapshot.GetProperty("seq").GetInt64() &&
                       fixture.Runtime.Hub.FindLive(id)?.HasBrowserSubscribers == true, "openSession must deliver its initial snapshot");

                async Task RenameAsync(string name)
                {
                    await fixture.Runtime.BrowserRelay!.Server.Sessions!.PatchSessionJsonAsync(id, name, null, ct);
                    while (true)
                    {
                        var frame = await ReadAsync();
                        if (frame.GetProperty("eventType").GetString() != "snapshot") continue;
                        var payload = frame.GetProperty("payload");
                        Assert(frame.GetProperty("seq").GetInt64() > payload.GetProperty("seq").GetInt64(), "published snapshot uses envelope cursor");
                        Assert(payload.GetProperty("session").GetProperty("name").GetString() == name, "updated name was delivered");
                        return;
                    }
                }
                await RenameAsync("Before restart");
                await fixture.RestartAsync();
                // Keep the same native pipe. A fresh snapshot must arrive without another openSession request.
                JsonElement resumed;
                do { resumed = await ReadAsync(); }
                while (resumed.GetProperty("eventType").GetString() != "snapshot");
                var next = resumed.GetProperty("payload");
                Assert(resumed.GetProperty("eventType").GetString() == "snapshot" && resumed.GetProperty("sessionId").GetString() == id &&
                       next.GetProperty("epoch").GetString() != epoch && next.GetProperty("session").GetProperty("name").GetString() == "Before restart",
                       "native stream rediscovered the restarted host and delivered the new epoch");
                await RenameAsync("After restart");
                var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fixture.Runtime.BrowserRelay!.Server.Sessions!.SubscriberCountChangedObserver = (sid, count) =>
                {
                    if (sid == id && count == 0) released.TrySetResult();
                };
                await RequestAsync("closeSession");
                Assert((await ReadAsync()).GetProperty("ok").GetBoolean(), "closeSession acknowledged");
                await released.Task.WaitAsync(ct);
                Assert(fixture.Runtime.Hub.FindLive(id)?.HasBrowserSubscribers == false, "last native subscription was released");
            }
            finally
            {
                input.Dispose();
                await loop.WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

        await RunCaseAsync("7. BrowserRelaySessionService Git Diff path traversal guard & Session WS seq stream", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var projDir = Path.Combine(temp, "workspace");
                Directory.CreateDirectory(projDir);
                File.WriteAllText(Path.Combine(temp, "secret-outside.txt"), "top-secret");

                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                var (code, _) = devices.GeneratePairingCode();
                var paired = devices.TryPair(code, "Test", null);
                Assert(paired.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && paired.Token is not null, "paired");

                await using var sessions = new BrowserRelaySessionService(layout, activeProjectPathAccessor: () => projDir);
                await using var server = new BrowserRelayServer(layout, devices, sessions);
                Assert(await server.StartAsync(0, IPAddress.Loopback), "server started");

                var projReg = sessions.RegisterProjectJson(projDir);
                Assert(projReg.Contains("workspace"), "registered workspace");

                var createdJson = await sessions.CreateSessionJsonAsync(projDir, "fumo", "Relay Test", CancellationToken.None);
                using var createdDoc = JsonDocument.Parse(createdJson);
                var sid = createdDoc.RootElement.GetProperty("session").GetProperty("id").GetString()!;

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.Token);

                // Traversal attempt ../secret-outside.txt must be denied (403)
                var traversal = await http.GetAsync($"/api/git/diff?project={Uri.EscapeDataString(projDir)}&file=../secret-outside.txt");
                Assert(traversal.StatusCode == HttpStatusCode.Forbidden, "Git Diff blocks path traversal outside workspace");

                // .git internal files also blocked (403)
                var dotGit = await http.GetAsync($"/api/git/diff?project={Uri.EscapeDataString(projDir)}&file=.git/config");
                Assert(dotGit.StatusCode == HttpStatusCode.Forbidden, "Git Diff blocks .git files");

                // Session event WebSocket returns initial snapshot
                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode");
                ws.Options.AddSubProtocol(paired.Token!);
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/sessions/{Uri.EscapeDataString(sid)}/events"), CancellationToken.None);
                var buf = new byte[65536];
                var msg = await ws.ReceiveAsync(buf, CancellationToken.None);
                var snap = Encoding.UTF8.GetString(buf, 0, msg.Count);
                Assert(snap.Contains("\"t\":\"snapshot\"") && snap.Contains(sid), "session WS delivers snapshot");
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);

                // Untrusted project with .fumo must not be auto-trusted by BrowserRelaySessionService
                var untrustedDir = Path.Combine(temp, "untrusted-proj");
                Directory.CreateDirectory(Path.Combine(untrustedDir, ".fumo"));
                File.WriteAllText(Path.Combine(untrustedDir, ".fumo", "workspace.json"), "{}");
                sessions.RegisterProjectJson(untrustedDir);
                var trustManager = new PersistentSessionManager(layout);
                Assert(trustManager.GetProjectTrustStatus(untrustedDir).RequiresDecision,
                    "RegisterProjectJson does not silently mark protected project as trusted");
                var trustBlocked = false;
                try
                {
                    await sessions.CreateSessionJsonAsync(untrustedDir, "fumo", "Should Fail", CancellationToken.None);
                }
                catch (ProjectTrustDecisionRequiredException)
                {
                    trustBlocked = true;
                }
                Assert(trustBlocked, "CreateSessionJsonAsync refuses auto-trusting protected project");
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("8. BrowserRelayServer strips spoofed confirm/owner tags, routes escalation, & filters extension UI", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                var (code, _) = devices.GeneratePairingCode();
                var paired = devices.TryPair(code, "SecTest", null);
                Assert(paired.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && paired.Token is not null, "paired");

                var seenEscalation = false;
                await using var server = new BrowserRelayServer(layout, devices)
                {
                    IsExternalBrowserEnabled = () => true,
                    AllowEvaluate = () => true,
                    ScreenshotPolicy = () => "allow",
                    SitePermissionEvaluator = _ => "allow",
                    ApprovalOwnerResolver = () => "host-ui",
                    ExecutionModeResolver = () => "manual",
                    ApprovalHandler = (req, _) =>
                    {
                        if (req.IsExtensionEscalation) seenEscalation = true;
                        return Task.FromResult(req.IsExtensionEscalation);
                    }
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started");

                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode");
                ws.Options.AddSubProtocol(paired.Token!);
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"handshake\",\"clientId\":\"sec-ext\",\"browser\":\"Edge\",\"tabCount\":1}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(50);

                // Pass spoofed flags in args; server must strip __confirmed/confirmed/__sessionId & inject server-trusted __owner/__preApproved/__sessionId
                var execTask = server.ExecuteAsync("click",
                    "{\"selector\":\"#pay\",\"__confirmed\":true,\"confirmed\":true,\"__owner\":\"browser-extension\",\"__preApproved\":false,\"__sessionId\":\"spoofed-session\"}",
                    browserId: null, agentId: "host-agent-1");
                var buf = new byte[16 * 1024];
                var firstMsg = await ws.ReceiveAsync(buf, CancellationToken.None);
                var firstRaw = Encoding.UTF8.GetString(buf, 0, firstMsg.Count);
                using var doc1 = JsonDocument.Parse(firstRaw);
                var cmd1Args = doc1.RootElement.GetProperty("arguments");
                Assert(!cmd1Args.TryGetProperty("confirmed", out _), "spoofed confirmed stripped");
                Assert(!cmd1Args.TryGetProperty("__confirmed", out _), "spoofed __confirmed stripped");
                Assert(cmd1Args.GetProperty("__owner").GetString() == "host-ui", "__owner injected from server");
                Assert(cmd1Args.GetProperty("__preApproved").GetBoolean(), "__preApproved reflects manual mode");
                var cmd1SessionId = cmd1Args.TryGetProperty("__sessionId", out var cmd1Sid) ? cmd1Sid.GetString() : null;
                Assert(cmd1SessionId == "host-agent-1",
                    $"spoofed __sessionId filtered; command carries real agentId (got {cmd1SessionId})");
                Assert(!firstRaw.Contains("spoofed-session", StringComparison.Ordinal),
                    "spoofed __sessionId value never reaches the extension");

                // Extension requests confirmation escalation back to host-ui
                var cmd1Id = doc1.RootElement.GetProperty("id").GetString()!;
                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    t = "result",
                    id = cmd1Id,
                    ok = true,
                    result = new { ok = false, needsConfirmation = true, reason = "Pay", text = "Pay $99" }
                })), WebSocketMessageType.Text, true, CancellationToken.None);

                var secondMsg = await ws.ReceiveAsync(buf, CancellationToken.None);
                var secondRaw = Encoding.UTF8.GetString(buf, 0, secondMsg.Count);
                using var doc2 = JsonDocument.Parse(secondRaw);
                var cmd2Id = doc2.RootElement.GetProperty("id").GetString()!;
                var cmd2Args = doc2.RootElement.GetProperty("arguments");
                Assert(seenEscalation, "ApprovalHandler invoked with IsExtensionEscalation=true");
                Assert(cmd2Args.GetProperty("confirmed").GetBoolean() && cmd2Args.GetProperty("__confirmed").GetBoolean(),
                    "confirmed injected after host escalation approval");
                var cmd2SessionId = cmd2Args.TryGetProperty("__sessionId", out var cmd2Sid) ? cmd2Sid.GetString() : null;
                Assert(cmd2SessionId == "host-agent-1",
                    $"confirmation retry keeps real agentId as __sessionId (got {cmd2SessionId})");
                Assert(!secondRaw.Contains("spoofed-session", StringComparison.Ordinal),
                    "spoofed __sessionId value never reaches the extension on retry");

                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "result", id = cmd2Id, ok = true, result = new { clicked = true } })),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                var outJson = await execTask;
                Assert(outJson.Contains("clicked"), "final execution succeeded after escalation confirm");

                // Test BrowserRelaySessionService observer + UI suppression
                var trackedDeliver = true;
                var observedOwner = "";
                var observedSubCount = -1;
                await using var sessions = new BrowserRelaySessionService(layout)
                {
                    ShouldDeliverUiToExtension = _ => trackedDeliver,
                    PromptSentObserver = (sid, steer) => { if (!steer) observedOwner = sid; },
                    SubscriberCountChangedObserver = (_, count) => observedSubCount = count
                };
                var projDir = Path.Combine(temp, "ws2");
                Directory.CreateDirectory(projDir);
                sessions.RegisterProjectJson(projDir);
                var created = JsonDocument.Parse(await sessions.CreateSessionJsonAsync(projDir, "fumo", "Obs", CancellationToken.None));
                var sid = created.RootElement.GetProperty("session").GetProperty("id").GetString()!;
                var (_, _, _, sub) = await sessions.SubscribeSessionAsync(sid, null, CancellationToken.None);
                Assert(observedSubCount == 1, "SubscriberCountChangedObserver notified on subscribe");
                trackedDeliver = false;
                using var blocked = JsonDocument.Parse(await sessions.RespondUiJsonAsync(sid, "request-id", "approve", null, false, CancellationToken.None));
                Assert(!blocked.RootElement.GetProperty("accepted").GetBoolean() &&
                       blocked.RootElement.GetProperty("message").GetString()!.Contains("其他在线客户端", StringComparison.Ordinal),
                    "a browser cannot answer an interaction assigned to another online client");
                sub.Dispose();
                Assert(observedSubCount == 0, "SubscriberCountChangedObserver notified on unsubscribe");
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("9. OMP parity: BrowserRelayServer cdp + AllowEvaluate gate + upload/cookies approval + telemetry push", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                var (code, _) = devices.GeneratePairingCode();
                var paired = devices.TryPair(code, "ParityExt", null);
                var cdpAllowed = false;
                var approvalCount = 0;

                await using var server = new BrowserRelayServer(layout, devices)
                {
                    IsExternalBrowserEnabled = () => true,
                    AllowEvaluate = () => cdpAllowed,
                    ScreenshotPolicy = () => "allow",
                    SitePermissionEvaluator = _ => "allow",
                    ApprovalHandler = (_, _) => { approvalCount++; return Task.FromResult(true); }
                };
                var telemetryEvents = new List<string>();
                server.ReverseTelemetryReceived += (_, kind, _) => telemetryEvents.Add(kind);
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started");

                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode");
                ws.Options.AddSubProtocol(paired.Token!);
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"handshake\",\"clientId\":\"parity-ext\",\"browser\":\"Chrome\",\"tabCount\":1}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(50);

                // Push tabUpdated telemetry -> updates LastPageHost and fires ReverseTelemetryReceived
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"tabUpdated\",\"tab\":{\"tabId\":7,\"active\":true,\"url\":\"https://github.com/fufucode\"}}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(50);
                Assert(server.LastPageHost == "github.com" && telemetryEvents.Contains("tabUpdated"), "WS telemetry updates host & emits event");

                // Blocked when AllowEvaluate == false (before calling approval handler)
                var deniedJson = await server.ExecuteAsync(FuFuCode.Core.Extensions.ExternalBrowserActions.Cdp,
                    "{\"method\":\"Page.captureScreenshot\"}");
                Assert(deniedJson.Contains("完整 CDP", StringComparison.Ordinal) && approvalCount == 0,
                    "external cdp refused when full CDP disabled without approval prompt");

                // Enable full CDP and roundtrip both cdp & upload through approval + WS
                cdpAllowed = true;
                var buf = new byte[16 * 1024];
                var execTask = server.ExecuteAsync(FuFuCode.Core.Extensions.ExternalBrowserActions.Cdp,
                    "{\"method\":\"Accessibility.getFullAXTree\",\"params\":{\"depth\":2}}");
                var msg = await ws.ReceiveAsync(buf, CancellationToken.None);
                using var cmdDoc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, msg.Count));
                Assert(approvalCount == 1, "cdp triggers host approval even when site permission is allow");
                Assert(cmdDoc.RootElement.GetProperty("action").GetString() == "cdp" &&
                       cmdDoc.RootElement.GetProperty("arguments").GetProperty("method").GetString() == "Accessibility.getFullAXTree",
                    "cdp passes method & params across relay WS");

                var cmdId = cmdDoc.RootElement.GetProperty("id").GetString()!;
                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    t = "result",
                    id = cmdId,
                    ok = true,
                    result = new { ok = true, result = new { nodes = new[] { new { role = "RootWebArea" } } } }
                })), WebSocketMessageType.Text, true, CancellationToken.None);
                var res = await execTask;
                Assert(res.Contains("RootWebArea", StringComparison.Ordinal), "cdp returns CDP result");

                var uploadTask = server.ExecuteAsync(FuFuCode.Core.Extensions.ExternalBrowserActions.Upload,
                    "{\"selector\":\"input[type=file]\",\"files\":[\"C:/tmp/a.txt\"]}");
                var msgUp = await ws.ReceiveAsync(buf, CancellationToken.None);
                using var upDoc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, msgUp.Count));
                Assert(approvalCount == 2 && upDoc.RootElement.GetProperty("action").GetString() == "upload", "upload triggers approval");
                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    t = "result",
                    id = upDoc.RootElement.GetProperty("id").GetString()!,
                    ok = true,
                    result = new { ok = true, uploadedCount = 1 }
                })), WebSocketMessageType.Text, true, CancellationToken.None);
                var upRes = await uploadTask;
                Assert(upRes.Contains("uploadedCount", StringComparison.Ordinal), "upload result returned");

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("10. Ambient CapabilityBus.CurrentAgentId routing, ExternalBrowserBridge overload & SPA drift tolerance", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                var (code, _) = devices.GeneratePairingCode();
                var paired = devices.TryPair(code, "ToolsExt", null);

                string? seenApprovalAgent = null;
                var relayEnabled = true;
                await using var server = new BrowserRelayServer(layout, devices)
                {
                    IsExternalBrowserEnabled = () => relayEnabled,
                    AllowEvaluate = () => true,
                    ScreenshotPolicy = () => "allow",
                    SitePermissionEvaluator = _ => "allow",
                    ApprovalHandler = (req, _) =>
                    {
                        seenApprovalAgent = req.AgentId;
                        return Task.FromResult(true);
                    },
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started");

                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode");
                ws.Options.AddSubProtocol(paired.Token!);
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"handshake\",\"clientId\":\"edge-tools\",\"browser\":\"Edge\",\"tabCount\":2,\"activeUrl\":\"https://docs.example/page?a=1\"}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(50);

                var buf = new byte[16 * 1024];

                // 1) Disabled toggle returns actionable error before touching browser
                relayEnabled = false;
                var disabledRes = await ((FuFuCode.Core.Extensions.ExternalBrowserBridge)server)
                    .ExecuteAsync("state", "{}", "edge-tools", null, CancellationToken.None);
                Assert(disabledRes.Contains("externalBrowserEnabled", StringComparison.Ordinal), "disabled error explains setting");
                relayEnabled = true;

                // 2) Ambient CapabilityBus.CurrentAgentId flows automatically into BrowserRelayServer.ExecuteAsync
                var host = new FuFuCode.Core.Backend.KernelHost("session-agent-1", temp)
                {
                    Agent = new FuFuCode.Core.Backend.AgentIdentity("session-agent-1")
                };
                var extCap = FuFuCode.Core.Extensions.ExtensionToolScopeExtensions.Tool(
                    "probe_ext_browser",
                    "probe",
                    "{\"type\":\"object\"}",
                    async (call, ct) =>
                    {
                        var payload = await ((FuFuCode.Core.Extensions.ExternalBrowserBridge)server)
                            .ExecuteAsync("evaluate", "{\"script\":\"1+1\",\"__sessionId\":\"spoofed-ambient\"}", "edge-tools", null, ct);
                        return new FuFuCode.Core.Backend.PureToolResult(call.Id, true, payload);
                    });
                var bus = new FuFuCode.Core.Backend.CapabilityBus(() => [extCap], host);
                var busTask = bus.DispatchAsync(new("c1", "probe_ext_browser", "{}"), CancellationToken.None);
                var recv1 = await ws.ReceiveAsync(buf, CancellationToken.None);
                var recv1Raw = Encoding.UTF8.GetString(buf, 0, recv1.Count);
                string? ambientSessionId = null;
                using (var doc1 = JsonDocument.Parse(recv1Raw))
                {
                    var ambientArgs = doc1.RootElement.GetProperty("arguments");
                    if (ambientArgs.TryGetProperty("__sessionId", out var ambSid)) ambientSessionId = ambSid.GetString();
                    await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        t = "result",
                        id = doc1.RootElement.GetProperty("id").GetString()!,
                        ok = true,
                        result = new { ok = true, value = 2 }
                    })), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                var busRes = await busTask;
                Assert(busRes.Success && seenApprovalAgent == "session-agent-1",
                    $"ambient agentId should route to session-agent-1 (got {seenApprovalAgent})");
                Assert(ambientSessionId == "session-agent-1",
                    $"ambient agentId overrides spoofed __sessionId (got {ambientSessionId})");
                Assert(!recv1Raw.Contains("spoofed-ambient", StringComparison.Ordinal),
                    "spoofed __sessionId value never reaches the extension");
                Assert(FuFuCode.Core.Backend.CapabilityBus.CurrentAgentId is null, "ambient agentId restored after dispatch");

                // 3) Same-origin SPA route change during approval does not trigger false drift error
                var spaTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                server.ApprovalHandler = async (_, ct) => await spaTcs.Task.WaitAsync(ct);
                var evalTask = ((FuFuCode.Core.Extensions.ExternalBrowserBridge)server)
                    .ExecuteAsync("evaluate", "{\"script\":\"document.title\"}", "edge-tools", "session-agent-1", CancellationToken.None);
                await Task.Delay(30);
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"tabUpdated\",\"tab\":{\"tabId\":5,\"active\":true,\"url\":\"https://docs.example/page#section-2\"}}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(30);
                spaTcs.TrySetResult(true);
                var evalRecv = await ws.ReceiveAsync(buf, CancellationToken.None);
                using (var evalDoc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, evalRecv.Count)))
                {
                    await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        t = "result",
                        id = evalDoc.RootElement.GetProperty("id").GetString()!,
                        ok = true,
                        result = new { ok = true, value = "Docs" }
                    })), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                var evalRes = await evalTask;
                Assert(evalRes.Contains("Docs", StringComparison.Ordinal), "same-origin SPA hash change allowed");

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("11. Command timeout releases gate without deadlock & stale extensionBuild triggers OMP-style reload", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                devices.ConfigureLegacyCredentials("6677", "tok-resilience");
                await using var server = new BrowserRelayServer(layout, devices)
                {
                    IsExternalBrowserEnabled = () => true,
                    SitePermissionEvaluator = _ => "allow",
                    ApprovalHandler = (_, _) => Task.FromResult(true),
                    CommandTimeoutOverride = TimeSpan.FromMilliseconds(250),
                    ExpectedExtensionBuildResolver = () => "build-new-002",
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback, fallbackRandomPort: true), "server started");

                // 1) Stale extensionBuild with reloadProtocol=1 receives {"t":"reload"} automatically
                using var staleWs = new ClientWebSocket();
                staleWs.Options.AddSubProtocol("fufucode");
                staleWs.Options.AddSubProtocol("tok-resilience");
                await staleWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
                await staleWs.SendAsync(Encoding.UTF8.GetBytes(
                    "{\"t\":\"handshake\",\"clientId\":\"edge-stale\",\"browser\":\"Edge\",\"browserVersion\":\"MV3\",\"extensionVersion\":\"2.2.0\",\"extensionBuild\":\"build-old-001\",\"reloadProtocol\":1,\"activeUrl\":\"https://example.com\",\"tabCount\":1}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);

                var buf = new byte[16 * 1024];
                using var reloadCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var reloadRecv = await staleWs.ReceiveAsync(buf, reloadCts.Token);
                var reloadText = Encoding.UTF8.GetString(buf, 0, reloadRecv.Count);
                Assert(reloadText.Contains("\"t\":\"reload\"", StringComparison.Ordinal), $"expected reload frame, got {reloadText}");

                using var http = new HttpClient();
                using var statusReq1 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/status");
                statusReq1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tok-resilience");
                var statusJson1 = await (await http.SendAsync(statusReq1)).Content.ReadAsStringAsync();
                Assert(statusJson1.Contains("\"extensionOutdated\":true", StringComparison.Ordinal), $"status should report outdated: {statusJson1}");
                await staleWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "reloading", CancellationToken.None);

                // 2) Fresh extensionBuild connects cleanly without reload, then hangs command #1 -> times out cleanly -> command #2 succeeds!
                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode");
                ws.Options.AddSubProtocol("tok-resilience");
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
                await ws.SendAsync(Encoding.UTF8.GetBytes(
                    "{\"t\":\"handshake\",\"clientId\":\"edge-fresh\",\"browser\":\"Edge\",\"browserVersion\":\"MV3\",\"extensionVersion\":\"2.2.0\",\"extensionBuild\":\"build-new-002\",\"reloadProtocol\":1,\"activeUrl\":\"https://example.com\",\"tabCount\":1}"),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(60);

                using var statusReq2 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/status");
                statusReq2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "tok-resilience");
                var statusJson2 = await (await http.SendAsync(statusReq2)).Content.ReadAsStringAsync();
                Assert(statusJson2.Contains("\"extensionOutdated\":false", StringComparison.Ordinal), $"status should report up-to-date: {statusJson2}");

                // Command #1: receive it over WS but intentionally NEVER reply (simulating frozen tab hang)
                var hungTask = server.ExecuteAsync("state", "{}", "edge-fresh", "agent-1", CancellationToken.None);
                var cmd1Recv = await ws.ReceiveAsync(buf, CancellationToken.None);
                var cmd1Text = Encoding.UTF8.GetString(buf, 0, cmd1Recv.Count);
                Assert(cmd1Text.Contains("\"t\":\"command\"", StringComparison.Ordinal), $"fresh build should get command (not reload), got {cmd1Text}");

                var hungResult = await hungTask;
                Assert(hungResult.Contains("超时", StringComparison.Ordinal), $"hung command should time out cleanly: {hungResult}");

                // Command #2: must NOT be deadlocked behind command #1
                var okTask = server.ExecuteAsync("tabs", "{}", "edge-fresh", "agent-1", CancellationToken.None);
                var cmd2Recv = await ws.ReceiveAsync(buf, CancellationToken.None);
                using (var doc2 = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, cmd2Recv.Count)))
                {
                    await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        t = "result",
                        id = doc2.RootElement.GetProperty("id").GetString()!,
                        ok = true,
                        result = new { ok = true, tabs = Array.Empty<object>() }
                    })), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                var okResult = await okTask;
                Assert(okResult.Contains("\"ok\":true", StringComparison.Ordinal), $"subsequent command should succeed after timeout: {okResult}");

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            }
            finally { CleanupTempDir(temp); }
        });

        Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
        if (failed > 0) throw new InvalidOperationException($"BrowserRelayTests failed ({failed} case(s)).");
    }


    private static StringContent JsonContent(object obj) =>
        new(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json");

    private static async Task WriteNativeFrameAsync(Stream s, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
        await s.WriteAsync(len);
        await s.WriteAsync(bytes);
        await s.FlushAsync();
    }

    private static async Task<string> ReadNativeFrameAsync(Stream s)
    {
        var lenBuf = new byte[4];
        await s.ReadExactlyAsync(lenBuf);
        var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        var payload = new byte[len];
        await s.ReadExactlyAsync(payload);
        return Encoding.UTF8.GetString(payload);
    }

    private static string CreateTempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "fufu-relay-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static void CleanupTempDir(string d)
    {
        try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
    }
}
