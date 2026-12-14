using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Views;
using FuFuCode.Core;

namespace FuFuCode.App;

public partial class MainWindow
{
    /// <summary>布局间隙保持 8px；透明命中区覆盖两侧，避免扩大永久空隙。</summary>
    internal const double DockSplitterSize = 8;
    internal const double DockSplitterHitSize = 24;

    private WorkbenchLayoutState _dockLayout = new();
    private readonly WorkbenchPageRegistry _workbenchPages = new();
    private Features.Plugins.PluginWorkspacePageHost? _pluginPageHost;
    private ITerminalWorkspacePage? _terminalPage;
    private bool _terminalPageVisible;
    private readonly OverviewView _overview = new();
    private readonly Grid _parkedPages = new() { IsVisible = false };
    private IChatSession? _workspaceSession;
    private string? _layoutContext;
    private string? _fullViewPageId;

    /// <summary>通用停靠页全宽查看（如浏览器全宽展开）；不重建子控件，退出时恢复原停靠布局。</summary>
    private void SetFullView(string pageId, bool full)
    {
        var next = full ? pageId : (string.Equals(_fullViewPageId, pageId, StringComparison.Ordinal) ? null : _fullViewPageId);
        if (string.Equals(_fullViewPageId, next, StringComparison.Ordinal)) return;
        _fullViewPageId = next;
        Dock.ApplyWorkspaceLayout(snap: true);
    }

    private bool _resizingDock;
    private bool _syncingDockState;
    private bool _leftDrawerOpen;
    private bool _rightDrawerOpen;
    private Control? _rightReturnFocus;
    private bool _drawerWasVisible;
    private Control? _drawerReturnFocus;
    internal bool IsRightDrawerForTesting { get; private set; }
    internal ITerminalWorkspacePage? TerminalPageForTesting => _terminalPage;
    internal bool TerminalPluginAvailableForTesting => _terminalPage is not null;
    internal double RightPreferenceForTesting => _dockLayout.RightWidth;
    internal WorkbenchLayoutState DockLayoutForTesting => _dockLayout;
    internal Control PageForTesting(string id) => _workbenchPages[id].Content;
    internal bool PageAvailableForTesting(string id) => CanOpenDockPage(id);

    private void InitializeWorkspaceShell()
    {
        Dock.LeftDockMotion = new(SidebarBorder, LeftPanelSplitter, (extent, gap) =>
        {
            ShellGrid.ColumnDefinitions[0].Width = new GridLength(extent);
            ShellGrid.ColumnDefinitions[1].Width = new GridLength(gap);
        });
        Dock.RightDockMotion = new(RightPanelBorder, RightPanelSplitter, (extent, gap) =>
        {
            WorkspaceShell.ColumnDefinitions[2].Width = new GridLength(extent);
            WorkspaceShell.ColumnDefinitions[1].Width = new GridLength(gap);
        });
        Dock.BottomDockMotion = new(TerminalBorder, TerminalSplitter, (extent, gap) =>
        {
            WorkspaceShell.RowDefinitions[2].Height = new GridLength(extent);
            WorkspaceShell.RowDefinitions[1].Height = new GridLength(gap);
        });
        Closed += (_, _) =>
        {
            Dock.LeftDockMotion.Dispose();
            Dock.RightDockMotion.Dispose();
            Dock.BottomDockMotion.Dispose();
        };
        ShellGrid.Children.Add(_parkedPages);
        // 唯一内建核心侧栏页：会话（与 FUI 统一使用 "sessions" ID）。
        // 其余全部侧栏页（文件/变更/浏览器/本地审查/侧聊/通知/Graph面板/终端/信息/上下文/计划/代理/任务等）
        // 均由扩展动态注册。
        _workbenchPages.RegisterCore(WorkbenchLayoutState.CoreSessionsPageId, "会话", "AppsList", _overview);
        _overview.DataContextChanged += (_, _) => RenderOverview();

        foreach (var dock in Dock.Docks())
        {
            dock.Catalog = _workbenchPages.Values.ToArray();
            dock.OpenRequested += Dock.MoveDockPage;
            dock.MoveRequested += Dock.MoveDockPage;
            dock.SelectRequested += id => Dock.OpenDockPage(id, dock.Zone);
            dock.CloseRequested += Dock.CloseDockPage;
            dock.FloatPageRequested += id => FloatingDock.FloatDockPage(id);
            dock.FloatRegionRequested += () => FloatingDock.FloatDockRegion(dock.Zone);
            dock.PinRequested += id =>
            {
                if (!_dockLayout.PinnedPages.Remove(id)) _dockLayout.PinnedPages.Add(id);
                Dock.RenderDockPages(); Dock.SaveWorkspaceDimensions();
            };
            dock.ReorderRequested += (id, index) => { _dockLayout.Reorder(id, index); Dock.RenderDockPages(); Dock.SaveWorkspaceDimensions(); };
            dock.HideRequested += Dock.ToggleDock;
            dock.DragPositionChanged += Dock.UpdateDockDropTargetFromScreen;
            dock.PageDragged += Dock.DropDockPageAtScreen;
        }
        LeftDock.Zone = DockZone.Left; RightDock.Zone = DockZone.Right; BottomDock.Zone = DockZone.Bottom;
        Opened += (_, _) =>
        {
            Core.Diagnostics.StartupProbe.Mark("window.opened.docks", "native window shown; re-rendering docks");
            Dock.RenderDockPages();
        };
        SizeChanged += (_, _) => Dock.ApplyWorkspaceLayout(snap: true);
        _chatPage.FindControl<Border>("ComposerCard")!.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5 && !_resizingDock)
                Dispatcher.UIThread.Post(() => Dock.ApplyWorkspaceLayout());
        };
        foreach (var splitter in new[] { LeftPanelSplitter, RightPanelSplitter, TerminalSplitter })
        {
            splitter.DragStarted += (_, _) => Dock.BeginDockResize();
            splitter.DragCompleted += (_, _) => { Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout(); };
            splitter.PointerCaptureLost += (_, _) =>
            {
                if (!_resizingDock) return;
                Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout();
            };
            splitter.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) Dock.BeginDockResize();
            }, RoutingStrategies.Tunnel);
            splitter.KeyUp += (_, _) => { Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout(); };
        }
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        Dock.RenderDockPages();
    }

    /// <summary>从会话变更卡跳到变更面板（由已启用的变更扩展提供，未启用时安静提示）。</summary>
    internal async Task ShowTurnChangesAsync(string? path)
    {
        if (_extensionHost?.ChangesViewerService is { } viewer)
        {
            await viewer.ShowTurnChangesAsync(path);
            return;
        }
        _vm?.Timeline.AddNotification("工作区变更扩展未启用，可在“设置 → 扩展”中开启。");
    }

    internal bool OpenUrlInBrowser(string url) =>
        _extensionHost?.BrowserHostService?.OpenUrl(url) == true;

    internal static void DetachWorkbenchControl(Control control)
    {
        if (control.Parent is ContentControl cc && ReferenceEquals(cc.Content, control)) cc.Content = null;
        else if (control.Parent is Panel panel) panel.Children.Remove(control);
    }

    /// <summary>收起状态的停靠区没有可见边界，拖拽时用工作区边缘这段宽度承接。</summary>
    internal const double DockEdgeDropWidth = 72;

    private void SetBrowserOcclusion(bool value)
    {
        foreach (var page in _workbenchPages.Values)
            page.WorkspacePage?.SetOccluded(value);
    }

    private void OnPluginPageStateChanged(object? sender, EventArgs e)
    {
        _actions.RefreshCapabilities();
        if (_terminalPage is null || _terminalPageVisible == _terminalPage.IsVisible) return;
        _terminalPageVisible = _terminalPage.IsVisible;
        if (_syncingDockState || FloatingDock.RenderingDockPages) return;
        var pageId = _terminalPage.PageId;
        var placed = _dockLayout.Find(pageId) is not null || _dockLayout.FindFloating(pageId) is not null;
        if (_terminalPageVisible && !placed) Dock.OpenDockPage(pageId, DockZone.Bottom);
        else if (!_terminalPageVisible && placed) Dock.CloseDockPage(pageId);
    }

    private int _dockContentFreezeGeneration;

    private void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (Views.TableLightboxOverlay.IsOpen(this)) return;
        if (e.Key == Key.Escape && Dock.Docks().Select(dock => dock.CancelDrag()).ToArray().Any(canceled => canceled))
        { Dock.UpdateDockDropTarget(null); e.Handled = true; return; }
        if (Overlays.HandleGlobalShortcut(e)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && _leftDrawerOpen) { Dock.ToggleDock(DockZone.Left); e.Handled = true; }
        else if (e.Key == Key.Escape && IsRightDrawerForTesting && _rightDrawerOpen) { Dock.ToggleDock(DockZone.Right); e.Handled = true; }
    }

    private void ToggleTheme_Click(object? sender, RoutedEventArgs e)
    {
        if (_customization is null) return;
        var next = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? "light" : "dark";
        _customization.Change(settings => settings with { Theme = next });
    }

    private void RestoreFocus(Control? control) => Dispatcher.UIThread.Post(() => { if (!_closed && control?.IsEffectivelyVisible == true) control.Focus(); });
}
