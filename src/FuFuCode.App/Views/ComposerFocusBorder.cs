using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Collections.Generic;
using FuFuCode.App.Integration;

namespace FuFuCode.App.Views;

/// <summary>用同一条 1px 主题描边表达输入焦点（design-system §卡片）；空闲呼吸只更新画刷透明度，不触发布局。</summary>
public sealed class ComposerFocusBorder : Border
{
    protected override Type StyleKeyOverride => typeof(Border);
    private readonly SolidColorBrush _stroke = new(Colors.White);
    private TopLevel? _topLevel;
    private Window? _window;
    private readonly DispatcherTimer _pulse = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly List<Visual> _visibilityOwners = new();

    public ComposerFocusBorder()
    {
        ActualThemeVariantChanged += (_, _) => UpdateStrokeColor();
        UpdateStrokeWidth();
        BorderBrush = _stroke;
        // 填充延伸到整个描边下面，半透明呼吸时不会出现内外两种底色。
        BackgroundSizing = BackgroundSizing.OuterBorderEdge;
        // 保留主题卡片阴影（FluentPillShadow），仅去掉无意义的空闲呼吸循环（motion-system.md §4.14）。
        Transitions = null;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsKeyboardFocusWithinProperty) UpdateStrokeColor();
        };
    }

    private void UpdateStrokeWidth()
    {
        BorderThickness = new Thickness(1);
        UpdateStrokeColor();
    }

    private void UpdateStrokeColor()
    {
        var key = IsKeyboardFocusWithin ? "SystemControlFocusVisualPrimaryBrush" : "AppComposerStroke";
        if (this.TryFindResource(key, ActualThemeVariant, out var value))
            _stroke.Color = value switch { ISolidColorBrush brush => brush.Color, Color color => color, _ => _stroke.Color };
    }

    private void OnScalingChanged(object? sender, EventArgs e) => UpdateStrokeWidth();

    internal double PulseStrength => _stroke.Opacity;
    internal bool IsPulseRunning => false;

    private bool IsWindowActiveForPulse => _window is null ||
        (_window.WindowState != WindowState.Minimized && (Program.SelfTestMode || _window.IsActive));

    private bool CanPulse => false;

    private void RefreshPulse()
    {
        _pulse.Stop();
        _stroke.Opacity = 1;
    }

    private void OnWindowActivityChanged(object? sender, EventArgs e) => RefreshPulse();

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty) RefreshPulse();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null) _topLevel.ScalingChanged += OnScalingChanged;
        _window = _topLevel as Window;
        if (_window is not null)
        {
            _window.Activated += OnWindowActivityChanged;
            _window.Deactivated += OnWindowActivityChanged;
            _window.PropertyChanged += OnWindowPropertyChanged;
        }
        MemoryProfile.VisualEffectsChanged += RefreshPulse;
        UpdateStrokeWidth();
        foreach (var owner in this.GetVisualAncestors())
        {
            _visibilityOwners.Add(owner);
            owner.PropertyChanged += OnOwnerVisibilityChanged;
        }
        RefreshPulse();
    }

    private void OnOwnerVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) RefreshPulse();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _pulse.Stop();
        _stroke.Opacity = 1;
        MemoryProfile.VisualEffectsChanged -= RefreshPulse;
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivityChanged;
            _window.Deactivated -= OnWindowActivityChanged;
            _window.PropertyChanged -= OnWindowPropertyChanged;
            _window = null;
        }
        if (_topLevel is not null) _topLevel.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
        foreach (var owner in _visibilityOwners) owner.PropertyChanged -= OnOwnerVisibilityChanged;
        _visibilityOwners.Clear();
        base.OnDetachedFromVisualTree(e);
    }
}
