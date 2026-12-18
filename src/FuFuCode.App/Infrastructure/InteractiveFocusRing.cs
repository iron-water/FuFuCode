using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;

namespace FuFuCode.App.Infrastructure;

/// <summary>
/// 全局 Fluent 双层交互外框（外 2px 主对比色 + 内 1px 次对比色，与控件圆角同心）：
/// 在窗口及 Popup 等所有 TopLevel 的 AdornerLayer 上绘制，零布局抖动、不拦截命中测试，
/// 让所有可鼠标交互元素（按钮、列表项、下拉项、菜单项、输入框、开关、可点卡片）在悬停时都呈现外框。
/// </summary>
internal static class InteractiveFocusRing
{
    private static readonly ConditionalWeakTable<TopLevel, HoverState> States = new();
    private static readonly ConditionalWeakTable<Control, HoverState> AttachedTargets = new();
    private static bool _installed;

    private sealed class HoverState
    {
        public AdornerLayer? Layer;
        public Control? Target;
        public Border? Outer;
        public Border? Inner;
    }

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(
            OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.PointerExitedEvent.AddClassHandler<TopLevel>(
            OnPointerExited, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static void OnPointerMoved(TopLevel topLevel, PointerEventArgs e)
    {
        var state = States.GetOrCreateValue(topLevel);
        var source = e.Source as Visual;
        var target = FindInteractiveTarget(source);
        if (ReferenceEquals(target, state.Target)) return;

        // 指针仍停在原可用目标上且当前并非落在排除子元素上时，忽略中间帧的空命中以防闪烁。
        if (target is null && source is not null && !IsInsideExcluded(source) &&
            state.Target is { IsPointerOver: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
            return;

        Detach(state);
        if (target is null) return;

        var layer = AdornerLayer.GetAdornerLayer(target);
        if (layer is null) return;

        // 若该控件已挂有键盘焦点双层外框，避免重复叠画。
        if (HasOtherAdorner(layer, target, state.Outer)) return;

        var (outer, inner) = EnsureRing(state);
        var radius = ResolveCornerRadius(target);
        outer.CornerRadius = new CornerRadius(
            radius.TopLeft + 2, radius.TopRight + 2, radius.BottomRight + 2, radius.BottomLeft + 2);
        inner.CornerRadius = radius;

        AdornerLayer.SetAdornedElement(outer, target);
        AdornerLayer.SetIsClipEnabled(outer, false);
        layer.Children.Add(outer);

        state.Layer = layer;
        state.Target = target;
        AttachedTargets.AddOrUpdate(target, state);
        target.DetachedFromVisualTree += OnTargetDetached;
    }

    private static void OnPointerExited(TopLevel topLevel, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Source, topLevel)) return;
        if (States.TryGetValue(topLevel, out var state)) Detach(state);
    }

    private static void OnTargetDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Control control) return;
        if (AttachedTargets.TryGetValue(control, out var state) &&
            ReferenceEquals(state.Target, control))
        {
            Detach(state);
            return;
        }
        control.DetachedFromVisualTree -= OnTargetDetached;
    }

    private static void Detach(HoverState state)
    {
        if (state.Target is { } old)
        {
            old.DetachedFromVisualTree -= OnTargetDetached;
            AttachedTargets.Remove(old);
            state.Target = null;
        }
        if (state.Layer is { } layer && state.Outer is { } outer)
        {
            layer.Children.Remove(outer);
            AdornerLayer.SetAdornedElement(outer, null);
        }
        state.Layer = null;
    }

    private static (Border Outer, Border Inner) EnsureRing(HoverState state)
    {
        if (state.Outer is not null && state.Inner is not null) return (state.Outer, state.Inner);

        var inner = new Border
        {
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
        };
        inner.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("SystemControlFocusVisualSecondaryBrush"));

        var outer = new Border
        {
            BorderThickness = new Thickness(2),
            Margin = new Thickness(-2),
            IsHitTestVisible = false,
            Child = inner,
        };
        outer.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("SystemControlFocusVisualPrimaryBrush"));

        state.Outer = outer;
        state.Inner = inner;
        return (outer, inner);
    }

    private static bool HasOtherAdorner(AdornerLayer layer, Control target, Border? ours) =>
        layer.Children.Any(child =>
            !ReferenceEquals(child, ours) &&
            ReferenceEquals(AdornerLayer.GetAdornedElement(child), target));

    private static bool IsInsideExcluded(Visual? source)
    {
        for (var cursor = source; cursor is not null; cursor = cursor.GetVisualParent())
            if (cursor is Control control && IsExcluded(control))
                return true;
        return false;
    }

    private static CornerRadius ResolveCornerRadius(Control target) => target switch
    {
        TemplatedControl tc => tc.CornerRadius,
        Border border => border.CornerRadius,
        _ => new CornerRadius(4),
    };

    private static Control? FindInteractiveTarget(Visual? source)
    {
        for (var cursor = source; cursor is not null; cursor = cursor.GetVisualParent())
        {
            if (cursor is not Control control) continue;
            if (!control.IsEffectivelyVisible || !control.IsEffectivelyEnabled || !control.IsHitTestVisible)
                continue;
            if (IsExcluded(control)) return null;
            if (IsMouseInteractive(control)) return control;
        }
        return null;
    }

    private static bool IsExcluded(Control control)
    {
        if (control.Name is "IslandScrim" or "RightDrawerScrim" or "TableLightboxScrim" or "ModalScrim")
            return true;
        if (control is Button && control.Parent is Grid { Name: "GlobalOverlay" })
            return true;
        if (control.Classes.Contains("captionButton") || control.Classes.Contains("composerInput"))
            return true;
        return false;
    }

    private static bool IsMouseInteractive(Control control) => control switch
    {
        MenuItem => true,
        ComboBoxItem => true,
        ListBoxItem => true,
        TabItem => true,
        Button => true,
        ComboBox => true,
        Slider => true,
        NumericUpDown => true,
        TextBox => true,
        Border b when b.Classes.Contains("clickable") || b.Classes.Contains("toolCard")
            || b.Classes.Contains("sessionIsland") || b.Classes.Contains("islandSatellite") => true,
        _ => false,
    };
}
