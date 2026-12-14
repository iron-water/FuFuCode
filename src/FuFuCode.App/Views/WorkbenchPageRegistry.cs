using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Views;

internal sealed record WorkbenchPage(
    string Id,
    string Title,
    string Icon,
    Control Content,
    string ModuleId,
    IWorkspacePage? WorkspacePage = null,
    SidebarZone DefaultZone = SidebarZone.Right,
    bool ModeRestrictedToGraph = false);

/// <summary>
/// 窗口级工作台侧栏页注册表。
/// 宿主仅注册唯一内建核心页（sessions）；其余全部侧栏页均通过扩展动态注册与卸载，不再保留内建可选模块槽位。
/// </summary>
internal sealed class WorkbenchPageRegistry : IDisposable
{
    private sealed record Registration(
        WorkbenchPage Page,
        bool PluginOwned,
        Action<Control>? Release);

    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);

    public IEnumerable<string> KnownPageIds => _registrations.Keys;
    public IEnumerable<WorkbenchPage> Values => _registrations.Values.Select(item => item.Page);
    public WorkbenchPage this[string id] => _registrations[id].Page;
    public bool ContainsKey(string id) => _registrations.ContainsKey(id);

    public IWorkspacePage? TryGetWorkspacePage(string id) =>
        _registrations.TryGetValue(id, out var item) ? item.Page.WorkspacePage : null;

    public SidebarZone TryGetDefaultZone(string id) =>
        _registrations.TryGetValue(id, out var item) ? item.Page.DefaultZone : SidebarZone.Right;

    public bool IsModeRestrictedToGraph(string id) =>
        _registrations.TryGetValue(id, out var item) && item.Page.ModeRestrictedToGraph;

    public void RegisterCore(string id, string title, string icon, Control content, SidebarZone defaultZone = SidebarZone.Left)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (_registrations.ContainsKey(id)) throw new InvalidOperationException("Page ID is already reserved: " + id);
        var page = new WorkbenchPage(id, title, icon, content, "core", null, defaultZone, ModeRestrictedToGraph: false);
        _registrations.Add(id, new Registration(page, PluginOwned: false, Release: null));
    }

    /// <summary>注册扩展贡献的侧栏页（原生 ExtensionPage 或声明式 DeclarativeSidebarPanelView）；扩展停用时自动释放。</summary>
    public void RegisterPlugin(
        string id,
        string title,
        string icon,
        string moduleId,
        Control content,
        Action<Control>? release,
        IWorkspacePage? workspacePage = null,
        SidebarZone defaultZone = SidebarZone.Right,
        bool modeRestrictedToGraph = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (_registrations.ContainsKey(id)) throw new InvalidOperationException("Page ID is already reserved: " + id);
        var page = new WorkbenchPage(id, title, icon, content, moduleId, workspacePage, defaultZone, modeRestrictedToGraph);
        _registrations.Add(id, new Registration(page, PluginOwned: true, Release: release));
    }

    /// <summary>移除扩展页（扩展停用/卸载或被原生视图覆写）。内建 core 页永不由插件路径移除。</summary>
    public void Unregister(string id)
    {
        if (!_registrations.TryGetValue(id, out var item) || !item.PluginOwned) return;
        _registrations.Remove(id);
        item.Release?.Invoke(item.Page.Content);
    }

    public void Dispose()
    {
        foreach (var item in _registrations.Values.ToArray())
            item.Release?.Invoke(item.Page.Content);
        _registrations.Clear();
    }
}
