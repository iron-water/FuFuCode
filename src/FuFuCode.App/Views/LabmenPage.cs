using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

/// <summary>
/// Labmen 协作拓扑主视图：与 <see cref="Views.ChatPage"/> 共用同一工作区壳层（左右与底部停靠栏），
/// 内部仅保留统一功能区命令栏与全幅拓扑画布；收件箱归属侧栏，成员详情与操作由点击节点后的悬浮信息块承载。
/// </summary>
internal sealed partial class LabmenView : Grid
{
    private readonly Func<TeamCommand, CancellationToken, Task<TeamResult>> _query;
    private readonly Func<string?> _origin;
    private readonly Func<string?, Task> _open;
    private readonly Func<Task>? _openInbox;
    private readonly Action<TeamSnapshot[]>? _accept;
    private readonly LabmenCommandBarSettings _barSettings;
    private readonly LabmenToolbar _toolbar;
    private readonly ComboBox _teams = new() { MinWidth = 170, MaxWidth = 310, Height = 28, Padding = new(8, 2), PlaceholderText = "选择团队" };
    private readonly TextBox _goal = new() { PlaceholderText = "从当前对话调集成员，输入目标" };
    private readonly TextBlock _originLabel = Label("");
    private (string? Id, string? Team) _shownOrigin;
    private readonly TextBox _text = new() { PlaceholderText = "给选中的成员发消息" };
    private readonly TextBlock _status = Label("正在准备…");
    private TeamSnapshot[] _snapshots = [];
    private bool _hasSnapshot;
    private TeamSnapshot? _team;
    private TeamMember? _member;
    private CancellationTokenSource? _visible;
    private bool _refreshing;
    private bool _busy;
    private TeamSnapshot[]? _deferred;
    private string? _requestedTeam;
    private string? _requestedMember;
    private bool _requestedOpenInspector;
    private int _revision;

    internal LabmenToolbar ToolbarForTesting => _toolbar;
    internal LabmenCommandBarSettings CommandBarSettingsForTesting => _barSettings;
    internal bool IsInspectorOpenForTesting => _inspector.IsVisible;
    internal bool IsSummonOpenForTesting => _summonCard.IsVisible;
    internal bool IsStatsOpenForTesting => _statsCard.IsVisible;

    internal LabmenView(
        Func<TeamCommand, CancellationToken, Task<TeamResult>> query,
        Func<string?> origin,
        Func<string?, Task> open,
        Func<Task> back,
        Action<TeamSnapshot[]>? accept = null,
        Func<Task>? openInbox = null,
        LabmenCommandBarSettings? barSettings = null)
    {
        _accept = accept;
        _openInbox = openInbox;
        _query = query;
        _origin = origin;
        _open = open;
        _barSettings = barSettings ?? new LabmenCommandBarSettings();
        _transform = new LayoutTransformControl { LayoutTransform = _scaleTransform };
        _overview = new Overview(this);
        _publishButton = CompactActionButton("发布", () => ActAsync("publish"), "labmen-member-publish");
        _inspectorToggleSubteam = CompactActionButton("展开子团队", () => { ToggleSelectedSubteam(); return Task.CompletedTask; }, "labmen-inspector-toggle-subteam");
        _summonConfirm = CompactActionButton("确认调集", SummonAsync, "labmen-summon-confirm");
        _emptySummonButton = CompactActionButton("调集成员", () => { ToggleSummonPopover(true); return Task.CompletedTask; }, "labmen-empty-summon");
        _restoreRibbon = ButtonFor("显示工具栏", () => { _barSettings.IsHidden = false; return Task.CompletedTask; });

        AutomationProperties.SetAutomationId(this, "LabmenTopology");
        AutomationProperties.SetName(_teams, "选择协作团队");
        this.Bind(BackgroundProperty, new DynamicResourceExtension("AppMicaPageBackground"));
        RowDefinitions = new("Auto,*,Auto");

        _toolbar = new LabmenToolbar(
            teamPicker: _teams,
            statusLine: _status,
            settings: _barSettings,
            summon: new("LabmenSummon", "Add", "调集", () => ToggleSummonPopover(), CanSummon, "从当前对话调集新成员"),
            lifetime: new("LabmenLifetime", "History", "存活策略", () => RunSafe(PrepareLifetime), CanLifetime, "设置最后一个交互窗口关闭时的整队存活策略"),
            attach: new("LabmenAttach", "PlugConnected", "接入当前对话", () => RunSafe(PrepareAttach), CanAttach),
            delete: new("LabmenDelete", "DismissCircle", "删除整队", () => RunSafe(PrepareDelete), CanDelete),
            openInbox: new("LabmenOpenInbox", "Alert", "收件箱", () => RunSafe(OpenInboxAsync), Tooltip: "打开侧栏收件箱与通知"),
            backToChat: new("LabmenBackToChat", "Chat", "返回对话", () => RunSafe(back), Tooltip: "返回当前对话"),
            newChat: new("LabmenNewChat", "WindowNew", "新对话", () => RunSafe(() => open(null)), Tooltip: "开启新对话"),
            zoomOut: new("LabmenZoomOut", "ZoomOut", "缩小", () => ZoomBy(1 / 1.2)),
            zoomIn: new("LabmenZoomIn", "ZoomIn", "放大", () => ZoomBy(1.2)),
            fit: new("LabmenFit", "FullScreenMaximize", "适应", FitToView, Tooltip: "缩放以适应当前画布"),
            refresh: new("LabmenRefresh", "ArrowClockwise", "刷新", () => RunSafe(RefreshAsync), Tooltip: "刷新团队拓扑"),
            stats: new("LabmenStats", "Speedometer", "统计", () => ToggleStatsPopover(), () => _team is not null, Tooltip: "查看团队统计、账单与验收条件"),
            expandAll: new("LabmenExpandAll", "ChevronDown", "展开全部", ExpandAllSubteams, HasCollapsibleSubteams),
            collapseAll: new("LabmenCollapseAll", "ChevronUp", "收起全部", CollapseAllSubteams, HasCollapsibleSubteams));

        InitializeOverlays();
        AddAt(this, _toolbar, 0);
        AddAt(this, CreateGraph(), 1);
        ApplyCommandBarLayout();
        _barSettings.Changed += ApplyCommandBarLayout;

        _teams.SelectionChanged += (_, _) =>
        {
            var i = _teams.SelectedIndex;
            if (!_refreshing && i >= 0 && i < _snapshots.Length) Show(_snapshots[i]);
        };
        _teams.DropDownClosed += (_, _) => ApplyDeferred();
        _text.LostFocus += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyDeferred);
        _goal.LostFocus += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyDeferred);

        KeyDown += OnViewKeyDown;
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
            _summonCard.IsVisible = false;
            _statsCard.IsVisible = false;
            var previous = _visible;
            _visible = null;
            _busy = false;
            previous?.Cancel();
            previous?.Dispose();
        };
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1 && e.KeyModifiers == KeyModifiers.Control)
        {
            _barSettings.IsHidden = !_barSettings.IsHidden;
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (_confirmation.IsVisible) { CancelConfirmation(); e.Handled = true; }
        else if (_summonCard.IsVisible) { _summonCard.IsVisible = false; e.Handled = true; }
        else if (_statsCard.IsVisible) { _statsCard.IsVisible = false; e.Handled = true; }
        else if (_inspector.IsVisible) { CloseInspector(); e.Handled = true; }
    }

    internal void ApplyCommandBarLayout()
    {
        _toolbar.IsVisible = !_barSettings.IsHidden;
        _restoreRibbon.IsVisible = _barSettings.IsHidden;
        SetRow(_toolbar, _barSettings.Placement == LabmenCommandBarPlacement.Bottom ? 2 : 0);
    }

    private bool HasCollapsibleSubteams() =>
        _team is not null && _team.Members.Any(m => m.OperatorId is not null && _team.Members.Any(c => c.OperatorId == m.Id));

    private Task OpenInboxAsync() => _openInbox?.Invoke() ?? Task.CompletedTask;

    private void RunSafe(Func<Task> command) => _ = RunSafeCoreAsync(command);

    private async Task RunSafeCoreAsync(Func<Task> command)
    {
        try { await command(); }
        catch (Exception error) { _status.Text = error.Message; }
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
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var button in buttons) bar.Children.Add(button);
        AddAt(grid, bar, 0, 1);
        return grid;
    }

    private Button ButtonFor(string name, Func<Task> command)
    {
        var button = new Button { Content = name, Margin = new Thickness(3, 0), VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => RunSafe(command);
        return button;
    }

    // 推送只保留最新完整快照；编辑消息或选择团队时不拆控件、不抢焦点。
    internal void ReceiveSnapshot(TeamSnapshot[] teams)
    {
        _revision++;
        _deferred = teams;
        ApplyDeferred();
    }

    private void ApplyDeferred()
    {
        if (_visible is null || _busy || _teams.IsDropDownOpen || _text.IsKeyboardFocusWithin || _goal.IsKeyboardFocusWithin || _deferred is null) return;
        ApplySnapshot(_deferred);
    }

    internal void FocusTeam(string teamId, string memberId, TeamSnapshot[]? latest = null)
    {
        CancelConfirmation();
        _requestedTeam = teamId;
        _requestedMember = memberId;
        _requestedOpenInspector = true;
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
        _toolbar.SetInboxPendingCount(_snapshots.Sum(CountPendingForTeam));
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
            Show(index < 0 ? null : _snapshots[index], forceOpenInspector: _requestedOpenInspector);
            if (index < 0 && _requestedTeam is not null) _status.Text = "目标团队已不可用，请刷新侧栏收件箱。";
        }
        finally
        {
            _refreshing = false;
            _requestedTeam = _requestedMember = null;
            _requestedOpenInspector = false;
        }
    }

    internal static string? SummonedTeamId(TeamCommand command, TeamResult response)
    {
        // 命令的返回集不一定按创建顺序排列；只接受与调集发起者匹配的团队。
        if (response.Teams is [var only]) return only.Id;
        return response.Teams.Where(t => t.Members.Any(m => m.Id == command.MemberId))
            .OrderByDescending(t => t.Updated).Select(t => t.Id).FirstOrDefault();
    }

    internal Task RefreshAsync() => ExecuteAsync(new("list"));

    private async Task ExecuteAsync(TeamCommand command, Action? success = null)
    {
        if (_busy) { _status.Text = "正在同步，请稍后重试。"; return; }
        CancelConfirmation();
        _busy = true;
        var lifetime = _visible;
        var token = lifetime?.Token ?? CancellationToken.None;
        try
        {
            if (command.Action != "list")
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
            // 请求在途时到达的推送比旧查询更可靠，尤其不能让已处理项在重连时复活。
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
        return ExecuteAsync(new("summon", _shownOrigin.Team, MemberId: id, Goal: goal, Tasks: [new(goal)]), () =>
        {
            if (_goal.Text?.Trim() == goal) _goal.Text = "";
            _summonCard.IsVisible = false;
        });
    }

    private Task ActAsync(string action)
    {
        if (_member is null || _team is null) return Task.CompletedTask;
        var body = action is "stop" or "publish" ? null : _text.Text;
        if (action is not ("stop" or "publish") && string.IsNullOrWhiteSpace(body)) { _status.Text = "请先填写消息。"; return Task.CompletedTask; }
        return ExecuteAsync(new(action, _team.Id, _member.Id, Body: body), () => { if (_text.Text == body) _text.Text = ""; });
    }

    private static bool IsPendingNotice(TeamSnapshot team, TeamNotice notice) =>
        notice.To == "human" && (notice.Delivery is "ask" or "approval" || team.PublicationConfirmation(notice) is not null);

    private static int CountPendingForTeam(TeamSnapshot team) =>
        team.Inbox.Count(n => IsPendingNotice(team, n));

    private static int CountPendingForMember(TeamSnapshot team, string memberId) =>
        team.Inbox.Count(n => IsPendingNotice(team, n) &&
            (n.From == memberId || team.PublicationConfirmation(n)?.MemberId == memberId));

    // 同名、同分钟更新的团队也必须是不同的下拉项，不能按显示字符串相等性选错。
    private sealed record TeamOption(string Id, string Caption)
    {
        public override string ToString() => Caption;
    }

    private static TeamOption TeamCaption(TeamSnapshot team) => new(team.Id,
        $"{TeamPresentation.State(team)} · {team.Updated.ToLocalTime():MM-dd HH:mm}  {Short(team.Goal)}");

    private void Show(TeamSnapshot? team, bool forceOpenInspector = false)
    {
        var changed = _team?.Id != team?.Id;
        _team = team;
        if (changed) CancelConfirmation();
        ToolTip.SetTip(_teams, team is null ? null : $"{team.Id} · {team.Goal}\n{TeamPresentation.State(team)} · {LifetimeSummary(team)}\n运行 {team.ActiveSlots}/{team.Members.Length} · {team.Bill.TokenDisplay} tokens");
        if (team is null)
        {
            ToolTip.SetTip(_status, null);
            _status.Text = "暂无团队";
            _statsCard.IsVisible = false;
            _emptyState.IsVisible = true;
            ClearGraph();
            Select(null, openInspector: false);
            return;
        }
        _emptyState.IsVisible = false;
        bool? openInspector = forceOpenInspector ? true : null;
        ShowGraph(team, _requestedMember, changed || _requestedTeam is not null, openInspector: openInspector);
    }
}
