using System.Text.Json;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Backend;

/// <summary>扩展启停动态索引源（<c>ext.&lt;id&gt;</c>）。</summary>
public sealed class ExtensionEntrySource : IEntrySource
{
    private readonly Func<IReadOnlyList<ExtensionStatus>> _list;

    public ExtensionEntrySource(Func<IReadOnlyList<ExtensionStatus>> list) =>
        _list = list ?? throw new ArgumentNullException(nameof(list));

    public ExtensionEntrySource(ExtensionRuntime runtime) : this(() => runtime.List()) { }

    public string Prefix => "ext.";

    public RegistryEntry? TryResolve(string canonicalKey)
    {
        if (!CapabilityRegistry.IsExtensionKey(canonicalKey, out var id)) return null;
        var status = _list().FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        if (status is null) return null;
        return CapabilityRegistry.CreateExtensionEntry(
            status.Id, status.Manifest.Name, status.Manifest.Description,
            status.Manifest.EnabledByDefault, status.Manifest.Category, status.Phase.ToString());
    }

    public IEnumerable<RegistryEntry> List()
    {
        foreach (var status in _list())
        {
            if (!status.Offered) continue;
            yield return CapabilityRegistry.CreateExtensionEntry(
                status.Id, status.Manifest.Name, status.Manifest.Description,
                status.Manifest.EnabledByDefault, status.Manifest.Category, status.Phase.ToString());
        }
    }
}

/// <summary>侧栏面板能力索引源（<c>panel.&lt;id&gt;</c>，供全表索引与权限/保护对照）。</summary>
public sealed class SidebarPanelEntrySource : IEntrySource
{
    private readonly ISidebarPanelRegistry _panels;

    public SidebarPanelEntrySource(ISidebarPanelRegistry panels) =>
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));

    public string Prefix => "panel.";

    public RegistryEntry? TryResolve(string canonicalKey)
    {
        if (!canonicalKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || canonicalKey.Length <= Prefix.Length)
            return null;
        var id = canonicalKey[Prefix.Length..].Trim();
        var desc = _panels.Find(id);
        return desc is null ? null : Project(desc);
    }

    public IEnumerable<RegistryEntry> List() => _panels.All.Select(Project);

    private static RegistryEntry Project(SidebarPanelDescriptor d) => new(
        Key: "panel." + d.Id.ToLowerInvariant(),
        Aliases: [],
        Kind: EntryKind.Panel,
        Category: "ui",
        Title: d.Title,
        Description: $"侧栏面板 {d.Id}（来源：{d.Source}，默认区：{d.DefaultZone}）",
        Owner: d.ExtensionId is { } ext ? "extension:" + ext : "ui",
        Schema: null,
        Default: JsonSerializer.SerializeToElement(d.DefaultZone.ToString().ToLowerInvariant()),
        Store: CapabilityRegistry.StoreReadOnly,
        Apply: ApplyMode.Live,
        ModelExposed: true,
        PromptVisible: false,
        Lockable: false,
        Advisory: PolicyAdvisory.Safe,
        Ui: new EntryUiBinding(SettingsSections.Extensions, "侧栏面板", d.Order, Icon: d.AppIconKey, UiOwner: "extensions"),
        Ref: d.Id);
}

/// <summary>通用只读能力描述符条目的前缀动态源（用于 tool.* / skill.* / action.* 等可查询目录）。</summary>
public sealed class DelegateEntrySource : IEntrySource
{
    private readonly Func<IEnumerable<RegistryEntry>> _enumerate;

    public DelegateEntrySource(string prefix, Func<IEnumerable<RegistryEntry>> enumerate)
    {
        Prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        _enumerate = enumerate ?? throw new ArgumentNullException(nameof(enumerate));
    }

    public string Prefix { get; }

    public RegistryEntry? TryResolve(string canonicalKey)
    {
        if (!canonicalKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return _enumerate().FirstOrDefault(e => string.Equals(e.Key, canonicalKey, StringComparison.OrdinalIgnoreCase));
    }

    public IEnumerable<RegistryEntry> List() => _enumerate();
}
