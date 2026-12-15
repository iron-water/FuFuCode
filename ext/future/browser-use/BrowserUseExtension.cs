using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.BrowserUse;

/// <summary>
/// 浏览器控制插件（agent.browser-use）的工具集：CDP 调用与 Browser Use 动作契约。
/// 作为独立物理插件包编译，不静态依赖或内置进核心默认二进制。
/// </summary>
public sealed class BrowserUseTools : ICapabilityProvider
{
    public const string CdpTool = "browser_cdp";
    public const string EvaluateTool = "browser_evaluate";
    public const string NavigateTool = "browser_navigate";
    public const string ClickTool = "browser_click";
    public const string TypeTool = "browser_type";
    public const string ScrollTool = "browser_scroll";
    public const string HoverTool = "browser_hover";
    public const string KeyTool = "browser_key";
    public const string SelectTool = "browser_select";
    public const string WaitTool = "browser_wait";
    public const string GetDomTool = "browser_get_dom";
    public const string ScreenshotTool = "browser_screenshot";
    public const string GetStateTool = "browser_get_state";

    /// <summary>设备自带浏览器（Chrome/Edge）的只读状态工具。</summary>
    public const string ExternalStateTool = "external_browser_state";
    /// <summary>设备自带浏览器的通用动作工具；action 取值见 <see cref="ExternalBrowserActions"/>。</summary>
    public const string ExternalActionTool = "external_browser_action";
    /// <summary>设备自带浏览器的原始 CDP 协议直通工具（需开启完整 CDP 权限并确认）。</summary>
    public const string ExternalCdpTool = "external_browser_cdp";

    private const string CdpSchema =
        "{\"type\":\"object\",\"properties\":{\"method\":{\"type\":\"string\",\"description\":\"CDP 方法名，如 Runtime.evaluate\"}," +
        "\"params\":{\"type\":[\"object\",\"string\"],\"description\":\"参数对象或 JSON 字符串\"}},\"required\":[\"method\"]}";

    private const string EvaluateSchema =
        "{\"type\":\"object\",\"properties\":{\"script\":{\"type\":\"string\",\"description\":\"要执行的 JavaScript 代码\"}},\"required\":[\"script\"]}";

    private const string NavigateSchema =
        "{\"type\":\"object\",\"properties\":{\"url\":{\"type\":\"string\",\"description\":\"目标 URL\"}},\"required\":[\"url\"]}";

    private const string ClickSchema =
        "{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\",\"description\":\"CSS 选择器，如 #submit\"}},\"required\":[\"selector\"]}";

    private const string TypeSchema =
        "{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\",\"description\":\"目标输入 CSS 选择器\"}," +
        "\"text\":{\"type\":\"string\",\"description\":\"输入文本\"}," +
        "\"clear\":{\"type\":\"boolean\",\"description\":\"先清空原内容，默认 false\"}}," +
        "\"required\":[\"selector\",\"text\"]}";

    private const string ScrollSchema =
        "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"integer\",\"description\":\"水平像素，默认 0\"}," +
        "\"y\":{\"type\":\"integer\",\"description\":\"垂直像素，正数向下\"}}}";

    private const string HoverSchema =
        "{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\",\"description\":\"CSS 选择器\"}},\"required\":[\"selector\"]}";

    private const string KeySchema =
        "{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"description\":\"按键名（如 Enter/Escape/ArrowDown）\"}," +
        "\"selector\":{\"type\":\"string\",\"description\":\"可选目标 CSS 选择器，默认当前焦点\"}," +
        "\"ctrl\":{\"type\":\"boolean\"},\"shift\":{\"type\":\"boolean\"},\"alt\":{\"type\":\"boolean\"},\"meta\":{\"type\":\"boolean\"}}," +
        "\"required\":[\"key\"]}";

    private const string SelectSchema =
        "{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\",\"description\":\"下拉框 CSS 选择器\"},\"value\":{\"type\":\"string\",\"description\":\"选项 value\"}}," +
        "\"required\":[\"selector\",\"value\"]}";

    private const string WaitSchema =
        "{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\",\"description\":\"CSS 选择器\"}," +
        "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"超时毫秒数，默认 5000\"}},\"required\":[\"selector\"]}";

    private const string GetDomSchema =
        "{\"type\":\"object\",\"properties\":{\"selector\":{\"type\":\"string\",\"description\":\"根节点 CSS 选择器，默认 body\"}," +
        "\"maxText\":{\"type\":\"integer\",\"description\":\"最大文本长度，默认 8000\"},\"maxHtml\":{\"type\":\"integer\",\"description\":\"最大 HTML 长度，默认 20000\"}}}";

    private const string ScreenshotSchema =
        "{\"type\":\"object\",\"properties\":{\"format\":{\"type\":\"string\",\"enum\":[\"png\",\"jpeg\"],\"description\":\"格式，默认 png\"}}}";

    private const string GetStateSchema =
        "{\"type\":\"object\",\"properties\":{}}";

    private const string ExternalStateSchema =
        "{\"type\":\"object\",\"properties\":{}}";

    private const string ExternalActionSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"action\":{\"type\":\"string\",\"enum\":[\"state\",\"aria_snapshot\",\"navigate\",\"back\",\"forward\",\"reload\",\"click\",\"dblclick\",\"rightclick\",\"drag\",\"hover\",\"type\",\"fill\",\"clear\",\"scroll\",\"key\",\"select\",\"wait\",\"upload\",\"dialog\",\"get_dom\",\"screenshot\",\"pdf\",\"console\",\"network\",\"downloads\",\"download\",\"cookies\",\"storage\",\"emulate\",\"evaluate\",\"cdp\",\"cdp_targets\",\"cdp_detach\",\"tabs\",\"activate_tab\",\"open_tab\",\"close_tab\",\"group_tabs\",\"ungroup_tabs\"]," +
        "\"description\":\"动作类型\"}," +
        "\"arguments\":{\"type\":[\"object\",\"string\"],\"description\":\"动作参数对象（也可直接平铺到顶层），含 url/selector/ref/x/y/text/key/value/timeoutMs/fullPage/tabId/script 等\"}}," +
        "\"required\":[\"action\"]}";

    private const string ExternalCdpSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"method\":{\"type\":\"string\",\"description\":\"CDP 方法名，如 Page.navigate / DOM.getDocument\"}," +
        "\"params\":{\"type\":[\"object\",\"string\"],\"description\":\"参数对象或 JSON 字符串\"}," +
        "\"tabId\":{\"type\":\"integer\",\"description\":\"可选标签页 ID（兼容 tab_id）\"}," +
        "\"sessionId\":{\"type\":\"string\",\"description\":\"可选子帧 sessionId（兼容 session_id）\"}," +
        "\"clearForeignFrames\":{\"type\":\"boolean\",\"description\":\"仅在明确授权时移除冲突第三方 iframe\"}}," +
        "\"required\":[\"method\"]}";

    /// <summary>只声明接上了桥的那一侧工具：没有内置浏览器就不声明内置浏览器工具。</summary>
    public BrowserUseTools(BrowserUseBridge? bridge, ExternalBrowserBridge? externalBridge)
    {
        Bridge = bridge;
        ExternalBridge = externalBridge;
        var tools = new List<PureToolDefinition>();
        if (bridge is not null)
        {
            tools.AddRange(
            [
                new(CdpTool, "通过 Chrome DevTools Protocol 调用内置浏览器内部方法（DOM、网络、性能等）。", CdpSchema),
                new(EvaluateTool, "在内置浏览器当前页面上下文执行 JavaScript 并返回结果。", EvaluateSchema),
                new(NavigateTool, "驱动内置浏览器导航到指定地址。", NavigateSchema),
                new(ClickTool, "在内置浏览器当前页面里点击匹配 CSS 选择器的元素。", ClickSchema),
                new(TypeTool, "向内置浏览器匹配 CSS 选择器的输入元素输入文本（可先清空）。", TypeSchema),
                new(ScrollTool, "按像素滚动内置浏览器页面。", ScrollSchema),
                new(HoverTool, "把鼠标悬停到内置浏览器匹配元素上。", HoverSchema),
                new(KeyTool, "向内置浏览器派发按键（Enter 会触发敏感操作确认）。", KeySchema),
                new(SelectTool, "选择内置浏览器下拉框选项。", SelectSchema),
                new(WaitTool, "等待内置浏览器中的元素出现。", WaitSchema),
                new(GetDomTool, "读取内置浏览器当前页面的文本与 HTML 快照。", GetDomSchema),
                new(ScreenshotTool, "截取内置浏览器当前可视区域的图片（base64）。", ScreenshotSchema),
                new(GetStateTool, "读取内置浏览器当前地址、标题、加载状态与权限状态。", GetStateSchema),
            ]);
        }
        if (externalBridge is not null)
        {
            tools.Add(new(ExternalStateTool, "读取设备浏览器（Chrome/Edge）当前页签、URL、标题与可交互元素状态。", ExternalStateSchema));
            tools.Add(new(ExternalActionTool,
                "控制设备浏览器（导航、点击/输入/按键/拖拽/上传/弹窗、ARIA 树/DOM/截图/PDF、控制台/网络/Cookie/存储/仿真与多页签管理）。",
                ExternalActionSchema));
            tools.Add(new(ExternalCdpTool, "在设备浏览器页签或子帧直接调用底层 CDP 方法。", ExternalCdpSchema));
        }
        Definitions = tools;
        Capabilities = tools.Select(d => ExtensionToolScopeExtensions.Tool(d.Name, d.Description, d.ParametersJsonSchema, ExecuteAsync)).ToArray();
    }

    public BrowserUseBridge? Bridge { get; }
    public ExternalBrowserBridge? ExternalBridge { get; }
    public IReadOnlyList<PureToolDefinition> Definitions { get; }
    public IEnumerable<Capability> Capabilities { get; }

    public bool IsConnected => Bridge is not null || ExternalBridge is not null;

    public async Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsConnected is false)
            return new PureToolResult(call.Id, false, "浏览器控制工具尚未接线到真实浏览器宿主。");

        try
        {
            var arguments = call.ArgumentsJson;
            return call.Name switch
            {
                ExternalStateTool => await ExternalStateAsync(call, cancellationToken).ConfigureAwait(false),
                ExternalActionTool => await ExternalActionAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                ExternalCdpTool => await ExternalCdpAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                _ when Bridge is null => new PureToolResult(call.Id, false, "内置浏览器控制尚未接线到真实浏览器宿主。"),
                CdpTool => await CallCdpAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                EvaluateTool => await EvaluateAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                NavigateTool => await NavigateAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                ClickTool => await ClickAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                TypeTool => await TypeAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                ScrollTool => await ScrollAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                HoverTool => await HoverAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                KeyTool => await KeyAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                SelectTool => await SelectAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                WaitTool => await WaitAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                GetDomTool => await GetDomAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                ScreenshotTool => await ScreenshotAsync(call, arguments, cancellationToken).ConfigureAwait(false),
                GetStateTool => await GetStateAsync(call, cancellationToken).ConfigureAwait(false),
                _ => new PureToolResult(call.Id, false, $"未知的浏览器控制工具：'{call.Name}'。"),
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
            return new PureToolResult(call.Id, false, $"浏览器控制执行失败：{ex.Message}");
        }
    }

    private async Task<PureToolResult> ExternalStateAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        if (ExternalBridge is null)
            return new PureToolResult(call.Id, false, "设备自带浏览器控制桥尚未接线。");
        var payload = await ExternalBridge.ExecuteAsync(ExternalBrowserActions.State, "{}", cancellationToken)
            .ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(payload), payload);
    }

    private async Task<PureToolResult> ExternalActionAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        if (ExternalBridge is null)
            return new PureToolResult(call.Id, false, "设备自带浏览器控制桥尚未接线。");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("action", out var actionElement) ||
            actionElement.ValueKind != JsonValueKind.String ||
            actionElement.GetString()?.Trim() is not { Length: > 0 } rawAction)
            return new PureToolResult(call.Id, false, "参数错误：'external_browser_action' 需要 action。");
        var action = rawAction.ToLowerInvariant();
        if (!TryResolveExternalActionArguments(root, out var argsJson, out var argsError))
            return new PureToolResult(call.Id, false, argsError!);
        var payload = await ExternalBridge.ExecuteAsync(action, argsJson, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(payload), payload);
    }

    private async Task<PureToolResult> ExternalCdpAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        if (ExternalBridge is null)
            return new PureToolResult(call.Id, false, "设备自带浏览器控制桥尚未接线。");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String ||
            methodElement.GetString()?.Trim() is not { Length: > 0 } method)
            return new PureToolResult(call.Id, false, "参数错误：'external_browser_cdp' 需要 method。");
        if (!TryNormalizeExternalCdpPayload(root, method, out var cdpJson, out var cdpError))
            return new PureToolResult(call.Id, false, cdpError!);
        var payload = await ExternalBridge.ExecuteAsync(ExternalBrowserActions.Cdp, cdpJson, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(payload), payload);
    }

    private async Task<PureToolResult> CallCdpAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String ||
            methodElement.GetString()?.Trim() is not { Length: > 0 } method)
        {
            return new PureToolResult(call.Id, false, "参数错误：'browser_cdp' 需要 method。");
        }

        if (!TryReadObjectJson(root, "params", out var parameters, out var paramError))
            return new PureToolResult(call.Id, false, paramError!);
        var result = await Bridge!.CallCdpAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        var payload = result ?? "null";
        return new PureToolResult(call.Id, !IsErrorPayload(payload), payload);
    }

    private static bool IsErrorPayload(string payload) => BrowserUseBridge.IsErrorResult(payload);

    private async Task<PureToolResult> EvaluateAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("script", out var scriptElement) ||
            scriptElement.ValueKind != JsonValueKind.String ||
            scriptElement.GetString() is not { Length: > 0 } script)
        {
            return new PureToolResult(call.Id, false, "参数错误：'browser_evaluate' 需要 script。");
        }

        var result = await Bridge!.EvaluateAsync(script, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result ?? "null"), result ?? "null");
    }

    private async Task<PureToolResult> NavigateAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("url", out var urlElement) ||
            urlElement.ValueKind != JsonValueKind.String ||
            urlElement.GetString() is not { Length: > 0 } url)
        {
            return new PureToolResult(call.Id, false, "参数错误：'browser_navigate' 需要 url。");
        }

        var ok = await Bridge!.NavigateAsync(url, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, ok, ok ? $"已导航到 {url}。" : $"导航到 {url} 被宿主拒绝或失败。");
    }

    private async Task<PureToolResult> ClickAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("selector", out var selectorElement) ||
            selectorElement.ValueKind != JsonValueKind.String ||
            selectorElement.GetString() is not { Length: > 0 } selector)
        {
            return new PureToolResult(call.Id, false, "参数错误：'browser_click' 需要 selector。");
        }

        var result = await Bridge!.ClickAsync(selector, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> TypeAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("selector", out var selectorElement) ||
            selectorElement.ValueKind != JsonValueKind.String ||
            selectorElement.GetString() is not { Length: > 0 } selector)
        {
            return new PureToolResult(call.Id, false, "参数错误：'browser_type' 需要 selector。");
        }
        if (!root.TryGetProperty("text", out var textElement) || textElement.ValueKind != JsonValueKind.String)
            return new PureToolResult(call.Id, false, "参数错误：'browser_type' 需要 text。");
        var text = textElement.GetString() ?? string.Empty;
        var clear = root.TryGetProperty("clear", out var clearElement) && clearElement.ValueKind == JsonValueKind.True;

        var result = await Bridge!.TypeAsync(selector, text, clear, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> ScrollAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var root = doc.RootElement;
        var x = TryInt(root, out var xi, "x") ? xi : 0;
        var y = TryInt(root, out var yi, "y") ? yi : 0;
        var result = await Bridge!.ScrollAsync(x, y, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> HoverAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (!TryString(doc.RootElement, "selector", out var selector))
            return new PureToolResult(call.Id, false, "参数错误：'browser_hover' 需要 selector。");
        var result = await Bridge!.HoverAsync(selector, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> KeyAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (!TryString(doc.RootElement, "key", out var key))
            return new PureToolResult(call.Id, false, "参数错误：'browser_key' 需要 key。");
        var selector = TryString(doc.RootElement, "selector", out var value) ? value : null;
        var result = await Bridge!.KeyAsync(key, selector,
            TryBool(doc.RootElement, "ctrl"), TryBool(doc.RootElement, "shift"),
            TryBool(doc.RootElement, "alt"), TryBool(doc.RootElement, "meta"),
            cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> SelectAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (!TryString(doc.RootElement, "selector", out var selector) ||
            !TryString(doc.RootElement, "value", out var value))
            return new PureToolResult(call.Id, false, "参数错误：'browser_select' 需要 selector 与 value。");
        var result = await Bridge!.SelectAsync(selector, value, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> WaitAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        if (!TryString(doc.RootElement, "selector", out var selector))
            return new PureToolResult(call.Id, false, "参数错误：'browser_wait' 需要 selector。");
        var timeout = TryInt(doc.RootElement, out var parsed, "timeoutMs", "timeout_ms") ? parsed : 5000;
        var result = await Bridge!.WaitAsync(selector, timeout, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> GetDomAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var selector = TryString(doc.RootElement, "selector", out var value) ? value : null;
        var maxText = TryInt(doc.RootElement, out var text, "maxText", "max_text") ? text : 8000;
        var maxHtml = TryInt(doc.RootElement, out var html, "maxHtml", "max_html") ? html : 20000;
        var result = await Bridge!.GetDomAsync(selector, maxText, maxHtml, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private static bool TryResolveExternalActionArguments(JsonElement root, out string argsJson, out string? error)
    {
        error = null;
        if (root.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind != JsonValueKind.Null)
        {
            if (argsElement.ValueKind == JsonValueKind.Object)
            {
                argsJson = argsElement.GetRawText();
                return true;
            }
            if (argsElement.ValueKind == JsonValueKind.String)
            {
                var raw = argsElement.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(raw);
                        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            argsJson = "{}";
                            error = "参数错误：arguments 必须是 JSON 对象。";
                            return false;
                        }
                        argsJson = raw;
                        return true;
                    }
                    catch (JsonException)
                    {
                        argsJson = "{}";
                        error = "参数错误：arguments 不是合法 JSON 对象。";
                        return false;
                    }
                }
            }
            else
            {
                argsJson = "{}";
                error = "参数错误：arguments 必须是 JSON 对象。";
                return false;
            }
        }

        // 模型常直接把 url/selector/text 等参数平铺写在顶层而省略 arguments；将其提取为 arguments 对象。
        var flat = new System.Text.Json.Nodes.JsonObject();
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "action", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "arguments", StringComparison.OrdinalIgnoreCase))
                continue;
            flat[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
        }
        argsJson = flat.Count == 0 ? "{}" : flat.ToJsonString();
        return true;
    }

    private static bool TryNormalizeExternalCdpPayload(JsonElement root, string method, out string cdpJson, out string? error)
    {
        error = null;
        var obj = System.Text.Json.Nodes.JsonObject.Create(root) ?? [];
        obj["method"] = method;
        if (!TryReadObjectJson(root, "params", out var paramsJson, out error))
        {
            cdpJson = "{}";
            return false;
        }
        if (root.TryGetProperty("params", out _))
            obj["params"] = System.Text.Json.Nodes.JsonNode.Parse(paramsJson);
        if (!obj.ContainsKey("tabId") && obj.TryGetPropertyValue("tab_id", out var tabIdNode) && tabIdNode is not null)
        {
            obj["tabId"] = tabIdNode.DeepClone();
            obj.Remove("tab_id");
        }
        if (!obj.ContainsKey("sessionId") && obj.TryGetPropertyValue("session_id", out var sessionIdNode) && sessionIdNode is not null)
        {
            obj["sessionId"] = sessionIdNode.DeepClone();
            obj.Remove("session_id");
        }
        if (!obj.ContainsKey("clearForeignFrames") && obj.TryGetPropertyValue("clear_foreign_frames", out var clearNode) && clearNode is not null)
        {
            obj["clearForeignFrames"] = clearNode.DeepClone();
            obj.Remove("clear_foreign_frames");
        }
        cdpJson = obj.ToJsonString();
        return true;
    }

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

    private static bool TryInt(JsonElement root, out int value, params string[] names)
    {
        value = 0;
        if (root.ValueKind != JsonValueKind.Object) return false;
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var elem) || elem.ValueKind != JsonValueKind.Number)
                continue;
            if (elem.TryGetInt32(out value))
                return true;
            if (elem.TryGetDouble(out var d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= int.MinValue && d <= int.MaxValue)
            {
                value = (int)d;
                return true;
            }
        }
        return false;
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryBool(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var element) &&
        element.ValueKind == JsonValueKind.True;

    private async Task<PureToolResult> ScreenshotAsync(PureToolCall call, string arguments, CancellationToken cancellationToken)
    {
        string? format = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("format", out var formatElement) &&
                formatElement.ValueKind == JsonValueKind.String &&
                formatElement.GetString()?.Trim() is { Length: > 0 } rawFormat)
                format = rawFormat.ToLowerInvariant();
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"工具参数不是合法 JSON：{ex.Message}");
        }

        var result = await Bridge!.ScreenshotAsync(format, cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }

    private async Task<PureToolResult> GetStateAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        var result = await Bridge!.GetStateAsync(cancellationToken).ConfigureAwait(false);
        return new PureToolResult(call.Id, !IsErrorPayload(result), result);
    }
}

/// <summary>浏览器控制扩展：按宿主提供的桥声明工具；桥出现或消失时重新激活。</summary>
public sealed class BrowserUseExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(BrowserUseBridge), typeof(ExternalBrowserBridge)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var tools = new BrowserUseTools(scope.Get<BrowserUseBridge>(), scope.Get<ExternalBrowserBridge>());
        scope.AddTools(tools);
        scope.AddPanel(new ExtensionPanel("browser-use", "浏览器控制", () => new ExtensionPanelSnapshot(
            "浏览器控制",
            [
                new("内置浏览器桥", tools.Bridge is not null ? "已接线" : "未接线"),
                new("外部浏览器桥", tools.ExternalBridge is not null ? "已接线" : "未接线"),
                new("工具数", tools.Definitions.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ],
            [],
            [])));
        return Task.CompletedTask;
    }
}
