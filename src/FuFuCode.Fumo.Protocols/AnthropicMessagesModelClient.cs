using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

/// <summary>
/// Anthropic Messages API（POST /v1/messages）原生客户端，纯 HTTP，无 SDK 依赖。
/// - 思考：Claude 4.6 及以后用自适应思考 + output_config.effort；更早的模型用 budget_tokens；
///   展示设为 summarized，FUMO 思考区才有内容（新模型默认 omitted 只给空块）。
/// - 回传：助手内容块（含带签名的 thinking/redacted_thinking）原样存进 ProviderState，下一轮逐字节回放；
///   签名因对话前缀变化失效被拒时，先请求服务端丢弃失效块，网关不支持再剥离思考后重发。
/// - 不发送 temperature（新模型一律 400）；顶层自动提示缓存；直连 api.anthropic.com 时开启工具参数流式。
/// - 网关拒绝可选字段（缓存、effort、思考形式、max_tokens 上限）时去掉或调整后重发一次，不让整轮失败。
/// </summary>
public sealed class AnthropicMessagesModelClient : SseModelClientBase
{
    public const string ApiVersion = "2023-06-01";
    private const string BindingBeta = "thinking-binding-controls-2026-08-01";
    internal const string StateKind = "anthropic-messages";

    private enum ThinkingMode { Auto, Adaptive, Budget, Off }

    private sealed record CapabilityState(
        ThinkingMode ThinkingOverride = ThinkingMode.Auto,
        int? MaxTokensCap = null,
        bool NoCacheControl = false,
        bool NoEagerStreaming = false,
        bool NoEffort = false,
        bool NoDisplay = false,
        bool EffortDowngraded = false,
        bool DropInvalidThinking = false,
        bool StripReplayedThinking = false,
        bool BindingBetaUnsupported = false,
        bool NoWebSearch = false,
        bool StripReplayedWebSearch = false);

    private sealed record AttemptState(
        CapabilityState Snapshot,
        bool WebSearchSent,
        bool ReplayedWebSearch);

    private readonly Lock _stateGate = new();
    private CapabilityState _caps = new();

    public AnthropicMessagesModelClient(string baseUrl, string? apiKey = null, string defaultModelId = "",
        HttpClient? httpClient = null, TimeSpan? requestTimeout = null)
        : base(baseUrl, apiKey, defaultModelId, httpClient, requestTimeout) { }

    protected override string ProtocolId => ModelApi.AnthropicMessages;

    public override string Endpoint =>
        BaseUrl.EndsWith("/messages", StringComparison.OrdinalIgnoreCase) ? BaseUrl :
        BaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? BaseUrl + "/messages" :
        BaseUrl + "/v1/messages";

    private bool IsFirstParty =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase));

    protected override void ApplyHeaders(HttpRequestMessage request) => ApplyHeaders(request, (object?)null);

    protected override void ApplyHeaders(HttpRequestMessage request, object? rawState)
    {
        CapabilityState caps;
        if (rawState is AttemptState attempt) caps = attempt.Snapshot;
        else lock (_stateGate) caps = _caps;

        request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", ApiKey);
            // 第三方 Anthropic 兼容网关多数按 Bearer 鉴权；官方端点只用 x-api-key。
            if (!IsFirstParty) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + ApiKey);
        }
        if (caps.DropInvalidThinking) request.Headers.TryAddWithoutValidation("anthropic-beta", BindingBeta);
    }

    // ───────────────────────── 请求体 ─────────────────────────

    /// <summary>Claude 4.6 起的模型用自适应思考；更早的 Claude 4.x / 3.7 用 budget_tokens；3.5 及以前不支持思考。</summary>
    internal static string ThinkingStyle(string model)
    {
        var id = model.ToLowerInvariant();
        string[] adaptive = ["opus-4-6", "sonnet-4-6", "opus-4-7", "opus-4-8", "opus-5", "sonnet-5", "haiku-5", "fable", "mythos"];
        if (adaptive.Any(id.Contains)) return "adaptive";
        if (id.Contains("claude-3-5") || id.Contains("claude-3-opus") || id.Contains("claude-3-haiku") ||
            id.Contains("claude-3-sonnet") || id.Contains("claude-instant") || id.Contains("claude-2")) return "none";
        return "budget";
    }

    private static string? Effort(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        null or "" or "off" or "none" => null,
        "minimal" => "low",
        var value => value,
    };

    protected override JsonElement BuildBody(PureModelRequest request, string model, bool streaming) =>
        BuildBodyWithState(request, model, streaming).Body;

    protected override (JsonElement Body, object? AttemptState) BuildBodyWithState(PureModelRequest request, string model, bool streaming)
    {
        CapabilityState caps;
        lock (_stateGate) caps = _caps;

        var maxTokens = Math.Min(caps.MaxTokensCap ?? int.MaxValue, streaming ? 64000 : 16000);
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
        };

        var system = string.Join("\n\n", request.Messages
            .Where(message => message.Role == PureAgentRole.System && !string.IsNullOrWhiteSpace(message.Content))
            .Select(message => message.Content.Trim()));
        if (system.Length > 0) body["system"] = system;

        var tools = ResolveTools(request);
        var includeWebSearch = request.NativeWebSearch && !caps.NoWebSearch && !HasClientWebSearch(tools);
        if (tools.Count > 0 || includeWebSearch)
        {
            var array = new JsonArray();
            foreach (var tool in tools)
            {
                var node = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = JsonNode.Parse(ToolSchema(tool).GetRawText()),
                };
                // 大参数（整文件内容）边生成边下发；代理与旧部署可能不认该字段，所以只对官方端点开启。
                if (streaming && IsFirstParty && !caps.NoEagerStreaming) node["eager_input_streaming"] = true;
                array.Add(node);
            }
            if (includeWebSearch)
            {
                array.Add(new JsonObject
                {
                    ["type"] = "web_search_20250305",
                    ["name"] = "web_search",
                });
            }
            body["tools"] = array;
        }

        ApplyThinking(body, model, Effort(request.ReasoningEffort), maxTokens, caps);
        if (!caps.NoCacheControl) body["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        if (streaming) body["stream"] = true;
        var replayedWebSearch = false;
        body["messages"] = BuildMessages(request.Messages, caps, ref replayedWebSearch);
        return (JsonSerializer.SerializeToElement(body), new AttemptState(caps, includeWebSearch, replayedWebSearch));
    }

    private static void ApplyThinking(JsonObject body, string model, string? effort, int maxTokens, CapabilityState caps)
    {
        var style = caps.ThinkingOverride switch
        {
            ThinkingMode.Adaptive => "adaptive",
            ThinkingMode.Budget => "budget",
            ThinkingMode.Off => "none",
            _ => ThinkingStyle(model),
        };
        if (style == "none" || effort is null) return;
        if (style == "adaptive")
        {
            var thinking = new JsonObject { ["type"] = "adaptive" };
            if (!caps.NoDisplay) thinking["display"] = "summarized";
            if (caps.DropInvalidThinking)
                thinking["block_binding"] = new JsonObject { ["prefix_mismatch_behavior"] = "drop_block" };
            body["thinking"] = thinking;
            if (!caps.NoEffort)
            {
                var value = caps.EffortDowngraded && effort is "xhigh" or "max" or "ultra" or "persistent" ? "high" : effort;
                body["output_config"] = new JsonObject { ["effort"] = value };
            }
            return;
        }
        var budget = ThinkingLevels.Normalize(effort) switch
        {
            "minimal" => 2048,
            "low" => 4096,
            "medium" => 10000,
            "high" => 24000,
            "xhigh" => 32000,
            "max" or "ultra" or "persistent" => 48000,
            _ => 32000
        };
        budget = Math.Max(1024, Math.Min(budget, maxTokens - 2048));
        body["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget };
    }

    private static JsonArray BuildMessages(IReadOnlyList<PureAgentMessage> messages, CapabilityState caps, ref bool replayedWebSearch)
    {
        var turns = new List<(string Role, JsonArray Content)>();
        void Append(string role, JsonArray content)
        {
            if (content.Count == 0) return;
            // 连续同角色合并：并行工具的多个 tool_result 必须在同一条 user 消息里。
            if (turns.Count > 0 && turns[^1].Role == role)
            {
                foreach (var block in content.ToArray())
                {
                    content.Remove(block);
                    turns[^1].Content.Add(block);
                }
                return;
            }
            turns.Add((role, content));
        }

        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case PureAgentRole.System:
                    continue;
                case PureAgentRole.Tool:
                    Append("user", new JsonArray(BuildToolResultBlock(message)));
                    break;
                case PureAgentRole.Assistant:
                    Append("assistant", AssistantContent(message, caps, ref replayedWebSearch));
                    break;
                default:
                    Append("user", UserContent(message));
                    break;
            }
        }

        // Messages API 要求从 user 开始。
        if (turns.Count > 0 && turns[0].Role != "user")
            turns.Insert(0, ("user", new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "(继续)" })));

        var result = new JsonArray();
        foreach (var (role, content) in turns)
            result.Add(new JsonObject { ["role"] = role, ["content"] = content });
        return result;
    }

    private static JsonObject BuildToolResultBlock(PureAgentMessage message)
    {
        var toolUseId = message.ToolCallId ?? "call_0";
        var text = string.IsNullOrEmpty(message.Content) ? "(无输出)" : message.Content;
        if (message.Images is not { Count: > 0 } images)
        {
            return new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = toolUseId,
                ["content"] = text,
            };
        }
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        var missing = 0;
        foreach (var image in images)
        {
            var data = SessionImageStore.Resolve(image);
            if (string.IsNullOrEmpty(data)) { missing++; continue; }
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject
                {
                    ["type"] = "base64",
                    ["media_type"] = image.MimeType,
                    ["data"] = data,
                },
            });
        }
        if (missing > 0)
            content.Add(new JsonObject { ["type"] = "text", ["text"] = $"[有 {missing} 张历史工具图片附件已不可读，未随本次请求发送]" });
        return new JsonObject
        {
            ["type"] = "tool_result",
            ["tool_use_id"] = toolUseId,
            ["content"] = content,
        };
    }

    private static JsonArray UserContent(PureAgentMessage message)
    {
        var content = new JsonArray();
        var missing = 0;
        foreach (var image in message.Images ?? Array.Empty<PureImageAttachment>())
        {
            var data = SessionImageStore.Resolve(image);
            if (string.IsNullOrEmpty(data)) { missing++; continue; }
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = image.MimeType, ["data"] = data },
            });
        }
        var text = message.Content ?? "";
        if (missing > 0) text += (text.Length > 0 ? "\n" : "") + $"[有 {missing} 张历史附件的本地文件已不可读，未随本次请求发送]";
        if (!string.IsNullOrWhiteSpace(text)) content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        return content;
    }

    /// <summary>
    /// 助手内容：保存的原始块与当前消息一致（正文、工具调用未被改写）时逐字节回放，
    /// 签名思考块才有效；不一致或已剥离思考时按正文与工具调用重建。
    /// </summary>
    private static JsonArray AssistantContent(PureAgentMessage message, CapabilityState caps, ref bool replayedWebSearch)
    {
        var saved = ReadState(message.ProviderState);
        if (saved is not null && MatchesMessage(saved, message))
        {
            var replay = new JsonArray();
            foreach (var block in saved)
            {
                if (block is null) continue;
                var type = block["type"]?.GetValue<string>();
                if (caps.StripReplayedThinking && type is "thinking" or "redacted_thinking") continue;
                if (caps.StripReplayedWebSearch && type is "server_tool_use" or "web_search_tool_result") continue;
                var clone = block.DeepClone();
                if (type is "server_tool_use" or "web_search_tool_result")
                {
                    replayedWebSearch = true;
                }
                else if (type == "text" && clone is JsonObject textObj && textObj.ContainsKey("citations"))
                {
                    if (caps.StripReplayedWebSearch) textObj.Remove("citations");
                    else replayedWebSearch = true;
                }
                replay.Add(clone);
            }
            return replay;
        }

        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(message.Content))
            content.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
        foreach (var call in message.ToolCalls ?? Array.Empty<PureToolCall>())
        {
            content.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = call.Id,
                ["name"] = call.Name,
                ["input"] = ParseInput(call.ArgumentsJson),
            });
        }
        return content;
    }

    private static JsonNode ParseInput(string arguments)
    {
        try
        {
            var node = JsonNode.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            return node is JsonObject ? node : new JsonObject { ["value"] = node };
        }
        catch (JsonException) { return new JsonObject(); }
    }

    internal static JsonArray? ReadState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return null;
        try
        {
            var root = JsonNode.Parse(state) as JsonObject;
            return root?["api"]?.GetValue<string>() == StateKind ? root["content"] as JsonArray : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    private static bool MatchesMessage(JsonArray saved, PureAgentMessage message)
    {
        var text = new StringBuilder();
        var ids = new List<string>();
        foreach (var block in saved)
        {
            switch (block?["type"]?.GetValue<string>())
            {
                case "text": text.Append(block["text"]?.GetValue<string>()); break;
                case "tool_use": ids.Add(block["id"]?.GetValue<string>() ?? ""); break;
            }
        }
        var expectedIds = (message.ToolCalls ?? Array.Empty<PureToolCall>()).Select(call => call.Id);
        return string.Equals(text.ToString().Trim(), (message.Content ?? "").Trim(), StringComparison.Ordinal) &&
               ids.SequenceEqual(expectedIds, StringComparer.Ordinal);
    }

    // ───────────────────────── 拒绝后的降级 ─────────────────────────

    private static readonly Regex MaxTokensLimit = new(@"(?:>\s*|maximum[^0-9]{0,40})(\d{3,7})", RegexOptions.IgnoreCase);

    protected override bool TryRecover(ModelClientException error) => TryRecover(error, (object?)null);

    protected override bool TryRecover(ModelClientException error, object? rawState)
    {
        var text = (error.ErrorBody ?? "") + " " + error.Message;
        bool Mentions(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

        lock (_stateGate)
        {
            var attempt = rawState as AttemptState ?? new AttemptState(_caps, false, false);
            var snapshot = attempt.Snapshot;

            if (Mentions("signature") && Mentions("thinking"))
            {
                if (snapshot.StripReplayedThinking) return false;
                // 对话前缀变了（系统提示/工具集重建），旧思考块失效：先让服务端丢弃失效块，网关不认 beta 再整段剥离。
                if (!snapshot.DropInvalidThinking && !snapshot.BindingBetaUnsupported)
                {
                    if (!_caps.DropInvalidThinking && !_caps.BindingBetaUnsupported && !_caps.StripReplayedThinking)
                        _caps = _caps with { DropInvalidThinking = true };
                    return true;
                }
                _caps = _caps with { DropInvalidThinking = false, StripReplayedThinking = true };
                return true;
            }
            if (snapshot.DropInvalidThinking && (Mentions("anthropic-beta") || Mentions("block_binding") || Mentions(BindingBeta)))
            {
                _caps = _caps with { DropInvalidThinking = false, BindingBetaUnsupported = true, StripReplayedThinking = true };
                return true;
            }
            if (Mentions("max_tokens"))
            {
                var match = MaxTokensLimit.Matches(text).Select(m => int.Parse(m.Groups[1].Value)).Where(v => v >= 1024).ToArray();
                var current = snapshot.MaxTokensCap ?? 64000;
                var next = match.Length > 0 ? match.Min() : current / 2;
                if (next >= current || next < 1024) return false;
                _caps = _caps with { MaxTokensCap = _caps.MaxTokensCap is { } existing ? Math.Min(existing, next) : next };
                return true;
            }
            if (attempt.ReplayedWebSearch && !snapshot.StripReplayedWebSearch &&
                (Mentions("server_tool_use") || Mentions("web_search_tool_result") || Mentions("web_search_result") ||
                 Mentions("encrypted_content") || Mentions("encrypted_index") || Mentions("citations")))
            {
                _caps = _caps with { StripReplayedWebSearch = true };
                return true;
            }
            if (attempt.WebSearchSent && !snapshot.NoWebSearch &&
                (Mentions("web_search") || Mentions("20250305") ||
                 (Mentions("tools") && (Mentions("unsupported") || Mentions("invalid") || Mentions("unknown") || Mentions("not allowed")))))
            {
                _caps = _caps with { NoWebSearch = true };
                return true;
            }
            if (Mentions("cache_control") && !snapshot.NoCacheControl) { _caps = _caps with { NoCacheControl = true }; return true; }
            if (Mentions("eager_input_streaming") && !snapshot.NoEagerStreaming) { _caps = _caps with { NoEagerStreaming = true }; return true; }
            if (Mentions("display") && !snapshot.NoDisplay) { _caps = _caps with { NoDisplay = true }; return true; }
            if ((Mentions("effort") || Mentions("output_config")) && !snapshot.NoEffort)
            {
                if (!snapshot.EffortDowngraded &&
                    (Mentions("xhigh") || Mentions("max") || Mentions("ultra") || Mentions("persistent")))
                {
                    if (!_caps.EffortDowngraded && !_caps.NoEffort) _caps = _caps with { EffortDowngraded = true };
                    return true;
                }
                _caps = _caps with { NoEffort = true };
                return true;
            }
            if (Mentions("budget_tokens") && snapshot.ThinkingOverride != ThinkingMode.Adaptive)
            {
                if (_caps.ThinkingOverride == snapshot.ThinkingOverride) _caps = _caps with { ThinkingOverride = ThinkingMode.Adaptive };
                return true;
            }
            if (Mentions("adaptive") && snapshot.ThinkingOverride != ThinkingMode.Budget)
            {
                if (_caps.ThinkingOverride == snapshot.ThinkingOverride) _caps = _caps with { ThinkingOverride = ThinkingMode.Budget };
                return true;
            }
            if (Mentions("thinking") && snapshot.ThinkingOverride != ThinkingMode.Off)
            {
                _caps = _caps with { ThinkingOverride = ThinkingMode.Off };
                return true;
            }
            return false;
        }
    }

    // ───────────────────────── 响应 ─────────────────────────

    protected override PureModelResponse ParseResponse(JsonElement root, int statusCode, string rawBody)
    {
        if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new ModelClientException(ModelClientErrorKind.Unknown, "Anthropic 响应缺少 content 数组。",
                statusCode, errorBody: Bound(rawBody));
        var parser = new AnthropicStreamParser();
        parser.ApplyFinished(root);
        return parser.Completion.ToResponse() with { ProviderState = parser.ProviderState };
    }

    protected override IModelStreamParser CreateStreamParser() => new AnthropicStreamParser();

    internal static string MapStopReason(string? reason) => reason switch
    {
        "tool_use" => "tool_calls",
        "max_tokens" => "length",
        "refusal" => "refusal",
        null => "stop",
        _ => "stop",
    };

    internal static ModelClientException StreamError(JsonElement error)
    {
        var type = Str(error, "type");
        int? status = type switch
        {
            "overloaded_error" => 529,
            "rate_limit_error" => 429,
            "api_error" => 500,
            "authentication_error" => 401,
            "permission_error" => 403,
            "invalid_request_error" => 400,
            "request_too_large" => 413,
            _ => null,
        };
        return ModelClientErrorMapper.FromStreamError(error, status);
    }

    private sealed class AnthropicStreamParser : IModelStreamParser
    {
        private sealed class Block
        {
            public required string Type;
            public required JsonObject Node;
            public readonly StringBuilder Text = new();
            public readonly StringBuilder Thinking = new();
            public readonly StringBuilder Signature = new();
            public readonly StringBuilder Json = new();
            public List<JsonNode>? Citations;
            public string? ServerToolId;
            public string? ServerToolName;
            public int ToolIndex = -1;
        }

        private readonly SortedDictionary<int, Block> _blocks = new();
        private readonly Dictionary<string, string> _serverQueries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string? Title, string? Snippet)> _citationsByUrl = new(StringComparer.OrdinalIgnoreCase);
        private readonly StreamedChoice _choice;
        private int _nextTool;
        private long? _input, _cacheRead, _cacheWrite, _output;
        private string? _stopReason;

        public AnthropicStreamParser() => _choice = Completion.Choice(0);

        public StreamedCompletion Completion { get; } = new();

        public string? ProviderState
        {
            get
            {
                // 含思考块或服务端搜索块（带 encrypted_content / 引用）时需要逐字节回放。
                var content = new JsonArray(_blocks.Values.Select(block => (JsonNode?)Finish(block)).ToArray());
                if (!content.Any(node => node?["type"]?.GetValue<string>() is
                        "thinking" or "redacted_thinking" or "server_tool_use" or "web_search_tool_result"))
                    return null;
                return new JsonObject { ["api"] = StateKind, ["content"] = content }.ToJsonString();
            }
        }

        public bool Apply(ServerSentEvent sse, ModelStreamCallbacks? callbacks)
        {
            using var document = JsonDocument.Parse(sse.Data);
            var root = document.RootElement;
            switch (Str(root, "type") ?? sse.EventName)
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var message))
                    {
                        Completion.Model = Str(message, "model");
                        if (message.TryGetProperty("usage", out var startUsage)) ReadUsage(startUsage);
                    }
                    break;
                case "content_block_start":
                    Start((int)(Long(root, "index") ?? _blocks.Count), root.GetProperty("content_block"), callbacks);
                    break;
                case "content_block_delta":
                    Delta((int)(Long(root, "index") ?? 0), root.GetProperty("delta"), callbacks);
                    break;
                case "content_block_stop":
                    Stop((int)(Long(root, "index") ?? 0), callbacks);
                    break;
                case "message_delta":
                    if (root.TryGetProperty("delta", out var delta) && Str(delta, "stop_reason") is { } reason) _stopReason = reason;
                    if (root.TryGetProperty("usage", out var usage)) ReadUsage(usage);
                    break;
                case "message_stop":
                    Complete(callbacks);
                    return true;
                case "error":
                    throw StreamError(root.TryGetProperty("error", out var error) ? error : root);
            }
            return false;
        }

        /// <summary>一次性响应：把完整 content 当作已结束的流折叠进来。</summary>
        public void ApplyFinished(JsonElement message)
        {
            Completion.Model = Str(message, "model");
            if (message.TryGetProperty("usage", out var usage)) ReadUsage(usage);
            var index = 0;
            foreach (var block in message.GetProperty("content").EnumerateArray())
            {
                var type = Str(block, "type") ?? "";
                var node = (JsonObject)JsonNode.Parse(block.GetRawText())!;
                var entry = new Block { Type = type, Node = node };
                switch (type)
                {
                    case "text":
                        _choice.AppendText(Str(block, "text") ?? "");
                        if (block.TryGetProperty("citations", out var citations) && citations.ValueKind == JsonValueKind.Array)
                            foreach (var citation in citations.EnumerateArray()) RecordCitation(citation);
                        break;
                    case "thinking":
                        _choice.AppendThinking(Str(block, "thinking") ?? "");
                        break;
                    case "tool_use":
                        entry.ToolIndex = _nextTool++;
                        var input = block.TryGetProperty("input", out var inputElement) ? inputElement.GetRawText() : "{}";
                        _choice.AppendToolCallChunk(entry.ToolIndex, Str(block, "id"), Str(block, "name"), input);
                        break;
                    case "server_tool_use":
                        entry.ServerToolId = Str(block, "id");
                        entry.ServerToolName = Str(block, "name");
                        if (IsWebSearchName(entry.ServerToolName) && entry.ServerToolId is { Length: > 0 } serverId)
                        {
                            var query = block.TryGetProperty("input", out var serverInput) ? ExtractQuery(serverInput) : "";
                            _serverQueries[serverId] = query;
                            _choice.RecordWebSearch(new PureWebSearchEvent(serverId, query, Completed: false));
                        }
                        break;
                    case "web_search_tool_result":
                        HandleWebSearchResult(block, callbacks: null);
                        break;
                }
                _blocks[index++] = entry;
            }
            _stopReason = Str(message, "stop_reason");
            Complete(null);
        }

        private void Start(int index, JsonElement block, ModelStreamCallbacks? callbacks)
        {
            var type = Str(block, "type") ?? "";
            var entry = new Block { Type = type, Node = (JsonObject)JsonNode.Parse(block.GetRawText())! };
            _blocks[index] = entry;
            switch (type)
            {
                case "text" when Str(block, "text") is { Length: > 0 } text:
                    entry.Text.Append(text);
                    _choice.AppendText(text);
                    callbacks?.OnTextDelta?.Invoke(text);
                    break;
                case "thinking" when Str(block, "thinking") is { Length: > 0 } thinking:
                    entry.Thinking.Append(thinking);
                    _choice.AppendThinking(thinking);
                    callbacks?.OnThinkingDelta?.Invoke(thinking);
                    break;
                case "tool_use":
                    entry.ToolIndex = _nextTool++;
                    var id = Str(block, "id");
                    var name = Str(block, "name");
                    _choice.AppendToolCallChunk(entry.ToolIndex, id, name, "");
                    callbacks?.OnToolCallChunk?.Invoke(id ?? "", name ?? "", "");
                    callbacks?.OnToolCallChunkIndexed?.Invoke(entry.ToolIndex, id, name, "");
                    break;
                case "server_tool_use":
                    entry.ServerToolId = Str(block, "id");
                    entry.ServerToolName = Str(block, "name");
                    if (IsWebSearchName(entry.ServerToolName) && entry.ServerToolId is { Length: > 0 } serverId &&
                        block.TryGetProperty("input", out var initialInput))
                    {
                        var initialQuery = ExtractQuery(initialInput);
                        if (initialQuery.Length > 0) _serverQueries[serverId] = initialQuery;
                    }
                    break;
                case "web_search_tool_result":
                    HandleWebSearchResult(block, callbacks);
                    break;
            }
        }

        private void Delta(int index, JsonElement delta, ModelStreamCallbacks? callbacks)
        {
            if (!_blocks.TryGetValue(index, out var entry)) return;
            switch (Str(delta, "type"))
            {
                case "text_delta" when Str(delta, "text") is { Length: > 0 } text:
                    entry.Text.Append(text);
                    _choice.AppendText(text);
                    callbacks?.OnTextDelta?.Invoke(text);
                    break;
                case "thinking_delta" when Str(delta, "thinking") is { Length: > 0 } thinking:
                    entry.Thinking.Append(thinking);
                    _choice.AppendThinking(thinking);
                    callbacks?.OnThinkingDelta?.Invoke(thinking);
                    break;
                case "signature_delta":
                    entry.Signature.Append(Str(delta, "signature"));
                    break;
                case "input_json_delta" when Str(delta, "partial_json") is { Length: > 0 } fragment:
                    entry.Json.Append(fragment);
                    if (entry.ToolIndex < 0) break;
                    _choice.AppendToolCallChunk(entry.ToolIndex, null, null, fragment);
                    callbacks?.OnToolCallChunk?.Invoke("", "", fragment);
                    callbacks?.OnToolCallChunkIndexed?.Invoke(entry.ToolIndex, null, null, fragment);
                    break;
                case "citations_delta" when delta.TryGetProperty("citation", out var citation) && citation.ValueKind == JsonValueKind.Object:
                    entry.Citations ??= new List<JsonNode>();
                    entry.Citations.Add(JsonNode.Parse(citation.GetRawText())!);
                    RecordCitation(citation);
                    break;
            }
        }

        private void Stop(int index, ModelStreamCallbacks? callbacks)
        {
            if (!_blocks.TryGetValue(index, out var entry)) return;
            if (entry.Type != "server_tool_use" || !IsWebSearchName(entry.ServerToolName)) return;
            var id = entry.ServerToolId ?? $"srvtoolu_{index}";
            var query = "";
            if (entry.Json.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(entry.Json.ToString());
                    query = ExtractQuery(doc.RootElement);
                }
                catch (JsonException) { }
            }
            if (query.Length == 0 && _serverQueries.TryGetValue(id, out var known)) query = known;
            _serverQueries[id] = query;
            var started = new PureWebSearchEvent(id, query, Completed: false);
            _choice.RecordWebSearch(started);
            callbacks?.OnWebSearch?.Invoke(started);
        }

        private void HandleWebSearchResult(JsonElement block, ModelStreamCallbacks? callbacks)
        {
            var id = Str(block, "tool_use_id") ?? $"srvtoolu_result_{_blocks.Count}";
            _serverQueries.TryGetValue(id, out var query);
            query ??= "";
            string? error = null;
            List<PureWebSearchSource>? sources = null;
            if (block.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == JsonValueKind.Array)
                {
                    sources = new List<PureWebSearchSource>();
                    foreach (var item in content.EnumerateArray())
                    {
                        if (Str(item, "type") == "web_search_tool_result_error")
                        {
                            error = Str(item, "error_code") ?? "web_search_error";
                            continue;
                        }
                        var url = Str(item, "url");
                        if (string.IsNullOrWhiteSpace(url)) continue;
                        var title = Str(item, "title");
                        var snippet = Str(item, "snippet") ?? Str(item, "content");
                        sources.Add(new PureWebSearchSource(url, title, snippet));
                    }
                }
                else if (content.ValueKind == JsonValueKind.Object && Str(content, "type") == "web_search_tool_result_error")
                {
                    error = Str(content, "error_code") ?? "web_search_error";
                }
            }
            var completed = new PureWebSearchEvent(id, query, Completed: true,
                Sources: sources is { Count: > 0 } ? sources : null, Error: error);
            _choice.RecordWebSearch(completed);
            callbacks?.OnWebSearch?.Invoke(completed);
        }

        private void RecordCitation(JsonElement citation)
        {
            var url = Str(citation, "url");
            if (string.IsNullOrWhiteSpace(url)) return;
            var title = Str(citation, "title");
            var snippet = Str(citation, "cited_text");
            if (!_citationsByUrl.TryGetValue(url, out var existing))
            {
                _citationsByUrl[url] = (title, snippet);
            }
            else
            {
                _citationsByUrl[url] = (
                    string.IsNullOrWhiteSpace(existing.Title) ? title : existing.Title,
                    string.IsNullOrWhiteSpace(existing.Snippet) ? snippet : existing.Snippet);
            }
        }

        private static bool IsWebSearchName(string? name) =>
            string.Equals(name, "web_search", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "deepseek_web_search", StringComparison.OrdinalIgnoreCase);

        private static string ExtractQuery(JsonElement input)
        {
            if (input.ValueKind != JsonValueKind.Object) return "";
            var single = Str(input, "query") ?? Str(input, "q");
            if (!string.IsNullOrEmpty(single)) return single;
            if (input.TryGetProperty("queries", out var queries) && queries.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in queries.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } q)
                        return q;
                }
            }
            return "";
        }

        private static JsonObject Finish(Block block)
        {
            var node = (JsonObject)block.Node.DeepClone();
            switch (block.Type)
            {
                case "text":
                    if (block.Text.Length > 0) node["text"] = block.Text.ToString();
                    if (block.Citations is { Count: > 0 })
                        node["citations"] = new JsonArray(block.Citations.Select(c => (JsonNode?)c.DeepClone()).ToArray());
                    break;
                case "thinking":
                    if (block.Thinking.Length > 0) node["thinking"] = block.Thinking.ToString();
                    if (block.Signature.Length > 0) node["signature"] = block.Signature.ToString();
                    break;
                case "tool_use":
                case "server_tool_use":
                    if (block.Json.Length > 0)
                    {
                        try { node["input"] = JsonNode.Parse(block.Json.ToString()); }
                        catch (JsonException) { node["input"] = new JsonObject(); }
                    }
                    break;
            }
            return node;
        }

        private void Complete(ModelStreamCallbacks? callbacks)
        {
            if (_citationsByUrl.Count > 0 && _choice.WebSearches.Count > 0)
            {
                foreach (var search in _choice.WebSearches.ToArray())
                {
                    if (search.Sources is not { Count: > 0 }) continue;
                    var enriched = new List<PureWebSearchSource>(search.Sources.Count);
                    var changed = false;
                    foreach (var src in search.Sources)
                    {
                        if (_citationsByUrl.TryGetValue(src.Url, out var cite))
                        {
                            var nextTitle = string.IsNullOrWhiteSpace(src.Title) ||
                                            string.Equals(src.Title, src.Url, StringComparison.OrdinalIgnoreCase)
                                ? (cite.Title ?? src.Title)
                                : src.Title;
                            var nextSnippet = string.IsNullOrWhiteSpace(src.Snippet) ? cite.Snippet : src.Snippet;
                            if (nextTitle != src.Title || nextSnippet != src.Snippet) changed = true;
                            enriched.Add(src with { Title = nextTitle, Snippet = nextSnippet });
                        }
                        else
                        {
                            enriched.Add(src);
                        }
                    }
                    if (changed)
                    {
                        var updated = search with { Sources = enriched };
                        _choice.RecordWebSearch(updated);
                        callbacks?.OnWebSearch?.Invoke(updated);
                    }
                }
            }
            var finish = MapStopReason(_stopReason);
            if (_stopReason == "refusal" && _choice.TextDeltaCount == 0)
            {
                const string notice = "（模型拒绝了这次请求。）";
                _choice.AppendText(notice);
                callbacks?.OnTextDelta?.Invoke(notice);
            }
            if (finish == "length")
            {
                foreach (var call in _choice.ToolCalls)
                {
                    try { using var _ = JsonDocument.Parse(call.ArgumentsJson); }
                    catch (JsonException)
                    {
                        throw new ModelClientException(ModelClientErrorKind.StreamError,
                            "模型输出达到 max_tokens 上限，工具参数被截断，本次工具调用未执行。", errorCode: "max_tokens");
                    }
                }
            }
            _choice.SetFinishReason(finish);
            if (_input is not null || _output is not null)
            {
                var input = _input + (_cacheRead ?? 0) + (_cacheWrite ?? 0);
                Completion.Usage = new PureUsage(input, _output, input + _output, _cacheRead, _cacheWrite);
            }
        }

        private void ReadUsage(JsonElement usage)
        {
            _input = Long(usage, "input_tokens") ?? _input;
            _cacheRead = Long(usage, "cache_read_input_tokens") ?? _cacheRead;
            _cacheWrite = Long(usage, "cache_creation_input_tokens") ?? _cacheWrite;
            _output = Long(usage, "output_tokens") ?? _output;
        }
    }
}
