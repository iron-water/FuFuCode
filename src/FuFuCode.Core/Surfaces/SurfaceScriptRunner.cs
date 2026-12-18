using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Surfaces;

/// <summary>只读上下文提供器（暴露给表面脚本读取会话/工作区/团队摘要）。</summary>
public sealed record SurfaceEvalContext(
    string? SessionId,
    string? ProjectRoot,
    Func<string, string?>? ReadService = null,
    bool AllowNativeCSharp = false);

public sealed record SurfaceEvalResult(
    bool Success,
    MetaSurfaceSnapshot Snapshot,
    JsonElement? NextState = null,
    SurfaceLayoutCommand? LayoutCommand = null,
    string? Error = null);

/// <summary>
/// 动态界面脚本执行器（支持 json / js / lua / csharp；复用 <see cref="ScriptRuntime"/> 沙箱）。
/// 脚本只看只读上下文与自身 <c>state</c>，返回 AST 节点与可选下一状态。
/// </summary>
public sealed class SurfaceScriptRunner
{
    public const int MaxFaultsBeforeFuse = 3;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly ScriptRuntime _runtime = new(new ScriptLimits(Statements: 150_000, Depth: 48, AllocatedBytes: 8_388_608, Milliseconds: 2_500));

    public Task<SurfaceEvalResult> RenderAsync(MetaSurfaceSpec spec, SurfaceEvalContext context, long revision,
        CancellationToken ct = default) =>
        EvaluateAsync(spec, mode: "render", action: null, context, revision, ct);

    public Task<SurfaceEvalResult> InvokeActionAsync(MetaSurfaceSpec spec, SurfaceActionRequest action,
        SurfaceEvalContext context, long revision, CancellationToken ct = default) =>
        EvaluateAsync(spec, mode: "action", action, context, revision, ct);

    private async Task<SurfaceEvalResult> EvaluateAsync(
        MetaSurfaceSpec spec,
        string mode,
        SurfaceActionRequest? action,
        SurfaceEvalContext context,
        long revision,
        CancellationToken ct)
    {
        if (spec.Disabled)
        {
            return Failure(spec, revision, spec.LastError ?? "界面已熔断停用；请修改脚本或重新启用后再试。");
        }

        var lang = (spec.Language ?? "json").Trim().ToLowerInvariant();
        if (lang == "csharp" && !context.AllowNativeCSharp)
        {
            return Failure(spec, revision,
                "C# 动态界面脚本未授权：需要 ui.surface.native-compile=true、项目受信任且具备 SessionCSharp 授权。");
        }

        var payloadObj = new
        {
            mode,
            surfaceId = spec.Id,
            title = spec.Title,
            target = spec.Target.ToString(),
            scope = spec.Scope.ToString(),
            sessionId = context.SessionId,
            projectRoot = context.ProjectRoot,
            state = spec.State,
            action = action is null ? null : new
            {
                id = action.ActionId,
                value = action.Value,
                values = action.Values,
                payload = action.Payload,
            },
        };
        var inputJson = JsonSerializer.Serialize(payloadObj, JsonOptions);

        string rawResult;
        try
        {
            if (lang == "json")
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(spec.Source) ? "{}" : spec.Source);
                rawResult = doc.RootElement.GetRawText();
            }
            else
            {
                var wrappedSource = WrapSource(lang, spec.Source);
                var tool = new ScriptTool(
                    Name: "surface:" + spec.Id,
                    Description: spec.Title,
                    Parameters: EntrySchema.Object(readOnly: true),
                    Language: lang,
                    Source: wrappedSource);
                var services = new BridgeScriptServices(context);
                rawResult = await _runtime.RunAsync(tool, inputJson, services, ct, generation: revision).ConfigureAwait(false);
            }

            return ParseOutput(spec, rawResult, revision);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Failure(spec, revision, ex.GetBaseException().Message);
        }
    }

    private static string WrapSource(string lang, string source) => lang switch
    {
        "js" =>
            "const ctx = args;\n" + source + "\n" +
            "if (args.mode === 'action' && typeof onAction === 'function') return onAction(args.action, ctx);\n" +
            "if (typeof render === 'function') return render(ctx);\n" +
            "if (typeof on_action === 'function' && args.mode === 'action') return on_action(args.action, ctx);\n",
        "lua" =>
            "local ctx = args\n" +
            "local __direct = (function()\n" + source + "\nend)()\n" +
            "if __direct ~= nil then return __direct end\n" +
            "if args.mode == 'action' and type(onAction) == 'function' then return onAction(args.action, ctx) end\n" +
            "if type(render) == 'function' then return render(ctx) end\n",
        _ => source,
    };

    private static SurfaceEvalResult ParseOutput(MetaSurfaceSpec spec, string rawJson, long revision)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            if (root.ValueKind == JsonValueKind.String)
            {
                var snap = new MetaSurfaceSnapshot
                {
                    SurfaceId = spec.Id,
                    Title = spec.Title,
                    Target = spec.Target,
                    Scope = spec.Scope,
                    ChipText = root.GetString(),
                    Revision = revision,
                    Lines = [new(root.GetString() ?? "")],
                    Nodes = [MetaSurfaceNode.TextLine(root.GetString() ?? "")],
                };
                return new(true, snap);
            }
            return Failure(spec, revision, "表面输出必须是 JSON 对象。");
        }

        var badge = ReadString(root, "badge");
        var chipText = ReadString(root, "chipText") ?? ReadString(root, "chip");
        var title = ReadString(root, "title") ?? spec.Title;
        var feedback = ReadString(root, "feedback");
        var tone = ParseTone(ReadString(root, "tone"));

        JsonElement? nextState = root.TryGetProperty("state", out var stateEl) && stateEl.ValueKind != JsonValueKind.Undefined
            ? stateEl.Clone()
            : spec.State;

        var metrics = root.TryGetProperty("metrics", out var metricsEl) && metricsEl.ValueKind == JsonValueKind.Array
            ? ParseMetrics(metricsEl)
            : [];

        var lines = root.TryGetProperty("lines", out var linesEl) && linesEl.ValueKind == JsonValueKind.Array
            ? ParseLines(linesEl)
            : root.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array
                ? ParseLines(rowsEl)
                : [];

        var actions = root.TryGetProperty("actions", out var actEl) && actEl.ValueKind == JsonValueKind.Array
            ? ParseActions(actEl)
            : [];

        var nodes = root.TryGetProperty("nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array
            ? ParseNodes(nodesEl)
            : SynthesizeNodesFromLegacy(metrics, lines, actions);

        if (nodes.Length == 0 && !string.IsNullOrWhiteSpace(badge) && spec.Target == SurfaceTarget.IslandChip)
            chipText ??= badge;

        SurfaceLayoutCommand? layoutCmd = null;
        if (root.TryGetProperty("layout", out var layoutEl) && layoutEl.ValueKind == JsonValueKind.Object)
        {
            layoutCmd = JsonSerializer.Deserialize<SurfaceLayoutCommand>(layoutEl.GetRawText(), JsonOptions);
        }

        var snapshot = new MetaSurfaceSnapshot
        {
            SurfaceId = spec.Id,
            Title = title,
            Target = spec.Target,
            Scope = spec.Scope,
            Badge = badge,
            ChipText = chipText,
            Tone = tone,
            Revision = revision,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            FaultCount = 0,
            LastError = null,
            Disabled = false,
            Nodes = nodes,
            Actions = actions,
            Metrics = metrics,
            Lines = lines,
            Feedback = feedback,
        };
        return new(true, snapshot, nextState, layoutCmd);
    }

    private static MetaSurfaceNode[] SynthesizeNodesFromLegacy(
        MetaSurfaceMetric[] metrics, SidebarPanelLine[] lines, MetaSurfaceActionDef[] actions)
    {
        var result = new List<MetaSurfaceNode>();
        if (metrics.Length > 0) result.Add(MetaSurfaceNode.MetricsGrid(metrics));
        foreach (var line in lines) result.Add(MetaSurfaceNode.TextLine(line.Text, line.Tone, line.ActionId));
        if (actions.Length > 0) result.Add(new() { Kind = "actions", Actions = actions });
        return result.ToArray();
    }

    private static MetaSurfaceNode[] ParseNodes(JsonElement arr)
    {
        var list = new List<MetaSurfaceNode>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var node = JsonSerializer.Deserialize<MetaSurfaceNode>(el.GetRawText(), JsonOptions);
            if (node is not null) list.Add(node);
        }
        return list.ToArray();
    }

    private static MetaSurfaceMetric[] ParseMetrics(JsonElement arr)
    {
        var list = new List<MetaSurfaceMetric>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var label = ReadString(el, "label") ?? "";
            var value = ReadString(el, "value") ?? (el.TryGetProperty("value", out var ve) ? ve.ToString() : "");
            var tone = ParseTone(ReadString(el, "tone"));
            list.Add(new(label, value, tone));
        }
        return list.ToArray();
    }

    private static SidebarPanelLine[] ParseLines(JsonElement arr)
    {
        var list = new List<SidebarPanelLine>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
                list.Add(new(el.GetString() ?? ""));
            else if (el.ValueKind == JsonValueKind.Object)
                list.Add(new(ReadString(el, "text") ?? "", ParseTone(ReadString(el, "tone")), ReadString(el, "actionId")));
        }
        return list.ToArray();
    }

    private static MetaSurfaceActionDef[] ParseActions(JsonElement arr)
    {
        var list = new List<MetaSurfaceActionDef>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = ReadString(el, "id") ?? "";
            var label = ReadString(el, "label") ?? id;
            if (id.Length > 0)
                list.Add(new(id, label, ParseTone(ReadString(el, "tone")),
                    el.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True));
        }
        return list.ToArray();
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static SidebarPanelTone ParseTone(string? raw) =>
        Enum.TryParse<SidebarPanelTone>(raw, ignoreCase: true, out var tone) ? tone : SidebarPanelTone.Plain;

    private static SurfaceEvalResult Failure(MetaSurfaceSpec spec, long revision, string error)
    {
        var faults = spec.FaultCount + 1;
        var disabled = spec.Disabled || faults >= MaxFaultsBeforeFuse;
        var snapshot = new MetaSurfaceSnapshot
        {
            SurfaceId = spec.Id,
            Title = spec.Title,
            Target = spec.Target,
            Scope = spec.Scope,
            Badge = disabled ? "停用" : "异常",
            Tone = SidebarPanelTone.Error,
            Revision = revision,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            FaultCount = faults,
            LastError = error,
            Disabled = disabled,
            Nodes =
            [
                MetaSurfaceNode.TextLine(
                    disabled ? $"已触发故障熔断（连续失败 {faults} 次）：{error}" : $"渲染失败（第 {faults} 次）：{error}",
                    SidebarPanelTone.Error)
            ],
            Lines = [new(error, SidebarPanelTone.Error)],
        };
        return new(false, snapshot, Error: error);
    }

    private sealed class BridgeScriptServices(SurfaceEvalContext context) : IScriptServices
    {
        public string? Read(string name)
        {
            if (context.ReadService is not null && context.ReadService(name) is { } val)
                return val;
            if (string.Equals(name, "context", StringComparison.OrdinalIgnoreCase))
            {
                return JsonSerializer.Serialize(new
                {
                    sessionId = context.SessionId,
                    projectRoot = context.ProjectRoot,
                });
            }
            return null;
        }

        public void Emit(string topic, string json)
        {
            // Render scripts emit passively through returned AST; no arbitrary host event bus injection.
        }
    }
}
