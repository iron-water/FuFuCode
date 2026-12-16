using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace FuFuCode.App;

internal sealed partial class LabmenView
{
    // 独立绘制缩略图，滚动时只刷新视口，不重建节点、答复框或第二份拓扑。
    private sealed class Overview : Control
    {
        private readonly LabmenView _view;
        private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.FromArgb(222, 30, 38, 51));
        private static readonly Pen Link = new(Brushes.SlateGray, 1);
        private static readonly Pen Frame = new(Brushes.LightSkyBlue, 1.5);

        internal Overview(LabmenView view)
        {
            _view = view;
            Width = 148;
            Height = 86;
            Margin = new Thickness(0, 0, 18, 18);
            HorizontalAlignment = HorizontalAlignment.Right;
            VerticalAlignment = VerticalAlignment.Bottom;
            IsVisible = false;
            AutomationProperties.SetAutomationId(this, "labmen-overview");
            AutomationProperties.SetName(this, "拓扑概览，点击定位");
            ToolTip.SetTip(this, "点击小地图移动视口；蓝色为选中节点，橙色为需关注的节点。");
        }

        internal void Update()
        {
            var viewport = _view._viewport.Viewport;
            IsVisible = viewport.Width >= 240 && viewport.Height >= 150 && _view._points.Count != 0 &&
                (_view._map.Width > viewport.Width || _view._map.Height > viewport.Height);
            if (IsVisible) InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (_view._graph is not { } graph || _view._points.Count == 0) return;
            var viewport = _view._viewport;
            double width = Math.Max(_view._map.Width, viewport.Viewport.Width), height = Math.Max(_view._map.Height, viewport.Viewport.Height);
            double sx = (Width - 12) / width, sy = (Height - 12) / height;
            Point Center(Point point) => new(6 + (point.X + 82) * sx, 6 + (point.Y + 20) * sy);
            context.DrawRectangle(BackgroundBrush, null, new Rect(Bounds.Size), 6, 6);
            foreach (var edge in graph.Edges)
                if (_view._points.TryGetValue(edge.From, out var a) && _view._points.TryGetValue(edge.To, out var b))
                    context.DrawLine(Link, Center(a), Center(b));
            foreach (var (id, point) in _view._points)
            {
                var center = Center(point);
                var brush = id == _view._member?.Id ? Brushes.LightSkyBlue : _view._attention.Contains(id) ? Brushes.Orange : Brushes.LightGray;
                context.DrawRectangle(brush, null, new Rect(center.X - 3, center.Y - 2, 6, 4), 1, 1);
            }
            context.DrawRectangle(null, Frame, new Rect(6 + viewport.Offset.X * sx, 6 + viewport.Offset.Y * sy,
                Math.Max(2, viewport.Viewport.Width * sx), Math.Max(2, viewport.Viewport.Height * sy)));
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            var point = e.GetPosition(this);
            var viewport = _view._viewport;
            viewport.Offset = new(ScrollTarget(point.X, Width, _view._map.Width, viewport.Viewport.Width),
                ScrollTarget(point.Y, Height, _view._map.Height, viewport.Viewport.Height));
            e.Handled = true;
        }

        private static double ScrollTarget(double p, double size, double extent, double viewport) =>
            Math.Clamp((p - 6) * extent / (size - 12) - viewport / 2, 0, Math.Max(0, extent - viewport));
    }
}
