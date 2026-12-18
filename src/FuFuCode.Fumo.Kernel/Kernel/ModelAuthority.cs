using System.Text.Json;

namespace FuFuCode.Core.Backend;

[Flags]
public enum ModelGrant
{
    None = 0, SessionScripts = 1, SessionCSharp = 2, SaveProject = 4, SaveGlobal = 8,
    Parameters = 16, Scheduling = 32, Timeout = 64, Renderer = 128, Model = 256,
    Defaults = SessionScripts | SessionCSharp, All = 511
}

/// <summary>只有组合根能构造授权来源。交给模型的能力仅检查权利，没有写权限表或修改沙箱的入口。</summary>
public sealed class ModelAuthority(Func<ModelGrant> grantedByUser, ModelGrant hostCeiling)
{
    // 两参数构造供直接签发权限的独立 SDK 宿主使用。绑定会话后，解析失败必须撤回全部权限。
    private readonly Func<AgentIdentity?>? _resolveAgent;
    private readonly Func<ModelGrant>? _sessionHumanGrants;

    public ModelAuthority(Func<ModelGrant> grantedByUser, ModelGrant hostCeiling, Func<AgentIdentity?> resolveAgent)
        : this(grantedByUser, hostCeiling) => _resolveAgent = resolveAgent ?? throw new ArgumentNullException(nameof(resolveAgent));

    public ModelAuthority(Func<ModelGrant> grantedByUser, ModelGrant hostCeiling, Func<AgentIdentity?> resolveAgent,
        Func<ModelGrant>? sessionHumanGrants)
        : this(grantedByUser, hostCeiling, resolveAgent) => _sessionHumanGrants = sessionHumanGrants;

    public ModelGrant Effective
    {
        get
        {
            var allowed = hostCeiling & ModelGrant.All;
            if (_resolveAgent is not null)
            {
                var agent = _resolveAgent();
                if (!AgentIdentity.IsValid(agent)) return ModelGrant.None;
                var p = agent.Permissions;
                allowed &= p.ModelGrants;
                if (!p.Dispatch.AllowScripts || !p.Grants.HasFlag(AgentGrants.DynamicTools))
                    allowed &= ~(ModelGrant.SessionScripts | ModelGrant.SessionCSharp);
            }
            var granted = grantedByUser() | (_sessionHumanGrants?.Invoke() ?? ModelGrant.None);
            return granted & allowed;
        }
    }

    public void Demand(ModelGrant right)
    {
        if (right == ModelGrant.None || (Effective & right) != right)
        {
            var missing = Labels.Keys
                .Where(flag => right.HasFlag(flag) && !Effective.HasFlag(flag))
                .Select(flag => "fumo.model-grant." + flag.ToString().ToLowerInvariant())
                .ToArray();
            var hint = missing.Length > 0
                ? $"（权限键：{string.Join(", ", missing)}）。请调用 ask_user 并携带 elevations 向人类申请提权（例如 {{\"key\":\"{missing[0]}\",\"action\":\"grant\",\"value\":true,\"suggestedScope\":\"session\",\"reason\":\"说明用途\"}}）；人类批准后直接生效，随后重试本操作。"
                : "";
            throw new UnauthorizedAccessException("该操作需要用户授权：" + right + hint);
        }
    }
    public static readonly IReadOnlyDictionary<ModelGrant, string> Labels = new Dictionary<ModelGrant, string>
    {
        [ModelGrant.SessionScripts] = "会话脚本工具", [ModelGrant.SessionCSharp] = "会话 C# 工具",
        [ModelGrant.SaveProject] = "保存到项目", [ModelGrant.SaveGlobal] = "保存到全局", [ModelGrant.Parameters] = "修改内核参数",
        [ModelGrant.Scheduling] = "修改调度规则", [ModelGrant.Timeout] = "重设调用超时", [ModelGrant.Renderer] = "替换渲染策略", [ModelGrant.Model] = "调整模型与重试策略"
    }.AsReadOnly();

    internal PureToolResult ApplyConfigure(string callId, JsonElement args, Func<PureCSharpAgentEngine> engine)
    {
        if (!args.TryGetProperty("setting", out var settingElem) || settingElem.ValueKind != JsonValueKind.String)
            return new PureToolResult(callId, false, "configure 需要必需字符串参数 'setting'（timeout / skip_writes_after_failure / compaction_threshold / renderer）。");
        if (!args.TryGetProperty("value", out var value))
            return new PureToolResult(callId, false, "configure 需要必需参数 'value'。");

        switch (settingElem.GetString()?.Trim().ToLowerInvariant())
        {
            case "timeout":
                Demand(ModelGrant.Timeout);
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var seconds) || seconds < 1)
                    return new PureToolResult(callId, false, "timeout 的 value 必须是正整数秒。");
                if (!args.TryGetProperty("id", out var idElem) || idElem.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(idElem.GetString()))
                    return new PureToolResult(callId, false, "timeout 需要非空字符串参数 'id'。");
                var callIdArg = idElem.GetString()!.Trim();
                if (!engine().Scheduler.ResetTimeout(callIdArg, TimeSpan.FromSeconds(seconds)))
                    return new PureToolResult(callId, false, "没有对应的在途调用。");
                break;
            case "skip_writes_after_failure":
                Demand(ModelGrant.Scheduling);
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return new PureToolResult(callId, false, "skip_writes_after_failure 的 value 必须是布尔值。");
                var scheduler = engine().Scheduler;
                scheduler.Rules = scheduler.Rules with { SkipWritesAfterFailure = value.GetBoolean() };
                break;
            case "compaction_threshold":
                Demand(ModelGrant.Parameters);
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var fraction) || !(fraction > 0 && fraction <= 1))
                    return new PureToolResult(callId, false, "compaction_threshold 的 value 必须在 (0, 1] 范围内。");
                engine().CompactionThreshold = fraction;
                break;
            case "renderer":
                Demand(ModelGrant.Renderer);
                if (value.ValueKind != JsonValueKind.String)
                    return new PureToolResult(callId, false, "renderer 的 value 必须是 default 或 provided。");
                var e = engine();
                e.Rendering.Stage(value.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "default" => null,
                    "provided" => e.Host?.ApplicationServices?.Get<IContextRenderer>() ?? throw new InvalidOperationException("没有已注册的候选渲染器。"),
                    _ => throw new ArgumentException("渲染策略须为 default 或 provided。")
                });
                break;
            default:
                return new PureToolResult(callId, false, "不是可由模型修改的策略。");
        }
        return new PureToolResult(callId, true, "已按授权更新。");
    }
}
