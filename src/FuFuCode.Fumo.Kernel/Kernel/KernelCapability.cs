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
        "查询或调整会话内核与权限（默认 inspect）：inspect 查状态；models 查模型/档位；context 查上下文预算；permissions / search 查全量开放权限（含默认值/schema/locked/bound/layer/setBy/风险建议）；get 查单项详情；set / set_permission 按三闸门与范围锁规则改未锁权限；lock 在当前会话自锁或收窄范围锁（只紧不可解）；configure 按授权改参；tighten_approval 单向收紧审批。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["inspect","models","context","permissions","get","search","set_permission","set","lock","configure","tighten_approval"],"description":"操作（默认 inspect）：inspect | models | context | permissions | get | search | set_permission | set | lock | configure | tighten_approval"},"key":{"type":"string","description":"[permissions / search / get] 键或关键字过滤；[set_permission / set / lock] 目标权限键"},"category":{"type":"string","description":"[permissions / search] 按分类过滤（session/fumo/security/team/ext/agent/ui）"},"setting":{"type":"string","enum":["timeout","skip_writes_after_failure","compaction_threshold","renderer"],"description":"[configure] 目标项"},"id":{"type":"string","description":"[configure:timeout] 在途工具调用 ID"},"value":{"description":"[configure / set_permission / set] 目标新值（布尔、整数、小数、字符串或数组）"},"bound":{"type":"object","description":"[lock] 可选范围锁边界（仅支持 minimum / maximum / enum）；省略表示硬锁"},"level":{"type":"string","enum":["Automatic","Rules","Human"],"description":"[tighten_approval] 更严格的审批档位"}}}""");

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
            return raw.Trim().ToLowerInvariant() is "inspect" or "models" or "context" or "permissions" or "get" or "search";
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
        Func<KernelModelSnapshot?>? models = null,
        IPermissionGovernance? governance = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        return new(
            CapabilityDescriptor.Meta(Definition, ToolEffect.Session) with
            {
                MaxResultChars = MaxResultChars,
                IsReadOnlyCall = IsReadOnlyCall,
                CustomClaim = static (call, _) => IsReadOnlyCall(call)
                    ? new("session", ResourceAccess.Read)
                    : new("session", ResourceAccess.Exclusive),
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
                        return new PureToolResult(call.Id, false, "参数 'action' 必须是字符串（inspect / models / context / permissions / set_permission / lock / configure / tighten_approval）。");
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
                        var approvalLocked = permissions?.Locked == true
                            || governance?.FindEntry("session.approval")?.Locked == true
                            || ApprovalRestriction(TryHost(engine)) is not null;
                        if (scripts is not null)
                        {
                            var rawScriptsJson = await scripts.InspectJsonAsync(ct).ConfigureAwait(false);
                            return new PureToolResult(call.Id, true, MergeInspectExtras(rawScriptsJson, modelSnapshot, approvalLocked));
                        }
                        var sample = log.InspectContext();
                        var payload = JsonSerializer.Serialize(new
                        {
                            generation = log.CurrentGeneration,
                            approval = permissions?.Level.ToString(),
                            approvalLocked,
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
                    case "permissions":
                    case "search":
                    {
                        var entries = governance?.ListEntries() ?? BuildFallbackEntries(permissions, authority, models?.Invoke(), TryHost(engine));
                        var keyFilter = args.TryGetProperty("key", out var kElem) && kElem.ValueKind == JsonValueKind.String
                            ? kElem.GetString()?.Trim() : null;
                        var catFilter = args.TryGetProperty("category", out var cElem) && cElem.ValueKind == JsonValueKind.String
                            ? cElem.GetString()?.Trim() : null;
                        var filtered = entries.Where(e =>
                            e.ModelExposed &&
                            (string.IsNullOrWhiteSpace(catFilter) || string.Equals(e.Category, catFilter, StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrWhiteSpace(keyFilter) ||
                             e.Key.Contains(keyFilter, StringComparison.OrdinalIgnoreCase) ||
                             e.Label.Contains(keyFilter, StringComparison.OrdinalIgnoreCase) ||
                             (e.Description?.Contains(keyFilter, StringComparison.OrdinalIgnoreCase) ?? false))).ToArray();
                        var resultJson = JsonSerializer.Serialize(new
                        {
                            total = entries.Count(e => e.ModelExposed),
                            lockedCount = entries.Count(e => e.ModelExposed && e.Locked),
                            categories = entries.Where(e => e.ModelExposed).Select(e => e.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                            entries = filtered.Select(FormatPolicyEntry)
                        });
                        return new PureToolResult(call.Id, true, resultJson);
                    }
                    case "get":
                    {
                        if (!args.TryGetProperty("key", out var keyElem) || keyElem.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(keyElem.GetString()))
                            return new PureToolResult(call.Id, false, "get 需要非空字符串参数 'key'。");
                        var rawKey = keyElem.GetString()!.Trim();
                        var found = governance is not null
                            ? governance.FindEntry(rawKey)
                            : BuildFallbackEntries(permissions, authority, models?.Invoke(), TryHost(engine))
                                .FirstOrDefault(e => string.Equals(e.Key, rawKey, StringComparison.OrdinalIgnoreCase));
                        if (found is null || !found.ModelExposed)
                            return new PureToolResult(call.Id, false, $"未知或未对模型开放的权限键：'{rawKey}'。");
                        return new PureToolResult(call.Id, true, JsonSerializer.Serialize(new
                        {
                            ok = true,
                            entry = FormatPolicyEntry(found)
                        }));
                    }
                    case "set_permission":
                    case "set":
                    {
                        if (!args.TryGetProperty("key", out var keyElem) || keyElem.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(keyElem.GetString()))
                            return new PureToolResult(call.Id, false, "set_permission 需要非空字符串参数 'key'。");
                        if (!args.TryGetProperty("value", out var valElem))
                            return new PureToolResult(call.Id, false, "set_permission 需要参数 'value'。");
                        var targetKey = keyElem.GetString()!.Trim();
                        if ((string.Equals(targetKey, "session.approval", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(targetKey, "approval.level", StringComparison.OrdinalIgnoreCase)) &&
                            ApprovalRestriction(TryHost(engine)) is { } lockReason)
                            return new PureToolResult(call.Id, false, lockReason);
                        var result = governance is not null
                            ? governance.SetValue(targetKey, valElem, human: false)
                            : SetFallbackPermission(targetKey, valElem, permissions);
                        var responseJson = JsonSerializer.Serialize(new
                        {
                            ok = result.Success,
                            message = result.Message,
                            entry = result.Entry is null ? null : FormatPolicyEntry(result.Entry)
                        });
                        return new PureToolResult(call.Id, result.Success, responseJson);
                    }
                    case "lock":
                    {
                        if (!args.TryGetProperty("key", out var keyElem) || keyElem.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(keyElem.GetString()))
                            return new PureToolResult(call.Id, false, "lock 需要非空字符串参数 'key'。");
                        JsonElement? boundElem = null;
                        if (args.TryGetProperty("bound", out var rawBound) && rawBound.ValueKind != JsonValueKind.Null)
                        {
                            if (rawBound.ValueKind != JsonValueKind.Object)
                                return new PureToolResult(call.Id, false, "参数 'bound' 必须是 JSON 对象（支持 minimum / maximum / enum）。");
                            boundElem = rawBound.Clone();
                        }
                        var targetKey = keyElem.GetString()!.Trim();
                        var result = governance is not null
                            ? governance.LockByModel(targetKey, boundElem)
                            : LockFallbackPermission(targetKey, boundElem, permissions);
                        var responseJson = JsonSerializer.Serialize(new
                        {
                            ok = result.Success,
                            message = result.Message,
                            entry = result.Entry is null ? null : FormatPolicyEntry(result.Entry)
                        });
                        return new PureToolResult(call.Id, result.Success, responseJson);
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
                        if (permissions.Locked)
                            return new PureToolResult(call.Id, false, "审批档位已锁定，仅人类可解锁。");
                        if (ApprovalRestriction(TryHost(engine)) is { } reason)
                            return new PureToolResult(call.Id, false, reason);
                        if (level < permissions.Level)
                            return new PureToolResult(call.Id, false, "模型不能放宽审批。");
                        if (governance is not null)
                        {
                            var res = governance.SetValue("session.approval", JsonSerializer.SerializeToElement(level.ToString()), human: false);
                            return new PureToolResult(call.Id, res.Success, res.Success ? $"当前审批强度：{permissions.Level}" : res.Message);
                        }
                        var ok = permissions.Tighten(level);
                        return new PureToolResult(call.Id, ok, ok ? $"当前审批强度：{permissions.Level}" : "模型不能放宽审批。");
                    }
                    default:
                        return new PureToolResult(call.Id, false,
                            $"未知 action '{action}'；支持 inspect / models / context / permissions / get / search / set_permission / set / lock / configure / tighten_approval。");
                }
            });
    }

    private static object FormatPolicyEntry(PolicyEntry e) => new
    {
        key = e.Key,
        category = e.Category,
        kind = e.Kind,
        label = e.Label,
        value = e.Value,
        prefill = e.Prefill,
        locked = e.Locked,
        bound = e.Bound,
        layer = e.LockLayer,
        setBy = e.LockSetBy,
        apply = e.Apply.ToString(),
        promptVisible = e.PromptVisible,
        advisory = e.Advisory.ToString(),
        allowed = e.Allowed,
        schema = e.Schema,
        description = e.Description
    };

    private static KernelHost? TryHost(Func<PureCSharpAgentEngine>? engine)
    {
        if (engine is null) return null;
        try { return engine().Host; }
        catch (InvalidOperationException) { return null; }
    }

    private static IReadOnlyList<PolicyEntry> BuildFallbackEntries(IKernelPermissions? permissions, ModelAuthority? authority,
        KernelModelSnapshot? snapshot, KernelHost? host)
    {
        var list = new List<PolicyEntry>(3);
        if (permissions is not null)
        {
            var locked = permissions.Locked || ApprovalRestriction(host) is not null;
            var min = (permissions as KernelPermissions)?.Minimum ?? ApprovalLevel.Full;
            var allowedLevels = Enum.GetValues<ApprovalLevel>().Where(lv => lv >= min).Select(lv => lv.ToString()).ToArray();
            JsonElement? bound = locked ? null : JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["enum"] = allowedLevels });
            var layer = permissions.Locked ? "session" : ApprovalRestriction(host) is not null ? "agent" : min > ApprovalLevel.Full ? "host" : null;
            var setBy = locked ? "human" : min > ApprovalLevel.Full ? "host" : null;
            list.Add(new("session.approval", "session", "会话审批档位", permissions.Level.ToString(),
                ApprovalLevel.Full.ToString(), true, true, locked, PolicyAdvisory.AskHuman,
                "控制工具执行前的人工确认强度（Full / Automatic / Rules / Human）", string.Join(", ", allowedLevels),
                bound, layer, setBy));
        }
        if (authority is not null)
        {
            list.Add(new("fumo.model-grants", "fumo", "内核能力授权", authority.Effective.ToString(),
                ModelGrant.All.ToString(), true, false, true, PolicyAdvisory.ExplicitInstructionOnly,
                "未挂载统一治理目录时只读展示当前有效 ModelGrant 掩码"));
        }
        if (snapshot is not null)
        {
            list.Add(new("fumo.dispatch.allowed-models", "team", "团队允许模型白名单", snapshot.MemberAllowedModels ?? [],
                Array.Empty<string>(), true, false, true, PolicyAdvisory.Risky,
                "团队成员可选模型白名单（空列表表示不限）"));
        }
        return list;
    }

    private static PolicyMutationResult SetFallbackPermission(string key, JsonElement value, IKernelPermissions? permissions)
    {
        if (!string.Equals(key, "session.approval", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(key, "approval.level", StringComparison.OrdinalIgnoreCase))
            return new(false, $"当前精简 SDK 会话未挂载权限 '{key}' 的修改器。");
        if (permissions is null)
            return new(false, "当前会话未配置审批控制器。");
        if (value.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<ApprovalLevel>(value.GetString()?.Trim(), ignoreCase: true, out var level) ||
            !Enum.IsDefined(level))
            return new(false, "session.approval 的 value 必须为 Full、Automatic、Rules 或 Human。");
        if (!permissions.TrySetByModel(level, out var error))
            return new(false, error ?? "修改审批档位失败。");
        var entry = new PolicyEntry("session.approval", "session", "会话审批档位", permissions.Level.ToString(),
            ApprovalLevel.Full.ToString(), true, true, permissions.Locked, PolicyAdvisory.AskHuman,
            "控制工具执行前的人工确认强度（Full / Automatic / Rules / Human）", "Full, Automatic, Rules, Human");
        return new(true, $"当前审批档位已更新为 {permissions.Level}。", entry);
    }

    private static PolicyMutationResult LockFallbackPermission(string key, JsonElement? bound, IKernelPermissions? permissions)
    {
        if (!string.Equals(key, "session.approval", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(key, "approval.level", StringComparison.OrdinalIgnoreCase))
            return new(false, $"当前精简 SDK 会话未挂载权限 '{key}' 的自锁控制器。");
        if (permissions is not KernelPermissions kp)
            return new(false, "当前会话未配置可自锁的审批控制器。");
        if (bound is not null)
            return new(false, "当前精简 SDK 会话不支持对 session.approval 设置范围锁。");
        if (kp.Locked)
            return new(false, "审批档位已锁定。");
        kp.SetLocked(true);
        var entry = new PolicyEntry("session.approval", "session", "会话审批档位", kp.Level.ToString(),
            ApprovalLevel.Full.ToString(), true, true, true, PolicyAdvisory.AskHuman,
            "控制工具执行前的人工确认强度（Full / Automatic / Rules / Human）", "Full, Automatic, Rules, Human",
            null, "session", "model");
        return new(true, "已在当前会话锁定 session.approval。", entry);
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

    private static string MergeInspectExtras(string inspectJson, KernelModelSnapshot? snapshot, bool approvalLocked)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(inspectJson)?.AsObject();
        if (node is null) return inspectJson;
        node["approvalLocked"] = approvalLocked;
        if (snapshot is not null)
        {
            node["model"] = JsonSerializer.SerializeToNode(new
            {
                currentModel = snapshot.CurrentModel,
                thinkingLevel = snapshot.ThinkingLevel,
                provider = snapshot.Provider,
                api = snapshot.Api,
                availableModels = snapshot.AvailableModels
            });
        }
        return node.ToJsonString();
    }
}
