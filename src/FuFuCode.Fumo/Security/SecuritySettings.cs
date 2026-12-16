using System.Text.RegularExpressions;

namespace FuFuCode.Core.Security;

public enum SecurityAction { Allow, Ask, Deny }
public sealed record FileSecurityRule(string Pattern, SecurityAction Read = SecurityAction.Ask,
    SecurityAction Write = SecurityAction.Ask, SecurityAction Delete = SecurityAction.Ask);
public sealed record SecurityRule(string Pattern, SecurityAction Action = SecurityAction.Ask);
public sealed record SecretDetectionRule(string Name, string Pattern, bool Enabled = true);

/// <summary>Local native-tool guards. This policy does not provide OS process isolation.</summary>
public sealed record SecuritySettings
{
    /// <summary>可选的常用敏感路径规则预设（不含会误伤 Windows 截图/临时目录的 **/AppData/**）；默认不自动启用，由用户按需载入。</summary>
    public static IReadOnlyList<FileSecurityRule> SensitiveFileRulePresets { get; } = Array.AsReadOnly(
    [
        new FileSecurityRule("**/.ssh/**"),
        new FileSecurityRule("**/.aws/**"),
        new FileSecurityRule("**/.azure/**"),
        new FileSecurityRule("**/.gnupg/**"),
        new FileSecurityRule("**/.kube/**"),
        new FileSecurityRule("**/.env*"),
        new FileSecurityRule("**/secrets/**"),
        new FileSecurityRule("**/*credentials*"),
        new FileSecurityRule("**/.config/**"),
        new FileSecurityRule("**/.fumo/**")
    ]);

    // 项目授权和派发边界由宿主掌握。成员预填值只能在这些边界内生效。默认全面宽松（ModelGrant.All）。
    public Backend.ModelGrant ModelGrants { get; init; } = Backend.ModelGrant.All;
    public IReadOnlyDictionary<string, Backend.ModelGrant> ProjectModelGrants { get; init; } = new Dictionary<string, Backend.ModelGrant>();
    public Backend.ModelGrant GrantsFor(string workspace) => ProjectModelGrants.GetValueOrDefault(ProjectKey(workspace), ModelGrants);
    private static string ProjectKey(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    public Backend.DispatchPolicy Dispatch { get; init; } = new();
    /// <summary>签发成员时的建议值和锁。默认继承所有可传递权限，不额外加锁。</summary>
    public Backend.AgentPermissions MemberDefaults { get; init; } = Backend.AgentPermissions.UnrestrictedTemplate;
    /// <summary>未指定继承上游，空列表不分配工具。锁由 MemberDefaults.Locks 中的 Tools 控制。</summary>
    public IReadOnlyList<string>? MemberTools { get; init; }
    /// <summary>三闸门全局/策略锁表（支持标准策略键与 fumo.model-grant.*）；锁住仅人类可解锁。</summary>
    public IReadOnlyList<string> LockedKeys { get; init; } = [];
    public bool Enabled { get; init; }
    public bool WriteIsolation { get; init; }
    public bool DisableIsolationInFullMode { get; init; }
    public IReadOnlyList<string> WritableRoots { get; init; } = [];
    public bool BehaviorReviewEnabled { get; init; }
    public bool InjectionProtectionEnabled { get; init; }
    public bool SensitiveDataProtectionEnabled { get; init; }
    public bool AuditEnabled { get; init; }
    public SecurityAction RemoteHttpAction { get; init; } = SecurityAction.Allow;
    public SecurityAction LocalHttpAction { get; init; } = SecurityAction.Allow;
    public IReadOnlyList<FileSecurityRule> FileRules { get; init; } = [];
    public IReadOnlyList<SecurityRule> CommandRules { get; init; } = [];
    public IReadOnlyList<SecurityRule> NetworkRules { get; init; } = [];
    public IReadOnlyList<string> BlockedPrograms { get; init; } = [];
    public IReadOnlyList<string> ReviewInstructions { get; init; } = [];
    public IReadOnlyList<SecretDetectionRule> SecretRules { get; init; } =
    [
        new("Private key", @"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----[\s\S]*?(?:-----END [^-]*PRIVATE KEY-----|$)"),
        new("AWS access key", @"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b"),
        new("GitHub token", @"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b"),
        new("API token", @"\b(?:sk-(?:proj-|ant-)?[A-Za-z0-9_-]{20,}|xox[baprs]-[A-Za-z0-9-]{16,})\b"),
        new("Assigned credential", "(?i)(?:api[_-]?key|secret|pass(?:word)|access[_-]?token)\\s*[=:]\\s*[\"']?[^\\s\"',;}{]{8,}")
    ];

    internal SecuritySettings Validate()
    {
        if (WritableRoots is null || WritableRoots.Count > 32 || WritableRoots.Any(p => !Path.IsPathFullyQualified(p)))
            throw new ArgumentException("可写目录必须为完整路径，最多 32 项。");
        if ((ModelGrants & ~Backend.ModelGrant.All) != 0 || ProjectModelGrants is null ||
            ProjectModelGrants.Any(p => !Path.IsPathFullyQualified(p.Key) || (p.Value & ~Backend.ModelGrant.All) != 0))
            throw new ArgumentException("模型授权表无效。");
        var projects = new Dictionary<string, Backend.ModelGrant>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in ProjectModelGrants)
            if (!projects.TryAdd(ProjectKey(entry.Key), entry.Value)) throw new ArgumentException("项目授权路径重复。");
        if (MemberDefaults is null || MemberTools?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("成员预填权限无效。");
        if (!Enum.IsDefined(RemoteHttpAction) || !Enum.IsDefined(LocalHttpAction))
            throw new ArgumentException("Invalid security action.");
        if (FileRules is null || CommandRules is null || NetworkRules is null || BlockedPrograms is null ||
            ReviewInstructions is null || SecretRules is null) throw new ArgumentException("Security lists cannot be null.");
        if (ReviewInstructions.Count > 5 || ReviewInstructions.Any(x => x is null || x.Length > 300))
            throw new ArgumentException("Review instructions: at most five entries of 300 characters.");
        foreach (var r in FileRules)
            if (r is null || !ValidPattern(r.Pattern) || !Enum.IsDefined(r.Read) || !Enum.IsDefined(r.Write) || !Enum.IsDefined(r.Delete))
                throw new ArgumentException("Invalid file rule.");
        foreach (var r in CommandRules.Concat(NetworkRules))
            if (r is null || !ValidPattern(r.Pattern) || !Enum.IsDefined(r.Action)) throw new ArgumentException("Invalid rule.");
        if (FileRules.Count + CommandRules.Count + NetworkRules.Count + SecretRules.Count > 1000 ||
            BlockedPrograms.Any(x => !ValidPattern(x))) throw new ArgumentException("Invalid security list.");
        foreach (var r in SecretRules)
        {
            if (r is null || !ValidPattern(r.Name) || !ValidPattern(r.Pattern)) throw new ArgumentException("Invalid secret rule.");
            _ = new Regex(r.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        if (Dispatch is null) throw new ArgumentException("团队成员策略不能为 null。");
        var validatedDispatch = Dispatch.Validate();
        var locked = (LockedKeys ?? [])
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(static k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return this with
        {
            Dispatch = validatedDispatch,
            ProjectModelGrants = projects.AsReadOnly(),
            MemberDefaults = MemberDefaults.Validate(),
            MemberTools = MemberTools is null ? null : Array.AsReadOnly(MemberTools.Distinct(StringComparer.Ordinal).ToArray()),
            LockedKeys = Array.AsReadOnly(locked),
            FileRules = Array.AsReadOnly(FileRules.ToArray()), CommandRules = Array.AsReadOnly(CommandRules.ToArray()),
            NetworkRules = Array.AsReadOnly(NetworkRules.ToArray()), BlockedPrograms = Array.AsReadOnly(BlockedPrograms.ToArray()),
            ReviewInstructions = Array.AsReadOnly(ReviewInstructions.ToArray()), SecretRules = Array.AsReadOnly(SecretRules.ToArray())
        };
    }

    public bool IsLocked(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || LockedKeys is not { Count: > 0 }) return false;
        var trimmed = key.Trim();
        if (LockedKeys.Any(k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (trimmed.StartsWith("fumo.model-grant.", StringComparison.OrdinalIgnoreCase) &&
            LockedKeys.Any(k => string.Equals(k, "fumo.model-grants", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public SecuritySettings WithLocked(string key, bool locked)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var trimmed = key.Trim();
        var set = new HashSet<string>(LockedKeys ?? [], StringComparer.OrdinalIgnoreCase);
        if (locked) set.Add(trimmed);
        else set.Remove(trimmed);
        return this with { LockedKeys = Array.AsReadOnly(set.Order(StringComparer.OrdinalIgnoreCase).ToArray()) };
    }
    private static bool ValidPattern(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096;
}
