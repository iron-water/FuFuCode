using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

internal sealed partial class LabmenView
{
    // 展开和选择是本窗口、本团队的显示状态。快照中的对象与数组顺序每次都可能变化。
    private sealed class BranchState
    {
        internal readonly HashSet<string> Expanded = new(StringComparer.Ordinal);
        internal string? Selected;
    }

    private readonly Dictionary<string, BranchState> _branches = new(StringComparer.Ordinal);
    private readonly Canvas _map = new();
    private readonly ScrollViewer _viewport = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Border _highlight = new() { Width = 170, Height = 46, BorderThickness = new(2), CornerRadius = new(7), IsHitTestVisible = false };
    private readonly Dictionary<string, Button> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _descriptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _attention = new(StringComparer.Ordinal);
    private Dictionary<string, Point> _points = [];
    private TeamTopology? _graph;
    private readonly Overview _overview;

    private Grid CreateGraph()
    {
        _viewport.Content = _map;
        _highlight.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppAccent"));
        _viewport.ScrollChanged += (_, _) => _overview.Update();
        return new Grid { Children = { _viewport, _overview } };
    }

    // Core 负责层级、折叠、等待和边重定向；客户端仅把逻辑格点转换为原画布像素。
    internal static Dictionary<string, Point> Positions(TeamTopology graph) =>
        graph.Nodes.ToDictionary(n => n.Member.Id, n => new Point(12 + n.Column * 221, 14 + n.Row * 72), StringComparer.Ordinal);

    private void ClearGraph()
    {
        _graph = null;
        _map.Children.Clear();
        _map.Width = _map.Height = 0;
        _nodes.Clear();
        _points.Clear();
        _descriptions.Clear();
        _attention.Clear();
        _overview.Update();
    }

    private void ShowGraph(TeamSnapshot team, string? focusId, bool reveal, string? folding = null)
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
        _map.Width = _points.Values.Select(p => p.X + 218).DefaultIfEmpty().Max();
        _map.Height = _points.Values.Select(p => p.Y + 68).DefaultIfEmpty().Max();
        _status.Text = $"{TeamPresentation.State(team)} · {LifetimeSummary(team)} · {team.Members.Length} 位成员 · 显示 {graph.Nodes.Length} 个节点 · {graph.Edges.Length} 条连接 · {Short(team.Goal)}";
        ToolTip.SetTip(_status, $"团队 {team.Id}\n{team.Goal}\n{LifetimeSummary(team)}");

        string Name(string id) => id == "human" ? "人工答复" : members.GetValueOrDefault(id)?.Name ?? id;
        var human = team.Inbox.Where(i => TeamPresentation.NeedsAction(i) && i.Delivery is ("ask" or "approval")).ToLookup(i => i.From, i => i.Delivery);
        var waits = graph.Edges.Where(e => e.Kind == "wait").ToLookup(e => e.From, e => e.To);
        foreach (var edge in graph.Edges.OrderBy(e => e.Kind is "wait" or "conflict"))
        {
            if (!_points.TryGetValue(edge.From, out var a) || !_points.TryGetValue(edge.To, out var b)) continue;
            var line = new Line
            {
                StartPoint = a + new Point(82, 20), EndPoint = b + new Point(82, 20), StrokeThickness = 2,
                Stroke = edge.Kind switch { "wait" => Brushes.Orange, "conflict" => Brushes.OrangeRed, _ => Brushes.SlateGray },
            };
            if (edge.Kind == "wait") line.StrokeDashArray = new() { 4, 3 };
            ToolTip.SetTip(line, $"{Name(edge.From)} → {Name(edge.To)} · {edge.Kind}");
            _map.Children.Add(line);
        }
        foreach (var n in graph.Nodes)
        {
            var m = n.Member;
            if (n.NeedsAttention || n is { Collapsed: true, AttentionDescendants: > 0 })
                _attention.Add(m.Id);
            var waiting = m.WaitingFor is { } target ? Name(target) : string.Join("、", waits[m.Id].Distinct().Select(Name));
            if (waiting.Length == 0 && human.Contains(m.Id)) waiting = human[m.Id].Contains("approval") ? "人工审批" : "人工答复";
            var summary = n.Descendants > 0 ? $"子团队 ×{n.Descendants} · 活跃 {n.ActiveDescendants}" +
                (n.AttentionDescendants > 0 ? $" · ! {n.AttentionDescendants}" : "") : "";
            var goal = $"目标：{m.Goal}" + (m.BatchDoneWhen is { } batch ? $"\n本批验收：{batch}" : "");
            var waitLabel = n.Collapsed && m.WaitingFor is null ? "分支等待" : "等待";
            var wait = waiting.Length == 0 ? null : $"{waitLabel}：{waiting}";
            if (m.WaitDeadline is { } deadline) wait += $" · 截止 {deadline.ToLocalTime():g}";
            _descriptions[m.Id] = wait is null ? goal : $"{goal}\n{wait}";
            var caption = $"{n.Symbol} {m.Name}";
            var node = ButtonFor(caption, () => { if (ReferenceEquals(_graph, graph)) Select(m); return Task.CompletedTask; });
            _nodes.Add(m.Id, node);
            node.Width = 164;
            node.Height = 40;
            node.Margin = default;
            var activity = TeamPresentation.Activity(m);
            node.Padding = new Thickness(7, 0);
            node.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            node.Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = activity, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            };
            if (_attention.Contains(m.Id)) node.Bind(Button.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
            var tip = new StackPanel { MaxWidth = 350, Spacing = 5 };
            tip.Children.Add(new TextBlock { Text = $"{m.Name} · {m.State}", FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            tip.Children.Add(Label("活动：" + activity));
            tip.Children.Add(Label(goal));
            if (wait is not null) tip.Children.Add(Label(wait));
            if (summary.Length > 0) tip.Children.Add(Label(summary));
            ToolTip.SetTip(node, tip);
            AutomationProperties.SetAutomationId(node, "labmen-node-" + m.Id);
            AutomationProperties.SetName(node, $"{caption} · {m.State} · 活动：{activity} · {summary}");
            var point = _points[m.Id];
            Place(node, point.X, point.Y);
            if (n.Column == 0 || n.Descendants == 0) continue;
            var toggle = ButtonFor(n.Collapsed ? "▸" : "▾", () =>
            {
                if (!ReferenceEquals(_graph, graph)) return Task.CompletedTask;
                if (n.Collapsed) state.Expanded.Add(m.Id);
                else state.Expanded.Remove(m.Id);
                ShowGraph(team, state.Selected, false, folding: n.Collapsed ? null : m.Id);
                return Task.CompletedTask;
            });
            toggle.Margin = default;
            toggle.Width = 34;
            toggle.Height = 32;
            toggle.Padding = default;
            toggle.HorizontalContentAlignment = HorizontalAlignment.Center;
            var action = (n.Collapsed ? "展开" : "收起") + m.Name + "的子团队";
            AutomationProperties.SetAutomationId(toggle, "labmen-toggle-" + m.Id);
            AutomationProperties.SetName(toggle, action);
            ToolTip.SetTip(toggle, action);
            Place(toggle, point.X + 170, point.Y + 4);
            var badge = new TextBlock { Text = summary, FontSize = 12, MaxWidth = 208, TextTrimming = TextTrimming.CharacterEllipsis };
            if (n.AttentionDescendants > 0) badge.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
            Place(badge, point.X, point.Y + 43);
        }
        _map.Children.Add(_highlight);
        Select(member);
        if (reveal && member is not null && _visible is not null)
            Dispatcher.UIThread.Post(() =>
            {
                if (_team?.Id == team.Id && _member?.Id == member.Id && _nodes.TryGetValue(member.Id, out var focus))
                    focus.BringIntoView();
            }, DispatcherPriority.Loaded);
    }

    private void Place(Control control, double left, double top)
    {
        Canvas.SetLeft(control, left);
        Canvas.SetTop(control, top);
        _map.Children.Add(control);
    }

    private void Select(TeamMember? member)
    {
        if (_member?.Id != member?.Id) CancelConfirmation();
        _member = member;
        _publishButton.IsEnabled = member?.Workspace == "fork";
        RefreshTeamActions();
        _highlight.IsVisible = member is not null;
        if (member is null || _team is null) return;
        _branches[_team.Id].Selected = member.Id;
        var point = _points[member.Id];
        Canvas.SetLeft(_highlight, point.X - 3);
        Canvas.SetTop(_highlight, point.Y - 3);
        _overview.Update();
        _detail.Text = $"{member.Name}   ·   活动：{TeamPresentation.Activity(member)}   ·   {member.State}   ·   {member.Workspace}   ·   {member.TokenDisplay} tokens\n{_descriptions[member.Id]}" +
            (member.Result is { } result ? $"\n{result}" : "");
        ToolTip.SetTip(_detail, _detail.Text);
    }
}
