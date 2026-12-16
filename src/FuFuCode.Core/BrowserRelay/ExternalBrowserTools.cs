using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// 挂载到 FUMO 核心的设备外部浏览器（Chrome/Edge）控制能力集。
/// 直接消费 <see cref="ExternalBrowserBridge"/> / <see cref="BrowserRelayServer"/>，
/// 支持每会话 <c>agentId</c> 透传、多浏览器定向 <c>browserId</c>、只读判定、容量池串行与截图多模态回传。
/// </summary>
public sealed class ExternalBrowserTools : ICapabilityProvider
{
    public const string StateTool = "external_browser_state";
    public const string ActionTool = "external_browser_action";
    public const string CdpTool = "external_browser_cdp";
    public const string ToolOrigin = "browser-relay";

    private static readonly CapacityClaim BrowserPool = new("external-browser", 1);

    private static readonly Dictionary<string, string> ActionAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["snapshot"] = ExternalBrowserActions.State,
        ["open_url"] = ExternalBrowserActions.Navigate,
        ["goto"] = ExternalBrowserActions.Navigate,
        ["press_key"] = ExternalBrowserActions.Key,
        ["input"] = ExternalBrowserActions.Type,
        ["wheel"] = ExternalBrowserActions.Scroll,
        ["file_upload"] = ExternalBrowserActions.Upload,
        ["select_option"] = ExternalBrowserActions.Select,
        ["eval"] = ExternalBrowserActions.Evaluate,
    };

    private static readonly (string Snake, string Camel)[] ArgAliases =
    [
        ("tab_id", "tabId"),
        ("tab_ids", "tabIds"),
        ("session_id", "sessionId"),
        ("browser_id", "browserId"),
        ("timeout_ms", "timeoutMs"),
        ("full_page", "fullPage"),
        ("max_text", "maxText"),
        ("max_html", "maxHtml"),
        ("max_depth", "maxDepth"),
        ("wait_until", "waitUntil"),
        ("load_state", "loadState"),
        ("bypass_cache", "bypassCache"),
        ("errors_only", "errorsOnly"),
        ("prompt_text", "promptText"),
        ("all_tabs", "allTabs"),
        ("clear_foreign_frames", "clearForeignFrames"),
        ("return_base64", "returnBase64"),
        ("file_payloads", "filePayloads"),
        ("from_selector", "fromSelector"),
        ("to_selector", "toSelector"),
        ("from_ref", "fromRef"),
        ("to_ref", "toRef"),
        ("from_x", "fromX"),
        ("from_y", "fromY"),
        ("to_x", "toX"),
        ("to_y", "toY"),
        ("click_count", "clickCount"),
        ("delta_x", "deltaX"),
        ("delta_y", "deltaY"),
        ("user_agent", "userAgent"),
        ("color_scheme", "colorScheme"),
    ];

    private const string StateSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"tabId\":{\"type\":\"integer\",\"description\":\"可选目标标签页 ID（兼容 tab_id），省略读取当前活动页\"}," +
        "\"aria\":{\"type\":\"boolean\",\"description\":\"是否附带 ARIA 语义树快照，默认 false\"}," +
        "\"browserId\":{\"type\":\"string\",\"description\":\"多浏览器时指定浏览器 ID（兼容 browser_id）\"}}}";

    private const string ActionSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"action\":{\"type\":\"string\",\"enum\":[\"state\",\"aria_snapshot\",\"navigate\",\"back\",\"forward\",\"reload\",\"click\",\"dblclick\",\"rightclick\",\"drag\",\"hover\",\"type\",\"fill\",\"clear\",\"scroll\",\"key\",\"select\",\"wait\",\"upload\",\"dialog\",\"get_dom\",\"screenshot\",\"pdf\",\"console\",\"network\",\"downloads\",\"download\",\"cookies\",\"storage\",\"emulate\",\"evaluate\",\"cdp\",\"cdp_targets\",\"cdp_detach\",\"tabs\",\"activate_tab\",\"open_tab\",\"close_tab\",\"group_tabs\",\"ungroup_tabs\"]," +
        "\"description\":\"动作类型\"}," +
        "\"arguments\":{\"type\":[\"object\",\"string\"],\"description\":\"动作参数对象（也可直接平铺到顶层），含 url/selector/ref/x/y/text/key/value/timeoutMs/fullPage/tabId/script/returnBase64 等\"}," +
        "\"browserId\":{\"type\":\"string\",\"description\":\"多浏览器时指定目标浏览器 ID（兼容 browser_id）\"}}," +
        "\"required\":[\"action\"]}";

    private const string CdpSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"method\":{\"type\":\"string\",\"description\":\"CDP 方法名，如 Page.navigate / DOM.getDocument / Accessibility.getFullAXTree\"}," +
        "\"params\":{\"type\":[\"object\",\"string\"],\"description\":\"参数对象或 JSON 字符串\"}," +
        "\"tabId\":{\"type\":\"integer\",\"description\":\"可选标签页 ID（兼容 tab_id）\"}," +
        "\"sessionId\":{\"type\":\"string\",\"description\":\"可选子帧 sessionId（兼容 session_id）\"}," +
        "\"browserId\":{\"type\":\"string\",\"description\":\"多浏览器时指定目标浏览器 ID（兼容 browser_id）\"}," +
        "\"clearForeignFrames\":{\"type\":\"boolean\",\"description\":\"仅在明确授权时移除冲突第三方 iframe\"}}," +
        "\"required\":[\"method\"]}";

    private readonly ExternalBrowserBridge _bridge;
    private readonly string? _agentId;

    public ExternalBrowserTools(ExternalBrowserBridge bridge, string? agentId = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _agentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();

        var stateDef = new PureToolDefinition(
            StateTool,
            "读取已连接设备浏览器（Chrome/Edge）当前标签页、URL、标题与可交互元素状态（支持 tabId/aria/browserId）。",
            StateSchema);
        var actionDef = new PureToolDefinition(
            ActionTool,
            "控制已连接设备浏览器（导航、点击/输入/按键/拖拽/上传/弹窗、ARIA 树/DOM/截图/PDF、控制台/网络/Cookie/存储/仿真、JS 执行与多标签页管理）。",
            ActionSchema);
        var cdpDef = new PureToolDefinition(
            CdpTool,
            "在设备浏览器标签页或子帧直接调用底层 CDP（Chrome DevTools Protocol）方法。",
            CdpSchema);

        Definitions = [stateDef, actionDef, cdpDef];
        Capabilities =
        [
            new(new CapabilityDescriptor(stateDef, ToolEffect.Network, TrustTier.External)
            {
                Source = ToolSource.Extension,
                Origin = ToolOrigin,
                IsReadOnlyCall = static _ => true,
                Pools = [BrowserPool],
                MaxResultChars = 64 * 1024,
            }, ExecuteAsync),
            new(new CapabilityDescriptor(actionDef, ToolEffect.Network | ToolEffect.Device, TrustTier.External)
            {
                Source = ToolSource.Extension,
                Origin = ToolOrigin,
                IsReadOnlyCall = IsReadOnlyActionCall,
                Pools = [BrowserPool],
                MaxResultChars = 64 * 1024,
            }, ExecuteAsync),
            new(new CapabilityDescriptor(cdpDef, ToolEffect.Network | ToolEffect.Device, TrustTier.External)
            {
                Source = ToolSource.Extension,
                Origin = ToolOrigin,
                Pools = [BrowserPool],
                MaxResultChars = 64 * 1024,
            }, ExecuteAsync),
        ];
    }

    public IReadOnlyList<PureToolDefinition> Definitions { get; }
    public IEnumerable<Capability> Capabilities { get; }

    public async Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return call.Name switch
            {
                StateTool => await ExecuteStateAsync(call, cancellationToken).ConfigureAwait(false),
                ActionTool => await ExecuteActionAsync(call, cancellationToken).ConfigureAwait(false),
                CdpTool => await ExecuteCdpAsync(call, cancellationToken).ConfigureAwait(false),
                _ => new PureToolResult(call.Id, false, $"未知的外部浏览器工具：'{call.Name}'。"),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"工具参数不是合法 JSON：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"外部浏览器控制执行失败：{ex.Message}");
        }
    }

    private async Task<PureToolResult> ExecuteStateAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "参数错误：'external_browser_state' 参数必须是 JSON 对象。");
        var obj = NormalizeObject(doc.RootElement);
        var browserId = ExtractBrowserId(obj);
        var payload = await DispatchAsync(ExternalBrowserActions.State, obj.Count == 0 ? "{}" : obj.ToJsonString(), browserId, cancellationToken)
            .ConfigureAwait(false);
        return BuildResult(call.Id, ExternalBrowserActions.State, payload, returnBase64: false);
    }

    private async Task<PureToolResult> ExecuteActionAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("action", out var actionElement) ||
            actionElement.ValueKind != JsonValueKind.String ||
            actionElement.GetString()?.Trim() is not { Length: > 0 } rawAction)
            return new PureToolResult(call.Id, false, "参数错误：'external_browser_action' 需要 action。");

        var action = NormalizeAction(rawAction);
        if (!TryResolveActionArguments(root, out var argsObj, out var browserId, out var argsError))
            return new PureToolResult(call.Id, false, argsError!);

        var returnBase64 = argsObj.TryGetPropertyValue("returnBase64", out var rb) && rb?.GetValueKind() == JsonValueKind.True;
        var argsJson = argsObj.Count == 0 ? "{}" : argsObj.ToJsonString();
        var payload = await DispatchAsync(action, argsJson, browserId, cancellationToken).ConfigureAwait(false);
        return BuildResult(call.Id, action, payload, returnBase64);
    }

    private async Task<PureToolResult> ExecuteCdpAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String ||
            methodElement.GetString()?.Trim() is not { Length: > 0 } method)
            return new PureToolResult(call.Id, false, "参数错误：'external_browser_cdp' 需要 method。");

        if (!TryNormalizeCdpPayload(root, method, out var cdpJson, out var browserId, out var cdpError))
            return new PureToolResult(call.Id, false, cdpError!);

        var payload = await DispatchAsync(ExternalBrowserActions.Cdp, cdpJson, browserId, cancellationToken).ConfigureAwait(false);
        return BuildResult(call.Id, ExternalBrowserActions.Cdp, payload, returnBase64: true);
    }

    private Task<string> DispatchAsync(string action, string argsJson, string? browserId, CancellationToken cancellationToken) =>
        _bridge is BrowserRelayServer relay
            ? relay.ExecuteAsync(action, argsJson, browserId, _agentId, cancellationToken)
            : _bridge.ExecuteAsync(action, argsJson, cancellationToken);

    private static PureToolResult BuildResult(string callId, string action, string payload, bool returnBase64)
    {
        var failed = IsErrorPayload(payload);
        if (!failed && !returnBase64 &&
            string.Equals(action, ExternalBrowserActions.Screenshot, StringComparison.OrdinalIgnoreCase) &&
            TryExtractScreenshotImage(payload, out var sanitizedJson, out var image))
        {
            return new PureToolResult(callId, true, sanitizedJson) { Images = [image] };
        }
        return new PureToolResult(callId, !failed, payload);
    }

    private static bool TryExtractScreenshotImage(string payload, out string sanitizedJson, out PureImageAttachment image)
    {
        sanitizedJson = payload;
        image = null!;
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject obj) return false;
            if (!obj.TryGetPropertyValue("image", out var imageNode) ||
                imageNode?.GetValueKind() != JsonValueKind.String)
                return false;
            var raw = imageNode.GetValue<string>();
            if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                return false;
            var comma = raw.IndexOf(',');
            if (comma <= 0 || comma + 1 >= raw.Length) return false;
            var header = raw[5..comma];
            var semi = header.IndexOf(';');
            var mimeType = semi > 0 ? header[..semi] : header;
            if (!header.Contains("base64", StringComparison.OrdinalIgnoreCase)) return false;
            var base64 = raw[(comma + 1)..];
            if (base64.Length < 16) return false;

            var approxBytes = (base64.Length * 3) / 4;
            obj["image"] = $"[已附加截图 {mimeType}，约 {approxBytes} 字节]";
            sanitizedJson = obj.ToJsonString();
            image = new PureImageAttachment(base64, mimeType);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsErrorPayload(string payload)
    {
        if (BrowserUseBridge.IsErrorResult(payload)) return true;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("ok", out var okEl) &&
                   okEl.ValueKind == JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsReadOnlyActionCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("action", out var actionEl) ||
                actionEl.ValueKind != JsonValueKind.String ||
                actionEl.GetString()?.Trim() is not { Length: > 0 } raw)
                return false;
            var action = NormalizeAction(raw);
            return action switch
            {
                ExternalBrowserActions.State or
                ExternalBrowserActions.AriaSnapshot or
                ExternalBrowserActions.GetDom or
                ExternalBrowserActions.Screenshot or
                ExternalBrowserActions.Tabs or
                ExternalBrowserActions.CdpTargets => true,
                ExternalBrowserActions.Console or ExternalBrowserActions.Network => !HasTrueArg(root, "clear"),
                ExternalBrowserActions.Downloads => ReadSubOp(root) is null or "list",
                ExternalBrowserActions.Dialog => HasTrueArg(root, "status"),
                _ => false,
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasTrueArg(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var top) && top.ValueKind == JsonValueKind.True) return true;
        if (root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.True)
            return true;
        return false;
    }

    private static string? ReadSubOp(JsonElement root)
    {
        if (root.TryGetProperty("op", out var top) && top.ValueKind == JsonValueKind.String)
            return top.GetString()?.Trim().ToLowerInvariant();
        if (root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("op", out var nested) && nested.ValueKind == JsonValueKind.String)
            return nested.GetString()?.Trim().ToLowerInvariant();
        return null;
    }

    private static string NormalizeAction(string raw)
    {
        var lower = raw.Trim().ToLowerInvariant();
        return ActionAliases.TryGetValue(lower, out var mapped) ? mapped : lower;
    }

    private static bool TryResolveActionArguments(JsonElement root, out JsonObject argsObj, out string? browserId, out string? error)
    {
        error = null;
        browserId = ReadOptionalString(root, "browserId") ?? ReadOptionalString(root, "browser_id");
        argsObj = [];

        if (root.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind != JsonValueKind.Null)
        {
            if (argsElement.ValueKind == JsonValueKind.Object)
            {
                argsObj = NormalizeObject(argsElement);
            }
            else if (argsElement.ValueKind == JsonValueKind.String)
            {
                var raw = argsElement.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(raw);
                        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            error = "参数错误：arguments 必须是 JSON 对象。";
                            return false;
                        }
                        argsObj = NormalizeObject(parsed.RootElement);
                    }
                    catch (JsonException)
                    {
                        error = "参数错误：arguments 不是合法 JSON 对象。";
                        return false;
                    }
                }
            }
            else
            {
                error = "参数错误：arguments 必须是 JSON 对象。";
                return false;
            }
        }

        // 模型常直接把 url/selector/text 等参数平铺写在顶层而省略 arguments；将其合并到 arguments 对象中。
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "action", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "arguments", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "browserId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "browser_id", StringComparison.OrdinalIgnoreCase))
                continue;
            var key = CanonicalArgName(prop.Name);
            if (!argsObj.ContainsKey(key))
                argsObj[key] = JsonNode.Parse(prop.Value.GetRawText());
        }

        browserId ??= ExtractBrowserId(argsObj);
        return true;
    }

    private static bool TryNormalizeCdpPayload(JsonElement root, string method, out string cdpJson, out string? browserId, out string? error)
    {
        error = null;
        var obj = NormalizeObject(root);
        browserId = ExtractBrowserId(obj);
        obj["method"] = method;
        if (!TryReadObjectJson(root, "params", out var paramsJson, out error))
        {
            cdpJson = "{}";
            return false;
        }
        if (root.TryGetProperty("params", out _))
            obj["params"] = JsonNode.Parse(paramsJson);
        cdpJson = obj.ToJsonString();
        return true;
    }

    private static JsonObject NormalizeObject(JsonElement element)
    {
        var obj = new JsonObject();
        foreach (var prop in element.EnumerateObject())
        {
            var key = CanonicalArgName(prop.Name);
            if (!obj.ContainsKey(key) || string.Equals(prop.Name, key, StringComparison.Ordinal))
                obj[key] = JsonNode.Parse(prop.Value.GetRawText());
        }
        return obj;
    }

    private static string CanonicalArgName(string name)
    {
        foreach (var (snake, camel) in ArgAliases)
        {
            if (string.Equals(name, snake, StringComparison.OrdinalIgnoreCase))
                return camel;
        }
        return name;
    }

    private static string? ExtractBrowserId(JsonObject obj)
    {
        string? value = null;
        if (obj.TryGetPropertyValue("browserId", out var node) && node?.GetValueKind() == JsonValueKind.String)
            value = node.GetValue<string>()?.Trim();
        obj.Remove("browserId");
        obj.Remove("browser_id");
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ReadOptionalString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var elem) &&
        elem.ValueKind == JsonValueKind.String &&
        elem.GetString()?.Trim() is { Length: > 0 } s
            ? s
            : null;

    private static bool TryReadObjectJson(JsonElement root, string name, out string objectJson, out string? error)
    {
        objectJson = "{}";
        error = null;
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return true;
        if (elem.ValueKind == JsonValueKind.Object)
        {
            objectJson = elem.GetRawText();
            return true;
        }
        if (elem.ValueKind == JsonValueKind.String)
        {
            var raw = elem.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return true;
            try
            {
                using var parsed = JsonDocument.Parse(raw);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = $"参数错误：'{name}' 必须是 JSON 对象。";
                    return false;
                }
                objectJson = raw;
                return true;
            }
            catch (JsonException)
            {
                error = $"参数错误：'{name}' 不是合法 JSON 对象。";
                return false;
            }
        }
        error = $"参数错误：'{name}' 必须是 JSON 对象。";
        return false;
    }

    /// <summary>生成追加到系统提示词的外部浏览器实时状态摘要；未开启或未连接时保持极简。</summary>
    public static string? BuildPromptSection(BrowserRelayServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!server.Running) return null;
        if (server.IsExternalBrowserEnabled is { } enabled && !enabled())
            return null;
        var browsers = server.ConnectedBrowsers;
        if (browsers.Count == 0)
            return null;
        var summary = string.Join("；", browsers.Select(b =>
            $"{b.BrowserId} ({b.BrowserName ?? "Browser"}, {b.TabCount} 页{(string.IsNullOrWhiteSpace(b.ActiveUrl) ? "" : ", " + b.ActiveUrl)})"));
        return $"[外部浏览器控制] 已连接 {browsers.Count} 个设备浏览器：{summary}。可直接通过 external_browser_state / external_browser_action / external_browser_cdp 读取页面、操作元素、截图与调用 CDP。";
    }
}
