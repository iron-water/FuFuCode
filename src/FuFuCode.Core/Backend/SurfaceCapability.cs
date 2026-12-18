using System.Text.Json;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 受保护的 <c>surface</c> 元工具：允许模型按三闸门与范围锁实时探测、排版并挂载元侧边栏 / 灵动岛动态界面。
/// 只读查询（<c>inspect</c> / <c>test</c>）自动归类为 Plan 安全操作；写入受 <c>ui.*</c> 开关与锁门控。
/// </summary>
public static class SurfaceCapability
{
    private static readonly PureToolDefinition Definition = new(
        CapabilityNames.Surface,
        "检查、调整与热挂载 FuFuCode 元侧边栏及灵动岛界面（双端语义同步）。\n" +
        "动作：\n" +
        "- inspect：读取当前侧栏页签目录、语义布局（zone/hidden/active）、ui.* 总控状态与已挂载表面；\n" +
        "- layout：调节页签分区（Left/Right/Bottom）、显隐或激活页签（遵循 ui.sidebar.control 与 protected-tabs）；\n" +
        "- mount / update：热挂载或更新动态界面（语言支持 json / js / lua / csharp；默认 scope=session，会话结束自动清理）；\n" +
        "- test：无副作用干跑验证脚本返回结构；\n" +
        "- unmount：卸载动态表面；\n" +
        "- compile_native：高风险，在信任项目且开启 ui.surface.native-compile + SessionCSharp 时编译原生扩展并重载。",
        """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["inspect", "layout", "mount", "test", "update", "unmount", "compile_native"],
              "description": "操作类型"
            },
            "id": { "type": "string", "description": "动态表面 ID（2-64 位 [a-z0-9][a-z0-9-_.]+）" },
            "title": { "type": "string", "description": "显示标题" },
            "shortTitle": { "type": "string", "description": "短标题（侧栏标签缩写）" },
            "icon": { "type": "string", "description": "FUI 图标字符（单字宽）" },
            "appIconKey": { "type": "string", "description": "App Icons.axaml Fluent 图标键（如 Sparkle / Terminal / AppsList）" },
            "target": {
              "type": "string",
              "enum": ["sidebar.left", "sidebar.right", "sidebar.bottom", "island.card", "island.chip", "island.action"],
              "description": "挂载目标槽位"
            },
            "scope": {
              "type": "string",
              "enum": ["session", "project", "global"],
              "description": "生命周期作用域，默认 session（跟随当前会话结束清理）"
            },
            "language": { "type": "string", "enum": ["json", "js", "lua", "csharp"], "description": "脚本或声明式语言" },
            "source": { "type": "string", "description": "声明式 JSON 或 render(ctx)/onAction(ev,ctx) 脚本源码" },
            "triggers": { "type": "array", "items": { "type": "string" }, "description": "触发重算条件（turn_settled / tool_result / file_changed / interval:5s / manual）" },
            "state": { "description": "初始或更新后的状态对象（JSON）" },
            "order": { "type": "integer", "description": "排序权重（越小越靠前）" },
            "tabId": { "type": "string", "description": "layout 动作目标页签 ID" },
            "zone": { "type": "string", "enum": ["Left", "Right", "Bottom"], "description": "layout 动作停靠区" },
            "visible": { "type": "boolean", "description": "layout 动作显示或隐藏页签" },
            "activate": { "type": "boolean", "description": "layout 动作是否设为对应停靠区当前激活页" }
          },
          "required": ["action"],
          "additionalProperties": false
        }
        """);

    public static bool IsReadOnlyCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String)
                return act.GetString()?.Trim().ToLowerInvariant() is "inspect" or "test";
        }
        catch (JsonException) { }
        return false;
    }

    public static Capability For(ISurfaceController controller, Func<SurfaceEvalContext> contextProvider)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(contextProvider);

        var descriptor = CapabilityDescriptor.Meta(Definition, ToolEffect.Session, TrustTier.Kernel, "surface") with
        {
            IsReadOnlyCall = IsReadOnlyCall,
            MaxResultChars = 32 * 1024,
        };

        return new Capability(descriptor, async (call, ct) =>
        {
            SurfaceCommand cmd;
            try
            {
                cmd = ParseCommand(call.ArgumentsJson);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                return new PureToolResult(call.Id, false, "参数无效：" + ex.Message);
            }

            var res = await controller.ExecuteAsync(cmd, contextProvider(), isModelCall: true, ct).ConfigureAwait(false);
            var payload = res.Payload is null
                ? JsonSerializer.Serialize(new { ok = res.Success, message = res.Message })
                : JsonSerializer.Serialize(new { ok = res.Success, message = res.Message, data = res.Payload });
            return new PureToolResult(call.Id, res.Success, payload);
        });
    }

    private static SurfaceCommand ParseCommand(string argsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("arguments 必须是 JSON 对象。");
        string? Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        bool? Bool(string name) => root.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
        int? Int(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;
        string[]? StrArr(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray()
            : null;
        JsonElement? State = root.TryGetProperty("state", out var st) && st.ValueKind != JsonValueKind.Undefined ? st.Clone() : null;

        return new SurfaceCommand
        {
            Action = Str("action") ?? throw new ArgumentException("缺少必填参数 action。"),
            Id = Str("id"),
            Title = Str("title"),
            ShortTitle = Str("shortTitle"),
            Icon = Str("icon"),
            AppIconKey = Str("appIconKey"),
            Target = Str("target"),
            Scope = Str("scope"),
            Order = Int("order"),
            Language = Str("language"),
            Source = Str("source"),
            Triggers = StrArr("triggers"),
            State = State,
            ActionId = Str("actionId"),
            Value = Str("value"),
            Values = StrArr("values"),
            TabId = Str("tabId"),
            Zone = Str("zone"),
            Visible = Bool("visible"),
            Activate = Bool("activate"),
        };
    }
}
