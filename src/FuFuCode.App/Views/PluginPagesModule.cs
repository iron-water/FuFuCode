using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.Plugins;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Views;

/// <summary>扩展页：挂接进程级扩展运行时与窗口服务桥，按扩展启停同步页面、动作与停靠布局。</summary>
internal sealed class PluginPagesModule(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;
    private readonly Dictionary<string, string> _pluginPageActions = new(StringComparer.Ordinal);
    private AppWindowExtensionBridges? _windowBridges;

    internal AppWindowExtensionBridges? WindowBridges => _windowBridges;

    internal void InitializePluginPages()
    {
        var root = _shell.Browser.BrowserSettingsRoot();
        Program.PrepareExtensionRootForTesting?.Invoke(root);

        _shell.ExtensionHostState ??= AppExtensionHost.Acquire(root);
        // 与扩展运行时共享同一份 BrowserSettingsHost 实例，确保浏览器设置与浏览器扩展始终读写同源。
        _shell.Browser.InitializeBrowserSettings(_shell.ExtensionHostState.BrowserSettings);

        _windowBridges ??= new AppWindowExtensionBridges(_shell);
        _windowBridges.AttachTo(_shell.ExtensionHostState);
        foreach (var dock in _shell.FloatingDock.AllDockHosts())
            dock.BadgeText = _windowBridges.GetBadge;

        _shell.PluginPageHost = new PluginWorkspacePageHost(_shell.WorkbenchPages,
            () => _shell.Options.Mode == AppSessionMode.Mock, _shell.ExtensionHostState, _windowBridges.Bindings);
        _shell.ChatPage.ComposerPluginHost = new PluginComposerHost(_shell.Owner);
        _shell.PluginPageHost.ComposerContributionsChanged += _shell.ChatPage.RefreshComposerPluginMenu;
        _shell.ExtensionHostState.Ui.Changed += OnUiExtensionsChanged;
        _shell.ExtensionHostState.StateChanged += OnExtensionRuntimeChanged;
        _shell.PluginPageHost.PagesChanged += OnPluginPagesChanged;

        _shell.InitializePerformance(root);
        _shell.PerfWiring?.Attach(_shell.ExtensionHostState);
        _shell.AttachComputerCursorOverlay();

        _shell.PluginPageHost.Start(_shell.Host?.ProjectPath ?? _shell.Options.ProjectPath ?? Environment.CurrentDirectory);
        _shell.Browser.OnBrowserPluginStateChanged();
        _shell.SyncSpeechService();
        SyncTerminalPageReference();
        _shell.SyncPerformanceSettings();
        PruneDockLayout();
        _shell.RenderDockPages();
        SyncPluginPageActions();
        _shell.Customization.SetActions(_shell.Actions.Actions);
        _shell.Customization.NotifyPagesChanged();
        _shell.PerfWiring?.OnExtensionsSynced();
    }

    internal void DisposeBridges()
    {
        _windowBridges?.Dispose();
        _windowBridges = null;
    }

    private void SyncPluginPageActions()
    {
        if (_shell.PluginPageHost is null) return;
        var active = _shell.PluginPageHost.ActivePages.Values
            .GroupBy(page => page.PageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var (pageId, actionId) in _pluginPageActions.ToArray())
        {
            if (active.ContainsKey(pageId)) continue;
            _shell.Actions.Unregister(actionId);
            _pluginPageActions.Remove(pageId);
        }

        foreach (var page in active.Values)
        {
            if (_shell.Actions.Contains(page.PageId) || _shell.Actions.Contains("page." + page.PageId)) continue;
            var actionId = "page." + page.PageId;
            if (_pluginPageActions.Values.Contains(actionId, StringComparer.Ordinal)) continue;
            var title = _shell.WorkbenchPages.ContainsKey(page.PageId) ? _shell.WorkbenchPages[page.PageId].Title : page.PageId;
            var defaultZone = _shell.WorkbenchPages.TryGetDefaultZone(page.PageId) switch
            {
                SidebarZone.Left => DockZone.Left,
                SidebarZone.Bottom => DockZone.Bottom,
                _ => DockZone.Right,
            };
            _shell.Actions.Register(new AppActionDefinition(actionId, "打开" + title, "工作台", "",
                "打开扩展贡献的工作区页面",
                () => { _shell.OpenDockPage(page.PageId, defaultZone); return Task.CompletedTask; },
                () => _shell.WorkbenchPages.ContainsKey(page.PageId) ? null : "扩展页面当前不可用。",
                HideWhenUnavailable: true));
            _pluginPageActions[page.PageId] = actionId;
        }
    }

    internal void OnUiExtensionsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => OnUiExtensionsChanged(sender, e)); return; }
        if (!_shell.IsClosed && _shell.Customization is not null) _shell.BuildActionSurfaces(_shell.Customization.Current);
    }

    internal void OnExtensionRuntimeChanged()
    {
        if (_shell.IsClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shell.IsClosed) return;
            _shell.Browser.OnBrowserPluginStateChanged();
            _shell.SyncSpeechService();
            _shell.SyncPerformanceSettings();
            _shell.PerfWiring?.OnExtensionsSynced();
            _shell.SettingsPage.RefreshBrowserHostAvailability();
        });
    }

    private void OnPluginPagesChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnPluginPagesChanged); return; }
        SyncTerminalPageReference();
        _shell.SyncPerformanceSettings();
        PruneDockLayout();
        _shell.RenderDockPages();
        SyncPluginPageActions();
        _shell.Actions.RefreshCapabilities();
        _shell.ChatPage.RefreshComposerPluginMenu();
        _shell.Customization.SetActions(_shell.Actions.Actions);
        _shell.Customization.NotifyPagesChanged();
        _shell.PerfWiring?.OnExtensionsSynced();
        _shell.SettingsPage.RefreshBrowserHostAvailability();
    }

    /// <summary>按能力接口（ITerminalWorkspacePage）发现终端工作页并接线快捷键，不按固定页面 ID 硬编码。</summary>
    internal void SyncTerminalPageReference()
    {
        var next = _shell.PluginPageHost?.FindCapability<ITerminalWorkspacePage>();
        var gained = _shell.TerminalPage is null && next is not null;
        if (!ReferenceEquals(next, _shell.TerminalPage))
        {
            if (_shell.TerminalPage is not null) _shell.TerminalPage.StateChanged -= _shell.OnPluginPageStateChanged;
            _shell.TerminalPage = next;
            _shell.TerminalPageVisible = next?.IsVisible == true;
            if (_shell.TerminalPage is not null)
            {
                _shell.TerminalPage.StateChanged += _shell.OnPluginPageStateChanged;
                _shell.TerminalPage.ShortcutMatches = (id, e) => _shell.ShortcutActions.FirstOrDefault(action => action.Id == id) is { } action &&
                    _shell.Shortcuts.Manager.EffectiveGestures(action).Any(gesture => gesture.Key == e.Key && gesture.Modifiers == e.KeyModifiers);
            }
        }
        if (gained && next is not null &&
            _shell.DockLayout.Find(next.PageId) is null &&
            _shell.DockLayout.FindFloating(next.PageId) is null)
        {
            var zone = _shell.WorkbenchPages.TryGetDefaultZone(next.PageId) switch
            {
                SidebarZone.Left => DockZone.Left,
                SidebarZone.Right => DockZone.Right,
                _ => DockZone.Bottom,
            };
            _shell.OpenDockPage(next.PageId, zone);
        }
        if (_shell.Shortcuts is not null) _shell.UpdateShortcutLabels();
        _shell.Actions.RefreshCapabilities();
    }

    internal void PruneDockLayout()
    {
        foreach (var zone in new[] { DockZone.Left, DockZone.Right, DockZone.Bottom })
        {
            var pages = _shell.DockLayout.Pages[zone];
            pages.RemoveAll(id => !_shell.WorkbenchPages.ContainsKey(id));
            if (_shell.DockLayout.Selected[zone] is { } selected && !_shell.WorkbenchPages.ContainsKey(selected))
                _shell.DockLayout.Selected[zone] = pages.FirstOrDefault();
            if (pages.Count == 0) _shell.DockLayout.Hidden[zone] = true;
        }
        var known = _shell.WorkbenchPages.KnownPageIds.ToHashSet(StringComparer.Ordinal);
        foreach (var floating in _shell.DockLayout.Floating)
        {
            floating.Pages.RemoveAll(id => !known.Contains(id));
            if (floating.Selected is { } selected && !known.Contains(selected)) floating.Selected = floating.Pages.FirstOrDefault();
        }
        _shell.DockLayout.Floating.RemoveAll(floating => floating.Pages.Count == 0);
    }
}
