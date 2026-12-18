using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

internal sealed partial class LabmenView
{
    private const double NodeWidth = 172;
    private const double NodeHeight = 46;
    private const double MinScale = 0.35;
    private const double MaxScale = 2.0;

    private IBrush ResolveThemeBrush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;

    private IBrush RunningStateBrush => ResolveThemeBrush("AppSuccessForeground", Brushes.MediumSeaGreen);
    private IBrush WaitEdgeBrush => ResolveThemeBrush("AppCautionForeground", Brushes.Goldenrod);
    private IBrush ConflictEdgeBrush => ResolveThemeBrush("AppCriticalForeground", Brushes.IndianRed);
    private IBrush NeutralStateBrush => ResolveThemeBrush("SystemFillColorNeutralBrush", Brushes.Gray);
    private IBrush DefaultEdgeBrush => ResolveThemeBrush("AppBorderBrush", NeutralStateBrush);

    // 展开、选择与信息块显隐是本窗口、本团队的显示状态。快照中的对象与数组顺序每次都可能变化。
    private sealed class BranchState
    {
        internal readonly HashSet<string> Expanded = new(StringComparer.Ordinal);
        internal string? Selected;
        internal bool InspectorOpen;
    }

    private readonly Dictionary<string, BranchState> _branches = new(StringComparer.Ordinal);
    private readonly Canvas _map = new() { Background = Brushes.Transparent };
    private readonly ScaleTransform _scaleTransform = new(1, 1);
    private readonly LayoutTransformControl _transform;
    private readonly ScrollViewer _viewport = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private readonly Dictionary<string, Button> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _waitTexts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _attention = new(StringComparer.Ordinal);
    private Dictionary<string, Point> _points = [];
    private TeamTopology? _graph;
    private readonly Overview _overview;
    private double _scale = 1.0;

    internal double ScaleForTesting => _scale;

    private Grid CreateGraph()
    {
        _transform.Child = _map;
        _viewport.Content = _transform;
        _viewport.ScrollChanged += (_, _) => _overview.Update();
        _viewport.SizeChanged += (_, _) => _overview.Update();
        _viewport.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_viewport).Properties.IsLeftButtonPressed) return;
            if (e.Source is Control source && (source is Button || source.FindAncestorOfType<Button>() is not null)) return;
            _summonCard.IsVisible = false;
            _statsCard.IsVisible = false;
            CloseInspector();
        };
        _viewport.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            ZoomBy(e.Delta.Y > 0 ? 1.15 : 1 / 1.15);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        return new Grid
        {
            ClipToBounds = true,
            Children =
            {
                _viewport,
                _emptyState,
                _legend,
                _overview,
                _inspector,
                _summonCard,
                _statsCard,
                _confirmation,
                _restoreRibbon,
            },
        };
    }

    internal void ZoomBy(double factor) => SetScale(_scale * factor);

    internal void SetScale(double scale)
    {
        var clamped = Math.Clamp(scale, MinScale, MaxScale);
        if (Math.Abs(clamped - _scale) < 0.001) return;
        _scale = clamped;
        _scaleTransform.ScaleX = clamped;
        _scaleTransform.ScaleY = clamped;
        _toolbar.SetZoom(clamped);
        _overview.Update();
    }

    internal void FitToView()
    {
        if (_map.Width < 1 || _map.Height < 1) { SetScale(1.0); return; }
        var vw = _viewport.Viewport.Width > 1 ? _viewport.Viewport.Width : _viewport.Bounds.Width;
        var vh = _viewport.Viewport.Height > 1 ? _viewport.Viewport.Height : _viewport.Bounds.Height;
        if (vw < 40 || vh < 40) { SetScale(1.0); return; }
        var fit = Math.Clamp(Math.Min((vw - 48) / _map.Width, (vh - 48) / _map.Height), MinScale, 1.0);
        SetScale(fit);
        _viewport.Offset = new Vector(0, 0);
    }

    private void ExpandAllSubteams()
    {
        if (_team is null) return;
        if (!_branches.TryGetValue(_team.Id, out var state)) _branches.Add(_team.Id, state = new());
        var operators = _team.Members.Where(m => m.OperatorId is not null).Select(m => m.OperatorId!).ToHashSet(StringComparer.Ordinal);
        foreach (var member in _team.Members)
            if (member.OperatorId is not null && operators.Contains(member.Id))
                state.Expanded.Add(member.Id);
        ShowGraph(_team, _member?.Id, reveal: false, openInspector: state.InspectorOpen);
    }

    private void CollapseAllSubteams()
    {
        if (_team is null) return;
        if (!_branches.TryGetValue(_team.Id, out var state)) return;
        if (state.Expanded.Count == 0) return;
        state.Expanded.Clear();
        // 找到选中节点在折叠后仍可见的根/一级祖先，避免 TeamTopology.Project 因选中态重新撑开子树。
        string? anchor = _member?.Id;
        var byId = _team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        while (anchor is not null && byId.TryGetValue(anchor, out var current) && current.OperatorId is { } parentId &&
               byId.TryGetValue(parentId, out var parent) && parent.OperatorId is not null)
        {
            anchor = parentId;
        }
        state.Selected = anchor;
        ShowGraph(_team, anchor, reveal: false, folding: _member?.Id, openInspector: state.InspectorOpen);
    }

    private void ToggleSelectedSubteam()
    {
        if (_team is null || _graph is null || _member is null) return;
        var node = _graph.Nodes.FirstOrDefault(n => n.Member.Id == _member.Id);
        if (node is not { Column: > 0, Descendants: > 0 }) return;
        if (!_branches.TryGetValue(_team.Id, out var state)) _branches.Add(_team.Id, state = new());
        if (node.Collapsed) state.Expanded.Add(_member.Id);
        else state.Expanded.Remove(_member.Id);
        ShowGraph(_team, state.Selected, reveal: false, folding: node.Collapsed ? null : _member.Id, openInspector: state.InspectorOpen);
    }

    // Core 负责层级、折叠、等待和边重定向；客户端仅把逻辑格点转换为原画布像素。
    internal static Dictionary<string, Point> Positions(TeamTopology graph) =>
        graph.Nodes.ToDictionary(n => n.Member.Id, n => new Point(24 + n.Column * 236, 24 + n.Row * 76), StringComparer.Ordinal);

    private static string SubteamSummary(TeamTopologyNode n) =>
        $"子团队 ×{n.Descendants} · 活跃 {n.ActiveDescendants}" +
        (n.AttentionDescendants > 0 ? $" · ! {n.AttentionDescendants}" : "");

    private void ClearGraph()
    {
        _graph = null;
        _map.Children.Clear();
        _map.Width = _map.Height = 0;
        _nodes.Clear();
        _points.Clear();
        _waitTexts.Clear();
        _attention.Clear();
        _legend.IsVisible = false;
        _overview.Update();
    }

    private void ShowGraph(TeamSnapshot team, string? focusId, bool reveal, string? folding = null, bool? openInspector = null)
    {
        if (!_branches.TryGetValue(team.Id, out var state)) _branches.Add(team.Id, state = new());
        var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        state.Expanded.RemoveWhere(id => !members.ContainsKey(id));
        var selected = focusId is not null && members.ContainsKey(focusId) ? focusId : state.Selected;
        // 手动折叠时不要让 focusId 把分支重开；只有选中节点被隐藏时才改选该分支的根。
        var graph = TeamTopology.Project(team, state.Expanded, folding is null ? selected : null);
        var member = graph.Nodes.FirstOrDefault(n => n.Member.Id == selected)?.Member ??
            graph.Nodes.FirstOrDefault(n => n.Member.Id == folding)?.Member ?? graph.Nodes.FirstOrDefault()?.Member;
        // 通知定位可能打开多级祖先。把实际展开状态留下，下一帧推送或点选同级节点时不要弹回。
        foreach (var n in graph.Nodes)
            if (n is { Descendants: > 0, Collapsed: false, Column: > 0 }) state.Expanded.Add(n.Member.Id);

        ClearGraph();
        _graph = graph;
        _points = Positions(graph);
        _map.Width = _points.Values.Select(p => p.X + NodeWidth + 68).DefaultIfEmpty().Max();
        _map.Height = _points.Values.Select(p => p.Y + NodeHeight + 44).DefaultIfEmpty().Max();

        var summary = $"{TeamPresentation.State(team)} · {LifetimeSummary(team)} · 运行 {team.ActiveSlots}/{team.Members.Length} · 节点 {graph.Nodes.Length} · {team.Bill.TokenDisplay} tok";
        _status.Text = summary;
        var assessment = team.Bill.CompletionMet switch { true => "满足", false => "未满足", _ => "未评估" };
        ToolTip.SetTip(_status, $"团队 {team.Id}\n{team.Goal}\n{LifetimeSummary(team)}\n验收条件：{(string.IsNullOrWhiteSpace(team.DoneWhen) ? "未指定" : team.DoneWhen)}（{assessment}）");

        string Name(string id) => id == "human" ? "人工答复" : members.GetValueOrDefault(id)?.Name ?? id;
        var human = team.Inbox.Where(i => TeamPresentation.NeedsAction(i) && i.Delivery is ("ask" or "approval")).ToLookup(i => i.From, i => i.Delivery);
        var waits = graph.Edges.Where(e => e.Kind == "wait").ToLookup(e => e.From, e => e.To);

        foreach (var edge in graph.Edges.OrderBy(e => e.Kind is "wait" or "conflict"))
        {
            if (!_points.TryGetValue(edge.From, out var a) || !_points.TryGetValue(edge.To, out var b)) continue;
            var path = CreateEdgePath(a, b, edge.Kind);
            ToolTip.SetTip(path, $"{Name(edge.From)} → {Name(edge.To)} · {edge.Kind}");
            _map.Children.Add(path);
        }

        foreach (var n in graph.Nodes)
        {
            var m = n.Member;
            var pendingForMember = CountPendingForMember(team, m.Id);
            if (n.NeedsAttention || n is { Collapsed: true, AttentionDescendants: > 0 } || pendingForMember > 0)
                _attention.Add(m.Id);
            var waiting = m.WaitingFor is { } target ? Name(target) : string.Join("、", waits[m.Id].Distinct().Select(Name));
            if (waiting.Length == 0 && human.Contains(m.Id)) waiting = human[m.Id].Contains("approval") ? "人工审批" : "人工答复";
            var subteam = n.Descendants > 0 ? SubteamSummary(n) : "";
            var goal = $"目标：{m.Goal}" + (m.BatchDoneWhen is { } batch ? $"\n本批验收：{batch}" : "");
            var waitLabel = n.Collapsed && m.WaitingFor is null ? "分支等待" : "等待";
            var wait = waiting.Length == 0 ? null : $"{waitLabel}：{waiting}";
            if (m.WaitDeadline is { } deadline) wait = (wait ?? "等待中") + $" · 截止 {deadline.ToLocalTime():g}";
            if (wait is not null) _waitTexts[m.Id] = wait;

            var caption = $"{n.Symbol} {m.Name}";
            var node = BuildNodeButton(n, m, caption, pendingForMember > 0, graph);
            _nodes.Add(m.Id, node);
            var activity = TeamPresentation.Activity(m);
            if (_attention.Contains(m.Id)) node.Classes.Add("attention");

            var tip = new StackPanel { MaxWidth = 350, Spacing = 4 };
            tip.Children.Add(new TextBlock { Text = $"{m.Name} · {StateLabel(m.State)}", FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            tip.Children.Add(Label("活动：" + activity));
            tip.Children.Add(Label(goal));
            if (wait is not null) tip.Children.Add(Label(wait));
            if (subteam.Length > 0) tip.Children.Add(Label(subteam));
            ToolTip.SetTip(node, tip);
            var point = _points[m.Id];
            Place(node, point.X, point.Y);
            if (n.Column == 0 || n.Descendants == 0) continue;

            var toggle = ButtonFor(n.Collapsed ? "▸" : "▾", () =>
            {
                if (!ReferenceEquals(_graph, graph)) return Task.CompletedTask;
                if (n.Collapsed) state.Expanded.Add(m.Id);
                else state.Expanded.Remove(m.Id);
                ShowGraph(team, state.Selected, reveal: false, folding: n.Collapsed ? null : m.Id, openInspector: state.InspectorOpen);
                return Task.CompletedTask;
            });
            toggle.Classes.Add("labmenSubteamToggle");
            toggle.Margin = default;
            var action = (n.Collapsed ? "展开" : "收起") + m.Name + "的子团队";
            AutomationProperties.SetAutomationId(toggle, "labmen-toggle-" + m.Id);
            AutomationProperties.SetName(toggle, action);
            ToolTip.SetTip(toggle, action);
            Place(toggle, point.X + NodeWidth + 6, point.Y + (NodeHeight - 28) / 2);

            var badge = new TextBlock { Text = subteam, FontSize = 12, MaxWidth = 212, TextTrimming = TextTrimming.CharacterEllipsis };
            badge.Classes.Add("caption");
            if (n.AttentionDescendants > 0) badge.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
            Place(badge, point.X + 2, point.Y + NodeHeight + 4);
        }

        UpdateLegend(graph);
        Select(member, openInspector ?? state.InspectorOpen);
        if (_statsCard.IsVisible) RenderStats(team);
        if (reveal && member is not null && _visible is not null)
            Dispatcher.UIThread.Post(() =>
            {
                if (_team?.Id == team.Id && _member?.Id == member.Id && _nodes.TryGetValue(member.Id, out var focus))
                    focus.BringIntoView();
            }, DispatcherPriority.Loaded);
    }

    private Button BuildNodeButton(TeamTopologyNode n, TeamMember m, string caption, bool hasPending, TeamTopology graph)
    {
        var symbol = new TextBlock
        {
            Text = n.Symbol,
            Foreground = StateBrush(m.State),
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var name = new TextBlock
        {
            Text = m.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 14,
        };
        var activity = new TextBlock
        {
            Text = TeamPresentation.Activity(m),
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 12,
        };
        activity.Classes.Add("caption");
        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { name, activity },
        };
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        AddAt(row, symbol, 0, 0);
        AddAt(row, textStack, 0, 1);
        if (hasPending)
        {
            var dot = new Ellipse { Width = 7, Height = 7, Fill = WaitEdgeBrush, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(dot, "有待处理收件");
            AddAt(row, dot, 0, 2);
        }

        var node = ButtonFor(caption, () =>
        {
            if (ReferenceEquals(_graph, graph)) Select(m, openInspector: true);
            return Task.CompletedTask;
        });
        node.Classes.Add("labmenNode");
        node.Width = NodeWidth;
        node.Height = NodeHeight;
        node.Margin = default;
        node.Content = row;
        AutomationProperties.SetAutomationId(node, "labmen-node-" + m.Id);
        AutomationProperties.SetName(node, caption);
        return node;
    }

    private Path CreateEdgePath(Point a, Point b, string kind)
    {
        var midY = NodeHeight / 2;
        Point start, end, c1, c2;
        if (b.X > a.X + 1)
        {
            start = new(a.X + NodeWidth, a.Y + midY);
            end = new(b.X, b.Y + midY);
            var dx = Math.Max(42, (end.X - start.X) * 0.48);
            c1 = new(start.X + dx, start.Y);
            c2 = new(end.X - dx, end.Y);
        }
        else if (Math.Abs(b.X - a.X) <= 1)
        {
            start = new(a.X + NodeWidth, a.Y + midY);
            end = new(b.X + NodeWidth, b.Y + midY);
            var bow = Math.Clamp(Math.Abs(end.Y - start.Y) * 0.3, 36, 72);
            c1 = new(start.X + bow, start.Y);
            c2 = new(end.X + bow, end.Y);
        }
        else
        {
            start = new(a.X, a.Y + midY);
            end = new(b.X + NodeWidth, b.Y + midY);
            var dx = Math.Max(40, (start.X - end.X) * 0.4);
            var lift = a.Y <= b.Y ? -38 : 38;
            c1 = new(start.X - dx, start.Y + lift);
            c2 = new(end.X + dx, end.Y + lift);
        }

        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments!.Add(new BezierSegment { Point1 = c1, Point2 = c2, Point3 = end });
        var geometry = new PathGeometry();
        geometry.Figures!.Add(figure);

        var path = new Path
        {
            Data = geometry,
            StrokeThickness = kind switch { "conflict" => 2.0, "wait" => 1.75, _ => 1.5 },
            Stroke = kind switch { "wait" => WaitEdgeBrush, "conflict" => ConflictEdgeBrush, _ => DefaultEdgeBrush },
            StrokeLineCap = PenLineCap.Round,
        };
        if (kind == "wait") path.StrokeDashArray = new() { 5, 3 };
        path.Classes.Add("labmenEdge");
        return path;
    }

    private void Place(Control control, double left, double top)
    {
        Canvas.SetLeft(control, left);
        Canvas.SetTop(control, top);
        _map.Children.Add(control);
    }

    private void Select(TeamMember? member, bool? openInspector = null)
    {
        if (_member?.Id != member?.Id) CancelConfirmation();
        var previous = _member?.Id;
        _member = member;
        if (previous is not null && _nodes.TryGetValue(previous, out var oldNode))
            oldNode.Classes.Set("selected", false);
        if (member is not null && _nodes.TryGetValue(member.Id, out var currentNode))
            currentNode.Classes.Set("selected", true);

        _publishButton.IsEnabled = member?.Workspace == "fork";
        _publishButton.IsVisible = member?.Workspace == "fork";
        RefreshTeamActions();
        if (member is null || _team is null)
        {
            _inspector.IsVisible = false;
            _overview.Update();
            return;
        }

        var state = _branches[_team.Id];
        state.Selected = member.Id;
        if (openInspector.HasValue) state.InspectorOpen = openInspector.Value;
        RenderInspector(member);
        _inspector.IsVisible = state.InspectorOpen;
        _overview.Update();
    }
}
