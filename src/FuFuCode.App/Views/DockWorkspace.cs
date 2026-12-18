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
using Avalonia.Media;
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

namespace FuFuCode.App.Views;

/// <summary>停靠区：左右下三栏的开合、拖放落点、页面渲染与浮出、布局动画与尺寸保存。</summary>
internal sealed class DockWorkspace(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;



    private bool _applyingWorkspaceLayout;
    private TranslateTransform? _centralOffset;
    private IDisposable? _centralSettleAnimation;
    private EventHandler? _centralPinHandler;

    /// <summary>下一次布局是否由用户主动开关触发；只有这种布局才做宽度动画。</summary>
    internal bool AnimateNextLayout { get; set; }

    internal DockRegionMotion LeftDockMotion { get; set; } = null!;

    internal DockRegionMotion RightDockMotion { get; set; } = null!;

    internal DockRegionMotion BottomDockMotion { get; set; } = null!;

    internal DockRegionView[] Docks() => [_shell.LeftDock,_shell.RightDock,_shell.BottomDock];

    private DockZone? DockTargetAt(Point point)
    {
        foreach (var (zone, border) in new[] { (DockZone.Left, _shell.SidebarBorder), (DockZone.Right, _shell.RightPanelBorder), (DockZone.Bottom, _shell.TerminalBorder) })
            if (border.IsEffectivelyVisible && border.TranslatePoint(default, _shell.Window) is { } location && new Rect(location, border.Bounds.Size).Contains(point))
                return zone;
        // 所有区域都已展开时没有额外热点，避免把普通拖放误判成停靠。
        if (_shell.Window.Bounds.Width <= 0 || _shell.Window.Bounds.Height <= 0 || point.X < 0 || point.Y < 0 ||
            point.X > _shell.Window.Bounds.Width || point.Y > _shell.Window.Bounds.Height) return null;
        if (DockClosed(DockZone.Left) && point.X is >= 0 and <= MainWindow.DockEdgeDropWidth) return DockZone.Left;
        if (DockClosed(DockZone.Right) && point.X <= _shell.Window.Bounds.Width && point.X >= _shell.Window.Bounds.Width - MainWindow.DockEdgeDropWidth) return DockZone.Right;
        if (DockClosed(DockZone.Bottom) && point.Y <= _shell.Window.Bounds.Height && point.Y >= _shell.Window.Bounds.Height - MainWindow.DockEdgeDropWidth) return DockZone.Bottom;
        return null;
    }

    /// <summary>窄窗左右栏是抽屉，抽屉收起等同停靠区关闭。</summary>
    private bool DockClosed(DockZone zone) => zone != DockZone.Bottom && _shell.Window.Bounds.Width < 1100
        ? zone == DockZone.Left ? !_shell.LeftDrawerOpen : !_shell.RightDrawerOpen
        : _shell.DockLayout.Hidden[zone];

    /// <summary>拖到收起的停靠区边缘时直接展开，让用户能把页面放进去，而不必先手动开启侧栏。</summary>
    private void OpenDockZoneForDrop(DockZone zone)
    {
        if (!DockClosed(zone)) return;
        AnimateNextLayout = true;
        if (zone != DockZone.Bottom && _shell.Window.Bounds.Width < 1100)
        { _shell.LeftDrawerOpen = zone == DockZone.Left; _shell.RightDrawerOpen = zone == DockZone.Right; }
        _shell.DockLayout.Hidden[zone] = false;
        RenderDockPages();
    }

    internal void UpdateDockDropTarget(Point? point)
    {
        var target = point is { } position ? DockTargetAt(position) : null;
        // 拖动过程中只高亮目标，不重排布局：中途展开区域会重建控件并丢失指针捕获，导致这次拖放失效。
        foreach (var dock in Docks()) dock.SetDropTarget(target == dock.Zone);
    }

    /// <summary>屏幕坐标 → 主窗客户区坐标。</summary>
    private Point ClientFromScreen(PixelPoint screen) => _shell.Window.PointToClient(screen);

    /// <summary>屏幕坐标直接与各停靠区的屏幕矩形比较，避免跨窗口换算误差把“拖到左栏”误判成空白区。</summary>
    internal DockZone? DockTargetAtScreen(PixelPoint screen)
    {
        try { return DockTargetAtScreenCore(screen); }
        catch (ArgumentException) { return DockTargetAt(ClientFromScreen(screen)); }
    }

    private DockZone? DockTargetAtScreenCore(PixelPoint screen)
    {
        var point = new Point(screen.X, screen.Y);
        var scaling = _shell.Window.RenderScaling > 0 ? _shell.Window.RenderScaling : 1;
        foreach (var (zone, border) in new[] { (DockZone.Left, _shell.SidebarBorder), (DockZone.Right, _shell.RightPanelBorder), (DockZone.Bottom, _shell.TerminalBorder) })
        {
            if (!border.IsEffectivelyVisible) continue;
            var origin = border.PointToScreen(new Point(0, 0));
            var size = new Size(border.Bounds.Width * scaling, border.Bounds.Height * scaling);
            if (new Rect(origin.X, origin.Y, size.Width, size.Height).Contains(point)) return zone;
        }
        var windowOrigin = Avalonia.VisualExtensions.PointToScreen(_shell.Window, new Point(0, 0));
        var windowWidth = _shell.Window.Bounds.Width * scaling;
        var windowHeight = _shell.Window.Bounds.Height * scaling;
        if (screen.X < windowOrigin.X || screen.X > windowOrigin.X + windowWidth ||
            screen.Y < windowOrigin.Y || screen.Y > windowOrigin.Y + windowHeight) return null;
        var edge = MainWindow.DockEdgeDropWidth * scaling;
        if (DockClosed(DockZone.Left) && screen.X >= windowOrigin.X && screen.X <= windowOrigin.X + edge) return DockZone.Left;
        if (DockClosed(DockZone.Right) && screen.X >= windowOrigin.X + windowWidth - edge && screen.X <= windowOrigin.X + windowWidth) return DockZone.Right;
        if (DockClosed(DockZone.Bottom) && screen.Y >= windowOrigin.Y + windowHeight - edge && screen.Y <= windowOrigin.Y + windowHeight) return DockZone.Bottom;
        return null;
    }

    /// <summary>页签拖动上报的是屏幕坐标，跨窗口拖放也落在同一套命中逻辑里。</summary>
    internal void UpdateDockDropTargetFromScreen(PixelPoint? screen)
    {
        var target = screen is { } point ? DockTargetAtScreen(point) : null;
        foreach (var dock in Docks()) dock.SetDropTarget(target == dock.Zone);
    }

    internal void DropDockPageAtScreen(string id, PixelPoint screen)
    {
        UpdateDockDropTarget(null);
        if (DockTargetAtScreen(screen) is { } zone) MoveDockPageAnimated(id, zone);
        else FloatPageFromDrag(id);
    }

    private void FloatPageFromDrag(string id)
    {
        if (!_shell.CanOpenDockPage(id) || _shell.DockLayout.FindFloating(id) is not null) return;
        AnimateNextLayout = true;
        _shell.FloatingDock.FloatDockPage(id);
    }

    /// <summary>拖入停靠区：区域展开 + 页面淡入；来自单页浮动窗时先让窗口淡出再关闭。</summary>
    private void MoveDockPageAnimated(string id, DockZone zone)
    {
        void Commit()
        {
            AnimateNextLayout = true;
            MoveDockPage(id, zone);
            Docks().FirstOrDefault(dock => dock.Zone == zone)?.AnimatePageArrival();
        }
        if (_shell.DockLayout.FindFloating(id) is { Pages.Count: 1 } floating &&
            _shell.FloatingDock.Windows.TryGetValue(floating.Id, out var host) && host.Window.IsVisible && !Motion.Reduced)
        {
            var window = host.Window;
            var disposed = false;
            _ = Motion.AnimateValue(1, 0, Motion.Base, value => window.Opacity = value, () =>
            {
                if (disposed) return;
                disposed = true;
                window.Opacity = 1;
                Commit();
            }, easing: Motion.Accelerate);
            return;
        }
        Commit();
    }

    internal void OpenDockPage(string id, DockZone target)
    {
        if (!_shell.CanOpenDockPage(id)) return;
        _shell.DockLayout.Open(id,target);
        if (_shell.Window.Bounds.Width < 1100 && _shell.DockLayout.Find(id) is { } drawer && drawer != DockZone.Bottom)
        { _shell.LeftDrawerOpen = drawer == DockZone.Left; _shell.RightDrawerOpen = drawer == DockZone.Right; }
        RenderDockPages(); SaveWorkspaceDimensions();
        using var scope = _shell.PluginPages.WindowBridges?.Bindings.Enter();
        _shell.WorkbenchPages.TryGetWorkspacePage(id)?.Show();
    }

    internal void MoveDockPage(string id, DockZone target)
    {
        if (!_shell.CanOpenDockPage(id)) return;
        _shell.DockLayout.Move(id,target);
        if (_shell.Window.Bounds.Width < 1100 && target != DockZone.Bottom)
        { _shell.LeftDrawerOpen = target == DockZone.Left; _shell.RightDrawerOpen = target == DockZone.Right; }
        RenderDockPages(); SaveWorkspaceDimensions();
        using var scope = _shell.PluginPages.WindowBridges?.Bindings.Enter();
        _shell.WorkbenchPages.TryGetWorkspacePage(id)?.Show();
    }

    internal void CloseDockPage(string id)
    {
        CloseDockPageCore(id);
    }

    internal void CloseDockPageForTesting(string id) => CloseDockPageCore(id);

    private void CloseDockPageCore(string id)
    {
        // Closing a workspace page only removes its view, never kills the project-owned terminal.
        var zone = _shell.DockLayout.Find(id);
        _shell.DockLayout.Close(id);
        if (_shell.DockLayout.Find(id) is null && _shell.DockLayout.FindFloating(id) is null)
        {
            using var scope = _shell.PluginPages.WindowBridges?.Bindings.Enter();
            _shell.WorkbenchPages.TryGetWorkspacePage(id)?.Hide();
        }
        if (zone is not null && _shell.DockLayout.Pages.TryGetValue(zone.Value, out var pages) && pages.Count == 0) _shell.DockLayout.Hidden[zone.Value] = true;
        RenderDockPages(); SaveWorkspaceDimensions();
    }

    internal void ToggleDockForTesting(DockZone zone) => ToggleDock(zone);

    internal void ToggleDock(DockZone zone)
    {
        // 设置页占满工作区，三区被强制隐藏；在这里只翻 Hidden 不会产生任何可见变化，
        // 用户看到的就是“点了没反应”。先把工作区切回来，再执行真正的开关。
        if (_shell.ViewModel?.IsSettingsPage == true)
        {
            _ = ToggleDockFromSettingsAsync(zone);
            return;
        }
        AnimateNextLayout = true;
        if (zone != DockZone.Bottom && _shell.Window.Bounds.Width < 1100)
        {
            var opening = zone == DockZone.Left ? !_shell.LeftDrawerOpen : !_shell.RightDrawerOpen;
            _shell.LeftDrawerOpen = opening && zone == DockZone.Left;
            _shell.RightDrawerOpen = opening && zone == DockZone.Right;
            _shell.DockLayout.Hidden[zone] = !opening;
            RefreshDockVisibility(); SaveWorkspaceDimensions();
            return;
        }
        // Hidden 表达开关意图；关闭动画结束前面板仍可见，不能把它当作仍需关闭。
        // 空右栏直接显示添加页面入口，不恢复用户已经关闭的页签。
        // 插件直接挂载的可见空面板则仍可正常收起。
        var border = zone switch
        {
            DockZone.Left => _shell.SidebarBorder,
            DockZone.Right => _shell.RightPanelBorder,
            _ => _shell.TerminalBorder,
        };
        var isOpen = !_shell.DockLayout.Hidden[zone] &&
            (_shell.DockLayout.Pages[zone].Count > 0 || border.IsVisible);
        if (isOpen) _shell.DockLayout.Hidden[zone] = true;
        else _shell.DockLayout.Hidden[zone] = false;
        RefreshDockVisibility(); SaveWorkspaceDimensions();
    }

    /// <summary>在设置页点停靠区开关：先回到对话工作区，并直接打开该区域的页签。
    /// 设置页会把三区强制隐藏，此时按可见性翻转只会关掉逻辑上的开态，用户看到的仍是“没反应”。</summary>
    private async Task ToggleDockFromSettingsAsync(DockZone zone)
    {
        await _shell.NavigateWorkspaceAsync(_shell.SettingsReturnPage);
        if (_shell.ViewModel?.IsSettingsPage == true) return;
        AnimateNextLayout = true;
        _shell.DockLayout.Hidden[zone] = false;
        if (zone != DockZone.Bottom && _shell.Window.Bounds.Width < 1100)
        {
            _shell.LeftDrawerOpen = zone == DockZone.Left;
            _shell.RightDrawerOpen = zone == DockZone.Right;
        }
        RenderDockPages();
        SaveWorkspaceDimensions();
    }

    private void ClearCentralPin(bool resetOffset)
    {
        if (_centralPinHandler is { } handler)
        {
            _shell.ShellGrid.LayoutUpdated -= handler;
            _centralPinHandler = null;
        }
        _centralSettleAnimation?.Dispose();
        _centralSettleAnimation = null;
        if (resetOffset && _centralOffset is not null)
        {
            _centralOffset.X = 0;
            _centralOffset.Y = 0;
        }
    }

    private TranslateTransform EnsureCentralOffset()
    {
        if (_centralOffset is not null)
        {
            if (ReferenceEquals(_shell.PageHost.RenderTransform, _centralOffset)) return _centralOffset;
            if (_shell.PageHost.RenderTransform is TransformGroup existingGroup && existingGroup.Children.Contains(_centralOffset))
                return _centralOffset;
        }
        var offset = new TranslateTransform();
        switch (_shell.PageHost.RenderTransform)
        {
            case null:
                _shell.PageHost.RenderTransform = offset;
                break;
            case Transform existing:
                _shell.PageHost.RenderTransform = new TransformGroup { Children = { existing, offset } };
                break;
            default:
                _shell.PageHost.RenderTransform = offset;
                break;
        }
        _centralOffset = offset;
        return offset;
    }

    /// <summary>
    /// 侧栏收起期间锁死中央区域的视觉位置与宽高（不动一像素）；
    /// 待全部停靠区动画完全结束后，再经 Motion.Slow（250ms Decelerate）缓缓归位扩展。
    /// </summary>
    private void FreezeCentralLayoutDuringDockMotion()
    {
        if (Views.Motion.Reduced || MemoryProfile.DisableVisualEffects || _shell.PageHost.Bounds.Width <= 0) return;
        if (_shell.PageHost.Parent is not Control cell) return;

        var generation = ++_shell.DockContentFreezeGeneration;
        var currentOrigin = _shell.PageHost.TranslatePoint(default, _shell.ShellGrid);
        var startWidth = _shell.PageHost.Bounds.Width;
        var startHeight = _shell.PageHost.Bounds.Height;
        ClearCentralPin(resetOffset: false);

        var offset = EnsureCentralOffset();
        var startX = currentOrigin?.X ?? 0;
        var startY = currentOrigin?.Y ?? 0;

        _shell.PageHost.Width = startWidth;
        _shell.PageHost.Height = startHeight;
        _shell.PageHost.HorizontalAlignment = HorizontalAlignment.Left;
        _shell.PageHost.VerticalAlignment = VerticalAlignment.Top;

        void Pin()
        {
            if (generation != _shell.DockContentFreezeGeneration) return;
            if (cell.TranslatePoint(default, _shell.ShellGrid) is not { } cellOrigin) return;
            // 仅在侧栏收起（cellOrigin 向左/上移动）时反向补偿，让中央区域纹丝不动；
            // 展开时不把中央区域推到侧栏下方。
            offset.X = cellOrigin.X < startX ? startX - cellOrigin.X : 0;
            offset.Y = cellOrigin.Y < startY ? startY - cellOrigin.Y : 0;
        }

        _centralPinHandler = (_, _) => Pin();
        _shell.ShellGrid.LayoutUpdated += _centralPinHandler;
        Pin();

        DispatcherTimer.RunOnce(WaitForDockFinish, TimeSpan.FromMilliseconds(16));

        void WaitForDockFinish()
        {
            if (generation != _shell.DockContentFreezeGeneration) return;
            if (LeftDockMotion.IsAnimating || RightDockMotion.IsAnimating || BottomDockMotion.IsAnimating)
            {
                Pin();
                DispatcherTimer.RunOnce(WaitForDockFinish, TimeSpan.FromMilliseconds(16));
                return;
            }

            if (_centralPinHandler is { } handler)
            {
                _shell.ShellGrid.LayoutUpdated -= handler;
                _centralPinHandler = null;
            }
            Pin();

            var targetWidth = cell.Bounds.Width;
            var targetHeight = cell.Bounds.Height;
            var fromX = offset.X;
            var fromY = offset.Y;
            var fromWidth = startWidth;
            var fromHeight = startHeight;

            if (targetWidth <= 0 || targetHeight <= 0 ||
                (Math.Abs(fromX) < 0.5 && Math.Abs(fromY) < 0.5 &&
                 Math.Abs(targetWidth - fromWidth) < 0.5 && Math.Abs(targetHeight - fromHeight) < 0.5))
            {
                FinishSettle();
                return;
            }

            _centralSettleAnimation = Views.Motion.AnimateValue(0, 1, Views.Motion.Slow, t =>
            {
                if (generation != _shell.DockContentFreezeGeneration) return;
                offset.X = fromX * (1 - t);
                offset.Y = fromY * (1 - t);
                _shell.PageHost.Width = fromWidth + (targetWidth - fromWidth) * t;
                _shell.PageHost.Height = fromHeight + (targetHeight - fromHeight) * t;
            }, () =>
            {
                if (generation != _shell.DockContentFreezeGeneration) return;
                FinishSettle();
            }, frameOwner: _shell.Window, easing: Views.Motion.Decelerate);
        }

        void FinishSettle()
        {
            _centralSettleAnimation = null;
            offset.X = 0;
            offset.Y = 0;
            _shell.PageHost.ClearValue(Layoutable.WidthProperty);
            _shell.PageHost.ClearValue(Layoutable.HeightProperty);
            _shell.PageHost.ClearValue(Layoutable.HorizontalAlignmentProperty);
            _shell.PageHost.ClearValue(Layoutable.VerticalAlignmentProperty);
        }
    }

    private void RefreshDockVisibility()
    {
        FreezeCentralLayoutDuringDockMotion();
        _shell.SyncingDockState = true;
        try { _shell.ViewModel?.SetRightPanelOpen(!_shell.DockLayout.Hidden[DockZone.Right]); }
        finally { _shell.SyncingDockState = false; }
        _shell.NoticeDelivery.SynchronizeAuxiliaryPageVisibility();
        _shell.NoticeDelivery.RefreshNotificationChannel();
        ApplyWorkspaceLayout();
    }

    internal void RenderDockPages()
    {
        if (_shell.FloatingDock.RenderingDockPages) return;
        _shell.FloatingDock.RenderingDockPages = true;
        try
        {
            _shell.DockLayout.Normalize(_shell.WorkbenchPages.KnownPageIds);
            _shell.FloatingDock.SynchronizeFloatingHosts();
            foreach (var dock in _shell.FloatingDock.AllDockHosts()) dock.Catalog = _shell.WorkbenchPages.Values.ToArray();
            foreach (var dock in _shell.FloatingDock.AllDockHosts()) dock.ReleasePages(_shell.DockLayout);
            foreach (var page in _shell.WorkbenchPages.Values)
            {
                if (_shell.DockLayout.Find(page.Id) is null && _shell.DockLayout.FindFloating(page.Id) is null)
                {
                    if (!_shell.ParkedPages.Children.Contains(page.Content)) _shell.ParkedPages.Children.Add(page.Content);
                }
                else _shell.ParkedPages.Children.Remove(page.Content);
            }
            foreach (var dock in _shell.FloatingDock.AllDockHosts()) dock.Render(_shell.DockLayout);
            _shell.NoticeDelivery.RefreshNotificationChannel();
            _shell.FloatingDock.RenderFloatingWindows();
            _shell.NoticeDelivery.SynchronizeAuxiliaryPageVisibility();
            _shell.SyncingDockState = true;
            try
            {
                _shell.ViewModel?.SetRightPanelOpen(!_shell.DockLayout.Hidden[DockZone.Right]);
            }
            finally { _shell.SyncingDockState = false; }
            ApplyWorkspaceLayout();
        }
        finally { _shell.FloatingDock.RenderingDockPages = false; }
    }

    internal void BeginDockResize()
    {
        if (_shell.ResizingDock) return;
        ApplyWorkspaceLayout(snap: true);
        _shell.ResizingDock = true;
    }

    internal void ApplyWorkspaceLayout(bool snap = false)
    {
        if (_applyingWorkspaceLayout || _shell.ResizingDock || _shell.IsClosed) return;
        // 重复刷新保留当前动画；窗口缩放、页面切换与拖动前才取消并落到终态。
        var shouldAnimate = AnimateNextLayout;
        AnimateNextLayout = false;
        _applyingWorkspaceLayout = true;
        try
        {
            // 动画只能从"当前实际宽度"出发，否则会先跳到目标再回跳。
            var currentLeftWidth = _shell.ShellGrid.ColumnDefinitions[0].ActualWidth;
            var currentRightWidth = _shell.WorkspaceShell.ColumnDefinitions[2].ActualWidth;
            var currentBottomHeight = _shell.WorkspaceShell.RowDefinitions[2].ActualHeight;
            var width = _shell.Window.Bounds.Width > 0 ? _shell.Window.Bounds.Width : _shell.Window.Width;
            var settings = _shell.ViewModel?.CurrentPage == AppPage.Settings;
            var narrow = width < 1100;

            // 保持标准 Grid 空间划分：各区域各占一格，互不遮挡，绝不重叠穿模。
            var left = !settings && (narrow ? _shell.LeftDrawerOpen : !_shell.DockLayout.Hidden[DockZone.Left]);
            var leftWidth = Math.Clamp(_shell.DockLayout.LeftWidth, 200, Math.Max(200, width - 750));
            var targetLeftWidth = left && !narrow ? leftWidth : 0;
            if (narrow) LeftDockMotion.SetDrawer(left, shouldAnimate, snap || settings);
            else LeftDockMotion.SetDocked(targetLeftWidth, currentLeftWidth,
                _shell.ShellGrid.ColumnDefinitions[1].ActualWidth, left, shouldAnimate, snap || settings);
            Grid.SetColumn(_shell.SidebarBorder, 0);
            Grid.SetColumnSpan(_shell.SidebarBorder, narrow ? 3 : 1);
            _shell.SidebarBorder.ZIndex = narrow ? 12 : 0;
            _shell.SidebarBorder.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            _shell.SidebarBorder.Width = narrow ? _shell.DockLayout.LeftWidth : double.NaN;
            if (narrow && _shell.SidebarBorder.IsVisible) _shell.SidebarBorder.Margin = DrawerBand();
            else _shell.SidebarBorder.ClearValue(Layoutable.MarginProperty);

            Grid.SetColumn(_shell.LeftPanelSplitter, 1);
            Grid.SetColumnSpan(_shell.LeftPanelSplitter, 1);
            _shell.LeftPanelSplitter.Margin = new Thickness(-8, 0);
            _shell.LeftPanelSplitter.Width = MainWindow.DockSplitterHitSize;
            _shell.LeftPanelSplitter.HorizontalAlignment = HorizontalAlignment.Center;
            _shell.LeftPanelSplitter.ZIndex = 5;

            Grid.SetColumn(_shell.WorkspaceShell, 2);
            Grid.SetColumnSpan(_shell.WorkspaceShell, 1);

            var available = width - (left && !narrow ? leftWidth + MainWindow.DockSplitterSize : 0);
            var right = !settings && (narrow ? _shell.RightDrawerOpen : !_shell.DockLayout.Hidden[DockZone.Right]);
            _shell.IsRightDrawerForTesting = narrow;
            var rightWidth = Math.Clamp(_shell.DockLayout.RightWidth, 32, Math.Max(32, available - 32));

            _shell.WorkspaceShell.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            var targetRightWidth = right && !_shell.IsRightDrawerForTesting ? rightWidth : 0;
            if (narrow) RightDockMotion.SetDrawer(right, shouldAnimate, snap || settings);
            else RightDockMotion.SetDocked(targetRightWidth, currentRightWidth,
                _shell.WorkspaceShell.ColumnDefinitions[1].ActualWidth, right, shouldAnimate, snap || settings);
            _shell.RightDrawerScrim.IsVisible = right && _shell.IsRightDrawerForTesting;

            Grid.SetColumn(_shell.RightPanelBorder, _shell.IsRightDrawerForTesting ? 0 : 2);
            Grid.SetColumnSpan(_shell.RightPanelBorder, _shell.IsRightDrawerForTesting ? 3 : 1);
            Grid.SetRow(_shell.RightPanelBorder, 0);
            Grid.SetRowSpan(_shell.RightPanelBorder, _shell.IsRightDrawerForTesting ? 1 : 3);
            _shell.RightPanelBorder.ZIndex = _shell.IsRightDrawerForTesting ? 12 : 0;
            _shell.RightPanelBorder.HorizontalAlignment = _shell.IsRightDrawerForTesting ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            _shell.RightPanelBorder.Width = _shell.IsRightDrawerForTesting ? rightWidth : double.NaN;
            if (_shell.IsRightDrawerForTesting && _shell.RightPanelBorder.IsVisible) _shell.RightPanelBorder.Margin = DrawerBand();
            else _shell.RightPanelBorder.ClearValue(Layoutable.MarginProperty);

            _shell.RightDrawerScrim.Margin = _shell.RightPanelBorder.Margin;
            Grid.SetColumn(_shell.RightPanelSplitter, 1);
            Grid.SetColumnSpan(_shell.RightPanelSplitter, 1);
            _shell.RightPanelSplitter.Margin = new Thickness(-8, 0);
            _shell.RightPanelSplitter.Width = MainWindow.DockSplitterHitSize;
            _shell.RightPanelSplitter.HorizontalAlignment = HorizontalAlignment.Center;
            _shell.RightPanelSplitter.ZIndex = 5;

            var bottom = !settings && !_shell.DockLayout.Hidden[DockZone.Bottom];
            var height = _shell.WorkspaceShell.Bounds.Height > 0 ? _shell.WorkspaceShell.Bounds.Height : _shell.Window.Height - 74;
            var bottomHeight = Math.Clamp(_shell.DockLayout.BottomHeight, 160, Math.Max(160, height - 360));
            _shell.WorkspaceShell.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            var targetBottomHeight = bottom ? bottomHeight : 0;
            BottomDockMotion.SetDocked(targetBottomHeight, currentBottomHeight,
                _shell.WorkspaceShell.RowDefinitions[1].ActualHeight, bottom, shouldAnimate, snap || settings);
            _shell.TerminalBorder.Height = double.NaN;
            _shell.TerminalBorder.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetColumn(_shell.TerminalBorder, 0);
            Grid.SetRow(_shell.TerminalBorder, 2);
            Grid.SetRowSpan(_shell.TerminalBorder, 1);
            _shell.TerminalBorder.ZIndex = 0;
            _shell.TerminalBorder.ClearValue(Layoutable.MarginProperty);

            Grid.SetColumn(_shell.TerminalSplitter, 0);
            Grid.SetRow(_shell.TerminalSplitter, 1);
            Grid.SetRowSpan(_shell.TerminalSplitter, 1);
            _shell.TerminalSplitter.Margin = new Thickness(0, -8);
            _shell.TerminalSplitter.Height = MainWindow.DockSplitterHitSize;
            _shell.TerminalSplitter.VerticalAlignment = VerticalAlignment.Center;
            _shell.TerminalSplitter.ZIndex = 5;

            var drawerVisible = narrow && (left || right);
            if (drawerVisible && !_shell.DrawerWasVisible)
                _shell.DrawerReturnFocus = _shell.Window.FocusManager?.GetFocusedElement() as Control;
            else if (!drawerVisible && _shell.DrawerWasVisible)
            {
                _shell.RestoreFocus(_shell.DrawerReturnFocus);
                _shell.DrawerReturnFocus = null;
            }
            _shell.DrawerWasVisible = drawerVisible;

            if (_shell.FullViewPageId is { } fullPageId && right && _shell.DockLayout.Find(fullPageId) == DockZone.Right)
            {
                // 全宽查看：右栏临时横跨整个工作区（左导航栏保留），不移动到别的宿主；退出时走正常布局恢复。
                Grid.SetColumn(_shell.RightPanelBorder, 0);
                Grid.SetColumnSpan(_shell.RightPanelBorder, 3);
                Grid.SetRowSpan(_shell.RightPanelBorder, 3);
                _shell.RightPanelBorder.ZIndex = 12;
                _shell.RightPanelBorder.IsVisible = true;
                _shell.RightPanelBorder.Width = double.NaN;
                _shell.RightPanelBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
                _shell.RightPanelBorder.Margin = default;
                _shell.RightPanelSplitter.IsVisible = false;
                _shell.RightDrawerScrim.IsVisible = false;
            }
        }
        finally { _applyingWorkspaceLayout = false; }
    }

    private Thickness DrawerBand() => _shell.ViewModel?.IsChatPage == true ? new(0, _shell.ChatPage.HeaderBandHeight, 0, _shell.ChatPage.BottomReserveHeight) : default;

    internal void CaptureWorkspaceDimensions()
    {
        if (!LeftDockMotion.IsAnimating && !_shell.DockLayout.Hidden[DockZone.Left] && _shell.SidebarBorder.IsVisible && _shell.Window.Bounds.Width >= 1100)
            _shell.DockLayout.LeftWidth = _shell.ShellGrid.ColumnDefinitions[0].ActualWidth;
        if (!RightDockMotion.IsAnimating && !_shell.DockLayout.Hidden[DockZone.Right] && _shell.RightPanelBorder.IsVisible && !_shell.IsRightDrawerForTesting && _shell.FullViewPageId is null)
            _shell.DockLayout.RightWidth = _shell.WorkspaceShell.ColumnDefinitions[2].ActualWidth;
        if (!BottomDockMotion.IsAnimating && !_shell.DockLayout.Hidden[DockZone.Bottom] && _shell.TerminalBorder.IsVisible)
            _shell.DockLayout.BottomHeight = _shell.WorkspaceShell.RowDefinitions[2].ActualHeight;
        SaveWorkspaceDimensions();
    }

    internal void SaveWorkspaceDimensions()
    {
        _shell.Customization?.SynchronizeLayout(_shell.DockLayout);
        if (_shell.Host is null) { _shell.LayoutStateText.Text = "演示布局 · 当前窗口"; return; }
        try { _shell.Host.Manager.Metadata.SetPreference(_shell.LayoutPreferenceKey(),_shell.DockLayout.Serialize()); _shell.LayoutStateText.Text = "布局已保存"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { _shell.LayoutStateText.Text = "布局保存失败"; _shell.ViewModel?.Timeline.AddNotification("布局保存失败：" + error.Message); }
    }

    internal void ToggleSidebar_Click(object? sender, RoutedEventArgs e) => ToggleDock(DockZone.Left);

    internal void ToggleTerminal_Click(object? sender, RoutedEventArgs e) => ToggleDock(DockZone.Bottom);

    internal void ToggleRightDock_Click(object? sender, RoutedEventArgs e) => ToggleDock(DockZone.Right);

    internal void CloseRightDrawer_Click(object? sender, RoutedEventArgs e) => ToggleDock(DockZone.Right);

    internal void ResetDockLayout() { _shell.LeftDrawerOpen = _shell.RightDrawerOpen = false; _shell.DockLayout = new(); RenderDockPages(); SaveWorkspaceDimensions(); }

    private void ResetLayout_Click(object? sender, RoutedEventArgs e) => ResetDockLayout();
}
