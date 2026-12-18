using System.Diagnostics;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Views;

namespace FuFuCode.Extensions.SidebarSessions.Avalonia;

/// <summary>
/// 沿运行中会话圆角边框周游的中性光带（迁移自旧版 SessionOrbit，去主题色、受 Motion.Reduced 与窗口失焦门控）。
/// 窗口最小化/失焦、父容器隐藏或卸载时自动停止计时。
/// </summary>
internal sealed class SessionOrbit : Control
{
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<SessionOrbit, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<SessionOrbit, CornerRadius>(nameof(CornerRadius), new CornerRadius(4));

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Visual> _ancestors = [];
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly AvaloniaList<double> _dashes = [1, 1];
    private readonly DashStyle _dashStyle;
    private Window? _window;
    private Pen? _pen;
    private IBrush? _penStroke;

    static SessionOrbit() => AffectsRender<SessionOrbit>(StrokeProperty, CornerRadiusProperty);

    public SessionOrbit()
    {
        IsHitTestVisible = false;
        _dashStyle = new DashStyle(_dashes, 0);
        _timer.Tick += (_, _) => InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null)
        {
            _window.PropertyChanged += OnWindowPropertyChanged;
            _window.Activated += OnWindowActivityChanged;
            _window.Deactivated += OnWindowActivityChanged;
        }
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _ancestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorChanged;
        }
        SyncTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        if (_window is not null)
        {
            _window.PropertyChanged -= OnWindowPropertyChanged;
            _window.Activated -= OnWindowActivityChanged;
            _window.Deactivated -= OnWindowActivityChanged;
            _window = null;
        }
        foreach (var ancestor in _ancestors)
            ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) SyncTimer();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty) SyncTimer();
    }

    private void OnWindowActivityChanged(object? sender, EventArgs e) => SyncTimer();

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) SyncTimer();
    }

    private bool CanAnimate =>
        VisualRoot is not null &&
        IsVisible &&
        !Motion.Reduced &&
        (_window is null || (_window.WindowState != WindowState.Minimized && _window.IsActive)) &&
        _ancestors.TrueForAll(a => a.IsVisible);

    private void SyncTimer()
    {
        if (CanAnimate) _timer.Start();
        else _timer.Stop();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Stroke is null || Bounds.Width < 4 || Bounds.Height < 4) return;
        const double thickness = 1.5;
        const double inset = thickness / 2;
        var rect = new Rect(inset, inset, Bounds.Width - thickness, Bounds.Height - thickness);
        var radius = Math.Clamp(CornerRadius.TopLeft - inset, 0, Math.Min(rect.Width, rect.Height) / 2);
        var perimeter = 2 * (rect.Width + rect.Height - 4 * radius) + 2 * Math.PI * radius;
        if (perimeter <= 0) return;

        var length = Math.Clamp(perimeter * 0.24, 24, 96);
        var phase = Motion.Reduced ? 0 : Stopwatch.GetElapsedTime(_start).TotalSeconds / 2.6;
        _dashes[0] = length / thickness;
        _dashes[1] = Math.Max(1, (perimeter - length) / thickness);
        _dashStyle.Offset = -phase * perimeter / thickness;

        if (_pen is null || !ReferenceEquals(_penStroke, Stroke))
        {
            _penStroke = Stroke;
            _pen = new Pen(Stroke, thickness, _dashStyle, PenLineCap.Round);
        }
        context.DrawRectangle(null, _pen, rect, radius, radius);
    }
}
