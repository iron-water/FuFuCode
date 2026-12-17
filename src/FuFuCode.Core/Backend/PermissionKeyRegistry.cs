using System.Diagnostics.CodeAnalysis;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;

namespace FuFuCode.Core.Backend;

/// <summary>统一权限键目录的静态定义条目（代码即唯一真源，不再允许未知锁键静默失效）。</summary>
public sealed record LockKeyDef(
    string Key,
    string[] Aliases,
    string ValueStore,
    bool Lockable,
    bool ModelExposed,
    bool PromptVisible,
    string? UiOwner);

/// <summary>
/// 全机权限键目录（单一真源）：定义所有可锁键、别名、值所在存储、闸门 1/2 标志与 UI 归属。
/// 锁存储（<see cref="PermissionLockStore"/>）与三端设置锁操作一律经此目录校验并归一化。
/// </summary>
public static class PermissionKeyRegistry
{
    public const string SessionApproval = "session.approval";
    public const string BrowserEnabled = "browser.enabled";
    public const string BrowserSiteTools = "browser.site-tools";
    public const string BrowserDefaultBrowse = "browser.default-browse";
    public const string BrowserDefaultDownload = "browser.default-download";
    public const string BrowserFullCdp = "browser.full-cdp";

    public const string StoreSession = "session";
    public const string StoreSecurity = "security.json";
    public const string StoreFumo = "settings.json/fumo";
    public const string StoreTeam = "settings.json/team";
    public const string StoreExtensions = "extensions.json";
    public const string StoreBrowser = "browser-settings.json";
    public const string StoreReadOnly = "readonly";

    private static readonly IReadOnlyList<LockKeyDef> AllStatic = BuildStatic();
    private static readonly Dictionary<string, LockKeyDef> Lookup = BuildLookup(AllStatic);

    public static IReadOnlyList<LockKeyDef> StaticKeys => AllStatic;

    public static bool TryResolve(string? rawKey, [NotNullWhen(true)] out LockKeyDef? def,
        Func<string, bool>? isKnownExtension = null)
    {
        def = null;
        if (string.IsNullOrWhiteSpace(rawKey)) return false;
        var trimmed = rawKey.Trim();
        if (Lookup.TryGetValue(trimmed, out var found))
        {
            def = found;
            return true;
        }
        if (TryResolveExtension(trimmed, isKnownExtension, out var extDef))
        {
            def = extDef;
            return true;
        }
        return false;
    }

    public static string? TryCanonicalize(string? rawKey, Func<string, bool>? isKnownExtension = null) =>
        TryResolve(rawKey, out var def, isKnownExtension) ? def.Key : null;

    public static LockKeyDef RequireLockable(string rawKey, Func<string, bool>? isKnownExtension = null)
    {
        if (!TryResolve(rawKey, out var def, isKnownExtension))
            throw new ArgumentException($"未知权限键：'{rawKey}'。", nameof(rawKey));
        if (!def.Lockable)
            throw new ArgumentException($"权限键 '{def.Key}' 为只读项，不支持上锁。", nameof(rawKey));
        return def;
    }

    public static bool IsExtensionKey(string key, out string extensionId)
    {
        const string prefix = "ext.";
        extensionId = "";
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || trimmed.Length <= prefix.Length)
            return false;
        var candidate = trimmed[prefix.Length..].Trim();
        if (!IsValidExtensionId(candidate)) return false;
        extensionId = candidate;
        return true;
    }

    private static bool TryResolveExtension(string trimmed, Func<string, bool>? isKnownExtension,
        [NotNullWhen(true)] out LockKeyDef? def)
    {
        def = null;
        if (!IsExtensionKey(trimmed, out var extensionId)) return false;
        if (isKnownExtension is not null && !isKnownExtension(extensionId)) return false;
        def = new LockKeyDef(
            "ext." + extensionId.ToLowerInvariant(),
            [],
            StoreExtensions,
            Lockable: true,
            ModelExposed: true,
            PromptVisible: false,
            UiOwner: "extensions");
        return true;
    }

    private static bool IsValidExtensionId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return false;
        try
        {
            ExtensionPathGuard.Segment(id);
            return !id.Any(char.IsWhiteSpace);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static IReadOnlyList<LockKeyDef> BuildStatic()
    {
        var list = new List<LockKeyDef>(64)
        {
            // ── 会话层 ──
            new(SessionApproval, ["approval.level"], StoreSession, Lockable: true, ModelExposed: true, PromptVisible: true, UiOwner: "kernel"),

            // ── 安全中心与写作隔离 ──
            new(SecurityPolicyKeys.SecurityEnabled, ["security"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: true, UiOwner: "security-center"),
            new(SecurityPolicyKeys.WriteIsolation, ["write-isolation", "sandbox"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: true, UiOwner: "advanced"),
            new(SecurityPolicyKeys.DisableIsolationInFull, [], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"),
            new(SecurityPolicyKeys.WritableRoots, ["writable-roots"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"),
            new(SecurityPolicyKeys.SecurityHighRiskCommand, ["high-risk-command", "behavior-review"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"),
            new(SecurityPolicyKeys.SecurityInjectionProtection, ["injection"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"),
            new(SecurityPolicyKeys.SecuritySensitiveData, ["sensitive"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"),
            new(SecurityPolicyKeys.SecurityAudit, ["audit"], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"),
            new(SecurityPolicyKeys.SecurityRemoteHttp, [], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"),
            new(SecurityPolicyKeys.SecurityLocalHttp, [], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"),

            // ── 模型授权总键（独立锁位，不再隐式覆盖子键）──
            new(SecurityPolicyKeys.ModelGrants, [], StoreSecurity, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "advanced"),
        };

        // ── 9 个逐位模型授权键 ──
        foreach (var flag in ModelAuthority.Labels.Keys)
        {
            var key = "fumo.model-grant." + flag.ToString().ToLowerInvariant();
            list.Add(new(key, [], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        }

        // ── 17 个开放派发策略键 + 2 个遗留兼容派发键 ──
        string[] exposedDispatchKeys =
        [
            SecurityPolicyKeys.DispatchEnabled,
            SecurityPolicyKeys.DispatchWorkspaces,
            SecurityPolicyKeys.DispatchEffects,
            SecurityPolicyKeys.DispatchMaxConcurrency,
            SecurityPolicyKeys.DispatchMaxDepth,
            SecurityPolicyKeys.DispatchMaxBatchSize,
            SecurityPolicyKeys.DispatchMaxTurns,
            SecurityPolicyKeys.DispatchAllowAttach,
            SecurityPolicyKeys.DispatchAllowFork,
            SecurityPolicyKeys.DispatchAllowModelOverride,
            SecurityPolicyKeys.DispatchDefaultModel,
            SecurityPolicyKeys.DispatchDefaultEffort,
            SecurityPolicyKeys.DispatchAllowedModels,
            SecurityPolicyKeys.DispatchAllowSkills,
            SecurityPolicyKeys.DispatchAllowMcp,
            SecurityPolicyKeys.DispatchAllowScripts,
            SecurityPolicyKeys.DispatchAllowExtensions,
        ];
        foreach (var key in exposedDispatchKeys)
            list.Add(new(key, [], StoreSecurity, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));

        list.Add(new(SecurityPolicyKeys.DispatchAllowMaxDepthOverride, [], StoreSecurity, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new(SecurityPolicyKeys.DispatchAllowApprovalOverride, [], StoreSecurity, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "advanced"));

        // ── FUMO 内核运行配置（8 项）──
        list.Add(new("fumo.shell", ["fumoShell"], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new("fumo.shell-profile", ["fumoShellProfile", "fumo.load-shell-profile"], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new("fumo.command-timeout", ["fumoCommandTimeout", "fumo.timeout"], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new("fumo.allow-command-timeout-override", ["fumoAllowCommandTimeoutOverride", "allowCommandTimeoutOverride"], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new("fumo.native-web-search", ["fumoNativeWebSearch", "fumo.web-search"], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new(SettingKeys.FumoCheckpoints, ["checkpoints", "shadow-git", "shadowgit", "fumo.shadow-git", "fumoCheckpoints"], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new("fumo.project-doc-max-chars", [], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new("fumo.rules-max-chars", [], StoreFumo, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));

        // ── 团队汇报策略（3 项）──
        list.Add(new(SettingKeys.TeamCompletionDelivery, [], StoreTeam, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new(SettingKeys.TeamBusyOperatorSend, [], StoreTeam, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));
        list.Add(new(SettingKeys.TeamIdleRootSend, [], StoreTeam, Lockable: true, ModelExposed: true, PromptVisible: false, UiOwner: "advanced"));

        // ── 浏览器权限键（5 项，仅人类侧）──
        list.Add(new(BrowserEnabled, [], StoreBrowser, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "browser"));
        list.Add(new(BrowserSiteTools, [], StoreBrowser, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "browser"));
        list.Add(new(BrowserDefaultBrowse, [], StoreBrowser, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "browser"));
        list.Add(new(BrowserDefaultDownload, [], StoreBrowser, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "browser"));
        list.Add(new(BrowserFullCdp, [], StoreBrowser, Lockable: true, ModelExposed: false, PromptVisible: false, UiOwner: "browser"));

        // ── 只读自省项（不可上锁）──
        list.Add(new("security.rules.summary", [], StoreReadOnly, Lockable: false, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"));
        list.Add(new("project.trusted", [], StoreReadOnly, Lockable: false, ModelExposed: true, PromptVisible: false, UiOwner: "security-center"));
        list.Add(new("agent.grants", [], StoreReadOnly, Lockable: false, ModelExposed: true, PromptVisible: false, UiOwner: "kernel"));
        list.Add(new("agent.edges", [], StoreReadOnly, Lockable: false, ModelExposed: true, PromptVisible: false, UiOwner: "kernel"));

        return Array.AsReadOnly(list.ToArray());
    }

    private static Dictionary<string, LockKeyDef> BuildLookup(IReadOnlyList<LockKeyDef> entries)
    {
        var map = new Dictionary<string, LockKeyDef>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in entries)
        {
            map[def.Key] = def;
            foreach (var alias in def.Aliases)
                map[alias] = def;
        }
        return map;
    }
}
