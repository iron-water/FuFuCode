using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

public interface IKernelInspector
{
    Task<string> InspectJsonAsync(CancellationToken cancellationToken = default);
}

/// <summary>会话当前模型、思考档位与可用模型目录快照（由宿主注入给 <c>kernel</c> 元工具）。</summary>
public sealed record KernelModelSnapshot(
    string? CurrentModel,
    string? ThinkingLevel,
    IReadOnlyList<string> AvailableModels,
    IReadOnlyList<string>? ThinkingLevels = null,
    string? Provider = null,
    string? Api = null,
    string? MemberDefaultModel = null,
    string? MemberDefaultEffort = null,
    IReadOnlyList<string>? MemberAllowedModels = null);

/// <summary>
/// 统一内核元工具（<c>kernel</c>）：合并状态巡检、可用模型查询、上下文预算、策略配置与审批收紧，
/// 通过 <see cref="IsReadOnlyCall"/> 区分只读（<c>inspect</c>/<c>models</c>/<c>context</c>）与会话变更。
/// </summary>
public static class KernelCapability
{
    public const string ToolName = CapabilityNames.Kernel;
    private const int MaxResultChars = 32 * 1024;

    public static PureToolDefinition Definition { get; } = new(
        ToolName,
        "查询或调整会话内核（默认 inspect）：inspect 查状态；models 查当前与可用模型/推理档位；context 查上下文预算；configure 按授权改参（非必要勿改）；tighten_approval 仅在审批档位未锁定时单向收紧。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["inspect","models","context","configure","tighten_approval"],"description":"操作（默认 inspect）：inspect | models | context | configure | tighten_approval"},"setting":{"type":"string","enum":["timeout","skip_writes_after_failure","compaction_threshold","renderer"],"description":"[configure] 目标项"},"id":{"type":"string","description":"[configure:timeout] 在途工具调用 ID"},"value":{"description":"[configure] timeout 为 1–3600 整数；skip_writes_after_failure 为布尔；compaction_threshold 为 (0,1]；renderer 为 default/provided"},"level":{"type":"string","enum":["Automatic","Rules","Human"],"description":"[tighten_approval] 更严格的审批档位"}}}""");

    public static bool IsReadOnlyCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
                return true;
            if (action.ValueKind != JsonValueKind.String) return false;
            var raw = action.GetString();
            if (string.IsNullOrWhiteSpace(raw)) return true;
            return raw.Trim().ToLowerInvariant() is "inspect" or "models" or "context";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static Capability For(
        KernelEventLog log,
        IKernelPermissions? permissions = null,
        ModelAuthority? authority = null,
        Func<PureCSharpAgentEngine>? engine = null,
        IKernelInspector? scripts = null,
        Func<double>? compactionThreshold = null,
        Func<KernelModelSnapshot?>? models = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        return new(
            CapabilityDescriptor.Meta(Definition, ToolEffect.Session) with
            {
                MaxResultChars = MaxResultChars,
                IsReadOnlyCall = IsReadOnlyCall
            },
            async (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

                string action;
                if (args.TryGetProperty("action", out var actionElem) && actionElem.ValueKind != JsonValueKind.Null)
                {
                    if (actionElem.ValueKind != JsonValueKind.String)
                        return new PureToolResult(call.Id, false, "参数 'action' 必须是字符串（inspect / models / context / configure / tighten_approval）。");
                    var raw = actionElem.GetString();
                    action = string.IsNullOrWhiteSpace(raw) ? "inspect" : raw.Trim().ToLowerInvariant();
                }
                else
                {
                    action = "inspect";
                }

                switch (action)
                {
                    case "inspect":
                    {
                        var modelSnapshot = models?.Invoke();
                        if (scripts is not null)
                        {
                            var rawScriptsJson = await scripts.InspectJsonAsync(ct).ConfigureAwait(false);
                            if (modelSnapshot is null)
                                return new PureToolResult(call.Id, true, rawScriptsJson);
                            return new PureToolResult(call.Id, true, MergeInspectModel(rawScriptsJson, modelSnapshot));
                        }
                        var sample = log.InspectContext();
                        var payload = JsonSerializer.Serialize(new
                        {
                            generation = log.CurrentGeneration,
                            approval = permissions?.Level.ToString(),
                            prefix = sample.Request?.Prefix,
                            cache = new
                            {
                                state = sample.State.ToString(),
                                generation = sample.Generation,
                                sampleSequence = sample.SampleSequence,
                                promptTokens = sample.PromptTokens,
                                cachedTokens = sample.CachedTokens,
                                hitRate = sample.HitRate,
                                reason = sample.CacheUnknownReason
                            },
                            context = new
                            {
                                capacityTokens = sample.Request?.CapacityTokens,
                                remainingTokens = sample.RemainingTokens,
                                windowShare = sample.WindowShare,
                                eventCount = log.Count
                            },
                            grants = authority?.Effective.ToString(),
                            model = modelSnapshot is null ? null : new
                            {
                                currentModel = modelSnapshot.CurrentModel,
                                thinkingLevel = modelSnapshot.ThinkingLevel,
                                provider = modelSnapshot.Provider,
                                api = modelSnapshot.Api,
                                availableModels = modelSnapshot.AvailableModels
                            }
                        });
                        return new PureToolResult(call.Id, true, payload);
                    }
                    case "models":
                    {
                        var snapshot = models?.Invoke();
                        var payload = JsonSerializer.Serialize(new
                        {
                            currentModel = snapshot?.CurrentModel,
                            thinkingLevel = snapshot?.ThinkingLevel ?? "off",
                            thinkingLevels = snapshot?.ThinkingLevels is { Count: > 0 } lv
                                ? lv
                                : ThinkingLevels.KnownOrder,
                            provider = snapshot?.Provider,
                            api = snapshot?.Api,
                            availableModels = snapshot?.AvailableModels ?? [],
                            dispatch = snapshot is null ? null : new
                            {
                                defaultModel = snapshot.MemberDefaultModel,
                                defaultEffort = snapshot.MemberDefaultEffort,
                                allowedModels = snapshot.MemberAllowedModels ?? []
                            }
                        });
                        return new PureToolResult(call.Id, true, payload);
                    }
                    case "context":
                    {
                        var sample = log.InspectContext(live: true);
                        var threshold = compactionThreshold?.Invoke() ?? 0.85;
                        var capacity = sample.Request?.CapacityTokens;
                        long? compactionTarget = capacity is > 0 ? (long)Math.Floor(capacity.Value * threshold) : null;
                        long? tokensUntilCompaction = compactionTarget is { } target && sample.PromptTokens is { } used
                            ? Math.Max(0, target - used)
                            : null;
                        var parts = sample.Request?.Parts?.Select(p => new
                        {
                            key = p.Key,
                            name = p.Name,
                            tokens = p.Tokens,
                        }).ToArray();

                        var payload = JsonSerializer.Serialize(new
                        {
                            generation = sample.Generation ?? log.CurrentGeneration,
                            state = sample.State.ToString(),
                            capacityTokens = capacity,
                            promptTokens = sample.PromptTokens,
                            cachedTokens = sample.CachedTokens,
                            uncachedTokens = sample.UncachedTokens,
                            remainingTokens = sample.RemainingTokens,
                            windowShare = sample.WindowShare,
                            cacheHitRate = sample.HitRate,
                            compactionThreshold = threshold,
                            compactionTargetTokens = compactionTarget,
                            tokensUntilCompaction,
                            eventCount = log.Count,
                            sampleSequence = sample.SampleSequence,
                            reason = sample.State == ContextUsageState.Measured ? null : sample.Reason,
                            parts,
                        });
                        return new PureToolResult(call.Id, true, payload);
                    }
                    case "configure":
                    {
                        if (authority is null || engine is null)
                            return new PureToolResult(call.Id, false, "当前会话未配置内核策略修改入口。");
                        return authority.ApplyConfigure(call.Id, args, engine);
                    }
                    case "tighten_approval":
                    {
                        if (permissions is null)
                            return new PureToolResult(call.Id, false, "当前会话未配置审批控制器。");
                        if (!args.TryGetProperty("level", out var value) || value.ValueKind != JsonValueKind.String ||
                            !Enum.TryParse<ApprovalLevel>(value.GetString()?.Trim(), ignoreCase: true, out var level) || !Enum.IsDefined(level))
                            return new PureToolResult(call.Id, false, "参数 'level' 必须是 Automatic、Rules 或 Human。");
                        if (ApprovalRestriction(engine?.Invoke().Host) is { } reason)
                            return new PureToolResult(call.Id, false, reason);
                        var ok = permissions.Tighten(level);
                        return new PureToolResult(call.Id, ok, ok ? $"当前审批强度：{permissions.Level}" : "模型不能放宽审批。");
                    }
                    default:
                        return new PureToolResult(call.Id, false,
                            $"未知 action '{action}'；支持 inspect / models / context / configure / tighten_approval。");
                }
            });
    }

    private static string? ApprovalRestriction(KernelHost? host)
    {
        // 独立 SDK 可直接签发审批控制器；已绑定身份的会话每次都须重新确认，不回退到过期快照。
        if (host is null || host is { Agent: null, ResolveAgent: null, LabmenCapabilities: null }) return null;
        const string missing = "无法确认当前成员身份，拒绝修改审批档位。";
        AgentIdentity? agent;
        try { agent = host.EffectiveAgent; }
        catch (UnauthorizedAccessException) { return missing; }
        if (!AgentIdentity.IsValid(agent) || host.Agent is { } issued &&
            (issued.MemberId != agent.MemberId || issued.TeamId != null && issued.TeamId != agent.TeamId))
            return missing;
        return agent.Permissions.EffectiveLocks.Has(AgentPolicyField.Approval)
            ? "审批档位已锁定，仅人类可解锁。" : null;
    }

    private static string MergeInspectModel(string inspectJson, KernelModelSnapshot snapshot)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(inspectJson)?.AsObject();
        if (node is null) return inspectJson;
        node["model"] = JsonSerializer.SerializeToNode(new
        {
            currentModel = snapshot.CurrentModel,
            thinkingLevel = snapshot.ThinkingLevel,
            provider = snapshot.Provider,
            api = snapshot.Api,
            availableModels = snapshot.AvailableModels
        });
        return node.ToJsonString();
    }
}
