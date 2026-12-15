using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Infrastructure.Browser;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.Plugins;
using TextBlock = Avalonia.Controls.TextBlock;

namespace FuFuCode.App;

public partial class MainWindow
{
    private void AttachWorkspaceContext(MainViewModel vm)
    {
        _chatPage.ChangeProjectRequested = _host is null ? null : OpenProjectAsync;
        _chatPage.RefreshSessionContext();
        var path = _host?.ProjectPath ?? _options.ProjectPath ?? Environment.CurrentDirectory;
        vm.ProjectRootPath = Path.GetFullPath(path);
        vm.Timeline.ResolveReferencedFiles(vm.ProjectRootPath);
        if (_workspaceSession is not null)
        {
            _workspaceSession.Event -= OnWorkspaceSessionEvent;
        }
        _workspaceSession = vm.Session;
        _workspaceSession.Event += OnWorkspaceSessionEvent;
        var key = Path.GetFullPath(path);
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("workspace.project.begin", key);
        _pluginPageHost?.SetProject(key, _options.Mode == AppSessionMode.Mock);
        PluginPages.WindowBridges?.NotifyContextChanged();
        PluginPages.SyncTerminalPageReference();
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("workspace.project.pages", "plugin pages project switched");
        if (_layoutContext != key)
        {
            _layoutContext = key;
            try
            {
                var text = _host?.Manager.Metadata.GetPreference(LayoutPreferenceKey());
                _dockLayout = WorkbenchLayoutState.Restore(text, _workbenchPages.KnownPageIds);
            }
            catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                vm.Timeline.AddNotification("布局设置读取失败：" + error.Message);
                _dockLayout = new();
            }
        }
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("workspace.modules", "layout preferences restored");
        _syncingDockState = true;
        try { vm.SetRightPanelOpen(!_dockLayout.Hidden[DockZone.Right]); }
        finally { _syncingDockState = false; }
        Dock.RenderDockPages();
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("workspace.dock-render", "dock pages rendered");
        vm.Settings.ShortcutsContent = Shortcuts.Page;
        // 快捷键页内部分组下钻 → 同步到设置页子页路由，让面包屑/标题/淡入一起走。
        Shortcuts.Page.GroupOpened += group => vm.Settings.OpenShortcutsGroup(group);
        Shortcuts.Page.GroupClosed += () => vm.Settings.CloseShortcutsGroup();
        // 面包屑返回（点分类名或 GoBack）→ 控件跟随回到一级目录。
        vm.Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModels.SettingsPageViewModel.CurrentPageId) &&
                Shortcuts.Page.ActiveGroup != vm.Settings.ShortcutsGroupId)
                Shortcuts.Page.SyncGroup(vm.Settings.ShortcutsGroupId);
        };
        vm.Settings.StorageContent = _storagePage;
        FuFuCode.Core.Diagnostics.StartupProbe.Mark("workspace.attach.end", "workspace context attached");
    }

    private string LayoutPreferenceKey() => "workbench:layout:v1:" + _layoutContext;

    private void OnWorkspaceSessionEvent(object? sender, SessionEvent e)
    {
        if (e is not (SessionEvent.TurnSettled or SessionEvent.ActivityChanged or SessionEvent.ConnectionChanged or SessionEvent.SessionError)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || !ReferenceEquals(sender, _workspaceSession)) return;
            if (e is SessionEvent.TurnSettled) PluginPages.WindowBridges?.NotifyTurnSettled();
            else PluginPages.WindowBridges?.NotifyContextChanged();
        }, DispatcherPriority.Background);
    }
}
