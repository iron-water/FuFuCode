using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// Chrome Native Messaging 标准输入/输出宿主（参照 OMP stdio 4 字节小端长度帧 + 分片重组）：
/// - Chrome 仅允许 AllowedOrigins 列表内的扩展通过 chrome.runtime.connectNative("sh.fufucode.browser") 唤起；
/// - 可独立应答探活、列举宿主；会话、工作区与 Git 操作只转发给同一数据根下的 Daemon 网关。
///   反向浏览器控制由网关的 /api/reverse-browser 提供，不在这里启动第二份内核。
/// </summary>
public sealed class BrowserRelayNativeHost : IAsyncDisposable
{
    private const int MaxInboundBytes = 1024 * 1024;
    private const int MaxChunkChars = 240 * 1024;

    private readonly AppDataLayout _layout;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ChunkBuffer> _inboundChunks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<HostWebSocketPump>> _sessionPumps = new(StringComparer.Ordinal);
    private readonly bool _autoStartHost;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _hostResolveGate = new(1, 1);

    private BrowserRelayEndpoint? _hostEndpoint;

    public BrowserRelayNativeHost(
        AppDataLayout layout,
        Stream? input = null,
        Stream? output = null,
        bool autoStartHost = false)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _input = input ?? Console.OpenStandardInput();
        _output = output ?? Console.OpenStandardOutput();
        _autoStartHost = autoStartHost;
    }

    /// <summary>兼容原有宿主诊断：Native Messaging 永不持有本地会话服务。</summary>
    public bool HasLocalSessionService => false;

    private async Task<BrowserRelayEndpoint> RequireHostEndpointAsync(CancellationToken ct) =>
        await TryResolveHostEndpointAsync(ct).ConfigureAwait(false)
        ?? throw new InvalidOperationException("无法连接 FuFuCode Daemon，请确认同一数据根的宿主和浏览器网关已启动。");

    private async Task<BrowserRelayEndpoint?> TryResolveHostEndpointAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = _hostEndpoint;
        if (current is not null)
        {
            var stillAlive = BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout)
                .FirstOrDefault(e => string.Equals(e.HostType, "host", StringComparison.OrdinalIgnoreCase) &&
                                     e.Pid == current.Pid && e.Port == current.Port);
            if (stillAlive is not null) return stillAlive;
            _hostEndpoint = null;
        }

        await _hostResolveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hostEndpoint is { } cached) return cached;
            var endpoint = FindHostRelayEndpoint();
            if (endpoint is null && _autoStartHost && HostLauncher.FindExecutable() is not null)
            {
                try
                {
                    await using var client = await HostLauncher.ConnectOrStartAsync(
                        _layout, "browser-native-host", timeout: TimeSpan.FromSeconds(10), cancellationToken: ct)
                        .ConfigureAwait(false);
                    endpoint = FindHostRelayEndpoint();
                }
                catch (Exception) when (!ct.IsCancellationRequested) { /* 探活可报告离线；业务请求由 RequireHostEndpointAsync 拒绝。 */ }
            }
            _hostEndpoint = endpoint;
            return endpoint;
        }
        finally { _hostResolveGate.Release(); }
    }

    private BrowserRelayEndpoint? FindHostRelayEndpoint() =>
        BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout)
            .FirstOrDefault(e => string.Equals(e.HostType, "host", StringComparison.OrdinalIgnoreCase) &&
                                 e.Port > 0 && !string.IsNullOrWhiteSpace(e.Token));

    private async Task<JsonElement> ForwardHostHttpAsync(BrowserRelayEndpoint ep, HttpMethod method, string pathAndQuery,
        object? jsonBody, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, $"http://127.0.0.1:{ep.Port}{pathAndQuery}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.Token);
        if (jsonBody is not null)
        {
            var raw = jsonBody is string s ? s : JsonSerializer.Serialize(jsonBody);
            req.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        }
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = body;
            try
            {
                using var errDoc = JsonDocument.Parse(body);
                if (errDoc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                    errMsg = errEl.GetString() ?? body;
            }
            catch { }
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errMsg) ? $"宿主网关错误 ({(int)resp.StatusCode})" : errMsg);
        }
        return string.IsNullOrWhiteSpace(body) ? ToElement(new { ok = true }) : ParseRaw(body);
    }

    private async Task<JsonElement> DispatchViaHostAsync(BrowserRelayEndpoint ep, string action, JsonElement p, CancellationToken ct)
    {
        switch (action)
        {
            case "workspaceTree":
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/workspace/tree", null, ct).ConfigureAwait(false);
            case "pastSessions":
            {
                var query = string.Empty;
                if (p.TryGetProperty("cwds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var cwds = arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!);
                    var joined = string.Join(';', cwds);
                    if (!string.IsNullOrEmpty(joined)) query = "?cwds=" + Uri.EscapeDataString(joined);
                }
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/sessions/past" + query, null, ct).ConfigureAwait(false);
            }
            case "registerProject":
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, "/api/projects",
                    new { path = ReadString(p, "path") ?? throw new ArgumentException("缺少 path。") }, ct).ConfigureAwait(false);
            case "createSession":
            {
                var el = await ForwardHostHttpAsync(ep, HttpMethod.Post, "/api/sessions", new
                {
                    project = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty,
                    backend = ReadString(p, "backend"),
                    name = ReadString(p, "name"),
                }, ct).ConfigureAwait(false);
                if (el.TryGetProperty("session", out var sess) && sess.TryGetProperty("id", out var sidEl) &&
                    sidEl.GetString() is { Length: > 0 } createdId)
                    await EnsureHostSubscribedAsync(ep, createdId, ct).ConfigureAwait(false);
                return el;
            }
            case "openSession" or "getSnapshot":
            {
                var sid = RequireSessionId(p);
                var el = await ForwardHostHttpAsync(ep, HttpMethod.Get, $"/api/sessions/{Uri.EscapeDataString(sid)}/snapshot", null, ct).ConfigureAwait(false);
                if (action == "openSession") await EnsureHostSubscribedAsync(ep, sid, ct).ConfigureAwait(false);
                return el;
            }
            case "getEntries":
            {
                var sid = RequireSessionId(p);
                var before = ReadString(p, "before");
                var limit = p.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var l) ? l : 30;
                var q = $"?limit={limit}" + (string.IsNullOrEmpty(before) ? "" : "&before=" + Uri.EscapeDataString(before));
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, $"/api/sessions/{Uri.EscapeDataString(sid)}/entries{q}", null, ct).ConfigureAwait(false);
            }
            case "patchSession":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Patch, $"/api/sessions/{Uri.EscapeDataString(sid)}", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "forkSession":
            {
                var sid = RequireSessionId(p);
                var el = await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/fork",
                    new { entryId = ReadString(p, "entryId") }, ct).ConfigureAwait(false);
                if (el.TryGetProperty("session", out var sess) && sess.TryGetProperty("id", out var sidEl) &&
                    sidEl.GetString() is { Length: > 0 } forkedId)
                    await EnsureHostSubscribedAsync(ep, forkedId, ct).ConfigureAwait(false);
                return el;
            }
            case "deleteSession":
            {
                var sid = RequireSessionId(p);
                // A busy session can reject deletion. Keep its existing stream until deletion succeeds.
                await ForwardHostHttpAsync(ep, HttpMethod.Delete, $"/api/sessions/{Uri.EscapeDataString(sid)}", null, ct).ConfigureAwait(false);
                if (_sessionPumps.TryRemove(sid, out var pump))
                    await pump.Value.DisposeAsync().ConfigureAwait(false);
                return ToElement(new { ok = true, sessionId = sid });
            }
            case "prompt" or "steer":
            {
                var sid = RequireSessionId(p);
                // 只有显式打开的文档持有订阅。定时任务和已关闭文档的在途发送不能留下常驻订阅。
                var sub = action == "steer" ? "steer" : "prompt";
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/{sub}", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "stop":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/stop", "{}", ct).ConfigureAwait(false);
            }
            case "dequeueLast":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Delete, $"/api/sessions/{Uri.EscapeDataString(sid)}/queue/last", null, ct).ConfigureAwait(false);
            }
            case "getModels":
            {
                var sid = ReadString(p, "sessionId");
                var q = string.IsNullOrEmpty(sid) ? "" : "?sessionId=" + Uri.EscapeDataString(sid);
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/models" + q, null, ct).ConfigureAwait(false);
            }
            case "setModel":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/model", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "setThinking":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/thinking", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "setMode":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/mode", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "compact":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/compact", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "uiResponse":
            {
                var sid = RequireSessionId(p);
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sid)}/ui-response", p.GetRawText(), ct).ConfigureAwait(false);
            }
            case "collect":
                return await ForwardHostHttpAsync(ep, HttpMethod.Post, "/api/extension/collect", p.GetRawText(), ct).ConfigureAwait(false);
            case "gitChanges":
            {
                var proj = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                return await ForwardHostHttpAsync(ep, HttpMethod.Get, "/api/git/changes?project=" + Uri.EscapeDataString(proj), null, ct).ConfigureAwait(false);
            }
            case "gitDiff":
            {
                var proj = ReadString(p, "project") ?? ReadString(p, "projectId") ?? ReadString(p, "path") ?? string.Empty;
                var file = ReadString(p, "file") ?? ReadString(p, "relativePath") ?? ReadString(p, "filePath") ?? string.Empty;
                return await ForwardHostHttpAsync(ep, HttpMethod.Get,
                    $"/api/git/diff?project={Uri.EscapeDataString(proj)}&file={Uri.EscapeDataString(file)}", null, ct).ConfigureAwait(false);
            }
            default:
                throw new InvalidOperationException($"未知的 Native Messaging 动作：{action}");
        }
    }

    private async Task EnsureHostSubscribedAsync(BrowserRelayEndpoint ep, string sessionId, CancellationToken ct)
    {
        // 并发打开同一会话时只启动一条流，所有调用方等待同一次连接尝试。
        var pump = _sessionPumps.GetOrAdd(sessionId, id => new(() => new HostWebSocketPump(this, ep, id))).Value;
        await pump.FirstAttempt.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new ConcurrentDictionary<long, Task>();
        long opCounter = 0;
        var endOfInput = false;

        try
        {
            while (!linked.IsCancellationRequested)
            {
                var raw = await ReadFrameAsync(linked.Token).ConfigureAwait(false);
                if (raw is null)
                {
                    endOfInput = true;
                    break;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(raw);
                }
                catch
                {
                    continue;
                }

                var root = doc.RootElement.Clone();
                doc.Dispose();
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                if (root.TryGetProperty("t", out var typeEl) &&
                    string.Equals(typeEl.GetString(), "chunk", StringComparison.Ordinal))
                {
                    var reassembled = TryAppendChunk(root);
                    if (reassembled is null)
                        continue;
                    using var innerDoc = JsonDocument.Parse(reassembled);
                    root = innerDoc.RootElement.Clone();
                }

                var seqId = Interlocked.Increment(ref opCounter);
                var task = Task.Run(async () =>
                {
                    try
                    {
                        await HandleRequestAsync(root, linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        inFlight.TryRemove(seqId, out _);
                    }
                }, CancellationToken.None);
                inFlight[seqId] = task;
            }
        }
        finally
        {
            // 正常 EOF 只是输入半关闭，仍须答复已收帧。读取出错则立即取消；调用方取消一直由 linked 传递。
            if (!endOfInput) await linked.CancelAsync().ConfigureAwait(false);
            if (!inFlight.IsEmpty)
            {
                try { await Task.WhenAll(inFlight.Values).ConfigureAwait(false); }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                catch (IOException) { /* 输出端也已断开。 */ }
            }
        }
    }

    private async Task HandleRequestAsync(JsonElement root, CancellationToken ct)
    {
        var reqId = ReadString(root, "id");
        var action = ReadString(root, "action") ?? string.Empty;
        var hasParams = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object;
        var pObj = hasParams ? p : root;

        try
        {
            var result = await DispatchActionAsync(action, pObj, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(reqId))
                await WriteResponseAsync(reqId, true, result, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!string.IsNullOrEmpty(reqId))
                await WriteResponseAsync(reqId, false, null, ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> DispatchActionAsync(string action, JsonElement p, CancellationToken ct)
    {
        switch (action)
        {
            case "ping":
            {
                var ep = await TryResolveHostEndpointAsync(ct).ConfigureAwait(false);
                return ToElement(new
                {
                    ok = true,
                    protocol = "fufucode-browser-relay-v1",
                    pid = Environment.ProcessId,
                    dataRoot = _layout.Root,
                    pipedToHost = ep is not null,
                    hostPort = ep?.Port
                });
            }

            case "listHosts":
            {
                _ = await TryResolveHostEndpointAsync(ct).ConfigureAwait(false);
                var endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(_layout);
                return ToElement(new
                {
                    dataRoot = _layout.Root,
                    hosts = endpoints.Select(e => new
                    {
                        pid = e.Pid,
                        hostId = e.HostId,
                        hostType = e.HostType,
                        projectPath = e.ProjectPath,
                        projectName = e.ProjectName,
                        sessionId = e.SessionId,
                        sessionTitle = e.SessionTitle,
                        port = e.Port,
                        token = e.Token,
                        capabilities = e.Capabilities,
                        startedAtUtc = e.StartedAtUtc
                    }).ToArray()
                });
            }

            case "listInstalls":
            {
                var installsPath = BrowserRelayInstaller.InstallsJsonPath(_layout);
                JsonElement? installsDoc = null;
                if (File.Exists(installsPath))
                {
                    try
                    {
                        using var d = JsonDocument.Parse(File.ReadAllText(installsPath, Encoding.UTF8));
                        installsDoc = d.RootElement.Clone();
                    }
                    catch { }
                }
                var hostEp = await RequireHostEndpointAsync(ct).ConfigureAwait(false);
                var tree = await ForwardHostHttpAsync(hostEp, HttpMethod.Get, "/api/workspace/tree", null, ct).ConfigureAwait(false);
                return ToElement(new
                {
                    dataRoot = _layout.Root,
                    installs = installsDoc,
                    workspace = tree
                });
            }

            case "closeSession":
            {
                var sid = RequireSessionId(p);
                if (_sessionPumps.TryRemove(sid, out var pump))
                    await pump.Value.DisposeAsync().ConfigureAwait(false);
                return ToElement(new { ok = true, sessionId = sid });
            }
        }

        var endpoint = await RequireHostEndpointAsync(ct).ConfigureAwait(false);
        return await DispatchViaHostAsync(endpoint, action, p, ct).ConfigureAwait(false);
    }

    private string? TryAppendChunk(JsonElement chunk)
    {
        var chunkId = ReadString(chunk, "id");
        var data = ReadString(chunk, "data");
        var index = chunk.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var idx) ? idx : 0;
        var last = chunk.TryGetProperty("last", out var lastEl) && lastEl.ValueKind == JsonValueKind.True;
        if (string.IsNullOrEmpty(chunkId) || data is null)
            return null;

        var buf = _inboundChunks.GetOrAdd(chunkId, _ => new ChunkBuffer());
        lock (buf)
        {
            if (buf.TotalChars + data.Length > 16 * 1024 * 1024)
            {
                _inboundChunks.TryRemove(chunkId, out _);
                return null;
            }
            buf.Parts[index] = data;
            buf.TotalChars += data.Length;
            if (!last)
                return null;
            var merged = new StringBuilder(buf.TotalChars);
            foreach (var part in buf.Parts.OrderBy(kv => kv.Key))
                merged.Append(part.Value);
            _inboundChunks.TryRemove(chunkId, out _);
            return merged.ToString();
        }
    }

    private async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await _input.ReadAsync(lenBuf.AsMemory(read, 4 - read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return null;
                throw new EndOfStreamException("Native Messaging 输入流意外结束。");
            }
            read += n;
        }
        var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > MaxInboundBytes)
            throw new InvalidDataException($"非法 Native Messaging 帧长度：{len}");

        var payload = new byte[len];
        var total = 0;
        while (total < len)
        {
            var n = await _input.ReadAsync(payload.AsMemory(total, len - total), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Native Messaging 负载不完整。");
            total += n;
        }
        return payload;
    }

    private Task WriteResponseAsync(string id, bool ok, JsonElement? data, string? error, CancellationToken ct)
    {
        var node = new JsonObject
        {
            ["id"] = id,
            ["ok"] = ok
        };
        if (data is { } d) node["data"] = JsonNode.Parse(d.GetRawText());
        if (!string.IsNullOrEmpty(error)) node["error"] = error;
        return WriteRawJsonAsync(node.ToJsonString(), ct);
    }

    private Task WriteEnvelopeAsync(object envelope, CancellationToken ct) =>
        WriteRawJsonAsync(JsonSerializer.Serialize(envelope), ct);

    private async Task WriteRawJsonAsync(string json, CancellationToken ct)
    {
        var rawBytes = Encoding.UTF8.GetBytes(json);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (rawBytes.Length <= 768 * 1024)
            {
                await WriteNativePacketLockedAsync(rawBytes, ct).ConfigureAwait(false);
                return;
            }

            // 超过 Chrome 1MB Native Messaging 单帧上限时按安全边界分片发送
            var chunkId = Guid.NewGuid().ToString("N");
            var offset = 0;
            var index = 0;
            while (offset < json.Length)
            {
                var take = Math.Min(MaxChunkChars, json.Length - offset);
                if (offset + take < json.Length && char.IsHighSurrogate(json[offset + take - 1]))
                    take--;
                if (take <= 0) take = Math.Min(2, json.Length - offset);
                var slice = json.Substring(offset, take);
                offset += take;
                var last = offset >= json.Length;
                var chunkJson = JsonSerializer.Serialize(new
                {
                    t = "chunk",
                    id = chunkId,
                    index,
                    data = slice,
                    last
                });
                index++;
                await WriteNativePacketLockedAsync(Encoding.UTF8.GetBytes(chunkJson), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteNativePacketLockedAsync(byte[] payload, CancellationToken ct)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await _output.WriteAsync(header, ct).ConfigureAwait(false);
        await _output.WriteAsync(payload, ct).ConfigureAwait(false);
        await _output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string RequireSessionId(JsonElement p) =>
        ReadString(p, "sessionId") ?? throw new ArgumentException("缺少 sessionId。");

    private static string? ReadString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(prop, out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static JsonElement ParseRaw(string json)
    {
        using var d = JsonDocument.Parse(json);
        return d.RootElement.Clone();
    }

    private static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value);

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _sessionPumps.Keys)
            if (_sessionPumps.TryRemove(id, out var pump)) await pump.Value.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
        _hostResolveGate.Dispose();
        _writeLock.Dispose();
    }

    private sealed class ChunkBuffer
    {
        public Dictionary<int, string> Parts { get; } = new();
        public int TotalChars { get; set; }
    }

    private sealed class HostWebSocketPump : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _firstAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;
        public Task FirstAttempt => _firstAttempt.Task;

        public HostWebSocketPump(BrowserRelayNativeHost host, BrowserRelayEndpoint endpoint, string sessionId) =>
            _loop = RunAsync(host, endpoint, sessionId, _cts.Token);

        private async Task RunAsync(BrowserRelayNativeHost host, BrowserRelayEndpoint initial, string sessionId, CancellationToken ct)
        {
            var delay = 500;
            var path = $"/api/sessions/{Uri.EscapeDataString(sessionId)}/events";
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // 网关重启会更换端口和凭据。重连只查同一数据根，不主动拉起已退出的宿主。
                    var endpoint = FirstAttempt.IsCompleted ? host.FindHostRelayEndpoint() : initial;
                    if (endpoint is not null)
                    {
                        using var ws = new ClientWebSocket();
                        ws.Options.SetRequestHeader("Authorization", "Bearer " + endpoint.Token);
                        // The native client times out its request after 25 seconds. Bound a stalled handshake or first frame.
                        using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        opening.CancelAfter(TimeSpan.FromSeconds(10));
                        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{endpoint.Port}{path}"), opening.Token).ConfigureAwait(false);
                        var receiving = opening.Token;
                        // 每次重连均由网关发完整快照，允许同一 ID 的新 epoch 从序号 0 开始。
                        while (ws.State == WebSocketState.Open)
                        {
                            message.SetLength(0);
                            WebSocketReceiveResult result;
                            do
                            {
                                result = await ws.ReceiveAsync(buffer, receiving).ConfigureAwait(false);
                                if (result.MessageType == WebSocketMessageType.Close) break;
                                message.Write(buffer, 0, result.Count);
                            } while (!result.EndOfMessage);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            if (receiving != ct)
                            {
                                opening.CancelAfter(Timeout.Infinite);
                                receiving = ct;
                                _firstAttempt.TrySetResult();
                            }
                            delay = 500;
                            await ForwardAsync(host, sessionId, message, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is WebSocketException or IOException or JsonException or OperationCanceledException)
                {
                    // 保持原生管道和文档订阅，等待网关重新就绪。
                }
                finally { _firstAttempt.TrySetResult(); }
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = Math.Min(10000, delay * 2);
            }
        }

        private static Task ForwardAsync(BrowserRelayNativeHost host, string sessionId, MemoryStream message, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Task.CompletedTask;
            var eventType = root.TryGetProperty("t", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
            var payload = root.TryGetProperty("payload", out var pEl) ? pEl : ToElement(new { });
            // 首帧游标在 payload 内，后续改名等快照使用信封序号。
            var seq = root.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var s) ? s
                : eventType == "snapshot" && payload.ValueKind == JsonValueKind.Object &&
                  payload.TryGetProperty("seq", out seqEl) && seqEl.TryGetInt64(out s) ? s : 0L;
            var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetDateTimeOffset(out var dto) ? dto : DateTimeOffset.UtcNow;
            return host.WriteEnvelopeAsync(new { t = "relayEvent", sessionId, seq, eventType, payload, timestampUtc = ts }, ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            finally { _cts.Dispose(); }
        }
    }
}
