using System.Diagnostics.CodeAnalysis;

namespace FuFuCode.Core.Backend;

/// <summary>统一权限键目录的静态定义投影（由 <see cref="CapabilityRegistry"/> 唯一真源派生，不再重复声明）。</summary>
public sealed record LockKeyDef(
    string Key,
    string[] Aliases,
    string ValueStore,
    bool Lockable,
    bool ModelExposed,
    bool PromptVisible,
    string? UiOwner);

/// <summary>
/// 权限键目录兼容门面：全部条目定义已统一收归 <see cref="CapabilityRegistry"/>（一表 · 一锁 · 多面），
/// 本类仅向既有多端调用方与测试投影 <see cref="LockKeyDef"/> 与校验语义。
/// </summary>
public static class PermissionKeyRegistry
{
    public const string SessionApproval = CapabilityRegistry.SessionApproval;
    public const string BrowserEnabled = CapabilityRegistry.BrowserEnabled;
    public const string BrowserSiteTools = CapabilityRegistry.BrowserSiteTools;
    public const string BrowserDefaultBrowse = CapabilityRegistry.BrowserDefaultBrowse;
    public const string BrowserDefaultDownload = CapabilityRegistry.BrowserDefaultDownload;
    public const string BrowserFullCdp = CapabilityRegistry.BrowserFullCdp;

    public const string StoreSession = CapabilityRegistry.StoreSession;
    public const string StoreSecurity = CapabilityRegistry.StoreSecurity;
    public const string StoreFumo = CapabilityRegistry.StoreFumo;
    public const string StoreTeam = CapabilityRegistry.StoreTeam;
    public const string StoreExtensions = CapabilityRegistry.StoreExtensions;
    public const string StoreBrowser = CapabilityRegistry.StoreBrowser;
    public const string StoreReadOnly = CapabilityRegistry.StoreReadOnly;

    private static readonly IReadOnlyList<LockKeyDef> CachedStatic =
        Array.AsReadOnly(CapabilityRegistry.StaticEntries
            .Where(e => e.Kind != EntryKind.Page)
            .Select(ToLockKeyDef)
            .ToArray());

    public static IReadOnlyList<LockKeyDef> StaticKeys => CachedStatic;

    public static bool TryResolve(string? rawKey, [NotNullWhen(true)] out LockKeyDef? def,
        Func<string, bool>? isKnownExtension = null, IReadOnlyList<IEntrySource>? dynamicSources = null)
    {
        if (CapabilityRegistry.TryResolve(rawKey, out var entry, isKnownExtension, dynamicSources) &&
            entry.Kind != EntryKind.Page)
        {
            def = ToLockKeyDef(entry);
            return true;
        }
        def = null;
        return false;
    }

    public static bool TryResolve(string? rawKey, [NotNullWhen(true)] out LockKeyDef? def,
        Func<string, bool>? isKnownExtension) =>
        TryResolve(rawKey, out def, isKnownExtension, null);

    public static string? TryCanonicalize(string? rawKey, Func<string, bool>? isKnownExtension = null) =>
        TryResolve(rawKey, out var def, isKnownExtension) ? def.Key : null;

    public static LockKeyDef RequireLockable(string rawKey, Func<string, bool>? isKnownExtension = null,
        IReadOnlyList<IEntrySource>? dynamicSources = null) =>
        ToLockKeyDef(CapabilityRegistry.RequireLockable(rawKey, isKnownExtension, dynamicSources));

    public static LockKeyDef RequireLockable(string rawKey, Func<string, bool>? isKnownExtension) =>
        RequireLockable(rawKey, isKnownExtension, null);

    public static bool IsExtensionKey(string key, out string extensionId) =>
        CapabilityRegistry.IsExtensionKey(key, out extensionId);

    private static LockKeyDef ToLockKeyDef(RegistryEntry entry) => new(
        entry.Key,
        entry.Aliases,
        entry.Store ?? StoreReadOnly,
        entry.Lockable,
        entry.ModelExposed,
        entry.PromptVisible,
        entry.Ui?.UiOwner ?? entry.Ui?.Page ?? entry.Category);
}
