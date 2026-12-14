using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Integration;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Features.Plugins;

/// <summary>
/// 把 <see cref="AppExtensionHost.Pages"/>（原生 Avalonia 扩展页）与
/// <see cref="AppExtensionHost.SidebarPanels"/>（本地/FumoHost 声明式侧栏面板）统一接入当前窗口停靠区。
/// 同名页面遵循 Native ExtensionPage 优先覆写 DeclarativeSidebarPanelView 的规则。
/// </summary>
internal sealed class PluginWorkspacePageHost : IDisposable
{
    private sealed record ActiveEntry(IWorkspacePage Page, bool IsNative, SidebarZone DefaultZone, bool ModeRestrictedToGraph);

    private readonly AppExtensionHost _host;
    private readonly WorkbenchPageRegistry _pages;
    private readonly Dictionary<string, ActiveEntry> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _loadErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<bool> _useMock;
    private string? _projectPath;
    private bool _started;
    private bool _disposed;

    public PluginWorkspacePageHost(WorkbenchPageRegistry pages, Func<bool> useMock, AppExtensionHost host)
    {
        _pages = pages ?? throw new ArgumentNullException(nameof(pages));
        _useMock = useMock ?? throw new ArgumentNullException(nameof(useMock));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _host.Pages.Changed += OnContributionsChanged;
        _host.SidebarPanels.Changed += OnContributionsChanged;
        _host.Composers.Changed += OnComposerContributionsChanged;
    }

    public event Action? PagesChanged;
    public event Action? ComposerContributionsChanged;

    public IReadOnlyDictionary<string, IWorkspacePage> ActivePages =>
        _active.ToDictionary(kv => kv.Key, kv => kv.Value.Page, StringComparer.OrdinalIgnoreCase);

    public ExtensionRuntime Runtime => _host.Runtime;
    public IReadOnlyDictionary<string, string> LoadErrors => _loadErrors;

    public bool TryGet(string pageId, out IWorkspacePage page)
    {
        foreach (var item in _active.Values)
        {
            if (string.Equals(item.Page.PageId, pageId, StringComparison.Ordinal))
            {
                page = item.Page;
                return true;
            }
        }
        page = null!;
        return false;
    }

    public T? FindCapability<T>() where T : class, IWorkspacePage =>
        _active.Values.Select(e => e.Page).OfType<T>().FirstOrDefault();

    public void Start(string? projectPath)
    {
        if (_started || _disposed) return;
        _started = true;
        _projectPath = projectPath;
        _host.EnsureStarted(projectPath);
        Sync();
    }

    public void SetProject(string? projectPath, bool useMock)
    {
        _projectPath = projectPath;
        _ = _host.Runtime.SetProjectAsync(projectPath);
        foreach (var entry in _active.Values) entry.Page.SetProject(projectPath, useMock);
    }

    private void OnContributionsChanged()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) Sync();
        else Dispatcher.UIThread.Post(Sync);
    }

    private void OnComposerContributionsChanged()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) ComposerContributionsChanged?.Invoke();
        else Dispatcher.UIThread.Post(() => ComposerContributionsChanged?.Invoke());
    }

    private void Sync()
    {
        if (_disposed) return;

        var nativeEntries = _host.Pages.Entries
            .GroupBy(e => e.Item.PageId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var declarativeEntries = _host.SidebarPanels.All
            .Where(d => d.Source != SidebarPanelSource.Core && !nativeEntries.ContainsKey(d.Id))
            .ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        var removed = false;
        foreach (var (pageId, existing) in _active.ToArray())
        {
            var wantNative = nativeEntries.ContainsKey(pageId);
            var wantDeclarative = declarativeEntries.ContainsKey(pageId);
            if (!wantNative && !wantDeclarative)
            {
                Remove(pageId);
                removed = true;
            }
            else if (wantNative != existing.IsNative)
            {
                // 同 ID 从声明式升级为原生视图，或原生退回声明式：重建替换
                Remove(pageId);
                removed = true;
            }
        }

        var added = false;

        // 1. 挂载原生 Avalonia 扩展页（最高优先级，覆写同名声明式面板）
        foreach (var (pageId, (extensionId, contribution)) in nativeEntries)
        {
            if (_active.ContainsKey(pageId)) continue;
            if (_pages.KnownPageIds.Contains(contribution.PageId, StringComparer.Ordinal)) continue;
            try
            {
                var created = contribution.Create();
                IWorkspacePage page = created switch
                {
                    IWorkspacePage wp => wp,
                    Control control => new ControlWorkspacePage(contribution.PageId, control),
                    _ => throw new InvalidOperationException("页面贡献没有实现宿主工作区页面契约。"),
                };
                page.SetProject(_projectPath, _useMock());
                try
                {
                    _pages.RegisterPlugin(
                        contribution.PageId,
                        contribution.Title,
                        contribution.IconKey,
                        extensionId,
                        page.View,
                        _ => page.Dispose(),
                        workspacePage: page,
                        defaultZone: contribution.DefaultZone,
                        modeRestrictedToGraph: contribution.ModeRestrictedToGraph);
                }
                catch (InvalidOperationException error) when (error.Message.Contains("already reserved", StringComparison.Ordinal))
                {
                    _loadErrors[extensionId] = "页面 ID 已由内建宿主保留：" + contribution.PageId;
                    page.Dispose();
                    continue;
                }
                _active[pageId] = new ActiveEntry(page, IsNative: true, contribution.DefaultZone, contribution.ModeRestrictedToGraph);
                _loadErrors.Remove(extensionId);
                page.StateChanged += OnPageStateChanged;
                added = true;
            }
            catch (Exception error)
            {
                _pages.Unregister(contribution.PageId);
                _loadErrors[extensionId] = error.GetBaseException().Message;
            }
        }

        // 2. 挂载本地 / FumoHost 声明式侧栏面板（通用 DeclarativeSidebarPanelView 渲染）
        foreach (var (pageId, descriptor) in declarativeEntries)
        {
            if (_active.ContainsKey(pageId)) continue;
            if (_pages.KnownPageIds.Contains(descriptor.Id, StringComparer.Ordinal)) continue;
            try
            {
                var view = new DeclarativeSidebarPanelView(descriptor, _host);
                view.SetProject(_projectPath, _useMock());
                _pages.RegisterPlugin(
                    descriptor.Id,
                    descriptor.Title,
                    descriptor.AppIconKey,
                    descriptor.ExtensionId ?? "extension",
                    view,
                    _ => view.Dispose(),
                    workspacePage: view,
                    defaultZone: descriptor.DefaultZone,
                    modeRestrictedToGraph: false);
                _active[pageId] = new ActiveEntry(view, IsNative: false, descriptor.DefaultZone, ModeRestrictedToGraph: false);
                added = true;
            }
            catch (Exception error)
            {
                _pages.Unregister(descriptor.Id);
                if (!string.IsNullOrWhiteSpace(descriptor.ExtensionId))
                    _loadErrors[descriptor.ExtensionId] = error.GetBaseException().Message;
            }
        }

        if (added || removed) PagesChanged?.Invoke();
    }

    private void OnPageStateChanged(object? sender, EventArgs e) => PagesChanged?.Invoke();

    private void Remove(string pageId)
    {
        if (!_active.Remove(pageId, out var entry)) return;
        entry.Page.StateChanged -= OnPageStateChanged;
        _pages.Unregister(entry.Page.PageId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Pages.Changed -= OnContributionsChanged;
        _host.SidebarPanels.Changed -= OnContributionsChanged;
        _host.Composers.Changed -= OnComposerContributionsChanged;
        foreach (var pageId in _active.Keys.ToArray()) Remove(pageId);
    }
}
