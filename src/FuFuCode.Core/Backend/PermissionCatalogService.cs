using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;
using FuFuCode.Core.Surfaces;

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
    private readonly SessionElevationTracker? _sessionElevations;
    private readonly Func<bool>? _isPlanMode;
    private readonly IReadOnlyList<IEntrySource>? _dynamicSources;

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
        Func<bool>? isPlanMode = null,
        IReadOnlyList<IEntrySource>? dynamicSources = null,
        SessionElevationTracker? sessionElevations = null)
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
        _sessionElevations = sessionElevations;
        _isPlanMode = isPlanMode;
        _dynamicSources = dynamicSources;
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

    private PermissionLockResolution ResolveLock(string canonicalKey)
    {
        var modelLockEntry = _sessionLocks?.GetWithSequence(canonicalKey);
        var baseRes = _locks.Resolve(canonicalKey, modelLockEntry?.Record);
        if (_sessionElevations?.GetWithSequence(canonicalKey) is not { } elevEntry)
            return baseRes;

        // If the model explicitly self-locked *after* the human's session elevation, honor the newer self-lock.
        if (modelLockEntry is { } ml && ml.Sequence > elevEntry.Sequence)
            return baseRes;

        var elev = elevEntry.Record;
        if (string.Equals(elev.Action, "widen", StringComparison.OrdinalIgnoreCase) && elev.Bound is { } widenedBound)
            return new(canonicalKey, PermissionLockState.Bounded, widenedBound.Clone(), "session-elevation", "human", elev.At);
        return new(canonicalKey, PermissionLockState.Free, null, "session-elevation", "human", elev.At);
    }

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
        var reports = app.EffectiveTeamReports;
        var sec = _security.Current;
        var browserDoc = ReadBrowserJson();
        var surfaceControls = SurfaceControlsFile.Load(_settings.DataRoot);
        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var agentLocks = agent?.Permissions.EffectiveLocks ?? default;
        var grantCeiling = (_host?.GrantCeiling ?? ModelGrant.All) & (agent?.Permissions.ModelGrants ?? ModelGrant.All);
        var projectGrants = sec.GrantsFor(_projectRoot) | (_sessionElevations?.GetElevatedModelGrants() ?? ModelGrant.None);
        var effectiveDispatch = _host is null ? sec.Dispatch : sec.Dispatch.Intersect(_host.Dispatch);

        var entries = new List<PolicyEntry>(96);
        foreach (var def in CapabilityRegistry.StaticEntries)
        {
            if (def.Kind is EntryKind.Page or EntryKind.Tool or EntryKind.Skill or EntryKind.Panel or EntryKind.Action or EntryKind.Surface)
                continue;
            if (def.Kind == EntryKind.Setting && !def.ModelExposed && !def.Lockable)
                continue;
            if (ProjectStaticEntry(def, fumo, reports, sec, browserDoc, surfaceControls, agent, subordinate, agentLocks, grantCeiling, projectGrants, effectiveDispatch) is { } projected)
                entries.Add(projected);
        }

        // 活跃扩展开关（若宿主装配了 ExtensionRuntime）
        if (_extensions is not null)
        {
            foreach (var status in _extensions.List())
            {
                if (!status.Offered) continue;
                var extDef = CapabilityRegistry.CreateExtensionEntry(
                    status.Id, status.Manifest.Name, status.Manifest.Description,
                    status.Manifest.EnabledByDefault, status.Manifest.Category, status.Phase.ToString());
                entries.Add(ProjectFromDef(extDef, status.Enabled, status.Manifest.EnabledByDefault, subordinate));
            }
        }

        // 动态 Entry 源（ui.surface.* 等）
        if (_dynamicSources is { Count: > 0 })
        {
            foreach (var source in _dynamicSources)
            {
                foreach (var dyn in source.List())
                {
                    if (dyn.Kind is EntryKind.Extension or EntryKind.Page or EntryKind.Tool or EntryKind.Skill or EntryKind.Panel or EntryKind.Action)
                        continue;
                    entries.Add(ProjectFromDef(dyn, ResolveDynamicValue(dyn), CapabilityRegistry.UnwrapJsonDefault(dyn.Default), subordinate));
                }
            }
        }

        return entries;
    }

    private PolicyEntry? ProjectStaticEntry(
        RegistryEntry def,
        FumoSettings fumo,
        TeamReportSettings reports,
        SecuritySettings sec,
        JsonObject? browserDoc,
        SurfaceControlConfig surfaceControls,
        AgentIdentity? agent,
        bool subordinate,
        AgentPolicyLocks agentLocks,
        ModelGrant grantCeiling,
        ModelGrant projectGrants,
        DispatchPolicy effectiveDispatch)
    {
        if (string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
        {
            if (_host is null) return null;
            var approvalRes = ResolveLock(CapabilityRegistry.SessionApproval);
            var (approvalLocked, approvalBound, approvalLayer, approvalSetBy) =
                EvaluateApprovalLock(_host.Permissions, agentLocks, approvalRes);
            var allowedText = approvalBound is { } ab ? PermissionLockBound.Format(ab) : def.AllowedText;
            return ProjectFromDef(def, _host.Permissions.Level.ToString(), CapabilityRegistry.UnwrapJsonDefault(def.Default),
                subordinate: false, extraLocked: approvalLocked, extraBound: approvalBound,
                extraLayer: approvalLayer, extraSetBy: approvalSetBy, overrideAllowed: allowedText, useDirectLockOverride: true);
        }

        if (string.Equals(def.Key, "project.trusted", StringComparison.OrdinalIgnoreCase))
        {
            if (_projectTrusted is null) return null;
            return ProjectFromDef(def, _projectTrusted(), CapabilityRegistry.UnwrapJsonDefault(def.Default),
                subordinate: false, extraLocked: true, extraLayer: "readonly", extraSetBy: "system");
        }

        if (string.Equals(def.Key, "security.rules.summary", StringComparison.OrdinalIgnoreCase))
        {
            var val = new
            {
                fileRules = sec.FileRules.Count,
                commandRules = sec.CommandRules.Count,
                networkRules = sec.NetworkRules.Count,
                blockedPrograms = sec.BlockedPrograms,
            };
            var prefill = new { fileRules = 0, commandRules = 0, networkRules = 0, blockedPrograms = Array.Empty<string>() };
            return ProjectFromDef(def, val, prefill, subordinate: false, extraLocked: true, extraLayer: "readonly", extraSetBy: "system");
        }

        if (string.Equals(def.Key, "agent.grants", StringComparison.OrdinalIgnoreCase))
        {
            if (agent is null) return null;
            return ProjectFromDef(def, agent.Permissions.Grants.ToString(), AgentGrants.All.ToString(),
                subordinate: false, extraLocked: true, extraLayer: "readonly", extraSetBy: "system");
        }

        if (string.Equals(def.Key, "agent.edges", StringComparison.OrdinalIgnoreCase))
        {
            if (agent is null) return null;
            return ProjectFromDef(def, agent.Permissions.Edges.ToString(), AgentEdges.All.ToString(),
                subordinate: false, extraLocked: true, extraLayer: "readonly", extraSetBy: "system");
        }

        if (string.Equals(def.Key, SecurityPolicyKeys.WriteIsolation, StringComparison.OrdinalIgnoreCase))
        {
            return ProjectFromDef(def, sec.WriteIsolation, CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate,
                extraLocked: !SecurityPolicyKeys.IsWriteIsolationSupported, extraLayer: "platform", extraSetBy: "platform");
        }

        if (def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None)
        {
            var flag = def.DelegatedFields.ModelGrants;
            var effectiveValue = projectGrants.HasFlag(flag) && grantCeiling.HasFlag(flag);
            var agentOrCeilingLocked = (agentLocks.ModelGrants & flag) != 0 || !grantCeiling.HasFlag(flag);
            return ProjectFromDef(def, effectiveValue, true, subordinate,
                extraLocked: agentOrCeilingLocked,
                extraLayer: (agentLocks.ModelGrants & flag) != 0 ? "agent" : "host",
                extraSetBy: (agentLocks.ModelGrants & flag) != 0 ? "agent" : "ceiling");
        }

        if (def.Category == "team" && def.Store == CapabilityRegistry.StoreSecurity)
        {
            var val = ReadDispatchValue(def.Key, effectiveDispatch);
            var agentLocked = def.DelegatedFields.Fields != AgentPolicyField.None &&
                              agentLocks.Has(def.DelegatedFields.Fields);
            return ProjectFromDef(def, val, ReadDispatchDefaultValue(def), subordinate,
                extraLocked: agentLocked, extraLayer: "agent", extraSetBy: "agent");
        }

        if (def.Store == CapabilityRegistry.StoreSecurity)
        {
            var rawVal = SecurityPolicyKeys.Read(sec, def.Key);
            if (rawVal is Enum enumVal) rawVal = enumVal.ToString().ToLowerInvariant();
            return ProjectFromDef(def, rawVal, CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Store == CapabilityRegistry.StoreFumo)
        {
            return ProjectFromDef(def, ReadFumoValue(def.Key, fumo), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Store == CapabilityRegistry.StoreTeam)
        {
            return ProjectFromDef(def, ReadTeamReportValue(def.Key, reports), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Store == CapabilityRegistry.StoreBrowser)
        {
            return ProjectFromDef(def, ReadBrowserValue(def.Key, browserDoc, CapabilityRegistry.UnwrapJsonDefault(def.Default)),
                CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Kind == EntryKind.SurfaceControl || def.Store == CapabilityRegistry.StoreSurface)
        {
            return ProjectFromDef(def, surfaceControls.Read(def.Key), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        return ProjectFromDef(def, ResolveDynamicValue(def), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
    }

    private PolicyEntry ProjectFromDef(
        RegistryEntry def,
        object? val,
        object? prefill,
        bool subordinate,
        bool extraLocked = false,
        JsonElement? extraBound = null,
        string? extraLayer = null,
        string? extraSetBy = null,
        string? overrideAllowed = null,
        bool useDirectLockOverride = false)
    {
        bool locked;
        JsonElement? bound;
        string? layer;
        string? setBy;
        if (useDirectLockOverride)
        {
            locked = extraLocked;
            bound = extraBound;
            layer = extraLayer;
            setBy = extraSetBy;
        }
        else
        {
            var res = def.Lockable ? ResolveLock(def.Key) : new PermissionLockResolution(def.Key, PermissionLockState.Free, null, null, null);
            locked = subordinate || res.IsLocked || extraLocked || !def.Lockable;
            layer = res.Layer ?? (extraLocked ? (extraLayer ?? "host") : subordinate ? "agent" : !def.Lockable ? "readonly" : null);
            setBy = res.SetBy ?? (extraLocked ? (extraSetBy ?? "host") : subordinate ? "subordinate" : !def.Lockable ? "system" : null);
            bound = extraBound ?? (res.IsBounded ? res.Bound : null);
        }

        return new PolicyEntry(
            Key: def.Key,
            Category: def.Category,
            Label: def.Title,
            Value: val,
            Prefill: prefill,
            ModelExposed: def.ModelExposed,
            PromptVisible: def.PromptVisible,
            Locked: locked,
            Advisory: def.Advisory,
            Description: def.Description,
            Allowed: overrideAllowed ?? def.AllowedText,
            Bound: bound,
            LockLayer: layer,
            LockSetBy: setBy,
            Apply: def.Apply,
            Schema: def.Schema,
            Kind: def.Kind.ToString());
    }

    private static object? ReadFumoValue(string key, FumoSettings fumo) => key.ToLowerInvariant() switch
    {
        "fumo.shell" => fumo.Shell ?? "auto",
        "fumo.shell-profile" => fumo.LoadShellProfile,
        "fumo.command-timeout" => fumo.CommandTimeoutSeconds,
        "fumo.allow-command-timeout-override" => fumo.AllowCommandTimeoutOverride,
        "fumo.native-web-search" => fumo.NativeWebSearch,
        SettingKeys.FumoCheckpoints => fumo.EffectiveCheckpoints,
        "fumo.project-doc-max-chars" => fumo.ProjectDocMaxChars,
        "fumo.rules-max-chars" => fumo.RulesMaxChars,
        _ => null,
    };

    private static object? ReadTeamReportValue(string key, TeamReportSettings reports) => key switch
    {
        SettingKeys.TeamCompletionDelivery => reports.EffectiveCompletionDelivery,
        SettingKeys.TeamBusyOperatorSend => reports.EffectiveBusyOperatorSend,
        SettingKeys.TeamIdleRootSend => reports.EffectiveIdleRootSend,
        _ => null,
    };

    private static object? ReadDispatchValue(string key, DispatchPolicy eff) => key switch
    {
        SecurityPolicyKeys.DispatchEnabled => eff.Enabled,
        SecurityPolicyKeys.DispatchWorkspaces => SecurityPolicyKeys.FormatWorkspaces(eff.AllowedWorkspaces),
        SecurityPolicyKeys.DispatchEffects => SecurityPolicyKeys.FormatEffects(eff.AllowedEffects),
        SecurityPolicyKeys.DispatchMaxConcurrency => eff.MaxConcurrency,
        SecurityPolicyKeys.DispatchMaxDepth => eff.MaxDepth,
        SecurityPolicyKeys.DispatchMaxBatchSize => eff.MaxBatchSize,
        SecurityPolicyKeys.DispatchMaxTurns => eff.MaxTurnsCeiling,
        SecurityPolicyKeys.DispatchAllowAttach => eff.AllowAttach,
        SecurityPolicyKeys.DispatchAllowFork => eff.AllowFork,
        SecurityPolicyKeys.DispatchAllowModelOverride => eff.AllowModelOverride,
        SecurityPolicyKeys.DispatchDefaultModel => eff.DefaultModel,
        SecurityPolicyKeys.DispatchDefaultEffort => eff.DefaultEffort,
        SecurityPolicyKeys.DispatchAllowedModels => eff.AllowedModels,
        SecurityPolicyKeys.DispatchAllowSkills => eff.AllowSkills,
        SecurityPolicyKeys.DispatchAllowMcp => eff.AllowMcp,
        SecurityPolicyKeys.DispatchAllowScripts => eff.AllowScripts,
        SecurityPolicyKeys.DispatchAllowExtensions => eff.AllowExtensions,
        SecurityPolicyKeys.DispatchAllowMaxDepthOverride => eff.AllowMaxDepthOverride,
        SecurityPolicyKeys.DispatchAllowApprovalOverride => eff.AllowApprovalOverride,
        _ => null,
    };

    private static object? ReadDispatchDefaultValue(RegistryEntry def)
    {
        if (def.Key == SecurityPolicyKeys.DispatchAllowedModels)
            return DispatchPolicy.Default.AllowedModels;
        return CapabilityRegistry.UnwrapJsonDefault(def.Default);
    }

    private JsonObject? ReadBrowserJson()
    {
        try
        {
            var path = Path.Combine(_settings.DataRoot, "browser-settings.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch { return null; }
    }

    private static object? ReadBrowserValue(string key, JsonObject? doc, object? fallback)
    {
        if (doc is null) return fallback;
        var field = key switch
        {
            CapabilityRegistry.BrowserEnabled => "browserUseEnabled",
            CapabilityRegistry.BrowserSiteTools => "enableSiteTools",
            CapabilityRegistry.BrowserDefaultBrowse => "defaultBrowsePermission",
            CapabilityRegistry.BrowserDefaultDownload => "defaultDownloadPermission",
            CapabilityRegistry.BrowserFullCdp => "enableFullCdpAccess",
            _ => null,
        };
        if (field is null || doc[field] is not JsonValue val) return fallback;
        if (val.TryGetValue<bool>(out var b)) return b;
        if (val.TryGetValue<string>(out var s)) return s;
        return fallback;
    }

    private static object? ResolveDynamicValue(RegistryEntry def) =>
        CapabilityRegistry.UnwrapJsonDefault(def.Default);

    public PolicyEntry? FindEntry(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var canonical = CapabilityRegistry.TryCanonicalize(key, IsKnownExtension, _dynamicSources)
                        ?? SecurityPolicyKeys.CanonicalKey(key);
        return ListEntries().FirstOrDefault(e =>
            string.Equals(e.Key, key.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    public PolicyMutationResult SetValue(string key, JsonElement value, bool human = false)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "权限键不能为空。");
        if (!CapabilityRegistry.TryResolve(key, out var keyDef, IsKnownExtension, _dynamicSources))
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
        if (string.Equals(keyDef.Store, CapabilityRegistry.StoreReadOnly, StringComparison.OrdinalIgnoreCase))
            return new(false, $"权限 '{entry.Key}' 为只读项，不支持修改。");

        var agent = CurrentAgent();
        if (!human)
        {
            var lockRes = ResolveLock(entry.Key);
            if (entry.Locked || lockRes.IsLocked)
            {
                var source = FormatLockSource(lockRes.Layer ?? entry.LockLayer, lockRes.SetBy ?? entry.LockSetBy);
                return new(false, $"权限 '{entry.Key}' 已锁定{source}，仅人类可解锁。如需提权，请调用 ask_user 并携带 elevations（key: \"{entry.Key}\", action: \"grant\"|\"unlock\", scope: \"session\"|\"global\", reason: \"...\"）。");
            }
            if (IsSubordinate(agent) && !string.Equals(entry.Key, PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
                return new(false, "团队子成员不能修改宿主机全局权限；请由根会话调整或通过上级经 team(policy) 调整成员授权。");
            if (lockRes.IsBounded && lockRes.Bound is { } bound && !PermissionLockBound.Allows(bound, value))
            {
                return new(false,
                    $"权限 '{entry.Key}' 的值超出范围锁边界（允许：{PermissionLockBound.Format(bound)}，来源：{lockRes.Layer}/{lockRes.SetBy}）。如需放宽范围，请调用 ask_user 并携带 elevations（key: \"{entry.Key}\", action: \"widen\"|\"grant\", bound: ..., value: ..., reason: \"...\"）。");
            }
            if (entry.Bound is { } entryBound && !PermissionLockBound.Allows(entryBound, value))
            {
                return new(false,
                    $"权限 '{entry.Key}' 的值超出允许范围（允许：{PermissionLockBound.Format(entryBound)}{FormatLockSource(entry.LockLayer, entry.LockSetBy)}）。如需放宽，请调用 ask_user 并携带 elevations 向人类申请。");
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

            if (keyDef.Kind == EntryKind.Surface)
                return new(false, $"动态表面 '{entry.Key}' 请使用 surface 工具（mount/update/unmount）修改，kernel 仅支持对其进行查询与上锁。");

            if (keyDef.Kind == EntryKind.SurfaceControl || keyDef.Store == CapabilityRegistry.StoreSurface)
                return SetSurfaceControlKey(entry.Key, value);

            if (keyDef.Store == CapabilityRegistry.StoreBrowser)
                return SetBrowserKey(entry.Key, value);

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
        if (!CapabilityRegistry.TryResolve(key, out var def, IsKnownExtension, _dynamicSources) || !def.ModelExposed)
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

    public PreparedElevation PrepareElevation(
        string id,
        string key,
        string action,
        string? requestedValue,
        string? requestedBound,
        string? reason,
        string? suggestedScope)
    {
        var normAction = string.IsNullOrWhiteSpace(action) ? "grant" : action.Trim().ToLowerInvariant();
        if (normAction is not ("grant" or "unlock" or "widen"))
            normAction = "grant";
        var normScope = suggestedScope?.Trim().ToLowerInvariant() is "project" or "global"
            ? suggestedScope!.Trim().ToLowerInvariant()
            : "session";

        var canonicalInput = NormalizeElevationKey(key);
        if (!CapabilityRegistry.TryResolve(canonicalInput, out var def, IsKnownExtension, _dynamicSources))
        {
            return new(id, key, key, normAction, requestedValue, requestedBound, null, "Free", null, null, null,
                PolicyAdvisory.AskHuman.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: $"未在 CapabilityRegistry 登记的权限键：'{key}'。");
        }
        if (string.Equals(def.Key, SecurityPolicyKeys.ModelGrants, StringComparison.OrdinalIgnoreCase))
        {
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound, null, "Free", null, null, null,
                def.Advisory.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: "请针对具体授权位请求提权（如 fumo.model-grant.saveproject / fumo.model-grant.saveglobal），不支持整表覆盖。");
        }
        if (!def.Lockable || string.Equals(def.Store, CapabilityRegistry.StoreReadOnly, StringComparison.OrdinalIgnoreCase))
        {
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound, null, "Locked", null, "readonly", "system",
                def.Advisory.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: $"'{def.Key}' 为只读或不可锁项，不支持经 ask_user 提权。");
        }

        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var entry = FindEntry(def.Key);
        var lockRes = ResolveLock(def.Key);
        var rawGlobalLock = _locks.Resolve(def.Key);
        var currentText = entry?.Value is null ? null : FormatJsonValue(JsonSerializer.SerializeToElement(entry.Value));
        var curBoundText = (entry?.Bound ?? lockRes.Bound) is { } cb ? PermissionLockBound.Format(cb) : null;

        if (subordinate)
        {
            var canSessionApproval = string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase)
                                     && !(agent?.Permissions.EffectiveLocks.Has(AgentPolicyField.Approval) == true);
            if (!canSessionApproval)
            {
                return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
                    currentText, lockRes.State.ToString(), curBoundText, lockRes.Layer, lockRes.SetBy,
                    def.Advisory.ToString(), reason, "session", ["deny"], Supported: false,
                    UnsupportedReason: "当前会话为团队子成员，不得突破上级团队权限天花板。");
            }
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
                currentText, lockRes.State.ToString(), curBoundText, lockRes.Layer, lockRes.SetBy,
                def.Advisory.ToString(), reason, "session", ["deny", "session"], Supported: true);
        }

        var scopes = new List<string>(4) { "deny", "session" };
        var isModelGrant = def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None;
        var hasProjectLayer = _locks is PermissionLockStore pls && !string.IsNullOrWhiteSpace(pls.ProjectFilePath);
        if (isModelGrant && !rawGlobalLock.IsLocked)
            scopes.Add("project");
        else if (!isModelGrant && hasProjectLayer && !rawGlobalLock.IsLocked && normAction is "unlock" or "widen")
            scopes.Add("project");
        scopes.Add("global");

        if (!scopes.Contains(normScope, StringComparer.Ordinal))
            normScope = scopes.Contains("session") ? "session" : "deny";

        var effectiveLockState = entry?.Locked == true ? "Locked" : lockRes.State.ToString();
        return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
            currentText, effectiveLockState, curBoundText, entry?.LockLayer ?? lockRes.Layer, entry?.LockSetBy ?? lockRes.SetBy,
            def.Advisory.ToString(), reason, normScope, scopes, Supported: true);
    }

    public ElevationApplyResult ApplyHumanElevation(PreparedElevation request, ElevationDecisionScope decision)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (decision == ElevationDecisionScope.Deny)
            return new(request.Id, request.Key, decision, Applied: false, $"人类拒绝了 '{request.Key}' 的提权请求。");
        if (!request.Supported)
            return new(request.Id, request.Key, decision, Applied: false, request.UnsupportedReason ?? $"'{request.Key}' 不支持提权。");
        var scopeToken = decision.ToString().ToLowerInvariant();
        if (!request.AllowedScopes.Contains(scopeToken, StringComparer.OrdinalIgnoreCase))
            return new(request.Id, request.Key, decision, Applied: false, $"'{request.Key}' 不支持生效范围 '{scopeToken}'。");

        if (!CapabilityRegistry.TryResolve(request.Key, out var def, IsKnownExtension, _dynamicSources) || !def.Lockable)
            return new(request.Id, request.Key, decision, Applied: false, $"无法解析可提权键：'{request.Key}'。");

        var agent = CurrentAgent();
        if (IsSubordinate(agent) && decision != ElevationDecisionScope.Session)
            return new(request.Id, def.Key, decision, Applied: false, "团队子成员不能修改项目/全局持久化权限。");

        JsonElement? parsedValue = null;
        if (!string.IsNullOrWhiteSpace(request.RequestedValue))
        {
            parsedValue = ParseElevationValue(request.RequestedValue, def.Schema);
        }
        else if (def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None && request.Action == "grant")
        {
            parsedValue = JsonSerializer.SerializeToElement(true);
        }

        JsonElement? parsedBound = null;
        var clearBound = false;
        if (request.Action == "widen")
        {
            if (string.IsNullOrWhiteSpace(request.RequestedBound))
            {
                clearBound = true;
            }
            else if (PermissionLockBound.TryParseHumanSpec(request.RequestedBound, def.Schema, out var bState, out var bElem, out var bErr))
            {
                if (bState == PermissionLockState.Free) clearBound = true;
                else if (bState == PermissionLockState.Bounded) parsedBound = bElem;
                else return new(request.Id, def.Key, decision, Applied: false, $"范围锁目标不能为 '{bState}'。");
            }
            else
            {
                return new(request.Id, def.Key, decision, Applied: false, bErr);
            }
        }

        try
        {
            if (decision == ElevationDecisionScope.Session)
            {
                if (_sessionElevations is null)
                    return new(request.Id, def.Key, decision, Applied: false, "当前会话未配置事件日志，无法保存会话级提权。");
                _sessionElevations.AppendHumanElevation(def.Key, request.Action, parsedValue, parsedBound);

                if (string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase) &&
                    parsedValue is { } approvalVal)
                {
                    var res = SetSessionApproval(approvalVal, human: true);
                    if (!res.Success) return new(request.Id, def.Key, decision, Applied: false, res.Message);
                }

                var updatedEntry = FindEntry(def.Key);
                var msg = def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None
                    ? $"已在本会话临时授予 '{def.Title}'（未改动全局 security.json）；可直接重试原操作。"
                    : string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase)
                        ? $"已在本会话临时调整并放行 '{def.Title}'（当前：{updatedEntry?.Value}）。"
                        : $"已在本会话临时放行/解锁 '{def.Title}'（未改动全局配置）；你现在可直接调整或重试原操作。";
                return new(request.Id, def.Key, decision, Applied: true, msg, updatedEntry);
            }

            if (decision == ElevationDecisionScope.Project)
            {
                var isModelGrant = def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None;
                if (isModelGrant)
                {
                    var flag = def.DelegatedFields.ModelGrants;
                    var enable = parsedValue is null || ReadBool(parsedValue.Value, def.Key);
                    _security.Update(before =>
                    {
                        var map = new Dictionary<string, ModelGrant>(
                            before.ProjectModelGrants,
                            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        var currentProj = before.GrantsFor(_projectRoot);
                        map[_projectRoot] = enable ? (currentProj | flag) : (currentProj & ~flag);
                        return before with { ProjectModelGrants = map };
                    });
                }

                if (_locks is PermissionLockStore store && !string.IsNullOrWhiteSpace(store.ProjectFilePath))
                {
                    if (request.Action == "widen" && !clearBound && parsedBound is { } pb)
                        store.SetProject(def.Key, new LockSpec(PermissionLockState.Bounded, pb, SetBy: "human"));
                    else
                        store.ClearProject(def.Key);
                }
                return new(request.Id, def.Key, decision, Applied: true,
                    $"已在当前项目授权并调整 '{def.Title}'（未修改其他项目）；可直接重试原操作。", FindEntry(def.Key));
            }

            // Global scope
            if (request.Action == "widen" && !clearBound && parsedBound is { } globalBound)
            {
                var lockRes = _locks.SetHuman(def.Key, new LockSpec(PermissionLockState.Bounded, globalBound, SetBy: "human"));
                if (!lockRes.Success) return new(request.Id, def.Key, decision, Applied: false, lockRes.Message);
            }
            else
            {
                var clearRes = _locks.ClearHuman(def.Key);
                if (!clearRes.Success) return new(request.Id, def.Key, decision, Applied: false, clearRes.Message);
                if (_locks is PermissionLockStore store && !string.IsNullOrWhiteSpace(store.ProjectFilePath))
                    store.ClearProject(def.Key);
            }

            if (request.Action == "grant" && parsedValue is { } targetVal)
            {
                var mut = SetValue(def.Key, targetVal, human: true);
                if (!mut.Success) return new(request.Id, def.Key, decision, Applied: false, mut.Message, mut.Entry);
                return new(request.Id, def.Key, decision, Applied: true,
                    $"已全局永久解锁并更新 '{def.Title}'（当前：{mut.Entry?.Value}）；可直接重试原操作。", mut.Entry);
            }

            return new(request.Id, def.Key, decision, Applied: true,
                $"已全局永久解除/调整 '{def.Title}' 的锁；可直接重试原操作。", FindEntry(def.Key));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or FormatException or IOException or InvalidDataException)
        {
            return new(request.Id, def.Key, decision, Applied: false, ex.Message);
        }
    }

    private static string NormalizeElevationKey(string rawKey)
    {
        var trimmed = rawKey.Trim();
        if (trimmed.StartsWith("ModelGrant.", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["ModelGrant.".Length..].Trim();
        if (Enum.TryParse<ModelGrant>(trimmed, ignoreCase: true, out var grant) &&
            grant != ModelGrant.None && grant != ModelGrant.All &&
            System.Numerics.BitOperations.PopCount((uint)grant) == 1)
            return "fumo.model-grant." + grant.ToString().ToLowerInvariant();
        return trimmed;
    }

    private static JsonElement ParseElevationValue(string rawValue, JsonElement? schema)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try { return JsonDocument.Parse(trimmed).RootElement.Clone(); }
            catch (JsonException) { }
        }
        if (bool.TryParse(trimmed, out var b))
            return JsonSerializer.SerializeToElement(b);
        var isNumber = schema is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("type", out var t) &&
                       ((t.ValueKind == JsonValueKind.String && t.GetString() is "integer" or "number") ||
                        (t.ValueKind == JsonValueKind.Array && t.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() is "integer" or "number")));
        if (isNumber && double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num))
            return JsonSerializer.SerializeToElement(num % 1 == 0 && Math.Abs(num) < long.MaxValue ? (object)(long)num : num);
        return JsonSerializer.SerializeToElement(trimmed);
    }

    private PolicyMutationResult SetBrowserKey(string key, JsonElement value)
    {
        var field = key switch
        {
            CapabilityRegistry.BrowserEnabled => "browserUseEnabled",
            CapabilityRegistry.BrowserSiteTools => "enableSiteTools",
            CapabilityRegistry.BrowserDefaultBrowse => "defaultBrowsePermission",
            CapabilityRegistry.BrowserDefaultDownload => "defaultDownloadPermission",
            CapabilityRegistry.BrowserFullCdp => "enableFullCdpAccess",
            _ => throw new ArgumentException($"未知浏览器权限键：{key}")
        };
        var path = Path.Combine(_settings.DataRoot, "browser-settings.json");
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) PlatformFs.EnsurePrivateDirectory(dir);
        JsonObject doc;
        try
        {
            doc = File.Exists(path) ? (JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()) : new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"读取 browser-settings.json 失败：{ex.Message}");
        }
        if (key is CapabilityRegistry.BrowserDefaultBrowse or CapabilityRegistry.BrowserDefaultDownload)
        {
            var mode = FormatJsonValue(value).Trim().ToLowerInvariant();
            if (mode is not ("approval" or "allow" or "block"))
                throw new ArgumentException($"{key} 必须为 approval、allow 或 block。");
            doc[field] = mode;
        }
        else
        {
            doc[field] = ReadBool(value, key);
        }
        doc["version"] ??= 1;
        var bytes = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        PlatformFs.WritePrivateBytesAtomic(path, bytes);
        return new(true, $"浏览器权限 '{key}' 已更新。", FindEntry(key));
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

        sb.Append("- 权限规则（三闸门）：开放权限可通过 `kernel(action=\"permissions\")` 查看当前值、默认值、locked、可调范围（bound）与风险建议；未锁项可在边界内通过 `kernel(action=\"set_permission\")`（本会话/全局）或 `team(action=\"policy\")`（空闲下属）调整，也可通过 `kernel(action=\"lock\")` 在本会话收紧自锁；已锁项、超界或缺失授权（如 SaveProject / SaveGlobal）不得只回复口头提示，应调用 `ask_user(elevations=[{key, action, value?, bound?, reason, suggestedScope?}])` 发起结构化提权请求，由用户直接选择 拒绝/仅本会话/本项目/全局 后生效。本段为换代快照，实时锁态以 `kernel(action=\"permissions\")` 为准。");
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

    private PolicyMutationResult SetSurfaceControlKey(string key, JsonElement value)
    {
        SurfaceControlsFile.Update(_settings.DataRoot, current => current.Apply(key, value));
        return new(true, $"界面控制项 '{key}' 已更新。", FindEntry(key));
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
