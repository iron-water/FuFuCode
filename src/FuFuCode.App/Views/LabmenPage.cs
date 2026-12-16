using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

internal sealed partial class LabmenView : Grid
{
    private readonly Func<TeamCommand, CancellationToken, Task<TeamResult>> _query;
    private readonly Func<string?> _origin;
    private readonly Func<string?, Task> _open;
    private readonly ComboBox _teams = new() { MinWidth = 160, MaxWidth = 340, PlaceholderText = "最近的团队" };
    private readonly TextBox _goal = new() { PlaceholderText = "输入调集目标" };
    private readonly TextBlock _originLabel = Label("");
    private readonly Button _summonButton;
    private (string? Id, string? Team) _shownOrigin;
    private readonly TextBox _text = new() { PlaceholderText = "给选中的成员发消息" };
    private readonly TextBlock _condition = Label("");
    private readonly StackPanel _inbox = new() { Spacing = 10 };
    private readonly TextBlock _status = Label("");
    private readonly TextBlock _detail = Label("");
    private readonly TextBlock _bill = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Expander _billPane = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Grid _actions = new();
    private readonly Button _publishButton;
    private readonly Dictionary<(string Team, string Id), TextBox> _replies = [];
    private TeamSnapshot[] _snapshots = [];
    private bool _hasSnapshot;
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
        _attachButton = ButtonFor("接入当前对话", PrepareAttach);
        _lifetimeButton = ButtonFor("存活策略", PrepareLifetime);
        _deleteButton = ButtonFor("删除整队", PrepareDelete);
        _attachButton.Margin = new(14, 0, 3, 0);
        _attachButton.IsEnabled = _lifetimeButton.IsEnabled = _deleteButton.IsEnabled = false;
        header.Children.Add(_attachButton);
        header.Children.Add(_lifetimeButton);
        header.Children.Add(_deleteButton);
        AddAt(this, header, 0);
        _summonButton = ButtonFor("调集", SummonAsync);
        _summonButton.IsEnabled = false;
        AddAt(this, new StackPanel { Spacing = 4, Children = { _originLabel, Editor(_goal, _summonButton) } }, 1);
        _condition.MaxLines = 2;
        _condition.IsVisible = false;
        AddAt(this, new StackPanel { Spacing = 4, Children = { _status, _condition, _confirmation } }, 2);
        var body = new Grid { ColumnDefinitions = new("3*,2*"), ColumnSpacing = 16 };
        body.ColumnDefinitions[1].MaxWidth = 340;
        _overview = new Overview(this);
        AddAt(body, CreateGraph(), 0);
        AddAt(body, new ScrollViewer { Content = _inbox }, 0, 1);
        AddAt(this, body, 3);
        _actions.RowDefinitions = new("Auto,Auto,Auto");
        _actions.RowSpacing = 6;
        AddAt(_actions, _detail, 0);
        _publishButton = ButtonFor("发布", () => ActAsync("publish"));
        var follow = ButtonFor("跟随", () =>
        {
            CancelConfirmation();
            return _member is null ? Task.CompletedTask : _open(_member.Id);
        });
        ToolTip.SetTip(follow, "只打开所选成员的对话，不改变团队成员关系。");
        AddAt(_actions, Editor(_text, ButtonFor("发送", () => ActAsync("send")), ButtonFor("插话", () => ActAsync("steer")),
            _publishButton, follow, ButtonFor("停止", () => ActAsync("stop"))), 1);
        _billPane.Content = new ScrollViewer { MaxHeight = 150, Content = _bill };
        AddAt(_actions, _billPane, 2);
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
            RefreshTeamActions();
            if (_deferred is not null) ApplyDeferred();
            else await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            CancelConfirmation();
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
        CancelConfirmation();
        _requestedTeam = teamId;
        _requestedMember = memberId;
        if (latest is not null) _deferred = latest;
        // 从系统通知首次打开时，页面和窗口级订阅都可能尚未收到首包。不得丢掉待定位的团队。
        if (!_busy && (_deferred is not null || _snapshots.Length > 0)) ApplySnapshot(_deferred ?? _snapshots);
    }

    private void ApplySnapshot(TeamSnapshot[] teams)
    {
        _deferred = null;
        _hasSnapshot = true;
        var id = _requestedTeam ?? _team?.Id;
        _snapshots = teams.OrderByDescending(t => t.Updated).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
        var teamIds = _snapshots.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _branches.Keys.Where(k => !teamIds.Contains(k)).ToArray()) _branches.Remove(key);
        var questions = _snapshots.SelectMany(t => t.Inbox.Where(n => n.Delivery == "ask" && TeamPresentation.NeedsAction(n))
            .Select(n => (t.Id, n.DeliveryId))).ToHashSet();
        foreach (var key in _replies.Keys.Where(k => !questions.Contains(k)).ToArray()) _replies.Remove(key);
        _refreshing = true;
        try
        {
            _teams.ItemsSource = _snapshots.Select(TeamCaption).ToArray();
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
        CancelConfirmation();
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
        var id = _origin();
        if (!_hasSnapshot || string.IsNullOrWhiteSpace(id) || _shownOrigin != (id, OriginTeam(_deferred ?? _snapshots, id)?.Id))
        {
            _status.Text = "调集起源不可用或已变化，请先打开对话并核对起源。";
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(_goal.Text)) { _status.Text = "请填写调集目标。"; return Task.CompletedTask; }
        var goal = _goal.Text.Trim();
        return ExecuteAsync(new("summon", _shownOrigin.Team, MemberId: id, Goal: goal, Tasks: [new(goal)]), () => { if (_goal.Text?.Trim() == goal) _goal.Text = ""; });
    }
    private Task ActAsync(string action)
    {
        if (_member is null || _team is null) return Task.CompletedTask;
        var body = action is "stop" or "publish" ? null : _text.Text;
        if (action is not ("stop" or "publish") && string.IsNullOrWhiteSpace(body)) { _status.Text = "请先填写消息。"; return Task.CompletedTask; }
        return ExecuteAsync(new(action, _team.Id, _member.Id, Body: body), () => { if (_text.Text == body) _text.Text = ""; });
    }

    // 同名、同分钟更新的团队也必须是不同的下拉项，不能按显示字符串相等性选错。
    private sealed record TeamOption(string Id, string Caption)
    {
        public override string ToString() => Caption;
    }

    private static TeamOption TeamCaption(TeamSnapshot team) => new(team.Id,
        $"{TeamPresentation.State(team)}  ·  {team.Updated.ToLocalTime():MM-dd HH:mm}  {Short(team.Goal)}  ·  运行 {team.ActiveSlots}/{team.Members.Length}  ·  {team.Bill.TokenDisplay} tokens");

    private static string BillText(TeamSnapshot team)
    {
        var bill = team.Bill;
        return $"结果  ·  发布 {bill.Publications}  ·  导出 {bill.Exports}  ·  发布失败 {bill.PublicationFailures}  ·  发布核验 {bill.PublishChecks}  ·  已核验发布 {bill.VerifiedPublications}"
            + $"\n速度  ·  墙钟 {bill.WallSeconds:F1}s  ·  活跃 {bill.ActiveSeconds:F1}s  ·  有效并行 {bill.EffectiveParallelism:F2}×  ·  关键路径 {bill.CriticalSeconds:F1}s  ·  墙钟差 {bill.LossSeconds:F1}s  ·  等待 {bill.WaitSeconds:F1}s"
            + $"\n成本  ·  {bill.TokenDisplay} tokens  ·  未报告 {bill.UnknownTokenMessages} 条  ·  消息 {bill.Messages}"
            + (bill.TokensPerPublication is { } cost ? $"  ·  每次发布 {cost:N0} tokens" : "")
            + $"\n摩擦  ·  失败 {bill.Failures}  ·  取消 {bill.Cancellations}  ·  冲突 {bill.Conflicts}  ·  死锁 {bill.Deadlocks}"
            + $"\n人工  ·  等人 {bill.HumanWaitSeconds:F1}s  ·  提问 {bill.Questions}  ·  人工消息 {bill.HumanMessages}  ·  收件 {bill.InboxItems}";
    }

    private void Show(TeamSnapshot? team)
    {
        var changed = _team?.Id != team?.Id;
        _team = team;
        ToolTip.SetTip(_teams, team is null ? null : $"{team.Id} · {team.Goal}\n{TeamPresentation.State(team)} · {LifetimeSummary(team)}\n运行槽 {team.ActiveSlots}/{team.Members.Length} · {team.Bill.TokenDisplay} tokens");
        _actions.IsVisible = team?.Members.Length > 0;
        _condition.IsVisible = !string.IsNullOrWhiteSpace(team?.DoneWhen);
        var assessment = team?.Bill.CompletionMet switch { true => " · 评估参考：满足", false => " · 评估参考：未满足", _ => "" };
        _condition.IsVisible |= assessment.Length > 0;
        _condition.Text = _condition.IsVisible ? $"验收条件：{team?.DoneWhen ?? "未指定"}{assessment}" : null;
        ToolTip.SetTip(_condition, _condition.Text);
        _inbox.Children.Clear();
        _inbox.Children.Add(new TextBlock { Text = "收件箱", FontSize = 16 });
        if (team is null)
        {
            ToolTip.SetTip(_status, null);
            _status.Text = "暂无团队。";
            ClearGraph();
            Select(null);
            return;
        }
        _bill.Text = BillText(team);
        _billPane.Header = $"团队账单  ·  {TeamPresentation.State(team)}  ·  运行槽 {team.ActiveSlots}  ·  {team.Bill.TokenDisplay} tokens";
        ShowGraph(team, _requestedMember, changed || _requestedTeam is not null);
        var notices = team.Inbox.Where(TeamPresentation.InInbox).OrderByDescending(m => m.Time).ToArray();
        if (notices.Length == 0) _inbox.Children.Add(Label("暂无消息"));
        foreach (var item in notices)
        {
            var from = team.Members.FirstOrDefault(m => m.Id == item.From)?.Name ?? item.From;
            _inbox.Children.Add(Label($"{from}   ·   {item.Time.ToLocalTime():MM-dd HH:mm}   ·   {item.Delivery}"));
            _inbox.Children.Add(new SelectableTextBlock { Text = item.Body, TextWrapping = TextWrapping.Wrap });
            // 冲突是可解除的宿主事实，不是要求人回答的请求。
            if (team.ConflictResolution(item) is { } resolution)
            {
                var resolve = ButtonFor("解除冲突提示", () => ExecuteAsync(resolution));
                ToolTip.SetTip(resolve, "仅确认解除这条提示，不会合并文件或更改工作区。");
                _inbox.Children.Add(resolve);
                continue;
            }
            if (!TeamPresentation.NeedsAction(item)) continue;
            if (team.PublicationConfirmation(item) is { } publish)
            {
                _inbox.Children.Add(ButtonFor("核对封存版本", () => Review(new(publish, team, _member?.Id, _origin()),
                    "确认核验并发布", $"{item.Body}\n仅授权此版本发布到团队分支，不会导出或推送。")));
                continue;
            }
            if (item.From == "host") continue;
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
                ExecuteAsync(new("reply", team.Id, item.From, InReplyTo: item.DeliveryId, Body: reply.Text), () => _replies.Remove(key)))));
        }
    }
}
