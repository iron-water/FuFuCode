using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace FuFuCode.App.Views;

public partial class SettingsPage
{
    private readonly TranslateTransform _navigationMarkerOffset = new();
    private readonly ScaleTransform _navigationMarkerScale = new(1, 1);
    private IDisposable? _navigationMarkerAnimation;
    private double _navigationMarkerTarget = double.NaN;
    private object? _navigationMarkerItem;

    private void InitializeNavigationMarker()
    {
        SettingsNavigationMarker.RenderTransformOrigin = new RelativePoint(0.5, 0, RelativeUnit.Relative);
        SettingsNavigationMarker.RenderTransform = new TransformGroup
        {
            Children = { _navigationMarkerScale, _navigationMarkerOffset },
        };
        // Layout changes include realization, search results, scrolling and responsive navigation.
        SettingsNavigationTrack.LayoutUpdated += (_, _) => UpdateNavigationMarker();
        SettingsCategoryList.SelectionChanged += (_, _) => UpdateNavigationMarker();
        DetachedFromVisualTree += (_, _) => HideNavigationMarker();
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && !IsVisible) HideNavigationMarker();
        };
    }

    private void HideNavigationMarker()
    {
        _navigationMarkerAnimation?.Dispose();
        _navigationMarkerAnimation = null;
        _navigationMarkerTarget = double.NaN;
        _navigationMarkerItem = null;
        _navigationMarkerScale.ScaleY = 1;
        SettingsNavigationMarker.IsVisible = false;
    }

    private void UpdateNavigationMarker()
    {
        if (!IsEffectivelyVisible || !SettingsCategoryList.IsEffectivelyVisible ||
            TopLevel.GetTopLevel(this) is null || SettingsCategoryList.SelectedItem is not { } selected)
        {
            HideNavigationMarker();
            return;
        }
        var row = SettingsCategoryList.GetVisualDescendants().OfType<ListBoxItem>()
            .FirstOrDefault(item => item.IsSelected && ReferenceEquals(item.DataContext, selected));
        var position = row?.TranslatePoint(default, SettingsNavigationTrack);
        if (row is null || position is null || row.Bounds.Height <= 0)
        {
            HideNavigationMarker();
            return;
        }
        var pillHeight = SettingsNavigationMarker.Height;
        var target = position.Value.Y + (row.Bounds.Height - pillHeight) / 2;
        // Offscreen selected rows must not leave a stale indicator in the viewport.
        if (target < 0 || target + pillHeight > SettingsNavigationTrack.Bounds.Height)
        {
            HideNavigationMarker();
            return;
        }
        _navigationMarkerOffset.X = position.Value.X + 4;
        var selectionChanged = !ReferenceEquals(_navigationMarkerItem, selected);
        if (!selectionChanged && Math.Abs(target - _navigationMarkerTarget) < 0.1) return;

        var animate = SettingsNavigationMarker.IsVisible && selectionChanged &&
            !Motion.Reduced && !Integration.MemoryProfile.DisableVisualEffects;
        var startY = _navigationMarkerOffset.Y;
        _navigationMarkerAnimation?.Dispose();
        _navigationMarkerAnimation = null;
        _navigationMarkerItem = selected;
        _navigationMarkerTarget = target;
        SettingsNavigationMarker.IsVisible = true;

        if (!animate || Math.Abs(target - startY) < 0.5)
        {
            _navigationMarkerScale.ScaleY = 1;
            _navigationMarkerOffset.Y = target;
            return;
        }

        // Windows 11 NavigationView SelectionIndicator：先向目标方向拉伸，再由尾端追赶收回到 16px。
        var startTop = startY;
        var startBottom = startY + pillHeight;
        var targetTop = target;
        var targetBottom = target + pillHeight;
        var movingDown = target > startY;
        _navigationMarkerAnimation = Motion.AnimateValue(0, 1, Motion.Slow, t =>
        {
            var fast = Motion.Decelerate.Ease(Math.Clamp(t / 0.65, 0, 1));
            var slow = Motion.PointToPoint.Ease(Math.Clamp((t - 0.18) / 0.82, 0, 1));
            var top = movingDown
                ? startTop + (targetTop - startTop) * slow
                : startTop + (targetTop - startTop) * fast;
            var bottom = movingDown
                ? startBottom + (targetBottom - startBottom) * fast
                : startBottom + (targetBottom - startBottom) * slow;
            var span = Math.Max(pillHeight * 0.6, bottom - top);
            _navigationMarkerOffset.Y = top;
            _navigationMarkerScale.ScaleY = span / pillHeight;
        }, () =>
        {
            _navigationMarkerOffset.Y = target;
            _navigationMarkerScale.ScaleY = 1;
        }, frameOwner: TopLevel.GetTopLevel(this), easing: Motion.Linear);
    }
}
