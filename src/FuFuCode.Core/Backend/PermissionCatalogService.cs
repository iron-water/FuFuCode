using System.Text;
using System.Text.Json;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 全机权限「前哨 + 三闸门 + 后哨」与两锁模型的单一事实治理服务：
/// 汇聚会话审批档位、FUMO 内核参数、安全中心规则、模型授权、团队协作策略、团队回报与已挂载扩展，
/// 统一通过 <see cref="IPermissionLocks"/>（<c>locks.json</c> + 项目层 + 会话自锁）裁决并向 <c>kernel</c> 元工具与系统提示词暴露。
/// </summary>
public sealed class PermissionCatalogService : IPermissionGovernance
{
    private readonly AppSettingsStore _settings;
    private readonly SecurityPolicyStore _security;
    private readonly KernelHost? _host;
    private readonly string _projectRoot;
    private readonly ExtensionRuntime? _extensions;
    private readonly Func<bool>? _projectTrusted;
    private readonly Func<ApprovalLevel, string?>? _syncSessionApproval;
    private readonly IPermissionLocks _locks;
    private readonly SessionLockTracker? _sessionLocks;
    private readonly Func<bool>? _isPlanMode;

    public PermissionCatalogService(
        AppSettingsStore settings,
        SecurityPolicyStore security,
        KernelHost? host,
        string projectRoot,
        ExtensionRuntime? extensions = null,
        Func<bool>? projectTrusted = null,
        Func<ApprovalLevel, string?>? syncSessionApproval = null,
        IPermissionLocks? locks = null,
        SessionLockTracker? sessionLocks = null,
        Func<bool>? isPlanMode = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _host = host;
        _projectRoot = Path.GetFullPath(projectRoot);
        _extensions = extensions;
        _projectTrusted = projectTrusted;
        _syncSessionApproval = syncSessionApproval;
        _locks = locks ?? new PermissionLockStore(settings.DataRoot, _projectRoot);
        _sessionLocks = sessionLocks;
        _isPlanMode = isPlanMode;
    }

    public IPermissionLocks Locks => _locks;

    private AgentIdentity? CurrentAgent()
    {
        if (_host is null) return null;
        try { return _host.ResolveAgent is null ? _host.Agent : _host.ResolveAgent(); }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsSubordinate(AgentIdentity? agent) =>
        agent is { OperatorChain.Count: > 0 };

    private bool IsKnownExtension(string extensionId) =>
        _extensions is null || _extensions.Catalog.Find(extensionId) is not null;

    private PermissionLockResolution ResolveLock(string canonicalKey) =>
        _locks.Resolve(canonicalKey, _sessionLocks?.Get(canonicalKey));

    private static (bool Locked, JsonElement? Bound, string? Layer, string? SetBy) EvaluateApprovalLock(
        KernelPermissions? permissions, AgentPolicyLocks agentLocks, PermissionLockResolution lockRes)
    {
        var minLevel = permissions?.Minimum ?? ApprovalLevel.Full;
        var ceilingLevels = Enum.GetValues<ApprovalLevel>()
            .Where(l => l >= minLevel)
            .Select(l => l.ToString())
            .ToArray();
        var ceilingBound = JsonSerializer.SerializeToElement(new { @enum = ceilingLevels });

        if (lockRes.IsLocked)
            return (true, ceilingBound, lockRes.Layer, lockRes.SetBy);
        if (permissions?.Locked == true)
            return (true, ceilingBound, "host", "host");
        if (agentLocks.Has(AgentPolicyField.Approval))
            return (true, ceilingBound, "agent", "agent");

        if (lockRes.IsBounded && lockRes.Bound is { } lockBound)
        {
            JsonElement? narrowed;
            try { narrowed = PermissionLockBound.Intersect(ceilingBound, lockBound); }
            catch (ArgumentException) { narrowed = null; }
            if (narrowed is null)
                return (true, null, lockRes.Layer ?? "global", "empty-intersection");
            return (false, narrowed, lockRes.Layer, lockRes.SetBy);
        }

        if (minLevel > ApprovalLevel.Full)
            return (false, ceilingBound, "host", "ceiling");

        return (false, ceilingBound, null, null);
    }

    public IReadOnlyList<PolicyEntry> ListEntries()
    {
        _settings.ReloadIfChanged();
        var app = _settings.Current;
        var fumo = app.Fumo ?? new FumoSettings();
        var fumoDefaults = new FumoSettings();
        var reports = app.EffectiveTeamReports;
        var reportDefaults = new TeamReportSettings();
        var sec = _security.Current;
        var secDefaults = new SecuritySettings();
        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var agentLocks = agent?.Permissions.EffectiveLocks ?? default;
        var grantCeiling = (_host?.GrantCeiling ?? ModelGrant.All) & (agent?.Permissions.ModelGrants ?? ModelGrant.All);
        var entries = new List<PolicyEntry>(64);

        // ── 1. 会话层（闸门 2 = Prompt 对关键项直入首轮提示词） ──
        if (_host is not null)
        {
            var approvalRes = ResolveLock(PermissionKeyRegistry.SessionApproval);
            var (approvalLocked, approvalBound, approvalLayer, approvalSetBy) =
                EvaluateApprovalLock(_host.Permissions, agentLocks, approvalRes);
            var allowedText = approvalBound is { } ab ? PermissionLockBound.Format(ab) : "Full, Automatic, Rules, Human";
            entries.Add(new(
                PermissionKeyRegistry.SessionApproval, "session", "会话审批档位",
                _host.Permissions.Level.ToString(), ApprovalLevel.Full.ToString(),
                ModelExposed: true, PromptVisible: true, Locked: approvalLocked,
                Advisory: PolicyAdvisory.AskHuman,
                Description: "工具执行前的人工审批档位（Full=全自动 / Automatic / Rules / Human）；未锁时可在边界内双向切换",
                Allowed: allowedText,
                Bound: approvalBound,
                LockLayer: approvalLayer,
                LockSetBy: approvalSetBy));
        }

        // ── 2. 安全中心（security.enabled 与 fumo.write-isolation 为 Prompt，其余 Pull） ──
        entries.Add(MakeEntry(SecurityPolicyKeys.SecurityEnabled, "security", "启用安全策略",
            sec.Enabled, secDefaults.Enabled, promptVisible: true, PolicyAdvisory.ExplicitInstructionOnly,
            "安全策略总闸（文件/命令/网络/敏感/注入/审计规则）；关闭后仅保留不可关系统底线", "true / false", subordinate));

        entries.Add(MakeEntry(SecurityPolicyKeys.WriteIsolation, "security", "Windows 写入隔离",
            sec.WriteIsolation, secDefaults.WriteIsolation, promptVisible: true, PolicyAdvisory.ExplicitInstructionOnly,
            SecurityPolicyKeys.IsWriteIsolationSupported
                ? "开启后写入落在影子副本，显式部署后入工作区"
                : "仅支持 Windows，Linux 3.0 不可开启",
            "true / false", subordinate, extraLocked: !SecurityPolicyKeys.IsWriteIsolationSupported, extraSetBy: "platform"));

        entries.Add(MakeEntry(SecurityPolicyKeys.DisableIsolationInFull, "security", "完全权限时关闭隔离",
            sec.DisableIsolationInFullMode, secDefaults.DisableIsolationInFullMode, false, PolicyAdvisory.AskHuman,
            "Full 审批档位下自动免除写入隔离", "true / false", subordinate));

        entries.Add(MakeEntry(SecurityPolicyKeys.WritableRoots, "security", "写入隔离额外可写目录",
            sec.WritableRoots, secDefaults.WritableRoots, false, PolicyAdvisory.AskHuman,
            "工作区外允许隔离沙箱写入的目录清单（完整路径，最多 32 项）",
            "string[] 或分号分隔完整路径", subordinate));

        entries.Add(MakeEntry(SecurityPolicyKeys.SecurityHighRiskCommand, "security", "高危命令风险检测",
            sec.BehaviorReviewEnabled, secDefaults.BehaviorReviewEnabled, false, PolicyAdvisory.ExplicitInstructionOnly,
            "开启安全策略后对 rm/提权/强推等命令要求人工确认", "true / false", subordinate));
        entries.Add(MakeEntry(SecurityPolicyKeys.SecurityInjectionProtection, "security", "注入特征拦截",
            sec.InjectionProtectionEnabled, secDefaults.InjectionProtectionEnabled, false, PolicyAdvisory.ExplicitInstructionOnly,
            "工具输出命中本地提示注入特征时拦截回填", "true / false", subordinate));
        entries.Add(MakeEntry(SecurityPolicyKeys.SecuritySensitiveData, "security", "敏感信息保护",
            sec.SensitiveDataProtectionEnabled, secDefaults.SensitiveDataProtectionEnabled, false, PolicyAdvisory.ExplicitInstructionOnly,
            "对工具输出与外部调用中的凭据进行脱敏或拦截", "true / false", subordinate));
        entries.Add(MakeEntry(SecurityPolicyKeys.SecurityAudit, "security", "记录安全事件",
            sec.AuditEnabled, secDefaults.AuditEnabled, false, PolicyAdvisory.ExplicitInstructionOnly,
            "写入 security-audit.jsonl 安全审计日志", "true / false", subordinate));
        entries.Add(MakeEntry(SecurityPolicyKeys.SecurityRemoteHttp, "security", "明文 HTTP 远程连接",
            sec.RemoteHttpAction.ToString().ToLowerInvariant(), secDefaults.RemoteHttpAction.ToString().ToLowerInvariant(),
            false, PolicyAdvisory.ExplicitInstructionOnly,
            "未命中域名白名单的远程明文 http:// 动作（https 默认 Allow）",
            "allow, ask, deny", subordinate));
        entries.Add(MakeEntry(SecurityPolicyKeys.SecurityLocalHttp, "security", "明文 HTTP 本地连接",
            sec.LocalHttpAction.ToString().ToLowerInvariant(), secDefaults.LocalHttpAction.ToString().ToLowerInvariant(),
            false, PolicyAdvisory.ExplicitInstructionOnly,
            "localhost / 回环地址的明文 http:// 动作",
            "allow, ask, deny", subordinate));

        // 规则集只读自省摘要（避免模型踩中拦截才猜）
        entries.Add(new(
            "security.rules.summary", "security", "规则表摘要",
            new
            {
                fileRules = sec.FileRules.Count,
                commandRules = sec.CommandRules.Count,
                networkRules = sec.NetworkRules.Count,
                blockedPrograms = sec.BlockedPrograms,
            },
            new { fileRules = 0, commandRules = 0, networkRules = 0, blockedPrograms = Array.Empty<string>() },
            ModelExposed: true, PromptVisible: false, Locked: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Description: "安全中心规则清单与禁用程序摘要（细则由人类在安全中心配置）",
            LockLayer: "readonly", LockSetBy: "system"));

        if (_projectTrusted is not null)
        {
            entries.Add(new(
                "project.trusted", "security", "项目信任状态",
                _projectTrusted(), false,
                ModelExposed: true, PromptVisible: false, Locked: true,
                Advisory: PolicyAdvisory.ExplicitInstructionOnly,
                Description: "项目是否已获人类信任（决定能否加载 .fumo/tools、skills、mcp.json、依赖命令）",
                LockLayer: "readonly", LockSetBy: "system"));
        }

        // ── 3. 模型内核能力授权（9 位 ModelGrant：逐键锁，无父锁继承） ──
        var projectGrants = sec.GrantsFor(_projectRoot);
        foreach (var pair in ModelAuthority.Labels)
        {
            var flag = pair.Key;
            var key = "fumo.model-grant." + flag.ToString().ToLowerInvariant();
            var effectiveValue = projectGrants.HasFlag(flag) && grantCeiling.HasFlag(flag);
            var agentOrCeilingLocked = (agentLocks.ModelGrants & flag) != 0 || !grantCeiling.HasFlag(flag);
            var advisory = flag is ModelGrant.SaveProject or ModelGrant.SaveGlobal
                ? PolicyAdvisory.Risky
                : PolicyAdvisory.Safe;
            entries.Add(MakeEntry(key, "fumo", $"模型授权：{pair.Value}",
                effectiveValue, true, false, advisory,
                $"是否允许模型执行「{pair.Value}」", "true / false",
                subordinate, extraLocked: agentOrCeilingLocked,
                extraLayer: (agentLocks.ModelGrants & flag) != 0 ? "agent" : "host",
                extraSetBy: (agentLocks.ModelGrants & flag) != 0 ? "agent" : "ceiling"));
        }

        // ── 4. FUMO 内核高级运行配置（FumoSettings） ──
        entries.Add(MakeEntry("fumo.shell", "fumo", "命令解释器",
            fumo.Shell ?? "auto", "auto", false, PolicyAdvisory.Safe,
            "run_command 默认解释器（auto 按系统顺序自动选）",
            "auto, " + string.Join(", ", CommandShells.All.Select(k => k.Id)), subordinate));
        entries.Add(MakeEntry("fumo.shell-profile", "fumo", "加载 shell 配置文件",
            fumo.LoadShellProfile, fumoDefaults.LoadShellProfile, false, PolicyAdvisory.Safe,
            "执行命令时是否加载用户配置文件（$PROFILE / AutoRun / --login）", "true / false", subordinate));
        entries.Add(MakeEntry("fumo.command-timeout", "fumo", "命令默认超时（秒）",
            fumo.CommandTimeoutSeconds, fumoDefaults.CommandTimeoutSeconds, false, PolicyAdvisory.Safe,
            "run_command 省略 timeout_seconds 时的默认超时秒数",
            $"1..{FumoSettings.MaxCommandTimeoutSeconds}", subordinate));
        entries.Add(MakeEntry("fumo.allow-command-timeout-override", "fumo", "允许模型覆写命令超时",
            fumo.AllowCommandTimeoutOverride, fumoDefaults.AllowCommandTimeoutOverride, false, PolicyAdvisory.Safe,
            "是否允许 run_command 显式传入 timeout_seconds 参数", "true / false", subordinate));
        entries.Add(MakeEntry("fumo.native-web-search", "fumo", "模型原生联网搜索",
            fumo.NativeWebSearch, fumoDefaults.NativeWebSearch, false, PolicyAdvisory.Risky,
            "是否允许通过线协议挂载模型服务端原生联网搜索", "true / false", subordinate));
        entries.Add(MakeEntry(SettingKeys.FumoCheckpoints, "fumo", "工作区检查点模式",
            fumo.EffectiveCheckpoints, fumoDefaults.EffectiveCheckpoints, false, PolicyAdvisory.Risky,
            "工作区检查点护栏模式（auto / on / off）", "auto, on, off", subordinate));
        entries.Add(MakeEntry("fumo.project-doc-max-chars", "fumo", "项目约定字符预算",
            fumo.ProjectDocMaxChars, fumoDefaults.ProjectDocMaxChars, false, PolicyAdvisory.Safe,
            "AGENTS.md / CLAUDE.md / GEMINI.md 注入系统提示词的总字符预算",
            $"1..{FumoSettings.MaxProjectDocMaxChars}", subordinate));
        entries.Add(MakeEntry("fumo.rules-max-chars", "fumo", "RULES.md 字符预算",
            fumo.RulesMaxChars, fumoDefaults.RulesMaxChars, false, PolicyAdvisory.Safe,
            "RULES.md 恒定生效规则注入系统提示词的字符预算",
            $"1..{FumoSettings.MaxRulesMaxChars}", subordinate));

        // ── 5. 团队汇报策略 + 宿主机团队派发边界 ──
        entries.Add(MakeEntry(SettingKeys.TeamCompletionDelivery, "team", "子成员完成汇报",
            reports.EffectiveCompletionDelivery, reportDefaults.EffectiveCompletionDelivery, false, PolicyAdvisory.Safe,
            "子成员结算后如何通知操作者（pull / passive / followup）", "pull, passive, followup", subordinate));
        entries.Add(MakeEntry(SettingKeys.TeamBusyOperatorSend, "team", "忙碌上级收成员消息",
            reports.EffectiveBusyOperatorSend, reportDefaults.EffectiveBusyOperatorSend, false, PolicyAdvisory.Safe,
            "子成员给忙碌上级发 msg(send) 时的投递时机（in_turn / followup）", "in_turn, followup", subordinate));
        entries.Add(MakeEntry(SettingKeys.TeamIdleRootSend, "team", "空闲主会话收成员消息",
            reports.EffectiveIdleRootSend, reportDefaults.EffectiveIdleRootSend, false, PolicyAdvisory.Safe,
            "子成员给空闲根会话发 msg(send) 是否唤醒（passive / wake）", "passive, wake", subordinate));

        var effectiveDispatch = _host is null ? sec.Dispatch : sec.Dispatch.Intersect(_host.Dispatch);
        AddDispatchEntries(entries, effectiveDispatch, agentLocks, subordinate);

        if (agent is not null)
        {
            entries.Add(new(
                "agent.grants", "agent", "当前成员协作授权",
                agent.Permissions.Grants.ToString(), AgentGrants.All.ToString(),
                ModelExposed: true, PromptVisible: false, Locked: true,
                Advisory: PolicyAdvisory.AskHuman,
                Description: "当前身份持有的成员级能力授权位（经 team(policy) 对下属调整）",
                LockLayer: "readonly", LockSetBy: "system"));
            entries.Add(new(
                "agent.edges", "agent", "当前成员通讯边授权",
                agent.Permissions.Edges.ToString(), AgentEdges.All.ToString(),
                ModelExposed: true, PromptVisible: false, Locked: true,
                Advisory: PolicyAdvisory.Risky,
                Description: "当前身份允许的通讯边类型（Operator / Peer / Introduction / Host）",
                LockLayer: "readonly", LockSetBy: "system"));
        }

        // ── 6. 活跃扩展开关（若宿主装配了 ExtensionRuntime） ──
        if (_extensions is not null)
        {
            foreach (var status in _extensions.List())
            {
                if (!status.Offered) continue;
                var advisory = status.Manifest.Category is "tool" or "workspace" or "agent"
                    ? PolicyAdvisory.Risky
                    : PolicyAdvisory.Safe;
                entries.Add(MakeEntry("ext." + status.Id, "ext", $"扩展：{status.Manifest.Name}",
                    status.Enabled, status.Manifest.EnabledByDefault, false, advisory,
                    $"{status.Manifest.Description}（当前阶段：{status.Phase}）", "true / false", subordinate));
            }
        }

        return entries;
    }

    private PolicyEntry MakeEntry(string key, string category, string label, object? val, object? prefill,
        bool promptVisible, PolicyAdvisory advisory, string description, string? allowed,
        bool subordinate, bool extraLocked = false, string? extraLayer = null, string? extraSetBy = null)
    {
        var res = ResolveLock(key);
        var locked = subordinate || res.IsLocked || extraLocked;
        var layer = res.Layer ?? (extraLocked ? (extraLayer ?? "host") : subordinate ? "agent" : null);
        var setBy = res.SetBy ?? (extraLocked ? (extraSetBy ?? "host") : subordinate ? "subordinate" : null);
        var bound = res.IsBounded ? res.Bound : null;
        return new PolicyEntry(key, category, label, val, prefill,
            ModelExposed: true, PromptVisible: promptVisible, Locked: locked,
            Advisory: advisory, Description: description, Allowed: allowed,
            Bound: bound, LockLayer: layer, LockSetBy: setBy);
    }

    private void AddDispatchEntries(List<PolicyEntry> entries, DispatchPolicy eff,
        AgentPolicyLocks locks, bool subordinate)
    {
        var def = DispatchPolicy.Default;
        void Add(string key, string label, object? val, object? prefill, AgentPolicyField lockField,
            PolicyAdvisory advisory, string desc, string? allowed = null)
        {
            var agentLocked = locks.Has(lockField);
            entries.Add(MakeEntry(key, "team", label, val, prefill, false, advisory, desc, allowed,
                subordinate, extraLocked: agentLocked, extraLayer: "agent", extraSetBy: "agent"));
        }

        Add(SecurityPolicyKeys.DispatchEnabled, "允许调集团队成员", eff.Enabled, def.Enabled,
            AgentPolicyField.Enabled, PolicyAdvisory.Risky, "是否允许创建或调集团队成员", "true / false");
        Add(SecurityPolicyKeys.DispatchWorkspaces, "成员允许的工作区形态", SecurityPolicyKeys.FormatWorkspaces(eff.AllowedWorkspaces),
            "all", AgentPolicyField.None, PolicyAdvisory.Risky, "团队成员可用工作区形态掩码", "all, none, shared_ro, shared_rw, worktree");
        Add(SecurityPolicyKeys.DispatchEffects, "成员工具效应上限", SecurityPolicyKeys.FormatEffects(eff.AllowedEffects),
            "all", AgentPolicyField.None, PolicyAdvisory.Risky, "团队成员允许使用的工具效应掩码", "all, none, read, write, execute, network, device, session, unknown");
        Add(SecurityPolicyKeys.DispatchMaxConcurrency, "成员最大并发数", eff.MaxConcurrency, def.MaxConcurrency,
            AgentPolicyField.MaxConcurrency, PolicyAdvisory.Risky, "同一操作者同时活跃子成员上限（null 表示无限制）", "正整数或 null");
        Add(SecurityPolicyKeys.DispatchMaxDepth, "成员最大嵌套深度", eff.MaxDepth, def.MaxDepth,
            AgentPolicyField.MaxDepth, PolicyAdvisory.Risky, "团队最大递归派发深度（null 表示无限制）", "非负整数或 null");
        Add(SecurityPolicyKeys.DispatchMaxBatchSize, "单批最大任务数", eff.MaxBatchSize, def.MaxBatchSize,
            AgentPolicyField.MaxBatchSize, PolicyAdvisory.Safe, "单次 summon tasks[] 最大任务数（null 表示无限制）", "正整数或 null");
        Add(SecurityPolicyKeys.DispatchMaxTurns, "成员轮次上限", eff.MaxTurnsCeiling, def.MaxTurnsCeiling,
            AgentPolicyField.MaxTurnsCeiling, PolicyAdvisory.Safe, "单个成员回合数上限（null 表示无限制）", "正整数或 null");
        Add(SecurityPolicyKeys.DispatchAllowAttach, "允许接入已有会话", eff.AllowAttach, def.AllowAttach,
            AgentPolicyField.AllowAttach, PolicyAdvisory.AskHuman, "是否允许将同项目普通会话接入团队", "true / false");
        Add(SecurityPolicyKeys.DispatchAllowFork, "允许 fork 工作树", eff.AllowFork, def.AllowFork,
            AgentPolicyField.AllowFork, PolicyAdvisory.Risky, "是否允许创建隔离 fork 工作树成员", "true / false");
        Add(SecurityPolicyKeys.DispatchAllowModelOverride, "允许覆写成员模型", eff.AllowModelOverride, def.AllowModelOverride,
            AgentPolicyField.AllowModelOverride, PolicyAdvisory.Safe, "是否允许 summon 指定与上级不同的模型/档位", "true / false");
        Add(SecurityPolicyKeys.DispatchDefaultModel, "默认成员模型", eff.DefaultModel, def.DefaultModel,
            AgentPolicyField.DefaultModel, PolicyAdvisory.Safe, "未显式指定时成员使用的默认模型 ID", "模型 ID 或 null");
        Add(SecurityPolicyKeys.DispatchDefaultEffort, "默认成员推理强度", eff.DefaultEffort, def.DefaultEffort,
            AgentPolicyField.DefaultEffort, PolicyAdvisory.Safe, "未显式指定时成员使用的默认推理档位", "off, low, medium, high, xhigh, max 或 null");
        Add(SecurityPolicyKeys.DispatchAllowedModels, "成员允许模型白名单", eff.AllowedModels, def.AllowedModels,
            AgentPolicyField.AllowedModels, PolicyAdvisory.Risky, "非空时仅允许匹配清单的通配模型", "string[]（空表示不限）");
        Add(SecurityPolicyKeys.DispatchAllowSkills, "成员可使用技能", eff.AllowSkills, def.AllowSkills,
            AgentPolicyField.AllowSkills, PolicyAdvisory.Risky, "是否允许团队成员调用 skill", "true / false");
        Add(SecurityPolicyKeys.DispatchAllowMcp, "成员可使用 MCP", eff.AllowMcp, def.AllowMcp,
            AgentPolicyField.AllowMcp, PolicyAdvisory.Risky, "是否允许团队成员调用 mcp", "true / false");
        Add(SecurityPolicyKeys.DispatchAllowScripts, "成员可使用动态脚本", eff.AllowScripts, def.AllowScripts,
            AgentPolicyField.AllowScripts, PolicyAdvisory.Risky, "是否允许团队成员调用或挂载 script", "true / false");
        Add(SecurityPolicyKeys.DispatchAllowExtensions, "成员可使用扩展工具", eff.AllowExtensions, def.AllowExtensions,
            AgentPolicyField.AllowExtensions, PolicyAdvisory.Risky, "是否允许团队成员使用已激活扩展工具", "true / false");
    }

    public PolicyEntry? FindEntry(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var canonical = PermissionKeyRegistry.TryCanonicalize(key, IsKnownExtension)
                        ?? SecurityPolicyKeys.CanonicalKey(key);
        return ListEntries().FirstOrDefault(e =>
            string.Equals(e.Key, key.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    public PolicyMutationResult SetValue(string key, JsonElement value, bool human = false)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "权限键不能为空。");
        if (!PermissionKeyRegistry.TryResolve(key, out var keyDef, IsKnownExtension))
            return new(false, $"未知或未对模型开放的权限键：'{key}'。");

        if (human && string.Equals(keyDef.Key, SecurityPolicyKeys.ModelGrants, StringComparison.OrdinalIgnoreCase))
        {
            try { return SetSecurityKey(keyDef.Key, value, human: true); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or FormatException)
            { return new(false, ex.Message); }
        }

        var entry = FindEntry(keyDef.Key);
        if (entry is null || (!human && !entry.ModelExposed))
            return new(false, $"未知或未对模型开放的权限键：'{key}'。");

        var agent = CurrentAgent();
        if (!human)
        {
            var lockRes = ResolveLock(entry.Key);
            if (entry.Locked || lockRes.IsLocked)
            {
                var source = FormatLockSource(lockRes.Layer ?? entry.LockLayer, lockRes.SetBy ?? entry.LockSetBy);
                return new(false, $"权限 '{entry.Key}' 已锁定{source}，仅人类可解锁。");
            }
            if (IsSubordinate(agent) && !string.Equals(entry.Key, PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
                return new(false, "团队子成员不能修改宿主机全局权限；请由根会话调整或通过上级经 team(policy) 调整成员授权。");
            if (lockRes.IsBounded && lockRes.Bound is { } bound && !PermissionLockBound.Allows(bound, value))
            {
                return new(false,
                    $"权限 '{entry.Key}' 的值超出范围锁边界（允许：{PermissionLockBound.Format(bound)}，来源：{lockRes.Layer}/{lockRes.SetBy}）。");
            }
            if (entry.Bound is { } entryBound && !PermissionLockBound.Allows(entryBound, value))
            {
                return new(false,
                    $"权限 '{entry.Key}' 的值超出允许范围（允许：{PermissionLockBound.Format(entryBound)}{FormatLockSource(entry.LockLayer, entry.LockSetBy)}）。");
            }
        }

        try
        {
            if (string.Equals(entry.Key, PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
                return SetSessionApproval(value, human);

            if (entry.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase))
                return SetExtensionState(entry, value, human);

            if (SecurityPolicyKeys.IsKnown(entry.Key))
                return SetSecurityKey(entry.Key, value, human);

            if (entry.Key is SettingKeys.TeamCompletionDelivery or SettingKeys.TeamBusyOperatorSend or SettingKeys.TeamIdleRootSend)
                return SetTeamReportKey(entry.Key, value);

            return SetFumoKey(entry.Key, value);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return new(false, ex.Message);
        }
    }

    public PolicyMutationResult LockByModel(string key, JsonElement? bound = null)
    {
        if (_sessionLocks is null)
            return new(false, "当前会话未配置事件日志，无法写入会话自锁。");
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "锁定的权限键不能为空。");
        if (!PermissionKeyRegistry.TryResolve(key, out var def, IsKnownExtension) || !def.ModelExposed)
            return new(false, $"未知或未对模型开放的权限键：'{key}'。");
        if (!def.Lockable)
            return new(false, $"权限 '{def.Key}' 为只读项，不支持上锁。");

        var agent = CurrentAgent();
        if (IsSubordinate(agent) && !string.Equals(def.Key, PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
            return new(false, "团队子成员只能在当前会话收紧 session.approval。");

        var entry = FindEntry(def.Key);
        if (entry is null)
            return new(false, $"当前会话不存在权限 '{def.Key}'。");

        var currentRes = ResolveLock(def.Key);
        if (currentRes.IsLocked || entry.Locked)
        {
            var source = FormatLockSource(currentRes.Layer ?? entry.LockLayer, currentRes.SetBy ?? entry.LockSetBy);
            return new(false, $"权限 '{def.Key}' 已锁定{source}，模型不能修改锁的归属。");
        }

        if (bound is { } incomingBound && incomingBound.ValueKind != JsonValueKind.Null && incomingBound.ValueKind != JsonValueKind.Undefined)
        {
            JsonElement? narrowed;
            try
            {
                var priorBound = entry.Bound ?? (currentRes.IsBounded ? currentRes.Bound : null);
                if (priorBound is { } prior)
                    PermissionLockBound.EnsureNotWidening(prior, incomingBound);
                narrowed = PermissionLockBound.Intersect(priorBound, incomingBound);
            }
            catch (ArgumentException ex)
            {
                return new(false, ex.Message);
            }
            if (narrowed is null)
                return new(false, "范围锁与现有边界交集为空，无法收窄。");

            var currentJson = JsonSerializer.SerializeToElement(entry.Value);
            if (!PermissionLockBound.Allows(narrowed.Value, currentJson))
                return new(false, "范围锁边界必须包含当前生效值。");

            _sessionLocks.AppendModelLock(def.Key, PermissionLockState.Bounded, narrowed);
            return new(true, $"已在当前会话收窄 '{def.Key}' 的范围锁（{PermissionLockBound.Format(narrowed.Value)}）。", FindEntry(def.Key));
        }

        _sessionLocks.AppendModelLock(def.Key, PermissionLockState.Locked, null);
        return new(true, $"已在当前会话锁定 '{def.Key}'。", FindEntry(def.Key));
    }

    public string BuildPromptSummary()
    {
        var planMode = _isPlanMode?.Invoke() == true;
        var sec = _security.Current;
        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var agentLocks = agent?.Permissions.EffectiveLocks ?? default;

        var level = _host?.Permissions.Level ?? ApprovalLevel.Full;
        var minLevel = _host?.Permissions.Minimum ?? ApprovalLevel.Full;
        var approvalRes = ResolveLock(PermissionKeyRegistry.SessionApproval);
        var (approvalLocked, approvalBound, approvalLayer, approvalSetBy) =
            EvaluateApprovalLock(_host?.Permissions, agentLocks, approvalRes);

        var isolationOn = sec.WriteIsolation &&
                          !(sec.DisableIsolationInFullMode && level == ApprovalLevel.Full);
        var isoRes = ResolveLock(SecurityPolicyKeys.WriteIsolation);
        var isoLocked = subordinate || isoRes.IsLocked || !SecurityPolicyKeys.IsWriteIsolationSupported;
        var isoLayer = isoRes.Layer ?? (!SecurityPolicyKeys.IsWriteIsolationSupported ? "host" : subordinate ? "agent" : null);
        var isoSetBy = isoRes.SetBy ?? (!SecurityPolicyKeys.IsWriteIsolationSupported ? "platform" : subordinate ? "subordinate" : null);

        var secRes = ResolveLock(SecurityPolicyKeys.SecurityEnabled);
        var secLocked = subordinate || secRes.IsLocked;
        var secLayer = secRes.Layer ?? (subordinate ? "agent" : null);
        var secSetBy = secRes.SetBy ?? (subordinate ? "subordinate" : null);

        var sb = new StringBuilder();
        sb.AppendLine("## 权限与模式");
        sb.AppendLine(planMode
            ? "- 模式：Plan（只读探索。只提供读取与分析工具，没有写入、编辑或命令执行工具）"
            : "- 模式：常规（可读写与执行）");

        var approvalLockText = approvalLocked
            ? $"已锁定{FormatLockSource(approvalLayer, approvalSetBy)}，仅人类可解锁"
            : "未锁定";
        var rangeText = FormatApprovalRange(minLevel, approvalBound);
        sb.AppendLine($"- 审批：{DescribeApprovalLevel(level)}（{approvalLockText}；会话审批档位，可调范围：{rangeText}）");

        var isoLockText = isoLocked ? $"已锁定{FormatLockSource(isoLayer, isoSetBy)}" : "未锁定";
        sb.AppendLine(isolationOn
            ? $"- 写入隔离：开启（{isoLockText}；Windows 写入隔离）。写入落在影子副本，需显式部署才落到工作区"
            : $"- 写入隔离：关闭（{isoLockText}；Windows 写入隔离）");

        var secLockText = secLocked ? $"已锁定{FormatLockSource(secLayer, secSetBy)}" : "未锁定";
        sb.AppendLine($"- 安全策略：{(sec.Enabled ? "开启" : "关闭")}（{secLockText}；启用安全策略）");

        if (HostElevation.IsCurrentProcessElevated())
            sb.AppendLine("- 宿主机进程权限：管理员/root（命令行调用将继承系统高权限）");

        sb.Append("- 权限规则（三闸门）：开放权限可通过 `kernel(action=\"permissions\")` 查看当前值、默认值、locked、可调范围（bound）与风险建议；未锁项可在边界内通过 `kernel(action=\"set_permission\")`（本会话/全局）或 `team(action=\"policy\")`（空闲下属）调整，也可通过 `kernel(action=\"lock\")` 在本会话收紧自锁；已锁项仅人类可解锁。本段为换代快照，实时锁态以 `kernel(action=\"permissions\")` 为准。");
        return sb.ToString();
    }

    private static string FormatApprovalRange(ApprovalLevel minLevel, JsonElement? bound)
    {
        if (bound is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("enum", out var choices) && choices.ValueKind == JsonValueKind.Array)
        {
            var items = choices.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
            if (items.Length == 1) return items[0];
            if (items.Length >= 2)
            {
                var contiguous = Enum.GetValues<ApprovalLevel>()
                    .Where(l => l >= minLevel)
                    .Select(l => l.ToString())
                    .SequenceEqual(items, StringComparer.OrdinalIgnoreCase);
                return contiguous ? $"{items[0]}…{items[^1]}" : string.Join(", ", items);
            }
        }
        return $"{minLevel}…{ApprovalLevel.Human}";
    }

    internal static string DescribeApprovalLevel(ApprovalLevel level) => level switch
    {
        ApprovalLevel.Full => "Full（已完全授权，无需逐次请求许可）",
        ApprovalLevel.Automatic => "Automatic（低风险操作直接执行，高风险仍需确认）",
        ApprovalLevel.Rules => "Rules（按规则表放行，未命中规则时需确认）",
        ApprovalLevel.Human => "Human（每次执行前都需要人类确认）",
        _ => level.ToString(),
    };

    private static string FormatLockSource(string? layer, string? setBy)
    {
        if (string.IsNullOrWhiteSpace(layer) && string.IsNullOrWhiteSpace(setBy)) return "";
        if (string.IsNullOrWhiteSpace(setBy)) return $"（来源：{layer}）";
        if (string.IsNullOrWhiteSpace(layer)) return $"（来源：{setBy}）";
        return $"（来源：{layer}/{setBy}）";
    }

    private PolicyMutationResult SetSessionApproval(JsonElement value, bool human)
    {
        if (value.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<ApprovalLevel>(value.GetString()?.Trim(), ignoreCase: true, out var level) ||
            !Enum.IsDefined(level))
            return new(false, "session.approval 的 value 必须为 Full、Automatic、Rules 或 Human。");

        if (_host is null)
            return new(false, "当前没有运行中的会话，会话审批档位只能在会话内修改。");
        if (!human)
        {
            var agent = CurrentAgent();
            if (agent is not null && agent.Permissions.EffectiveLocks.Has(AgentPolicyField.Approval))
                return new(false, "审批档位已锁定，仅人类可解锁。");
            if (!_host.Permissions.TrySetByModel(level, out var error))
                return new(false, error ?? "修改审批档位失败。");
        }
        else
        {
            _host.Permissions.SetByHost(level);
        }

        var syncError = _syncSessionApproval?.Invoke(level);
        if (!string.IsNullOrEmpty(syncError))
            return new(false, syncError);

        return new(true, $"当前会话审批档位已更新为 {_host.Permissions.Level}。", FindEntry(PermissionKeyRegistry.SessionApproval));
    }

    private PolicyMutationResult SetExtensionState(PolicyEntry entry, JsonElement value, bool human)
    {
        if (_extensions is null)
            return new(false, "当前会话未挂载扩展运行时，无法切换扩展状态。");
        var id = entry.Key["ext.".Length..];
        var enabled = ReadBool(value, entry.Key);
        _extensions.State.SetEnabled(id, enabled, byModel: !human);
        _ = _extensions.ReloadStateAsync(CancellationToken.None);
        return new(true, $"扩展 {id} 已{(enabled ? "启用" : "停用")}。", FindEntry(entry.Key));
    }

    private PolicyMutationResult SetSecurityKey(string canonical, JsonElement value, bool human)
    {
        var raw = FormatJsonValue(value);
        ModelGrant beforeGrants = default;
        ModelGrant afterGrants = default;
        _security.Update(before =>
        {
            beforeGrants = before.ModelGrants;
            var next = SecurityPolicyKeys.Apply(before, canonical, raw);
            afterGrants = next.ModelGrants;
            return next;
        });
        if (human)
            PermissionLockStore.LockRevokedModelGrants(_locks, beforeGrants, afterGrants);
        return new(true, $"安全/内核策略 '{canonical}' 已更新。", FindEntry(canonical));
    }

    private PolicyMutationResult SetTeamReportKey(string key, JsonElement value)
    {
        var raw = FormatJsonValue(value);
        _settings.Update(before =>
        {
            var reports = before.EffectiveTeamReports;
            var next = key switch
            {
                SettingKeys.TeamCompletionDelivery => reports with
                {
                    CompletionDelivery = raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                        ? TeamReportSettings.DeliveryPull
                        : TeamReportSettings.NormalizeCompletionDelivery(raw)
                },
                SettingKeys.TeamBusyOperatorSend => reports with
                {
                    BusyOperatorSend = raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                        ? TeamReportSettings.SendInTurn
                        : TeamReportSettings.NormalizeBusyOperatorSend(raw)
                },
                SettingKeys.TeamIdleRootSend => reports with
                {
                    IdleRootSend = raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                        ? TeamReportSettings.IdleRootPassive
                        : TeamReportSettings.NormalizeIdleRootSend(raw)
                },
                _ => throw new ArgumentException($"未知团队汇报设置：{key}")
            };
            return before with { TeamReports = next == new TeamReportSettings() ? null : next };
        });
        return new(true, $"团队策略 '{key}' 已更新。", FindEntry(key));
    }

    private PolicyMutationResult SetFumoKey(string key, JsonElement value)
    {
        var canonical = key.Trim().ToLowerInvariant();
        _settings.Update(before =>
        {
            var fumo = before.Fumo ?? new FumoSettings();
            var raw = FormatJsonValue(value);
            var next = canonical switch
            {
                "fumo.shell" => fumo with
                {
                    Shell = string.IsNullOrWhiteSpace(raw) || raw.Equals("auto", StringComparison.OrdinalIgnoreCase) || raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : CommandShells.Find(raw.Trim())?.Id ?? throw new ArgumentException($"未知命令解释器：{raw}")
                },
                "fumo.shell-profile" => fumo with { LoadShellProfile = SecurityPolicyKeys.ParseBool(raw, canonical) },
                "fumo.command-timeout" => fumo with
                {
                    CommandTimeoutSeconds = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, canonical, 1, FumoSettings.MaxCommandTimeoutSeconds)
                        ?? FumoSettings.DefaultCommandTimeoutSeconds
                },
                "fumo.allow-command-timeout-override" => fumo with { AllowCommandTimeoutOverride = SecurityPolicyKeys.ParseBool(raw, canonical) },
                "fumo.native-web-search" => fumo with { NativeWebSearch = SecurityPolicyKeys.ParseBool(raw, canonical) },
                SettingKeys.FumoCheckpoints => fumo with
                {
                    Checkpoints = string.IsNullOrWhiteSpace(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                        ? FumoSettings.CheckpointsAuto
                        : FumoSettings.NormalizeCheckpointsMode(raw)
                },
                "fumo.project-doc-max-chars" => fumo with
                {
                    ProjectDocMaxChars = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, canonical, 1000, FumoSettings.MaxProjectDocMaxChars)
                        ?? FumoSettings.DefaultProjectDocMaxChars
                },
                "fumo.rules-max-chars" => fumo with
                {
                    RulesMaxChars = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, canonical, 500, FumoSettings.MaxRulesMaxChars)
                        ?? FumoSettings.DefaultRulesMaxChars
                },
                _ => throw new ArgumentException($"未知或只读的权限键：'{key}'。")
            };
            return before with { Fumo = next == new FumoSettings() ? null : next };
        });
        return new(true, $"FUMO 设置 '{canonical}' 已更新。", FindEntry(canonical));
    }

    private static bool ReadBool(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => SecurityPolicyKeys.ParseBool(value.GetString()!, key),
        _ => throw new ArgumentException($"{key} 需要布尔值（true/false）。")
    };

    private static string FormatJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Array => string.Join(',', value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText())),
        _ => value.GetRawText()
    };
}
