using System.Collections.ObjectModel;

namespace FuFuCode.Core.Extensions;

/// <summary>侧栏面板来源：宿主核心、本端扩展部件、或 FumoHost 无头扩展。</summary>
public enum SidebarPanelSource
{
    Core,
    LocalExtension,
    HostExtension,
}

/// <summary>跨端统一的侧栏面板元数据描述符。</summary>
public sealed record SidebarPanelDescriptor(
    string Id,
    string Title,
    string ShortTitle,
    string Icon,
    string AppIconKey,
    SidebarZone DefaultZone,
    int Order,
    SidebarPanelSource Source,
    string? ExtensionId = null,
    string? FullscreenCommand = null,
    IReadOnlyList<string>? Aliases = null)
{
    public string EffectiveShortTitle => !string.IsNullOrEmpty(ShortTitle)
        ? ShortTitle
        : (string.IsNullOrEmpty(Title) ? "?" : Title[..1]);

    public bool Matches(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        if (string.Equals(Id, trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(Title, trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        if (Aliases is { Count: > 0 })
        {
            for (var i = 0; i < Aliases.Count; i++)
            {
                if (string.Equals(Aliases[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static SidebarPanelDescriptor FromExtensionPanel(
        string extensionId,
        ExtensionPanel panel,
        SidebarPanelSource source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentNullException.ThrowIfNull(panel);
        var opt = panel.Sidebar ?? new SidebarPanelOptions();
        var title = string.IsNullOrWhiteSpace(panel.Title) ? panel.PanelId : panel.Title.Trim();
        var shortTitle = !string.IsNullOrWhiteSpace(opt.ShortTitle)
            ? opt.ShortTitle.Trim()
            : title[..1];
        return new SidebarPanelDescriptor(
            Id: panel.PanelId,
            Title: title,
            ShortTitle: shortTitle,
            Icon: string.IsNullOrWhiteSpace(opt.Icon) ? "◫" : opt.Icon,
            AppIconKey: string.IsNullOrWhiteSpace(opt.AppIconKey) ? "AppsList" : opt.AppIconKey,
            DefaultZone: opt.DefaultZone,
            Order: opt.Order,
            Source: source,
            ExtensionId: extensionId,
            FullscreenCommand: opt.FullscreenCommand,
            Aliases: opt.Aliases ?? []);
    }
}

/// <summary>实例级统一侧栏注册表：FUI 与 App 共享同一注册、查询、排序与变化通知模型。</summary>
public interface ISidebarPanelRegistry
{
    event Action? Changed;

    IReadOnlyList<SidebarPanelDescriptor> All { get; }

    SidebarPanelDescriptor? Find(string? idOrAlias);

    IDisposable Register(SidebarPanelDescriptor descriptor);

    void ReplaceLocalPanels(IEnumerable<SidebarPanelDescriptor> localPanels);

    void ReplaceHostPanels(IEnumerable<SidebarPanelDescriptor> hostPanels);
}

/// <summary>
/// 线程安全的侧栏注册表实现。同 ID 面板按来源优先级去重（Core > LocalExtension > HostExtension），
/// 从而支持“无头声明式面板默认全端可见，本端原生 Face 视图自动覆写同名页签”。
/// </summary>
public sealed class SidebarPanelRegistry : ISidebarPanelRegistry
{
    private readonly Lock _gate = new();
    private readonly List<(Guid Token, SidebarPanelDescriptor Descriptor)> _explicit = [];
    private List<SidebarPanelDescriptor> _localPanels = [];
    private List<SidebarPanelDescriptor> _host = [];
    private IReadOnlyList<SidebarPanelDescriptor> _snapshot = [];

    public event Action? Changed;

    public IReadOnlyList<SidebarPanelDescriptor> All
    {
        get
        {
            lock (_gate) return _snapshot;
        }
    }

    public SidebarPanelDescriptor? Find(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
        var list = All;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Matches(idOrAlias)) return list[i];
        }
        return null;
    }

    public IDisposable Register(SidebarPanelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Id))
            throw new ArgumentException("侧栏面板 ID 不能为空。", nameof(descriptor));
        var token = Guid.NewGuid();
        lock (_gate)
        {
            _explicit.Add((token, descriptor));
            RebuildLocked();
        }
        Changed?.Invoke();
        return new Registration(this, token);
    }

    public void ReplaceLocalPanels(IEnumerable<SidebarPanelDescriptor> localPanels)
    {
        ArgumentNullException.ThrowIfNull(localPanels);
        var next = localPanels.Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id)).ToList();
        var changed = false;
        lock (_gate)
        {
            if (!PanelListsEqual(_localPanels, next))
            {
                _localPanels = next;
                RebuildLocked();
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    public void ReplaceHostPanels(IEnumerable<SidebarPanelDescriptor> hostPanels)
    {
        ArgumentNullException.ThrowIfNull(hostPanels);
        var next = hostPanels.Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id)).ToList();
        var changed = false;
        lock (_gate)
        {
            if (!PanelListsEqual(_host, next))
            {
                _host = next;
                RebuildLocked();
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    private void Unregister(Guid token)
    {
        bool removed;
        lock (_gate)
        {
            var idx = _explicit.FindIndex(entry => entry.Token == token);
            removed = idx >= 0;
            if (removed)
            {
                _explicit.RemoveAt(idx);
                RebuildLocked();
            }
        }
        if (removed) Changed?.Invoke();
    }

    private void RebuildLocked()
    {
        var byId = new Dictionary<string, SidebarPanelDescriptor>(StringComparer.OrdinalIgnoreCase);

        // 先放宿主侧无头面板，再放本地声明式面板，最后放显式注册（Core / 端原生 Face 视图）；
        // 同 ID 时高优先级覆盖低优先级，同优先级后登记者可覆写先登记者（例如 Face 视图覆写同名声明式面板）。
        foreach (var panel in _host)
            Merge(byId, panel);
        foreach (var panel in _localPanels)
            Merge(byId, panel);
        foreach (var (_, panel) in _explicit)
            Merge(byId, panel);

        var ordered = byId.Values
            .OrderBy(p => p.Order)
            .ThenBy(p => SourcePriority(p.Source))
            .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _snapshot = new ReadOnlyCollection<SidebarPanelDescriptor>(ordered);
    }

    private static void Merge(Dictionary<string, SidebarPanelDescriptor> map, SidebarPanelDescriptor candidate)
    {
        if (!map.TryGetValue(candidate.Id, out var existing))
        {
            map[candidate.Id] = candidate;
            return;
        }
        if (SourcePriority(candidate.Source) <= SourcePriority(existing.Source))
            map[candidate.Id] = candidate;
    }

    private static int SourcePriority(SidebarPanelSource source) => source switch
    {
        SidebarPanelSource.Core => 0,
        SidebarPanelSource.LocalExtension => 1,
        _ => 2,
    };

    private static bool PanelListsEqual(List<SidebarPanelDescriptor> a, List<SidebarPanelDescriptor> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(x.Title, y.Title, StringComparison.Ordinal) ||
                !string.Equals(x.ShortTitle, y.ShortTitle, StringComparison.Ordinal) ||
                !string.Equals(x.Icon, y.Icon, StringComparison.Ordinal) ||
                !string.Equals(x.AppIconKey, y.AppIconKey, StringComparison.Ordinal) ||
                x.DefaultZone != y.DefaultZone ||
                x.Order != y.Order ||
                !string.Equals(x.ExtensionId, y.ExtensionId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(x.FullscreenCommand, y.FullscreenCommand, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private sealed class Registration(SidebarPanelRegistry owner, Guid token) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unregister(token);
        }
    }
}
