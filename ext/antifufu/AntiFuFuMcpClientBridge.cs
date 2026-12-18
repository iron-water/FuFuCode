using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;

using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.AntiFuFu;

/// <summary>
/// AntiFuFu 逆向工作台 MCP 客户端桥（C# ⇄ Python stdio JSON-RPC 2.0）。
///
/// 生命周期边界（与插件市场状态严格对齐）：
/// - 只有 <c>tool.antifufu</c> 处于“已安装且已启用”时，宿主才调用
///   <see cref="StartAsync"/> 启动 Python 子进程并注册工具；
/// - 停用或卸载时必须调用 <see cref="StopAsync"/>：终止子进程并清空工具表，
///   <see cref="Definitions"/> 随即为空，不再可能被调度（不留幽灵工具）；
/// - 未启动时执行任何工具调用都如实返回“未启动”，不伪造结果。
///
/// 工具清单不硬编码：启动时通过 <c>tools/list</c> 从服务端动态获取
/// （2026-10-16 实测为 23 个），因此工作台升级工具后无需改 C# 代码。
/// </summary>
public sealed class AntiFuFuMcpClientBridge : ICapabilityProvider, IAsyncDisposable
{
    private const string ProtocolVersion = "2024-11-05";
    private const string ClientName = "fufucode-antifufu-bridge";
    private const string ClientVersion = "1.0.0";

    private readonly IAfProcessFactory _factory;
    private readonly AfProcessSpec _processSpec;
    private readonly SemaphoreSlim _startGate = new(1, 1);   // Start/Stop 互斥（生命周期）
    private readonly SemaphoreSlim _writeGate = new(1, 1);   // 写 stdin 序列化（并发调用共用一条管道）
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly object _gate = new();
    private readonly List<PureToolDefinition> _registrations = new();
    private readonly Dictionary<string, string> _descriptions = new(StringComparer.Ordinal);

    private IAfProcess? _process;
    private Task? _readerTask;
    private int _nextRequestId;
    private bool _disposed;

    public AntiFuFuMcpClientBridge(
        AfProcessSpec? processSpec = null,
        IAfProcessFactory? processFactory = null,
        string? labRoot = null)
    {
        _processSpec = processSpec ?? AntiFuFuAssets.CreateMcpProcessSpec(labRoot);
        _factory = processFactory ?? new AfProcessFactory();
    }

    /// <summary>解析后的 MCP 服务脚本绝对路径，供诊断与交付记录使用。</summary>
    public string McpServerPath => _processSpec.Arguments.Count > 0 ? _processSpec.Arguments[0] : string.Empty;

    /// <summary>子进程是否正在运行；子进程异常退出后为 false。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate) return _process is { HasExited: false };
        }
    }

    /// <summary>从服务端 tools/list 动态获得的工具数量；未启动时为 0。</summary>
    public int ToolCount
    {
        get { lock (_gate) return _registrations.Count; }
    }

    /// <summary>服务端上报的 serverInfo.name / version，未握手成功时为 null。</summary>
    public string? ServerInfo { get; private set; }

    /// <summary>当前 MCP 子进程的真实操作系统 PID；未运行时为 null（供收尾核验用）。</summary>
    public int? ProcessId
    {
        get
        {
            lock (_gate) return _process?.ProcessId;
        }
    }

    /// <summary>最近一次启动或调用失败的如实原因；成功时为 null。</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 动态工具契约。插件注册表在 <see cref="StartAsync"/> 之后读取本属性，
    /// <see cref="StopAsync"/> 之后立即为空数组 —— 未启动即无工具可调度。
    /// </summary>
    public IReadOnlyList<PureToolDefinition> Definitions
    {
        get { lock (_gate) return _registrations.ToArray(); }
    }

    /// <summary>
    /// 启动 MCP 子进程并完成 initialize + tools/list，随后动态填充 <see cref="Definitions"/>。
    /// 重复调用是幂等的：已在运行时直接返回当前工具清单。
    /// </summary>
    public async Task<IReadOnlyList<PureToolDefinition>> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_process is { HasExited: false }) return _registrations.ToArray();
        }

        // 工作台未部署时如实报告缺项，不去启动一个必然失败的子进程。
        var probe = AntiFuFuAssets.Probe(LabRootOf(_processSpec));
        if (!probe.McpAvailable)
        {
            LastError = probe.Describe();
            return Array.Empty<PureToolDefinition>();
        }

        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StopCore();
            var process = _factory.Start(_processSpec);
            lock (_gate) _process = process;

            // 后台读循环：按 JSON-RPC id 把响应分发给对应的等待者（支持并发调用）。
            _readerTask = Task.Run(() => ReadLoopAsync(process));

            await InitializeAsync(process, cancellationToken).ConfigureAwait(false);
            var tools = await ListToolsAsync(process, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _registrations.Clear();
                _registrations.AddRange(tools);
            }
            LastError = null;
            return Definitions;
        }
        catch (OperationCanceledException)
        {
            StopCore();
            throw;
        }
        catch (Exception error)
        {
            StopCore();
            LastError = $"启动 antifufu MCP 子进程失败：{error.Message}";
            return Array.Empty<PureToolDefinition>();
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// 停止桥接：终止子进程并清空工具表。幂等；重复调用不抛异常、不影响其它处理器。
    /// 这是卸载/停用路径，必须保证调用后 <see cref="Definitions"/> 为空。
    /// </summary>
    public Task StopAsync()
    {
        StopCore();
        return Task.CompletedTask;
    }

    private void StopCore()
    {
        IAfProcess? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            _registrations.Clear();
            _descriptions.Clear();
            ServerInfo = null;
        }
        // 进程停掉：所有等响应的调用都失败（不让它们傻等到超时）。
        FailPending(new InvalidOperationException("AntiFuFu 工作台 MCP 子进程已停止。"));
        if (process is null) return;
        try { process.Dispose(); }
        catch (Exception error) { LastError = $"终止 antifufu MCP 子进程时发生异常：{error.GetType().Name}"; }
    }

    private void FailPending(Exception error)
    {
        foreach (var key in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(key, out var tcs)) tcs.TrySetException(error);
        }
    }

    /// <summary>执行一次已注册工具调用；工具名不在清单中时如实拒绝，不透传给其它调度器。</summary>
    /// <summary>当前工具清单对应的外部能力；停止后为空。</summary>
    public IEnumerable<Capability> Capabilities =>
        Definitions.Select(d => ExtensionToolScopeExtensions.Tool(d.Name, d.Description, d.ParametersJsonSchema, ExecuteAsync));

    public async Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        IAfProcess? process;
        lock (_gate)
        {
            if (!_descriptions.ContainsKey(call.Name))
                return new PureToolResult(call.Id, false, $"未知的 AntiFuFu 工作台工具：'{call.Name}'。");
            process = _process;
        }

        if (process is null || process.HasExited)
            return new PureToolResult(call.Id, false, "AntiFuFu 工作台 MCP 子进程未运行（扩展未启用或已停止）。");

        var argumentsJson = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
        if (!TryParseArguments(argumentsJson, out var arguments, out var parseError))
            return new PureToolResult(call.Id, false, parseError!);

        var requestId = 0;
        try
        {
            requestId = NextId();
            using var request = JsonDocument.Parse(BuildToolCallRequest(requestId, call.Name, arguments));
            var response = await SendRequestAsync(process, request.RootElement, cancellationToken).ConfigureAwait(false);
            return InterpretToolResult(call.Id, response);
        }
        catch (OperationCanceledException)
        {
            // 取消要告诉服务端（P5-h 的 notifications/cancelled hook 会杀掉工具子进程树）。
            // 不发的话：服务端跑完后会写回一个没人读的响应，后面的调用就得靠 id 错位辨别。
            await NotifyCancelledAsync(process, requestId, "client cancelled").ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            return new PureToolResult(call.Id, false, $"AntiFuFu 工作台工具 '{call.Name}' 调用失败：{error.Message}");
        }
    }

    private static bool TryParseArguments(string argumentsJson, out JsonElement arguments, out string? error)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                arguments = default;
                error = "工具参数必须是 JSON 对象。";
                return false;
            }
            arguments = doc.RootElement.Clone();
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            arguments = default;
            error = $"工具参数不是合法 JSON：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 构造 tools/call 请求。id 必须每条递增：若固定用同一个 id，
    /// 上一次被取消的调用后到的响应会与下一次请求的 id 撞上，把旧结果当成新结果返回。
    /// </summary>
    private static string BuildToolCallRequest(int requestId, string toolName, JsonElement arguments) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = requestId,
            method = "tools/call",
            @params = new { name = toolName, arguments },
        });

    /// <summary>向服务端发 notifications/cancelled（无 id，不等响应）；进程已退出时静默忽略。</summary>
    private static async Task NotifyCancelledAsync(IAfProcess process, int requestId, string reason)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/cancelled",
                @params = new { requestId, reason },
            });
            await process.StandardInput.WriteLineAsync(payload).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 子进程已退出或管道已断：取消通知送不到不影响调用方拿到取消异常。
        }
    }

    private async Task InitializeAsync(IAfProcess process, CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = NextId(),
            method = "initialize",
            @params = new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = ClientName, version = ClientVersion },
            },
        });
        using var doc = JsonDocument.Parse(request);
        var response = await SendRequestAsync(process, doc.RootElement, cancellationToken).ConfigureAwait(false);
        if (!response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("MCP initialize 未返回 result。");

        var serverInfo = result.TryGetProperty("serverInfo", out var info) && info.ValueKind == JsonValueKind.Object
            ? string.Concat(
                info.TryGetProperty("name", out var n) ? n.GetString() : "antifufu",
                " ",
                info.TryGetProperty("version", out var v) ? v.GetString() : "?")
            : null;
        ServerInfo = serverInfo;

        // 按 MCP stdio 规范，initialize 完成后必须发送 initialized 通知（无 id，无需响应）。
        await WriteLineAsync(process,
            """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""", cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<PureToolDefinition>> ListToolsAsync(
        IAfProcess process, CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = NextId(),
            method = "tools/list",
            @params = new { },
        });
        using var doc = JsonDocument.Parse(request);
        var response = await SendRequestAsync(process, doc.RootElement, cancellationToken).ConfigureAwait(false);
        if (!response.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("tools", out var tools) ||
            tools.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("MCP tools/list 未返回工具数组。");
        }

        var registrations = new List<PureToolDefinition>();
        var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object) continue;
            if (!tool.TryGetProperty("name", out var nameElement) ||
                nameElement.GetString() is not { Length: > 0 } name)
                continue;

            var description = tool.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString() ?? string.Empty : string.Empty;
            // inputSchema 缺失时给合法空对象，绝不写入 null（下游工具声明必须可解析）。
            var schema = tool.TryGetProperty("inputSchema", out var s) && s.ValueKind == JsonValueKind.Object
                ? s.GetRawText()
                : """{"type":"object","properties":{}}""";

            registrations.Add(new PureToolDefinition(name, description, schema));
            descriptions[name] = description;
        }

        lock (_gate) _descriptions.Clear();
        foreach (var (name, description) in descriptions) lock (_gate) _descriptions[name] = description;
        return registrations;
    }

    private int NextId() => Interlocked.Increment(ref _nextRequestId);

    /// <summary>
    /// 发送一条请求并等它的响应：按 JSON-RPC id 在 pending 表里登记，由后台读循环
    /// <see cref="ReadLoopAsync"/> 分发。并发调用互不阻塞（各自等自己的 id）。
    /// 取消时从 pending 表摘除并抛 OperationCanceledException。
    /// </summary>
    private async Task<JsonElement> SendRequestAsync(
        IAfProcess process, JsonElement request, CancellationToken cancellationToken)
    {
        var requestId = request.TryGetProperty("id", out var id) ? id.GetInt32() : -1;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;
        try
        {
            // 写 stdin 需要串行（并发调用共用一条管道），用独立的小闸门。
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await WriteLineAsync(process, request.GetRawText(), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }

            var response = await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number
                    ? c.GetInt32().ToString(CultureInfo.InvariantCulture) : "?";
                throw new InvalidOperationException($"MCP 错误 {code}：{message ?? "未提供原因"}");
            }
            return response;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    /// <summary>
    /// 后台读循环：读子进程 stdout 的每一行，按 JSON-RPC id 把响应分发给对应的等待者。
    /// 通知（无 id）与非 JSON 噪声行直接跳过；进程退出时让所有 pending 失败。
    /// </summary>
    private async Task ReadLoopAsync(IAfProcess process)
    {
        try
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; } // 非 JSON 噪声行（如告警）不参与协议判定。

                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number)
                        continue; // 通知（无 id）跳过。
                    if (!_pending.TryRemove(idElement.GetInt32(), out var tcs)) continue;
                    tcs.TrySetResult(root.Clone());
                }
            }
            FailPending(new InvalidOperationException("antifufu MCP 子进程已退出，未返回响应。"));
        }
        catch (Exception)
        {
            FailPending(new InvalidOperationException("antifufu MCP 子进程读取循环中断。"));
        }
    }

    private static async Task WriteLineAsync(IAfProcess process, string payload, CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteLineAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>把 MCP tools/call 的 result 翻译成工具调度结果；isError 不被当作成功。</summary>
    private static PureToolResult InterpretToolResult(string callId, JsonElement response)
    {
        if (!response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            return new PureToolResult(callId, false, "antifufu MCP 返回缺少 result 字段。");

        var isError = result.TryGetProperty("isError", out var flag) && flag.ValueKind == JsonValueKind.True;
        var text = ExtractText(result);
        if (string.IsNullOrEmpty(text))
            text = result.GetRawText();
        return new PureToolResult(callId, !isError, text);
    }

    private static string ExtractText(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var builder = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("type", out var type) ||
                !string.Equals(type.GetString(), "text", StringComparison.Ordinal)) continue;
            if (item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(text.GetString());
            }
        }
        return builder.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
        }
        await StopAsync().ConfigureAwait(false);
        lock (_gate) _disposed = true;
        _startGate.Dispose();
        _writeGate.Dispose();
    }

    /// <summary>从启动参数反推工作台根目录（脚本路径形如 &lt;root&gt;\Tool\... 时取 &lt;root&gt;）。</summary>
    private static string LabRootOf(AfProcessSpec spec)
    {
        if (spec.Arguments.Count == 0) return AntiFuFuAssets.ResolveRoot();
        var script = spec.Arguments[0];
        var directory = System.IO.Path.GetDirectoryName(script);
        // Tool\mcp → <root>
        for (var i = 0; i < 2 && !string.IsNullOrEmpty(directory); i++)
        {
            if (string.Equals(System.IO.Path.GetFileName(directory), "Tool", StringComparison.OrdinalIgnoreCase))
                return System.IO.Path.GetDirectoryName(directory) ?? AntiFuFuAssets.ResolveRoot();
            directory = System.IO.Path.GetDirectoryName(directory);
        }
        return AntiFuFuAssets.ResolveRoot();
    }
}
