using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;

namespace FuFuCode.Core.Backend;

/// <summary>能力总表条目类型（两类条目同表：ValueEntry 含 Schema/Default/Store，CapabilityEntry 仅登记存在/门控/锁位）。</summary>
public enum EntryKind
{
    Setting = 0,
    Policy = 1,
    Grant = 2,
    SurfaceControl = 3,
    Surface = 4,
    Tool = 5,
    Skill = 6,
    Extension = 7,
    Panel = 8,
    Action = 9,
    ReadOnly = 10,
    Page = 11,
}

/// <summary>枚举型设置的选项展示规格（单点声明机器值与人类可读标签）。</summary>
public sealed record ChoiceItemSpec(
    string Value,
    string Label,
    string? Detail = null);

/// <summary>人类设置页与 UI 投影绑定元数据。</summary>
public sealed record EntryUiBinding(
    string? Page,
    string? Group = null,
    int Order = 100,
    string? Editor = null,
    string? Visible = null,
    string? Icon = null,
    string? PaletteKey = null,
    string? SearchTerms = null,
    string? Tier = null,
    IReadOnlyList<ChoiceItemSpec>? ChoiceItems = null,
    string? UiOwner = null);

/// <summary>
/// 能力总表条目（一表 · 一锁 · 多面 的唯一真源）。
/// 每条能力/设置/权限/表面控件的身份、默认天花板、三闸门、建议等级与 UI 绑定仅在此声明一次。
/// </summary>
public sealed record RegistryEntry(
    string Key,
    string[] Aliases,
    EntryKind Kind,
    string Category,
    string Title,
    string? Description,
    string Owner,
    JsonElement? Schema,
    JsonElement? Default,
    string? Store,
    ApplyMode Apply,
    bool ModelExposed,
    bool PromptVisible,
    bool Lockable,
    PolicyAdvisory Advisory,
    EntryUiBinding? Ui = null,
    string? AllowedText = null,
    AgentPolicyLocks DelegatedFields = default,
    string? Ref = null)
{
    public bool IsValueEntry => Store is not null && !string.Equals(Store, CapabilityRegistry.StoreReadOnly, StringComparison.OrdinalIgnoreCase) &&
                                Kind is EntryKind.Setting or EntryKind.Policy or EntryKind.Grant or EntryKind.SurfaceControl or EntryKind.Extension;
}

/// <summary>动态能力条目源（用于扩展、动态表面、工具、技能、侧栏面板等不能静态穷举的条目族）。</summary>
public interface IEntrySource
{
    string Prefix { get; }
    RegistryEntry? TryResolve(string canonicalKey);
    IEnumerable<RegistryEntry> List();
}

/// <summary>最小 JSON Schema 构造与校验器：供 Entry 定义、Range Lock 与设置页生成器复用。</summary>
public static class EntrySchema
{
    public static JsonElement Bool() => JsonSerializer.SerializeToElement(new { type = "boolean" });

    public static JsonElement Enum(params string[] values) =>
        JsonSerializer.SerializeToElement(new { type = "string", @enum = values });

    public static JsonElement IntRange(int? minimum = null, int? maximum = null, int? step = null, bool nullable = false)
    {
        var dict = new Dictionary<string, object?>
        {
            ["type"] = nullable ? new[] { "integer", "null" } : "integer"
        };
        if (minimum is { } min) dict["minimum"] = min;
        if (maximum is { } max) dict["maximum"] = max;
        if (step is { } st) dict["step"] = st;
        return JsonSerializer.SerializeToElement(dict);
    }

    public static JsonElement NumberRange(double minimum, double maximum, double? step = null)
    {
        var dict = new Dictionary<string, object?>
        {
            ["type"] = "number",
            ["minimum"] = minimum,
            ["maximum"] = maximum
        };
        if (step is { } st) dict["step"] = st;
        return JsonSerializer.SerializeToElement(dict);
    }

    public static JsonElement Text(bool nullable = false, bool secret = false, int? maxLength = null)
    {
        var dict = new Dictionary<string, object?>
        {
            ["type"] = nullable ? new[] { "string", "null" } : "string"
        };
        if (secret) dict["format"] = "secret";
        if (maxLength is { } ml) dict["maxLength"] = ml;
        return JsonSerializer.SerializeToElement(dict);
    }

    public static JsonElement StringArray(int? maxItems = null)
    {
        var dict = new Dictionary<string, object?>
        {
            ["type"] = "array",
            ["items"] = new { type = "string" }
        };
        if (maxItems is { } mi) dict["maxItems"] = mi;
        return JsonSerializer.SerializeToElement(dict);
    }

    public static JsonElement Object(bool readOnly = true) =>
        JsonSerializer.SerializeToElement(new { type = "object", @readOnly });
}

/// <summary>
/// 全机能力总表（Capability Registry · 一表 · 一锁 · 多面）。
/// 合并原 <c>PermissionKeyRegistry</c>（静态锁键）与 <c>PermissionCatalogService</c>（标签/描述/建议/默认值/UI 元数据），
/// 所有端与内核投影均只从此读取，投影不再重复声明事实。
/// </summary>
public static partial class CapabilityRegistry
{
    public const string SessionApproval = "session.approval";
    public const string BrowserEnabled = "browser.enabled";
    public const string BrowserSiteTools = "browser.site-tools";
    public const string BrowserDefaultBrowse = "browser.default-browse";
    public const string BrowserDefaultDownload = "browser.default-download";
    public const string BrowserFullCdp = "browser.full-cdp";

    public const string UiSidebarControl = "ui.sidebar.control";
    public const string UiSidebarScripts = "ui.sidebar.scripts";
    public const string UiSidebarProtectedTabs = "ui.sidebar.protected-tabs";
    public const string UiIslandControl = "ui.island.control";
    public const string UiIslandChip = "ui.island.chip";
    public const string UiSurfaceNativeCompile = "ui.surface.native-compile";

    public const string StoreSession = "session";
    public const string StoreSecurity = "security.json";
    public const string StoreFumo = "settings.json/fumo";
    public const string StoreTeam = "settings.json/team";
    public const string StoreSettings = "settings.json";
    public const string StoreUi = "ui.json";
    public const string StoreFuiSettings = "fui/settings.json";
    public const string StoreNotifications = "notifications.json";
    public const string StoreExtensions = "extensions.json";
    public const string StoreBrowser = "browser-settings.json";
    public const string StoreSurface = "surfaces.json";
    public const string StoreReadOnly = "readonly";

    private static readonly IReadOnlyList<RegistryEntry> StaticEntriesValue = BuildStatic();
    private static readonly Dictionary<string, RegistryEntry> StaticLookup = BuildLookup(StaticEntriesValue);

    public static IReadOnlyList<RegistryEntry> StaticEntries => StaticEntriesValue;

    public static bool TryResolve(string? rawKey, [NotNullWhen(true)] out RegistryEntry? entry,
        Func<string, bool>? isKnownExtension = null, IReadOnlyList<IEntrySource>? dynamicSources = null)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(rawKey)) return false;
        var trimmed = rawKey.Trim();
        if (StaticLookup.TryGetValue(trimmed, out var found))
        {
            entry = found;
            return true;
        }
        if (dynamicSources is { Count: > 0 })
        {
            foreach (var source in dynamicSources)
            {
                if (source.TryResolve(trimmed) is { } resolved)
                {
                    entry = resolved;
                    return true;
                }
            }
        }
        if (TryResolveExtension(trimmed, isKnownExtension, out var extEntry))
        {
            entry = extEntry;
            return true;
        }
        if (TryResolveSurface(trimmed, out var surfEntry))
        {
            entry = surfEntry;
            return true;
        }
        return false;
    }

    public static string? TryCanonicalize(string? rawKey, Func<string, bool>? isKnownExtension = null,
        IReadOnlyList<IEntrySource>? dynamicSources = null) =>
        TryResolve(rawKey, out var entry, isKnownExtension, dynamicSources) ? entry.Key : null;

    public static RegistryEntry RequireLockable(string rawKey, Func<string, bool>? isKnownExtension = null,
        IReadOnlyList<IEntrySource>? dynamicSources = null)
    {
        if (!TryResolve(rawKey, out var entry, isKnownExtension, dynamicSources))
            throw new ArgumentException($"未知权限键：'{rawKey}'。", nameof(rawKey));
        if (!entry.Lockable)
            throw new ArgumentException($"权限键 '{entry.Key}' 为只读或不可锁项，不支持上锁。", nameof(rawKey));
        return entry;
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

    public static RegistryEntry CreateExtensionEntry(string extensionId, string? title = null, string? description = null,
        bool defaultEnabled = false, string? category = null, string? phase = null)
    {
        var id = extensionId.Trim();
        var canonical = "ext." + id.ToLowerInvariant();
        var adv = category is "tool" or "workspace" or "agent" ? PolicyAdvisory.Risky : PolicyAdvisory.Safe;
        var desc = string.IsNullOrWhiteSpace(description)
            ? $"扩展 {id} 启停开关"
            : string.IsNullOrWhiteSpace(phase) ? description : $"{description}（当前阶段：{phase}）";
        return new RegistryEntry(
            Key: canonical,
            Aliases: [],
            Kind: EntryKind.Extension,
            Category: "ext",
            Title: string.IsNullOrWhiteSpace(title) ? $"扩展：{id}" : $"扩展：{title}",
            Description: desc,
            Owner: "extension:" + id,
            Schema: EntrySchema.Bool(),
            Default: JsonSerializer.SerializeToElement(defaultEnabled),
            Store: StoreExtensions,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: adv,
            Ui: new EntryUiBinding(SettingsSections.Extensions, "扩展启停", Editor: "toggle", Icon: "PuzzlePiece", UiOwner: "extensions"),
            AllowedText: "true / false",
            Ref: id);
    }

    public static bool TryResolveExtension(string trimmed, Func<string, bool>? isKnownExtension,
        [NotNullWhen(true)] out RegistryEntry? entry)
    {
        entry = null;
        if (!IsExtensionKey(trimmed, out var extensionId)) return false;
        if (isKnownExtension is not null && !isKnownExtension(extensionId)) return false;
        entry = CreateExtensionEntry(extensionId);
        return true;
    }

    public static bool IsValidExtensionId(string id)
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

    public static bool TryResolveSurface(string trimmed, [NotNullWhen(true)] out RegistryEntry? entry)
    {
        const string prefix = "ui.surface.";
        entry = null;
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || trimmed.Length <= prefix.Length)
            return false;
        var candidate = trimmed[prefix.Length..].Trim().ToLowerInvariant();
        if (candidate == "native-compile" ||
            candidate.Length is < 2 or > 64 ||
            !char.IsAsciiLetterOrDigit(candidate[0]) ||
            candidate.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return false;

        entry = new RegistryEntry(
            Key: prefix + candidate,
            Aliases: [],
            Kind: EntryKind.Surface,
            Category: "ui",
            Title: $"动态界面：{candidate}",
            Description: "动态挂载的元侧边栏 / 灵动岛微件",
            Owner: "model",
            Schema: EntrySchema.Bool(),
            Default: JsonSerializer.SerializeToElement(true),
            Store: StoreSurface,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding("advanced", "元侧边栏与灵动岛", Editor: "toggle", Icon: "Sparkle", UiOwner: "surface:" + candidate),
            AllowedText: "true / false",
            Ref: candidate);
        return true;
    }

    public static string InferEditor(RegistryEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Ui?.Editor)) return entry.Ui.Editor!;
        if (string.Equals(entry.Store, StoreReadOnly, StringComparison.OrdinalIgnoreCase) || entry.Kind == EntryKind.ReadOnly)
            return "readonly";
        if (entry.Schema is { ValueKind: JsonValueKind.Object } schema)
        {
            if (schema.TryGetProperty("enum", out _)) return "choice";
            if (schema.TryGetProperty("type", out var t))
            {
                var kind = t.ValueKind == JsonValueKind.Array
                    ? t.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.String && e.GetString() != "null").GetString()
                    : t.GetString();
                if (kind == "boolean") return "toggle";
                if (kind is "integer" or "number") return "number";
                if (kind == "array") return "list";
                if (kind == "string")
                    return schema.TryGetProperty("format", out var fmt) && fmt.GetString() == "secret" ? "secret" : "text";
            }
        }
        return "text";
    }

    private static IReadOnlyList<RegistryEntry> BuildStatic()
    {
        var secDefaults = new SecuritySettings();
        var fumoDefaults = new FumoSettings();
        var reportDefaults = new TeamReportSettings();
        var dispatchDefaults = DispatchPolicy.Default;
        var list = new List<RegistryEntry>(96);

        JsonElement J(object? v) => JsonSerializer.SerializeToElement(v);
        ChoiceItemSpec C(string v, string l, string? d = null) => new(v, l, d);

        // ── 1. 会话层（闸门 2 = PromptVisible）──
        list.Add(new(
            Key: SessionApproval,
            Aliases: ["approval.level"],
            Kind: EntryKind.Policy,
            Category: "session",
            Title: "会话审批档位",
            Description: "工具执行前的人工审批档位（Full=全自动 / Automatic / Rules / Human）；未锁时可在边界内双向切换",
            Owner: "kernel",
            Schema: EntrySchema.Enum("Full", "Automatic", "Rules", "Human"),
            Default: J(ApprovalLevel.Full.ToString()),
            Store: StoreSession,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: true,
            Lockable: true,
            Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "会话权限锁", Order: 100, Editor: "choice", Icon: "ShieldCheckmark", UiOwner: "kernel",
                ChoiceItems: [C("Full", "全自动 (Full)"), C("Automatic", "低风险放行 (Automatic)"), C("Rules", "规则表 (Rules)"), C("Human", "每次确认 (Human)")]),
            AllowedText: "Full, Automatic, Rules, Human",
            DelegatedFields: new(Fields: AgentPolicyField.Approval)));

        // ── 2. 安全中心（security.enabled 与 fumo.write-isolation 为 PromptVisible）──
        ChoiceItemSpec[] secActions = [C("allow", "允许"), C("ask", "询问"), C("deny", "拒绝")];

        list.Add(new(
            Key: SecurityPolicyKeys.SecurityEnabled,
            Aliases: ["security"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "启用安全策略",
            Description: "安全策略总闸（文件/命令/网络/敏感/注入/审计规则）；关闭后仅保留不可关系统底线",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.Enabled),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: true,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding(SettingsSections.Security, "安全总开关", Order: 10, Editor: "toggle", Icon: "ShieldCheckmark", UiOwner: "security-center"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.WriteIsolation,
            Aliases: ["write-isolation", "sandbox"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "Windows 写入隔离",
            Description: SecurityPolicyKeys.IsWriteIsolationSupported
                ? "开启后写入落在影子副本，显式部署后入工作区"
                : "仅支持 Windows，Linux 3.0 不可开启",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.WriteIsolation),
            Store: StoreSecurity,
            Apply: ApplyMode.NextTurn,
            ModelExposed: true,
            PromptVisible: true,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "写入隔离", Order: 20, Editor: "toggle", Visible: "windows", Icon: "ShieldCheckmark", UiOwner: "advanced"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.DisableIsolationInFull,
            Aliases: [],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "完全权限时关闭隔离",
            Description: "Full 审批档位下自动免除写入隔离",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.DisableIsolationInFullMode),
            Store: StoreSecurity,
            Apply: ApplyMode.NextTurn,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "写入隔离", Order: 21, Editor: "toggle", Visible: "windows", UiOwner: "advanced"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.WritableRoots,
            Aliases: ["writable-roots"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "写入隔离额外可写目录",
            Description: "工作区外允许隔离沙箱写入的目录清单（完整路径，最多 32 项）",
            Owner: "permission-catalog",
            Schema: EntrySchema.StringArray(32),
            Default: J(secDefaults.WritableRoots),
            Store: StoreSecurity,
            Apply: ApplyMode.NextTurn,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "写入隔离", Order: 22, Editor: "list", Visible: "windows", Icon: "Folder", UiOwner: "advanced"),
            AllowedText: "string[] 或分号分隔完整路径"));

        list.Add(new(
            Key: SecurityPolicyKeys.SecurityHighRiskCommand,
            Aliases: ["high-risk-command", "behavior-review"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "高危命令风险检测",
            Description: "开启安全策略后对 rm/提权/强推等命令要求人工确认",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.BehaviorReviewEnabled),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding("security.commands", "高危命令", Order: 10, Editor: "toggle", Icon: "ShieldCheckmark", UiOwner: "security-center"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.SecurityInjectionProtection,
            Aliases: ["injection"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "注入特征拦截",
            Description: "工具输出命中本地提示注入特征时拦截回填",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.InjectionProtectionEnabled),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding("security.sensitive", "内容安全", Order: 10, Editor: "toggle", Icon: "ShieldCheckmark", UiOwner: "security-center"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.SecuritySensitiveData,
            Aliases: ["sensitive"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "敏感信息保护",
            Description: "对工具输出与外部调用中的凭据进行脱敏或拦截",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.SensitiveDataProtectionEnabled),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding("security.sensitive", "内容安全", Order: 11, Editor: "toggle", Icon: "Key", UiOwner: "security-center"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.SecurityAudit,
            Aliases: ["audit"],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "记录安全事件",
            Description: "写入 security-audit.jsonl 安全审计日志",
            Owner: "permission-catalog",
            Schema: EntrySchema.Bool(),
            Default: J(secDefaults.AuditEnabled),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding("security.audit", "安全审计", Order: 10, Editor: "toggle", Icon: "History", UiOwner: "security-center"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SecurityPolicyKeys.SecurityRemoteHttp,
            Aliases: [],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "明文 HTTP 远程连接",
            Description: "未命中域名白名单的远程明文 http:// 动作（https 默认 Allow）",
            Owner: "permission-catalog",
            Schema: EntrySchema.Enum("allow", "ask", "deny"),
            Default: J(secDefaults.RemoteHttpAction.ToString().ToLowerInvariant()),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding("security.network", "明文连接", Order: 10, Editor: "choice", Icon: "Globe", UiOwner: "security-center", ChoiceItems: secActions),
            AllowedText: "allow, ask, deny"));

        list.Add(new(
            Key: SecurityPolicyKeys.SecurityLocalHttp,
            Aliases: [],
            Kind: EntryKind.Policy,
            Category: "security",
            Title: "明文 HTTP 本地连接",
            Description: "localhost / 回环地址的明文 http:// 动作",
            Owner: "permission-catalog",
            Schema: EntrySchema.Enum("allow", "ask", "deny"),
            Default: J(secDefaults.LocalHttpAction.ToString().ToLowerInvariant()),
            Store: StoreSecurity,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding("security.network", "明文连接", Order: 11, Editor: "choice", Icon: "Globe", UiOwner: "security-center", ChoiceItems: secActions),
            AllowedText: "allow, ask, deny"));

        // ── 3. 模型内核能力授权（总键 + 9 位逐位键）──
        list.Add(new(
            Key: SecurityPolicyKeys.ModelGrants,
            Aliases: [],
            Kind: EntryKind.Grant,
            Category: "fumo",
            Title: "模型内核能力授权总集",
            Description: "全部 ModelGrant 授权位的统一字符串表示（人类侧管理总键；模型侧改逐位键）",
            Owner: "kernel",
            Schema: EntrySchema.Text(),
            Default: J(SecurityPolicyKeys.FormatModelGrants(ModelGrant.All)),
            Store: StoreSecurity,
            Apply: ApplyMode.NextTurn,
            ModelExposed: false,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(null, UiOwner: "advanced"),
            AllowedText: "all / none / 逗号分隔标志"));

        var grantOrder = 30;
        foreach (var pair in ModelAuthority.Labels)
        {
            var flag = pair.Key;
            var key = "fumo.model-grant." + flag.ToString().ToLowerInvariant();
            var advisory = flag is ModelGrant.SaveProject or ModelGrant.SaveGlobal ? PolicyAdvisory.Risky : PolicyAdvisory.Safe;
            list.Add(new(
                Key: key,
                Aliases: [],
                Kind: EntryKind.Grant,
                Category: "fumo",
                Title: $"模型授权：{pair.Value}",
                Description: $"是否允许模型执行「{pair.Value}」",
                Owner: "kernel",
                Schema: EntrySchema.Bool(),
                Default: J(true),
                Store: StoreSecurity,
                Apply: ApplyMode.NextTurn,
                ModelExposed: true,
                PromptVisible: false,
                Lockable: true,
                Advisory: advisory,
                Ui: new EntryUiBinding(SettingsSections.Advanced, "模型授权", Order: grantOrder++, Editor: "toggle", Icon: "Key", UiOwner: "advanced"),
                AllowedText: "true / false",
                DelegatedFields: new(ModelGrants: flag)));
        }

        // ── 4. 团队派发边界（17 个模型开放键 + 2 个遗留兼容键）──
        void AddDispatch(string key, string title, string desc, JsonElement schema, object? defVal,
            AgentPolicyField lockField, PolicyAdvisory adv, bool modelExposed, int order, string? allowedText = null, ChoiceItemSpec[]? choices = null)
        {
            list.Add(new(
                Key: key,
                Aliases: [],
                Kind: EntryKind.Policy,
                Category: "team",
                Title: title,
                Description: desc,
                Owner: "permission-catalog",
                Schema: schema,
                Default: J(defVal),
                Store: StoreSecurity,
                Apply: ApplyMode.NextTurn,
                ModelExposed: modelExposed,
                PromptVisible: false,
                Lockable: true,
                Advisory: adv,
                Ui: new EntryUiBinding(SettingsSections.Advanced, "团队派发边界", Order: order, Icon: "Branch", UiOwner: "advanced", ChoiceItems: choices),
                AllowedText: allowedText,
                DelegatedFields: new(Fields: lockField)));
        }

        AddDispatch(SecurityPolicyKeys.DispatchEnabled, "允许调集团队成员", "是否允许创建或调集团队成员",
            EntrySchema.Bool(), dispatchDefaults.Enabled, AgentPolicyField.Enabled, PolicyAdvisory.Risky, true, 50, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchWorkspaces, "成员允许的工作区形态", "团队成员可用工作区形态掩码",
            EntrySchema.Text(), SecurityPolicyKeys.FormatWorkspaces(dispatchDefaults.AllowedWorkspaces), AgentPolicyField.None, PolicyAdvisory.Risky, true, 51, "all, none, shared_ro, shared_rw, worktree");
        AddDispatch(SecurityPolicyKeys.DispatchEffects, "成员工具效应上限", "团队成员允许使用的工具效应掩码",
            EntrySchema.Text(), SecurityPolicyKeys.FormatEffects(dispatchDefaults.AllowedEffects), AgentPolicyField.None, PolicyAdvisory.Risky, true, 52, "all, none, read, write, execute, network, device, session, unknown");
        AddDispatch(SecurityPolicyKeys.DispatchMaxConcurrency, "成员最大并发数", "同一操作者同时活跃子成员上限（null 表示无限制）",
            EntrySchema.IntRange(1, 1024, 1, nullable: true), dispatchDefaults.MaxConcurrency, AgentPolicyField.MaxConcurrency, PolicyAdvisory.Risky, true, 53, "正整数或 null");
        AddDispatch(SecurityPolicyKeys.DispatchMaxDepth, "成员最大嵌套深度", "团队最大递归派发深度（null 表示无限制）",
            EntrySchema.IntRange(0, 64, 1, nullable: true), dispatchDefaults.MaxDepth, AgentPolicyField.MaxDepth, PolicyAdvisory.Risky, true, 54, "非负整数或 null");
        AddDispatch(SecurityPolicyKeys.DispatchMaxBatchSize, "单批最大任务数", "单次 summon tasks[] 最大任务数（null 表示无限制）",
            EntrySchema.IntRange(1, 1024, 1, nullable: true), dispatchDefaults.MaxBatchSize, AgentPolicyField.MaxBatchSize, PolicyAdvisory.Safe, true, 55, "正整数或 null");
        AddDispatch(SecurityPolicyKeys.DispatchMaxTurns, "成员轮次上限", "单个成员回合数上限（null 表示无限制）",
            EntrySchema.IntRange(1, 10000, 1, nullable: true), dispatchDefaults.MaxTurnsCeiling, AgentPolicyField.MaxTurnsCeiling, PolicyAdvisory.Safe, true, 56, "正整数或 null");
        AddDispatch(SecurityPolicyKeys.DispatchAllowAttach, "允许接入已有会话", "是否允许将同项目普通会话接入团队",
            EntrySchema.Bool(), dispatchDefaults.AllowAttach, AgentPolicyField.AllowAttach, PolicyAdvisory.AskHuman, true, 57, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowFork, "允许 fork 工作树", "是否允许创建隔离 fork 工作树成员",
            EntrySchema.Bool(), dispatchDefaults.AllowFork, AgentPolicyField.AllowFork, PolicyAdvisory.Risky, true, 58, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowModelOverride, "允许覆写成员模型", "是否允许 summon 指定与上级不同的模型/档位",
            EntrySchema.Bool(), dispatchDefaults.AllowModelOverride, AgentPolicyField.AllowModelOverride, PolicyAdvisory.Safe, true, 59, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchDefaultModel, "默认成员模型", "未显式指定时成员使用的默认模型 ID",
            EntrySchema.Text(nullable: true), dispatchDefaults.DefaultModel, AgentPolicyField.DefaultModel, PolicyAdvisory.Safe, true, 60, "模型 ID 或 null");
        AddDispatch(SecurityPolicyKeys.DispatchDefaultEffort, "默认成员推理强度", "未显式指定时成员使用的默认推理档位",
            EntrySchema.Enum("off", "low", "medium", "high", "xhigh", "max"), dispatchDefaults.DefaultEffort, AgentPolicyField.DefaultEffort, PolicyAdvisory.Safe, true, 61, "off, low, medium, high, xhigh, max 或 null");
        AddDispatch(SecurityPolicyKeys.DispatchAllowedModels, "成员允许模型白名单", "非空时仅允许匹配清单的通配模型",
            EntrySchema.StringArray(), dispatchDefaults.AllowedModels, AgentPolicyField.AllowedModels, PolicyAdvisory.Risky, true, 62, "string[]（空表示不限）");
        AddDispatch(SecurityPolicyKeys.DispatchAllowSkills, "成员可使用技能", "是否允许团队成员调用 skill",
            EntrySchema.Bool(), dispatchDefaults.AllowSkills, AgentPolicyField.AllowSkills, PolicyAdvisory.Risky, true, 63, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowMcp, "成员可使用 MCP", "是否允许团队成员调用 mcp",
            EntrySchema.Bool(), dispatchDefaults.AllowMcp, AgentPolicyField.AllowMcp, PolicyAdvisory.Risky, true, 64, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowScripts, "成员可使用动态脚本", "是否允许团队成员调用或挂载 script",
            EntrySchema.Bool(), dispatchDefaults.AllowScripts, AgentPolicyField.AllowScripts, PolicyAdvisory.Risky, true, 65, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowExtensions, "成员可使用扩展工具", "是否允许团队成员使用已激活扩展工具",
            EntrySchema.Bool(), dispatchDefaults.AllowExtensions, AgentPolicyField.AllowExtensions, PolicyAdvisory.Risky, true, 66, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowMaxDepthOverride, "允许覆写嵌套深度（遗留）", "遗留兼容派发策略开关",
            EntrySchema.Bool(), dispatchDefaults.AllowMaxDepthOverride, AgentPolicyField.AllowMaxDepthOverride, PolicyAdvisory.ExplicitInstructionOnly, false, 67, "true / false");
        AddDispatch(SecurityPolicyKeys.DispatchAllowApprovalOverride, "允许覆写审批档位（遗留）", "遗留兼容派发策略开关",
            EntrySchema.Bool(), dispatchDefaults.AllowApprovalOverride, AgentPolicyField.AllowApprovalOverride, PolicyAdvisory.ExplicitInstructionOnly, false, 68, "true / false");

        // ── 5. FUMO 内核运行配置（8 项）──
        var shellChoices = new[] { "auto" }.Concat(CommandShells.All.Select(k => k.Id)).ToArray();
        var defaultShellName = CommandShells.Find(CommandShells.DefaultId)?.DisplayName ?? CommandShells.DefaultId;
        var shellChoiceItems = new[] { C("auto", $"默认 ({defaultShellName})") }
            .Concat(CommandShells.All.Select(k => C(k.Id, k.DisplayName))).ToArray();

        list.Add(new(
            Key: "fumo.shell",
            Aliases: ["fumoShell"],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "命令解释器",
            Description: "run_command 默认解释器（auto 按系统顺序自动选）",
            Owner: "fumo",
            Schema: EntrySchema.Enum(shellChoices),
            Default: J("auto"),
            Store: StoreFumo,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 1, Editor: "choice", Icon: "Terminal", UiOwner: "advanced", ChoiceItems: shellChoiceItems),
            AllowedText: "auto, " + string.Join(", ", CommandShells.All.Select(k => k.Id))));

        list.Add(new(
            Key: "fumo.shell-profile",
            Aliases: ["fumoShellProfile", "fumo.load-shell-profile"],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "加载 shell 配置文件",
            Description: "执行命令时是否加载用户配置文件（$PROFILE / AutoRun / --login）",
            Owner: "fumo",
            Schema: EntrySchema.Bool(),
            Default: J(fumoDefaults.LoadShellProfile),
            Store: StoreFumo,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 2, Editor: "toggle", UiOwner: "advanced"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: "fumo.command-timeout",
            Aliases: ["fumoCommandTimeout", "fumo.timeout"],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "命令默认超时（秒）",
            Description: "run_command 省略 timeout_seconds 时的默认超时秒数",
            Owner: "fumo",
            Schema: EntrySchema.IntRange(1, FumoSettings.MaxCommandTimeoutSeconds, 30),
            Default: J(fumoDefaults.CommandTimeoutSeconds),
            Store: StoreFumo,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 3, Editor: "number", UiOwner: "advanced"),
            AllowedText: $"1..{FumoSettings.MaxCommandTimeoutSeconds}"));

        list.Add(new(
            Key: "fumo.allow-command-timeout-override",
            Aliases: ["fumoAllowCommandTimeoutOverride", "allowCommandTimeoutOverride"],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "允许模型覆写命令超时",
            Description: "是否允许 run_command 显式传入 timeout_seconds 参数",
            Owner: "fumo",
            Schema: EntrySchema.Bool(),
            Default: J(fumoDefaults.AllowCommandTimeoutOverride),
            Store: StoreFumo,
            Apply: ApplyMode.Generation,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 4, Editor: "toggle", UiOwner: "advanced"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: "fumo.native-web-search",
            Aliases: ["fumoNativeWebSearch", "fumo.web-search"],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "模型原生联网搜索",
            Description: "是否允许通过线协议挂载模型服务端原生联网搜索",
            Owner: "fumo",
            Schema: EntrySchema.Bool(),
            Default: J(fumoDefaults.NativeWebSearch),
            Store: StoreFumo,
            Apply: ApplyMode.NextTurn,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Risky,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 5, Editor: "toggle", Icon: "Globe", UiOwner: "advanced"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: SettingKeys.FumoCheckpoints,
            Aliases: ["checkpoints", "shadow-git", "shadowgit", "fumo.shadow-git", "fumoCheckpoints"],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "工作区检查点模式",
            Description: "工作区检查点护栏模式（auto / on / off）",
            Owner: "fumo",
            Schema: EntrySchema.Enum("auto", "on", "off"),
            Default: J(fumoDefaults.EffectiveCheckpoints),
            Store: StoreFumo,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Risky,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 6, Editor: "choice", Icon: "History", UiOwner: "advanced",
                ChoiceItems: [C("auto", "自动"), C("on", "开启"), C("off", "关闭")]),
            AllowedText: "auto, on, off"));

        list.Add(new(
            Key: "fumo.project-doc-max-chars",
            Aliases: [],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "项目约定字符预算",
            Description: "AGENTS.md / CLAUDE.md / GEMINI.md 注入系统提示词的总字符预算",
            Owner: "fumo",
            Schema: EntrySchema.IntRange(1_000, FumoSettings.MaxProjectDocMaxChars, 1_000),
            Default: J(fumoDefaults.ProjectDocMaxChars),
            Store: StoreFumo,
            Apply: ApplyMode.Generation,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 7, Editor: "number", UiOwner: "advanced"),
            AllowedText: $"1..{FumoSettings.MaxProjectDocMaxChars}"));

        list.Add(new(
            Key: "fumo.rules-max-chars",
            Aliases: [],
            Kind: EntryKind.Setting,
            Category: "fumo",
            Title: "RULES.md 字符预算",
            Description: "RULES.md 恒定生效规则注入系统提示词的字符预算",
            Owner: "fumo",
            Schema: EntrySchema.IntRange(500, FumoSettings.MaxRulesMaxChars, 500),
            Default: J(fumoDefaults.RulesMaxChars),
            Store: StoreFumo,
            Apply: ApplyMode.Generation,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "运行与检查点", Order: 8, Editor: "number", UiOwner: "advanced"),
            AllowedText: $"1..{FumoSettings.MaxRulesMaxChars}"));

        // ── 6. 团队汇报策略（3 项）──
        list.Add(new(
            Key: SettingKeys.TeamCompletionDelivery,
            Aliases: [],
            Kind: EntryKind.Setting,
            Category: "team",
            Title: "子成员完成汇报",
            Description: "子成员结算后如何通知操作者（pull / passive / followup）",
            Owner: "permission-catalog",
            Schema: EntrySchema.Enum("pull", "passive", "followup"),
            Default: J(reportDefaults.EffectiveCompletionDelivery),
            Store: StoreTeam,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "团队协作汇报", Order: 40, Editor: "choice", UiOwner: "advanced",
                ChoiceItems: [C("pull", "拉取去重 (pull)"), C("passive", "静默等待 (passive)"), C("followup", "自动续回 (followup)")]),
            AllowedText: "pull, passive, followup"));

        list.Add(new(
            Key: SettingKeys.TeamBusyOperatorSend,
            Aliases: [],
            Kind: EntryKind.Setting,
            Category: "team",
            Title: "忙碌上级收成员消息",
            Description: "子成员给忙碌上级发 msg(send) 时的投递时机（in_turn / followup）",
            Owner: "permission-catalog",
            Schema: EntrySchema.Enum("in_turn", "followup"),
            Default: J(reportDefaults.EffectiveBusyOperatorSend),
            Store: StoreTeam,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "团队协作汇报", Order: 41, Editor: "choice", UiOwner: "advanced",
                ChoiceItems: [C("in_turn", "回合内可见 (in_turn)"), C("followup", "排队后发 (followup)")]),
            AllowedText: "in_turn, followup"));

        list.Add(new(
            Key: SettingKeys.TeamIdleRootSend,
            Aliases: [],
            Kind: EntryKind.Setting,
            Category: "team",
            Title: "空闲主会话收成员消息",
            Description: "子成员给空闲根会话发 msg(send) 是否唤醒（passive / wake）",
            Owner: "permission-catalog",
            Schema: EntrySchema.Enum("passive", "wake"),
            Default: J(reportDefaults.EffectiveIdleRootSend),
            Store: StoreTeam,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "团队协作汇报", Order: 42, Editor: "choice", UiOwner: "advanced",
                ChoiceItems: [C("passive", "不主动打扰 (passive)"), C("wake", "自动唤醒 (wake)")]),
            AllowedText: "passive, wake"));

        // ── 7. 浏览器权限键（5 项，仅人类侧）──
        ChoiceItemSpec[] browserPermChoices = [C("approval", "需要批准"), C("allow", "始终允许"), C("block", "禁止访问")];
        ChoiceItemSpec[] browserDownloadChoices = [C("approval", "需要批准"), C("allow", "始终允许"), C("block", "禁止下载")];

        list.Add(new(
            Key: BrowserEnabled, Aliases: [], Kind: EntryKind.Policy, Category: "browser",
            Title: "让智能体控制内置浏览器", Description: "关闭后智能体无法操作内置浏览器，人类手动使用不受影响",
            Owner: "app", Schema: EntrySchema.Bool(), Default: J(true), Store: StoreBrowser, Apply: ApplyMode.Live,
            ModelExposed: false, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Browser, "常规", Order: 1, Editor: "toggle", Icon: "Globe", UiOwner: "browser"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: BrowserSiteTools, Aliases: [], Kind: EntryKind.Policy, Category: "browser",
            Title: "启用站点工具（WebMCP）", Description: "是否向智能体暴露当前网页声明的 WebMCP 站点工具",
            Owner: "app", Schema: EntrySchema.Bool(), Default: J(true), Store: StoreBrowser, Apply: ApplyMode.Live,
            ModelExposed: false, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.Risky,
            Ui: new EntryUiBinding(SettingsSections.Browser, "权限与智能体控制", Order: 10, Editor: "toggle", Icon: "PuzzlePiece", UiOwner: "browser"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: BrowserDefaultBrowse, Aliases: [], Kind: EntryKind.Policy, Category: "browser",
            Title: "智能体浏览权限", Description: "未单独配置的域名的默认浏览放行策略",
            Owner: "app", Schema: EntrySchema.Enum("approval", "allow", "block"), Default: J("allow"), Store: StoreBrowser, Apply: ApplyMode.Live,
            ModelExposed: false, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Browser, "权限与智能体控制", Order: 11, Editor: "choice", Icon: "ShieldCheckmark", UiOwner: "browser", ChoiceItems: browserPermChoices),
            AllowedText: "approval, allow, block"));

        list.Add(new(
            Key: BrowserDefaultDownload, Aliases: [], Kind: EntryKind.Policy, Category: "browser",
            Title: "智能体下载权限", Description: "是否允许智能体触发内置浏览器文件下载",
            Owner: "app", Schema: EntrySchema.Enum("approval", "allow", "block"), Default: J("allow"), Store: StoreBrowser, Apply: ApplyMode.Live,
            ModelExposed: false, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Browser, "权限与智能体控制", Order: 12, Editor: "choice", Icon: "ArrowDownload", UiOwner: "browser", ChoiceItems: browserDownloadChoices),
            AllowedText: "approval, allow, block"));

        list.Add(new(
            Key: BrowserFullCdp, Aliases: [], Kind: EntryKind.Policy, Category: "browser",
            Title: "启用完整 CDP 开发者接入", Description: "允许直接通过 Chrome DevTools Protocol 操纵页面与网络",
            Owner: "app", Schema: EntrySchema.Bool(), Default: J(true), Store: StoreBrowser, Apply: ApplyMode.Live,
            ModelExposed: false, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Browser, "开发者模式", Order: 20, Editor: "toggle", Icon: "Code", UiOwner: "browser"),
            AllowedText: "true / false"));

        // ── 8. 只读自省项（不可上锁）──
        list.Add(new(
            Key: "security.rules.summary", Aliases: [], Kind: EntryKind.ReadOnly, Category: "security",
            Title: "规则表摘要", Description: "安全中心规则清单与禁用程序摘要（细则由人类在安全中心配置）",
            Owner: "permission-catalog", Schema: EntrySchema.Object(readOnly: true),
            Default: J(new { fileRules = 0, commandRules = 0, networkRules = 0, blockedPrograms = Array.Empty<string>() }),
            Store: StoreReadOnly, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: false, Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding(null, UiOwner: "security-center")));

        list.Add(new(
            Key: "project.trusted", Aliases: [], Kind: EntryKind.ReadOnly, Category: "security",
            Title: "项目信任状态", Description: "项目是否已获人类信任（决定能否加载 .fumo/tools、skills、mcp.json、依赖命令）",
            Owner: "permission-catalog", Schema: EntrySchema.Bool(), Default: J(false),
            Store: StoreReadOnly, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: false, Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding(null, UiOwner: "security-center")));

        list.Add(new(
            Key: "agent.grants", Aliases: [], Kind: EntryKind.ReadOnly, Category: "agent",
            Title: "当前成员协作授权", Description: "当前身份持有的成员级能力授权位（经 team(policy) 对下属调整）",
            Owner: "kernel", Schema: EntrySchema.Text(), Default: J(AgentGrants.All.ToString()),
            Store: StoreReadOnly, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: false, Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(null, UiOwner: "kernel")));

        list.Add(new(
            Key: "agent.edges", Aliases: [], Kind: EntryKind.ReadOnly, Category: "agent",
            Title: "当前成员通讯边授权", Description: "当前身份允许的通讯边类型（Operator / Peer / Introduction / Host）",
            Owner: "kernel", Schema: EntrySchema.Text(), Default: J(AgentEdges.All.ToString()),
            Store: StoreReadOnly, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: false, Advisory: PolicyAdvisory.Risky,
            Ui: new EntryUiBinding(null, UiOwner: "kernel")));

        // ── 9. 元侧边栏与灵动岛总控权限（SurfaceControl，6 项）──
        list.Add(new(
            Key: UiSidebarControl, Aliases: [], Kind: EntryKind.SurfaceControl, Category: "ui",
            Title: "侧栏与页签控制", Description: "模型对元侧边栏与页签目录的操控等级（full / manage-model-tabs / toggle-only / readonly）",
            Owner: "ui", Schema: EntrySchema.Enum("full", "manage-model-tabs", "toggle-only", "readonly"), Default: J("full"),
            Store: StoreSurface, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "元侧边栏与灵动岛权限", Order: 70, Editor: "choice", Icon: "PanelRight", UiOwner: "advanced",
                ChoiceItems: [C("full", "完全控制 (full)"), C("manage-model-tabs", "仅管理模型页签"), C("toggle-only", "仅切换显隐/激活"), C("readonly", "只读自省")]),
            AllowedText: "full, manage-model-tabs, toggle-only, readonly"));

        list.Add(new(
            Key: UiSidebarScripts, Aliases: [], Kind: EntryKind.SurfaceControl, Category: "ui",
            Title: "动态界面脚本执行", Description: "允许模型通过 surface 挂载动态脚本界面（all / session / off；可用 Bounded 锁限定为 session）",
            Owner: "ui", Schema: EntrySchema.Enum("all", "session", "off"), Default: J("all"),
            Store: StoreSurface, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.Risky,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "元侧边栏与灵动岛权限", Order: 71, Editor: "choice", Icon: "Code", UiOwner: "advanced",
                ChoiceItems: [C("all", "全局+项目+会话 (all)"), C("session", "仅限当前会话 (session)"), C("off", "禁用动态脚本 (off)")]),
            AllowedText: "all, session, off (或 true/false)"));

        list.Add(new(
            Key: UiSidebarProtectedTabs, Aliases: [], Kind: EntryKind.SurfaceControl, Category: "ui",
            Title: "受保护侧栏页签", Description: "禁止模型隐藏或删除的固定侧栏页签 ID 列表",
            Owner: "ui", Schema: EntrySchema.StringArray(64), Default: J(Array.Empty<string>()),
            Store: StoreSurface, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.AskHuman,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "元侧边栏与灵动岛权限", Order: 72, Editor: "list", Icon: "Pin", UiOwner: "advanced"),
            AllowedText: "string[]（页签 ID，逗号或分号分隔）"));

        list.Add(new(
            Key: UiIslandControl, Aliases: [], Kind: EntryKind.SurfaceControl, Category: "ui",
            Title: "灵动岛交互控制", Description: "允许模型读写 App 顶部灵动岛的卡片、状态胶囊与动作磁贴（full / cards / chips-only / off）",
            Owner: "ui", Schema: EntrySchema.Enum("full", "cards", "chips-only", "off"), Default: J("full"),
            Store: StoreSurface, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "元侧边栏与灵动岛权限", Order: 73, Editor: "choice", Icon: "Sparkle", UiOwner: "advanced",
                ChoiceItems: [C("full", "卡片+胶囊+动作 (full)"), C("cards", "卡片与胶囊 (cards)"), C("chips-only", "仅轻量胶囊 (chips-only)"), C("off", "禁止模型写入 (off)")]),
            AllowedText: "full, cards, chips-only, off (或 true/false)"));

        list.Add(new(
            Key: UiIslandChip, Aliases: [], Kind: EntryKind.SurfaceControl, Category: "ui",
            Title: "灵动岛状态胶囊", Description: "是否允许在灵动岛折叠胶囊上更新状态微徽标",
            Owner: "ui", Schema: EntrySchema.Bool(), Default: J(true),
            Store: StoreSurface, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "元侧边栏与灵动岛权限", Order: 74, Editor: "toggle", Icon: "Sparkle", UiOwner: "advanced"),
            AllowedText: "true / false"));

        list.Add(new(
            Key: UiSurfaceNativeCompile, Aliases: [], Kind: EntryKind.SurfaceControl, Category: "ui",
            Title: "允许编译原生扩展UI", Description: "高风险：允许从脚本工作区编译原生扩展并重载插件目录（还须项目已受信任且具备 SessionCSharp 授权）",
            Owner: "ui", Schema: EntrySchema.Bool(), Default: J(false),
            Store: StoreSurface, Apply: ApplyMode.Live,
            ModelExposed: true, PromptVisible: false, Lockable: true, Advisory: PolicyAdvisory.ExplicitInstructionOnly,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "元侧边栏与灵动岛权限", Order: 75, Editor: "toggle", Icon: "Wrench", UiOwner: "advanced"),
            AllowedText: "true / false"));

        // ── 10. 纯人类配置条目（ModelExposed: false, Lockable: false — UI 单真源索引与渲染）──
        void AddHumanSetting(string key, string category, string title, string? desc, JsonElement schema, object? defVal,
            string store, ApplyMode apply, string page, string group, int order, string? editor = null, string? icon = null, ChoiceItemSpec[]? choices = null)
        {
            list.Add(new(
                Key: key, Aliases: [], Kind: EntryKind.Setting, Category: category,
                Title: title, Description: desc, Owner: "app", Schema: schema, Default: J(defVal),
                Store: store, Apply: apply, ModelExposed: false, PromptVisible: false, Lockable: false, Advisory: PolicyAdvisory.Safe,
                Ui: new EntryUiBinding(page, group, Order: order, Editor: editor, Icon: icon, UiOwner: page, ChoiceItems: choices)));
        }

        // 性能与内存
        AddHumanSetting("performance.software-rendering", "performance", "软件渲染", "禁用 GPU 硬件加速与 D3D/ANGLE，显著降低内存占用（重启生效）",
            EntrySchema.Bool(), false, StoreSettings, ApplyMode.Restart, SettingsSections.Performance, "内存优化", 1, "toggle", "Settings");
        AddHumanSetting("performance.disable-visual-effects", "performance", "关闭视觉特效", "关闭亚克力玻璃/模糊采样等重绘特效（立即生效）",
            EntrySchema.Bool(), false, StoreSettings, ApplyMode.Live, SettingsSections.Performance, "内存优化", 2, "toggle", "Settings");
        AddHumanSetting("performance.reduce-terminal-scrollback", "performance", "减少终端回滚", "内置终端最大回滚行数由 1500 行降为 500 行（新终端生效）",
            EntrySchema.Bool(), false, StoreSettings, ApplyMode.Generation, SettingsSections.Performance, "内存优化", 3, "toggle", "Terminal");
        AddHumanSetting("performance.reduce-browser-memory", "performance", "浏览器后台降内存", "后台浏览器页签降低 WebView2 内存优先级并延迟创建实例",
            EntrySchema.Bool(), false, StoreSettings, ApplyMode.Live, SettingsSections.Performance, "内存优化", 4, "toggle", "Globe");

        // 后台与托盘
        AddHumanSetting("background.exit-while-running", "background", "关窗或退出时存在运行中任务", "控制窗口关闭或退出应用时对活跃会话与后台作业的处置方式",
            EntrySchema.Enum("ask", "background", "stop"), "ask", StoreSettings, ApplyMode.Live, SettingsSections.Background, "关闭与后台", 1, "choice", "History",
            [C("ask", "每次询问"), C("background", "转为后台继续运行"), C("stop", "停止任务并退出")]);
        AddHumanSetting("background.close-to-tray", "background", "关闭窗口时最小化到托盘", "主窗口关闭时不直接退出进程，保留托盘常驻图标",
            EntrySchema.Bool(), false, StoreSettings, ApplyMode.Live, SettingsSections.Background, "关闭与后台", 2, "toggle", "WindowNew");

        // 浏览器人类偏好
        ChoiceItemSpec[] openTargets = [C("builtin", "内置浏览器"), C("system", "系统默认浏览器")];
        ChoiceItemSpec[] screenshotModes = [C("always", "始终包含"), C("ask", "询问"), C("never", "从不")];
        AddHumanSetting("browser.web-url-open-target", "browser", "网页链接打开位置", "点击普通 http/https 链接时的默认打开载体",
            EntrySchema.Enum("builtin", "system"), "builtin", StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 2, "choice", "Globe", openTargets);
        AddHumanSetting("browser.local-url-open-target", "browser", "本地文件打开位置", "点击本地 HTML/文件链接时的打开载体",
            EntrySchema.Enum("builtin", "system"), "builtin", StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 3, "choice", "Folder", openTargets);
        AddHumanSetting("browser.show-full-url", "browser", "显示完整网址", "地址栏显示包含协议、查询参数与锚点的完整 URL",
            EntrySchema.Bool(), true, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 4, "toggle", "Search");
        AddHumanSetting("browser.screenshot-mode", "browser", "截图策略", "视觉标注及浏览交互时是否自动截取页面图像",
            EntrySchema.Enum("always", "ask", "never"), "ask", StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 5, "choice", "ZoomIn", screenshotModes);
        AddHumanSetting("browser.default-download-directory", "browser", "默认下载目录", "内置浏览器保存下载文件的默认文件夹（留空使用系统下载目录）",
            EntrySchema.Text(), "", StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "下载", 13, "text", "Folder");
        AddHumanSetting("browser.search-url-template", "browser", "默认搜索模板", "地址栏输入非网址关键字时跳转的搜索模板（{0} 为转义词）",
            EntrySchema.Text(), "https://www.google.com/search?q={0}", StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 6, "text", "Search");
        AddHumanSetting("browser.user-agent", "browser", "自定义 User-Agent", "留空使用 WebView2 内置默认值",
            EntrySchema.Text(), "", StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 7, "text", "Code");
        AddHumanSetting("browser.enable-autofill", "browser", "表单自动填充", "在内置浏览器页面启用常用表单自动填充",
            EntrySchema.Bool(), true, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 8, "toggle", "Person");
        AddHumanSetting("browser.enable-password-autosave", "browser", "密码自动保存", "启用 WebView2 内置网页密码保存提示",
            EntrySchema.Bool(), true, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "常规", 9, "toggle", "Key");
        AddHumanSetting("browser.annotation-include-screenshot", "browser", "标注时附带区域截图", "页面标注回传给对话时同时附上对应区域截图",
            EntrySchema.Bool(), true, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "标注", 14, "toggle", "ArrowDownload");
        AddHumanSetting("browser.prompt-download-location", "browser", "下载前询问保存位置", "触发文件下载时弹出保存目录选择框",
            EntrySchema.Bool(), false, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "下载", 15, "toggle", "ArrowDownload");
        AddHumanSetting("browser.download-history-enabled", "browser", "记录下载历史", "在浏览器设置页保留最近下载文件清单",
            EntrySchema.Bool(), true, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "下载", 16, "toggle", "History");
        AddHumanSetting("browser.memory-budget-mb", "browser", "内存总预算（MB）", "WebView2 子进程内存预算上限（128–8192 MB）",
            EntrySchema.IntRange(128, 8192, 64), 500, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "内存生命周期", 30, "number", "Speedometer");
        AddHumanSetting("browser.hot-tab-limit", "browser", "热页签数量上限", "同时常驻 WebView2 Controller 的页签数（1–12）",
            EntrySchema.IntRange(1, 12, 1), 3, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "内存生命周期", 31, "number", "Speedometer");
        AddHumanSetting("browser.suspend-minutes", "browser", "后台挂起时间（分钟）", "非活动页签进入省电挂起的空闲分钟数（1–60）",
            EntrySchema.IntRange(1, 60, 1), 2, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "内存生命周期", 32, "number", "History");
        AddHumanSetting("browser.discard-minutes", "browser", "后台释放时间（分钟）", "非活动页签释放内核进程的空闲分钟数（2–180）",
            EntrySchema.IntRange(2, 180, 1), 5, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "内存生命周期", 33, "number", "History");
        AddHumanSetting("browser.discard-all-minutes", "browser", "全后台释放时间（分钟）", "切出浏览器后释放全部后台页签的分钟数（3–360）",
            EntrySchema.IntRange(3, 360, 1), 10, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "内存生命周期", 34, "number", "History");
        AddHumanSetting("browser.external-enabled", "browser", "启用外部浏览器控制桥", "开启本机回环桥服务，允许 Chrome/Edge 扩展连接当前工作台",
            EntrySchema.Bool(), false, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "设备自带浏览器控制扩展", 40, "toggle", "PuzzlePiece");
        AddHumanSetting("browser.external-port", "browser", "控制桥首选端口", "外部浏览器扩展连接端口（1024–65535）",
            EntrySchema.IntRange(1024, 65535, 1), 54321, StoreBrowser, ApplyMode.Live, SettingsSections.Browser, "设备自带浏览器控制扩展", 41, "number", "PlugConnected");

        // 会话与消息（Functions）
        AddHumanSetting("functions.message-actions", "functions", "消息操作常显", "始终显示消息复制/编辑等动作栏，否则仅悬停显示",
            EntrySchema.Bool(), false, StoreUi, ApplyMode.Live, SettingsSections.Functions, "消息卡片", 1, "toggle");
        AddHumanSetting("functions.show-change-summary", "functions", "逐轮变更摘要", "在每轮助手回复底部汇总本次修改的文件清单",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Live, SettingsSections.Functions, "消息卡片", 2, "toggle");
        AddHumanSetting("functions.show-artifact-summary", "functions", "逐轮生成产物", "展示每轮生成的工件与文件附件列表",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Live, SettingsSections.Functions, "消息卡片", 3, "toggle");
        AddHumanSetting("functions.show-avatars", "functions", "头像", "消息旁显示用户与助手头像标识",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Live, SettingsSections.Functions, "显示要素", 4, "toggle");
        AddHumanSetting("functions.show-user-names", "functions", "用户名称", "显示用户消息发送者称呼",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Live, SettingsSections.Functions, "显示要素", 5, "toggle");
        AddHumanSetting("functions.show-assistant-names", "functions", "助手名称", "显示助手消息发送者名称",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Live, SettingsSections.Functions, "显示要素", 6, "toggle");
        AddHumanSetting("functions.show-message-times", "functions", "消息时间", "在消息卡片中展示发送时间",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Live, SettingsSections.Functions, "显示要素", 7, "toggle");
        AddHumanSetting("functions.composer-width", "functions", "输入区宽度", "聊天输入区的水平宽度模式",
            EntrySchema.Enum("wide", "reading", "hidden"), "wide", StoreUi, ApplyMode.Live, SettingsSections.Functions, "输入区", 8, "choice", null,
            [C("wide", "全宽"), C("reading", "跟随阅读宽度"), C("hidden", "沉浸式")]);
        AddHumanSetting("functions.user-name", "functions", "用户称呼", "在界面与提示中代表你的称呼",
            EntrySchema.Text(), "你", StoreUi, ApplyMode.Live, "functions.names", "名称", 1, "text");
        AddHumanSetting("functions.assistant-name", "functions", "助手名称", "在界面与提示中代表助手的名称",
            EntrySchema.Text(), "FuFuCode", StoreUi, ApplyMode.Live, "functions.names", "名称", 2, "text");
        AddHumanSetting("functions.session-naming", "functions", "自动取名", "新会话首次对话后自动生成标题的方式",
            EntrySchema.Enum("model", "mechanical"), "model", StoreUi, ApplyMode.Live, "functions.names", "自动取名", 3, "choice", null,
            [C("model", "模型取名"), C("mechanical", "截取首条消息")]);
        AddHumanSetting("functions.use-names-in-prompt", "functions", "把名称偏好发送给模型", "在系统提示中告知模型你设定的用户称呼与助手名称",
            EntrySchema.Bool(), true, StoreUi, ApplyMode.Generation, "functions.names", "名称", 4, "toggle");

        AppendExtraHumanSettings(list);

        // ── 11. 设置导航一级页与子页（EntryKind.Page，唯一真源）──
        var pageOrder = 1;
        void AddPage(string id, string title, string tier, string searchTerms, string icon, string paletteKey)
        {
            list.Add(new(
                Key: "ui.page." + id, Aliases: [], Kind: EntryKind.Page, Category: "ui",
                Title: title, Description: null, Owner: "app", Schema: null, Default: null,
                Store: null, Apply: ApplyMode.Live, ModelExposed: false, PromptVisible: false, Lockable: false,
                Advisory: PolicyAdvisory.Safe,
                Ui: new EntryUiBinding(id, Group: "primary", Order: pageOrder++, Icon: icon, PaletteKey: paletteKey, SearchTerms: searchTerms, Tier: tier, UiOwner: id),
                Ref: id));
        }

        // 基础类（顺序受 SettingsTests 与 SettingsCatalogTests 保护）
        AddPage("appearance", "外观", "Basic",
            "主题 皮肤 skin Fluent 亮色 暗色 强调色 字体 英文 中文 font 字号 密度 圆角 阅读宽度 停靠区 页面位置 显隐 入口位置 appearance theme layout dock",
            "Color", "Accent");
        AddPage("about", "关于", "Basic",
            "版本 数据目录 配置目录 日志 诊断 更新 runtime about update",
            "Info", "Neutral");
        AddPage("network", "网络与端点", "Basic",
            "代理 自定义端点 API Key 环境变量 URL proxy endpoint provider",
            "Globe", "Green");
        AddPage("shortcuts", "键盘快捷键", "Basic",
            "快捷键 按键 绑定 冲突 keyboard shortcuts",
            "Keyboard", "Neutral");
        AddPage("models", "模型与思考", "Basic",
            "模型 思考 等级 默认 提供商 model thinking provider",
            "Brain", "Orange");
        AddPage("security", "安全中心", "Basic",
            "安全 规则 文件 命令 网络 敏感 密钥 注入 审批 放行 审计 约束 security permissions secrets audit allowlist",
            "ShieldCheckmark", "Green");
        AddPage("storage", "储存", "Basic",
            "空间 占用 缓存 日志 保留 清理 storage cache logs",
            "Folder", "Neutral");
        AddPage("performance", "性能与内存", "Basic",
            "内存 优化 软件渲染 GPU 动画 玻璃 终端 回滚 performance memory render gpu software",
            "Speedometer", "Orange");
        AddPage("advanced", "高级", "Basic",
            "高级 FUMO 内核 shell 命令解释器 PowerShell pwsh cmd Git Bash 超时 配置文件 run_command 联网 搜索 web_search native 影子 git 检查点 checkpoint checkpoints 写入隔离 沙箱 sandbox 可写目录 模型授权 元侧边栏 灵动岛 advanced kernel surface island",
            "Wrench", "Neutral");

        // 大功能
        AddPage("marketplace", "扩展", "Features",
            "扩展 插件 市场 商店 安装 卸载 浏览器控制 extensions plugins marketplace",
            "PuzzlePiece", "Purple");
        AddPage("browser", "浏览器", "Features",
            "Browser Use 网页 导航 链接 CDP 控制 下载 历史 缓存 权限 扩展桥 browser cdp web",
            "Globe", "Blue");
        AddPage("terminal", "终端", "Features",
            "终端 命令 shell 输出 复制 粘贴 字体 terminal shell",
            "Terminal", "Accent");

        // 其他
        AddPage("notifications", "通知", "Other",
            "完成 失败 权限 问题 审批 提醒 失焦 notification",
            "Alert", "Yellow");
        AddPage("background", "后台与托盘", "Other",
            "后台 常驻 托盘 关闭窗口 最小化 退出 单实例 tray background close minimize single instance",
            "WindowNew", "Accent");
        AddPage("config", "配置文件", "Other",
            "JSON 导入 导出 项目覆盖 全局 ui.json config",
            "Code", "Violet");
        AddPage("functions", "会话与消息", "Other",
            "消息 摘要 头像 名称 输入区 显示 选项 功能 function detail",
            "AppsList", "Accent");
        AddPage("memory", "记忆", "Other",
            "记忆 记住 偏好 更正 MEMORY.md memory remember",
            "Brain", "Violet");

        var subOrder = 1;
        void AddSubPage(string id, string title, string searchTerms)
        {
            list.Add(new(
                Key: "ui.subpage." + id, Aliases: [], Kind: EntryKind.Page, Category: "ui",
                Title: title, Description: null, Owner: "app", Schema: null, Default: null,
                Store: null, Apply: ApplyMode.Live, ModelExposed: false, PromptVisible: false, Lockable: false,
                Advisory: PolicyAdvisory.Safe,
                Ui: new EntryUiBinding(id, Group: "subpage", Order: subOrder++, SearchTerms: searchTerms, UiOwner: id),
                Ref: id));
        }

        AddSubPage("appearance", "外观", "主题 皮肤 skin Fluent 亮色 暗色 强调色 字号 密度 圆角 阅读宽度 theme accent font");
        AddSubPage("appearance.arrange", "前端功能排布", "停靠区 页面位置 显隐 状态栏 入口位置 dock layout page");
        AddSubPage("appearance.arrange.aux", "辅助栏", "辅助 left right auxiliary");
        AddSubPage("functions", "会话与消息", "消息 摘要 头像 名称 输入区 显示 message");
        AddSubPage("functions.names", "名称", "名称 用户称呼 助手名称 name");
        AddSubPage("functions.floating", "通知提示", "通知 提醒 渠道 浮动 notifications");
        AddSubPage("models.providers", "提供商", "提供商 端点 provider endpoint 模型 model magpie");
        AddSubPage("models.providers.add", "添加提供商", "添加 提供商 预设 provider preset");
        AddSubPage("models.providers.edit", "选择模型", "模型 选择 勾选 model select");
        AddSubPage("marketplace.backend", "后端内核", "后端 内核 engine backend native");
        AddSubPage("marketplace.capability", "智能体能力", "能力 浏览器控制 capability browser");
        AddSubPage("marketplace.service", "后台服务", "服务 后台 service remote");
        AddSubPage("marketplace.automation", "工作流与自动化", "自动化 工作流 automation workflow");
        AddSubPage("marketplace.workspace", "工作区", "工作区 终端 文件 workspace terminal layerfs");
        AddSubPage("marketplace.tools", "工具扩展", "工具 扩展 tools extension");
        AddSubPage("security.files", "文件规则", "路径 文件 权限 file");
        AddSubPage("security.commands", "命令规则", "程序 命令 高危 shell command");
        AddSubPage("security.network", "网络规则", "域名 HTTP network");
        AddSubPage("security.sensitive", "敏感信息保护", "敏感 密钥 token secret");
        AddSubPage("security.prompts", "系统提示约束", "提示 约束 prompt review");
        AddSubPage("security.allowlist", "始终允许放行表", "始终允许 放行 审批 allowlist approval");
        AddSubPage("security.audit", "安全审计", "审计 日志 audit");

        return Array.AsReadOnly(list.ToArray());
    }

    public static IReadOnlyList<RegistryEntry> GetNavPages() =>
        StaticEntriesValue
            .Where(e => e.Kind == EntryKind.Page && string.Equals(e.Ui?.Group, "primary", StringComparison.Ordinal))
            .OrderBy(e => e.Ui?.Order ?? int.MaxValue)
            .ToArray();

    public static IReadOnlyList<RegistryEntry> GetNavSubPages() =>
        StaticEntriesValue
            .Where(e => e.Kind == EntryKind.Page && string.Equals(e.Ui?.Group, "subpage", StringComparison.Ordinal))
            .OrderBy(e => e.Ui?.Order ?? int.MaxValue)
            .ToArray();

    public static IReadOnlyList<RegistryEntry> EntriesForPage(string pageId) =>
        StaticEntriesValue
            .Where(e => e.Kind != EntryKind.Page && string.Equals(e.Ui?.Page, pageId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Ui?.Order ?? int.MaxValue)
            .ToArray();

    private static Dictionary<string, RegistryEntry> BuildLookup(IReadOnlyList<RegistryEntry> entries)
    {
        var map = new Dictionary<string, RegistryEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in entries)
        {
            map[def.Key] = def;
            foreach (var alias in def.Aliases)
                map[alias] = def;
        }
        return map;
    }

    public static object? UnwrapJsonDefault(JsonElement? defaultElem)
    {
        if (defaultElem is not { } el) return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetInt32(out var i) ? i : el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el
        };
    }
}
