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
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

internal sealed class LabmenView : Grid
{
    private readonly Func<TeamCommand, CancellationToken, Task<TeamResult>> _query;
    private readonly Func<string?> _origin;
    private readonly Func<string?, Task> _open;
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
    private readonly Action<TeamSnapshot[]>? _accept;
    private readonly Func<TeamNotice, bool, CancellationToken, Task>? _approve;
    private TeamSnapshot[]? _deferred;
    private string? _requestedTeam;
    private string? _requestedMember;
    private int _revision;

    internal LabmenView(Func<TeamCommand, CancellationToken, Task<TeamResult>> query,
        Func<string?> origin, Func<string?, Task> open, Func<Task> back,
        Action<TeamSnapshot[]>? accept = null, Func<TeamNotice, bool, CancellationToken, Task>? approve = null)
    {
        _accept = accept;
        _approve = approve;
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
        _teams.DropDownClosed += (_, _) => ApplyDeferred();
        _inbox.LostFocus += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyDeferred);
        AttachedToVisualTree += async (_, _) =>
        {
            _visible = new();
            if (_deferred is not null) ApplyDeferred();
            else await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            var previous = _visible;
            _visible = null;
            _busy = false;
            previous?.Cancel();
            previous?.Dispose();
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

    // 推送只保留最新完整快照；输入答复或选择团队时不拆控件、不抢焦点。
    internal void ReceiveSnapshot(TeamSnapshot[] teams)
    {
        _revision++;
        _deferred = teams;
        ApplyDeferred();
    }

    private void ApplyDeferred()
    {
        if (_visible is null || _busy || _inbox.IsKeyboardFocusWithin || _teams.IsDropDownOpen || _deferred is null) return;
        ApplySnapshot(_deferred);
    }

    internal void FocusTeam(string teamId, string memberId, TeamSnapshot[]? latest = null)
    {
        _requestedTeam = teamId;
        _requestedMember = memberId;
        if (latest is not null) _deferred = latest;
        // 从系统通知首次打开时，页面和窗口级订阅都可能尚未收到首包。不得丢掉待定位的团队。
        if (!_busy && (_deferred is not null || _snapshots.Length > 0)) ApplySnapshot(_deferred ?? _snapshots);
    }

    private void ApplySnapshot(TeamSnapshot[] teams)
    {
        _deferred = null;
        var id = _requestedTeam ?? _team?.Id;
        _snapshots = teams.OrderByDescending(t => t.Updated).ToArray();
        var questions = _snapshots.SelectMany(t => t.Inbox.Where(n => n.Delivery == "ask").Select(n => (t.Id, n.DeliveryId))).ToHashSet();
        foreach (var key in _replies.Keys.Where(k => !questions.Contains(k)).ToArray()) _replies.Remove(key);
        _refreshing = true;
        try
        {
            _teams.ItemsSource = _snapshots.Select(t => $"{t.Updated.ToLocalTime():MM-dd HH:mm}   {t.Goal}").ToArray();
            var index = Array.FindIndex(_snapshots, t => t.Id == id);
            if (index < 0 && _requestedTeam is null)
            {
                var origin = _origin();
                index = Array.FindIndex(_snapshots, t => t.Members.Any(m => m.Id == origin));
                if (index < 0 && _snapshots.Length > 0) index = 0;
            }
            _teams.SelectedIndex = index;
            Show(index < 0 ? null : _snapshots[index]);
            if (index < 0 && _requestedTeam is not null) _status.Text = "目标团队已不可用，请刷新收件箱。";
        }
        finally { _refreshing = false; _requestedTeam = _requestedMember = null; }
    }

    internal static string? SummonedTeamId(TeamCommand command, TeamResult response)
    {
        // 命令的返回集不一定按创建顺序排列；只接受与调集发起者匹配的团队。
        if (response.Teams is [var only]) return only.Id;
        return response.Teams.Where(t => t.Members.Any(m => m.Id == command.MemberId))
            .OrderByDescending(t => t.Updated).Select(t => t.Id).FirstOrDefault();
    }

    internal Task RefreshAsync() => ExecuteAsync(new("list"));

    private async Task ExecuteAsync(TeamCommand command, Action? success = null,
        Func<CancellationToken, Task>? operation = null)
    {
        if (_busy) { _status.Text = "正在同步，请稍后重试。"; return; }
        _busy = true;
        var lifetime = _visible;
        var token = lifetime?.Token ?? CancellationToken.None;
        try
        {
            if (operation is not null) await operation(token);
            else if (command.Action != "list")
            {
                var result = await _query(command, token);
                token.ThrowIfCancellationRequested();
                if (command.Action == "summon")
                    _requestedTeam = SummonedTeamId(command, result) ?? throw new InvalidOperationException("无法定位调集的团队，请刷新核对。");
            }
            token.ThrowIfCancellationRequested();
            success?.Invoke();
            var revision = _revision;
            var response = await _query(new("list"), token);
            token.ThrowIfCancellationRequested();
            // 请求在途时到达的推送比旧查询更可靠，尤其不能让已答复的问题在重连时复活。
            var teams = revision != _revision && _deferred is not null ? _deferred : response.Teams;
            _accept?.Invoke(teams);
            ApplySnapshot(teams);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!token.IsCancellationRequested) _status.Text = error.Message; }
        finally
        {
            // 过渡动画可能已开始下一次展示，旧页请求不能解锁或重绘新页。
            if (ReferenceEquals(lifetime, _visible)) { _busy = false; ApplyDeferred(); }
        }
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
        _bill.Text = $"运行槽 {team.ActiveSlots}   ·   耗时 {bill.WallSeconds:F1}s   ·   并行度 {bill.EffectiveParallelism:F2}   ·   {bill.Tokens:N0} tokens   ·   等待 {bill.WaitSeconds:F1}s   ·   消息 {bill.Messages}   ·   提问 {bill.Questions}   ·   失败 {bill.Failures}   ·   取消 {bill.Cancellations}"
            + $"\n关键路径 {bill.CriticalSeconds:F1}s   ·   损耗 {bill.LossSeconds:F1}s   ·   等人 {bill.HumanWaitSeconds:F1}s   ·   人工消息 {bill.HumanMessages}   ·   收件 {bill.InboxItems}   ·   发布 {bill.Publications}   ·   导出 {bill.Exports}   ·   发布失败 {bill.PublicationFailures}   ·   冲突 {bill.Conflicts}   ·   死锁 {bill.Deadlocks}";
        Select(team.Members.FirstOrDefault(m => m.Id == (_requestedMember ?? _member?.Id)) ?? team.Members.FirstOrDefault());
        Draw(team);
        if (team.Inbox.Length == 0) _inbox.Children.Add(Label("暂无消息"));
        foreach (var item in team.Inbox.OrderByDescending(m => m.Time))
        {
            var from = team.Members.FirstOrDefault(m => m.Id == item.From)?.Name ?? item.From;
            _inbox.Children.Add(Label($"{from}   ·   {item.Time.ToLocalTime():MM-dd HH:mm}   ·   {item.Delivery}"));
            _inbox.Children.Add(new SelectableTextBlock { Text = item.Body, TextWrapping = TextWrapping.Wrap });
            if (item.To != "human") continue;
            if (item.Delivery == "approval" && _approve is not null)
            {
                var decisions = new StackPanel { Orientation = Orientation.Horizontal };
                Task Decide(bool allow) => ExecuteAsync(new("list"), operation: ct => _approve(item, allow, ct));
                decisions.Children.Add(ButtonFor("允许一次", () => Decide(true)));
                decisions.Children.Add(ButtonFor("拒绝", () => Decide(false)));
                _inbox.Children.Add(decisions);
                continue;
            }
            if (item.Delivery != "ask") continue;
            var key = (team.Id, item.DeliveryId);
            if (!_replies.TryGetValue(key, out var reply)) _replies.Add(key, reply = new TextBox { PlaceholderText = "在此答复" });
            if (reply.Parent is Grid old) old.Children.Remove(reply);
            _inbox.Children.Add(Editor(reply, ButtonFor("回复", () => string.IsNullOrWhiteSpace(reply.Text) ? Task.CompletedTask :
                ExecuteAsync(new("reply", team.Id, InReplyTo: item.DeliveryId, Body: reply.Text), () => _replies.Remove(key)))));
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
