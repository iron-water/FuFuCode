using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

public partial class MainWindow
{
    private LabmenView? _labmen;
    private DispatcherTimer? _labmenNoticeTimer;
    private LabmenView LabmenPage => _labmen ??= new(async (command, token) =>
    {
        if (_host is null) throw new InvalidOperationException("请先打开真实会话。");
        await using var client = await FumoHostClient.ConnectAsync(Graph.GraphLayout, "app", token);
        return await client.TeamAsync(command, token);
    }, () => CurrentSessionId, async id =>
    {
        if (id != CurrentSessionId) await SwitchSessionAsync(id);
        if (id == CurrentSessionId || id is null) await NavigateWorkspaceAsync(AppPage.Chat);
    }, () => NavigateWorkspaceAsync(AppPage.Chat), Overlays.Notifications.ObserveTeamNotice);

    private void StartLabmenNoticePolling()
    {
        if (_labmenNoticeTimer is null)
        {
            _labmenNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _labmenNoticeTimer.Tick += async (_, _) =>
            {
                if (_closed || _host is not { HasLiveSession: true } || _vm?.CurrentPage == AppPage.Topology) return;
                await LabmenPage.PollNoticesAsync();
            };
        }
        if (!_labmenNoticeTimer.IsEnabled) _labmenNoticeTimer.Start();
    }

    private void StopLabmenNoticePolling() => _labmenNoticeTimer?.Stop();
}

internal sealed class LabmenView : Grid
{
    private readonly Func<TeamCommand, CancellationToken, Task<TeamResult>> _query;
    private readonly Func<string?> _origin;
    private readonly Func<string?, Task> _open;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly ComboBox _teams = new() { MinWidth = 160, MaxWidth = 340, PlaceholderText = "最近的团队" };
    private readonly TextBox _goal = new() { PlaceholderText = "从当前对话调集成员，输入目标" };
    private readonly TextBox _text = new() { PlaceholderText = "给选中的成员发消息" };
    private readonly Canvas _map = new();
    private readonly StackPanel _inbox = new() { Spacing = 10 };
    private readonly TextBlock _status = Label("");
    private readonly TextBlock _detail = Label("");
    private readonly TextBlock _bill = Label("");
    private readonly Grid _actions = new();
    private readonly Button _publishButton;
    private readonly Dictionary<(string Team, string Id), TextBox> _replies = [];
    private TeamSnapshot[] _snapshots = [];
    private TeamSnapshot? _team;
    private TeamMember? _member;
    private CancellationTokenSource? _visible;
    private bool _refreshing;
    private bool _busy;
    private readonly Action<string, string, bool>? _notify;
    private HashSet<string>? _notices;

    internal LabmenView(Func<TeamCommand, CancellationToken, Task<TeamResult>> query,
        Func<string?> origin, Func<string?, Task> open, Func<Task> back, Action<string, string, bool>? notify = null)
    {
        _notify = notify;
        _query = query;
        _origin = origin;
        _open = open;
        AutomationProperties.SetAutomationId(this, "LabmenTopology");
        Margin = new Thickness(18);
        RowDefinitions = new("Auto,Auto,Auto,*,Auto");
        RowSpacing = 10;
        var header = new WrapPanel();
        header.Children.Add(new TextBlock { Text = "Labmen  /  协作拓扑", FontSize = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new(0,0,14,0) });
        header.Children.Add(_teams);
        header.Children.Add(ButtonFor("刷新", () => RefreshAsync()));
        header.Children.Add(ButtonFor("返回对话", back));
        header.Children.Add(ButtonFor("新对话", () => open(null)));
        AddAt(this, header, 0);
        AddAt(this, Editor(_goal, ButtonFor("调集", SummonAsync)), 1);
        AddAt(this, _status, 2);
        var body = new Grid { ColumnDefinitions = new("3*,2*"), ColumnSpacing = 16 };
        body.ColumnDefinitions[1].MaxWidth = 340;
        AddAt(body, new ScrollViewer { Content = _map, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto }, 0);
        AddAt(body, new ScrollViewer { Content = _inbox }, 0, 1);
        AddAt(this, body, 3);
        _actions.RowDefinitions = new("Auto,Auto,Auto");
        _actions.RowSpacing = 6;
        AddAt(_actions, _detail, 0);
        _publishButton = ButtonFor("发布", () => ActAsync("publish"));
        AddAt(_actions, Editor(_text, ButtonFor("发送", () => ActAsync("send")), ButtonFor("插话", () => ActAsync("steer")),
            _publishButton, ButtonFor("跟随", () => _member is null ? Task.CompletedTask : _open(_member.Id)), ButtonFor("停止", () => ActAsync("stop"))), 1);
        AddAt(_actions, _bill, 2);
        AddAt(this, _actions, 4);
        _teams.SelectionChanged += (_, _) =>
        {
            var i = _teams.SelectedIndex;
            if (!_refreshing && i >= 0 && i < _snapshots.Length) Show(_snapshots[i]);
        };
        _timer.Tick += async (_, _) => { if (!_inbox.IsKeyboardFocusWithin && !_teams.IsDropDownOpen) await RefreshAsync(true); };
        AttachedToVisualTree += async (_, _) =>
        {
            _visible = new();
            _timer.Start();
            await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            _visible?.Cancel();
            _visible?.Dispose();
            _visible = null;
        };
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis };
    private static void AddAt(Grid grid, Control child, int row, int col = 0)
    {
        SetRow(child, row);
        SetColumn(child, col);
        grid.Children.Add(child);
    }
    private static Grid Editor(TextBox input, params Button[] buttons)
    {
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
        AddAt(grid, input, 0);
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var button in buttons) bar.Children.Add(button);
        AddAt(grid, bar, 0, 1);
        return grid;
    }
    private Button ButtonFor(string name, Func<Task> command)
    {
        var button = new Button { Content = name, Margin = new Thickness(3, 0), VerticalAlignment = VerticalAlignment.Center };
        button.Click += async (_, _) =>
        {
            try { await command(); }
            catch (Exception error) { _status.Text = error.Message; }
        };
        return button;
    }

    private void SyncNotices(TeamSnapshot[] snapshots)
    {
        HashSet<string> current = [];
        foreach (var snapshot in snapshots)
        foreach (var item in snapshot.Inbox.Where(n => n.Delivery is "ask" or "result"))
        {
            var key = $"labmen/{snapshot.Id}/{item.Id}";
            if (current.Add(key) && _notices?.Contains(key) == false && snapshot.Members.Any(m => m.Id == item.From))
                _notify?.Invoke(key, item.From, item.Delivery == "ask");
        }
        _notices = current;
        foreach (var key in _replies.Keys.Where(k => !current.Contains($"labmen/{k.Team}/{k.Id}")).ToArray()) _replies.Remove(key);
    }

    internal async Task PollNoticesAsync()
    {
        if (_busy || _visible is not null) return;
        _busy = true;
        try
        {
            using var source = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await _query(new("list"), source.Token);
            SyncNotices(response.Teams.OrderByDescending(t => t.Updated).ToArray());
        }
        catch { }
        finally { _busy = false; }
    }

    internal Task RefreshAsync(bool periodic = false) => ExecuteAsync(new("list"), periodic: periodic);
    private async Task ExecuteAsync(TeamCommand command, Action? success = null, bool periodic = false)
    {
        if (_busy) { if (!periodic) _status.Text = "正在同步，请稍后重试。"; return; }
        _busy = true;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_visible?.Token ?? CancellationToken.None);
        source.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var response = await _query(command, source.Token);
            source.Token.ThrowIfCancellationRequested();
            var id = command.Action == "summon" ? response.Teams.FirstOrDefault()?.Id : _team?.Id;
            if (command.Action != "list")
            {
                success?.Invoke();
                response = await _query(new("list"), source.Token);
                source.Token.ThrowIfCancellationRequested();
            }
            _snapshots = response.Teams.OrderByDescending(t => t.Updated).ToArray();
            SyncNotices(_snapshots);
            _refreshing = true;
            _teams.ItemsSource = _snapshots.Select(t => $"{t.Updated.ToLocalTime():MM-dd HH:mm}   {t.Goal}").ToArray();
            _teams.SelectedIndex = _snapshots.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(_snapshots, t => t.Id == id));
            Show(_teams.SelectedIndex < 0 ? null : _snapshots[_teams.SelectedIndex]);
        }
        catch (OperationCanceledException) { if (_visible is not null) _status.Text = "同步超时，请刷新核对执行结果。"; }
        catch (Exception error) { _status.Text = error.Message; }
        finally { _refreshing = false; _busy = false; }
    }

    private Task SummonAsync()
    {
        if (_origin() is not { } id || string.IsNullOrWhiteSpace(_goal.Text)) { _status.Text = "请打开对话并填写目标。"; return Task.CompletedTask; }
        var goal = _goal.Text.Trim();
        return ExecuteAsync(new("summon", MemberId: id, Goal: goal, Tasks: [new(goal)]), () => { if (_goal.Text?.Trim() == goal) _goal.Text = ""; });
    }
    private Task ActAsync(string action)
    {
        if (_member is null || _team is null) return Task.CompletedTask;
        var body = action is "stop" or "publish" ? null : _text.Text;
        if (action is not ("stop" or "publish") && string.IsNullOrWhiteSpace(body)) { _status.Text = "请先填写消息。"; return Task.CompletedTask; }
        return ExecuteAsync(new(action, _team.Id, _member.Id, Body: body), () => { if (_text.Text == body) _text.Text = ""; });
    }

    private void Show(TeamSnapshot? team)
    {
        _team = team;
        _status.Text = team is null ? "暂无团队。输入目标后点击调集。" : $"{team.Goal}   ·   {team.Members.Length} 位成员   ·   {team.Edges.Length} 条连接";
        _actions.IsVisible = team?.Members.Length > 0;
        _map.Children.Clear();
        _inbox.Children.Clear();
        _inbox.Children.Add(new TextBlock { Text = "收件箱", FontSize = 16 });
        if (team is null) { _member = null; return; }
        var bill = team.Bill;
        _bill.Text = $"耗时 {bill.WallSeconds:F1}s   ·   并行度 {bill.EffectiveParallelism:F2}   ·   {bill.Tokens:N0} tokens   ·   等待 {bill.WaitSeconds:F1}s   ·   消息 {bill.Messages}   ·   提问 {bill.Questions}   ·   失败 {bill.Failures}   ·   取消 {bill.Cancellations}";
        Select(team.Members.FirstOrDefault(m => m.Id == _member?.Id) ?? team.Members.FirstOrDefault());
        Draw(team);
        if (team.Inbox.Length == 0) _inbox.Children.Add(Label("暂无消息"));
        foreach (var item in team.Inbox.OrderByDescending(m => m.Time))
        {
            var from = team.Members.FirstOrDefault(m => m.Id == item.From)?.Name ?? item.From;
            _inbox.Children.Add(Label($"{from}   ·   {item.Time.ToLocalTime():MM-dd HH:mm}   ·   {item.Delivery}"));
            _inbox.Children.Add(new SelectableTextBlock { Text = item.Body, TextWrapping = TextWrapping.Wrap });
            if (item.Delivery != "ask") continue;
            var key = (team.Id, item.Id);
            if (!_replies.TryGetValue(key, out var reply)) _replies.Add(key, reply = new TextBox { PlaceholderText = "在此答复" });
            if (reply.Parent is Grid old) old.Children.Remove(reply);
            _inbox.Children.Add(Editor(reply, ButtonFor("回复", () => string.IsNullOrWhiteSpace(reply.Text) ? Task.CompletedTask :
                ExecuteAsync(new("reply", team.Id, InReplyTo: item.Id, Body: reply.Text), () => _replies.Remove(key)))));
        }
    }

    private void Select(TeamMember? member)
    {
        _member = member;
        _publishButton.IsEnabled = member?.Workspace == "fork";
        if (member is null) return;
        _detail.Text = $"{member.Name}   ·   {member.State}   ·   {member.Workspace}   ·   {member.Tokens:N0} tokens   {member.Goal}" +
            (member.WaitingFor is { } wait ? $"   等待 {wait}" : "") + (member.Result is { } result ? $"\n{result}" : "");
        ToolTip.SetTip(_detail, _detail.Text);
    }

    internal static Dictionary<string, Point> Positions(TeamMember[] members)
    {
        var byId = members.ToDictionary(m => m.Id);
        Dictionary<int, int> rows = [];
        Dictionary<string, Point> points = [];
        foreach (var member in members)
        {
            HashSet<string> seen = [member.Id];
            var id = member.OperatorId;
            while (id is not null && byId.TryGetValue(id, out var parent) && seen.Add(id)) id = parent.OperatorId;
            var depth = seen.Count - 1;
            var row = rows.GetValueOrDefault(depth);
            points[member.Id] = new(12 + depth * 221, 14 + row * 72);
            rows[depth] = row + 1;
        }
        return points;
    }

    private void Draw(TeamSnapshot team)
    {
        var points = Positions(team.Members);
        _map.Width = points.Values.Select(p => p.X + 180).DefaultIfEmpty().Max();
        _map.Height = points.Values.Select(p => p.Y + 60).DefaultIfEmpty().Max();
        foreach (var edge in team.Edges.Concat(team.Members.Where(m => m.WaitingFor != null).Select(m => new TeamEdge(m.Id, m.WaitingFor!, "wait"))))
        {
            if (!points.TryGetValue(edge.From, out var a) || !points.TryGetValue(edge.To, out var b)) continue;
            var line = new Line { StartPoint = a + new Point(82, 20), EndPoint = b + new Point(82, 20), StrokeThickness = 2,
                Stroke = edge.Kind == "wait" ? Brushes.Orange : Brushes.SlateGray };
            ToolTip.SetTip(line, edge.Kind);
            _map.Children.Add(line);
        }
        foreach (var member in team.Members)
        {
            var glyph = member.State.ToLowerInvariant() switch { "failed" => "✕", "running" => "●", "suspended" or "waiting" => "◌", "completed" => "✓", _ => "○" };
            var node = ButtonFor($"{glyph} {member.Name}", () => { Select(member); return Task.CompletedTask; });
            node.Width = 164;
            node.Height = 40;
            node.Content = new TextBlock { Text = $"{glyph} {member.Name}", TextTrimming = TextTrimming.CharacterEllipsis };
            if (glyph == "✕") node.Foreground = Brushes.OrangeRed;
            ToolTip.SetTip(node, $"{member.State} · {member.Goal}\n{member.WaitingFor}");
            Canvas.SetLeft(node, points[member.Id].X);
            Canvas.SetTop(node, points[member.Id].Y);
            _map.Children.Add(node);
        }
    }
}
