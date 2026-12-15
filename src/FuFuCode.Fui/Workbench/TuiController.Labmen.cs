using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private sealed record LabmenResponse(ITuiSession Owner, TeamCommand Command, TeamResult Result);
    private LabmenView? _labmen;
    private TeamCommand? _labmenEdit;
    private FuiLabmenFeed? _labmenFeed;
    private HashSet<(string Team, string Id)> _labmenNotices = [];
    private TeamSnapshot[] _labmenTeams = [];
    private LabmenView? VisibleLabmen => _approvals.Count == 0 && _dialog is null && _inlineEdit is null ? _labmen : null;

    private void OpenLabmen(string argument)
    {
        if (argument.Length == 0) RequestLabmen(new("list"));
        else if (argument.StartsWith("summon ", StringComparison.OrdinalIgnoreCase) && argument[7..].Trim().Length > 0)
            RequestLabmen(new("summon", MemberId: _active.Id, Goal: argument[7..].Trim()));
        else Error("用法 /team 或 /team summon 目标");
    }

    private void RequestLabmen(TeamCommand command)
    {
        if (_job != null) return;
        if (_active is not IFuiExtensionSession { TeamClient: { } client })
        {
            Error("当前会话没有连接 FumoHost。");
            return;
        }
        var owner = _active;
        Begin("team", async ct => new(Labmen: new(owner, command, await client.TeamAsync(command, ct))),
            cancellable: command.Action is "list" or "status" or "bill");
    }

    private void ApplyLabmen(LabmenResponse response)
    {
        if (response.Owner != _active) return;
        var result = response.Result;
        var action = response.Command.Action;
        // list/推送是全量；summon 等动作只返回目标团队，即使此前未打开拓扑也不能丢失其余团队。
        _labmenTeams = action == "list" ? result.Teams : LabmenView.MergeTeams(_labmenTeams, result.Teams);
        var focus = action == "summon" ? result.Teams.SingleOrDefault()?.Id : _labmen?.Team?.Id;
        _labmen = (_labmen ?? new LabmenView([])).Refresh(_labmenTeams, focus) with
        {
            Message = result.Message, ConfirmStop = false
        };
        if (action == "bill" && _labmen.Team is { Bill: var b })
            _labmen = _labmen with { Message = $"关键路径 {b.CriticalSeconds:F1}s · 损耗 {b.LossSeconds:F1}s · 等人 {b.HumanWaitSeconds:F1}s · 发布 {b.Publications} · 冲突 {b.Conflicts} · 死锁 {b.Deadlocks} · 收件 {b.InboxItems} · 活跃 {b.ActiveSeconds:F1}s · 消息 {b.Messages} · 取消 {b.Cancellations} · 失败 {b.Failures}" };
        Dirty = true;
    }

    // 只在前台标签恢复后执行，后台标签排空事件的临时切换不改变窗口挂钩。
    private void ObserveLabmen()
    {
        var client = (_active as IFuiExtensionSession)?.TeamClient;
        if (_labmenFeed?.Client != client)
        {
            if (_labmenFeed is { } old) _closingTabs.Add(old.DisposeAsync().AsTask());
            _labmenNotices.Clear();
            _labmenTeams = [];
            _labmen = null;
            _labmenFeed = client is null ? null : new(client, _wake, token);
        }
        if (_labmenFeed is not { } feed) return;
        feed.SetConversation(_labmen is null ? _active.Id : null);
        if (feed.TakeError() is { } error)
        {
            _status = "Labmen · " + TerminalText.SingleLine(error);
            Dirty = true;
        }
        if (feed.TakeSnapshot() is not { } snapshot) return;
        var notices = LabmenView.NoticeKeys(snapshot.Teams);
        if (notices.Any(key => !_labmenNotices.Contains(key)))
            NotifyEvent(FuiNotificationEventKind.Attention, "Labmen 收件箱有新消息 · /team");
        _labmenNotices = notices;
        _labmenTeams = snapshot.Teams;
        if (_labmen is null) return; // 后台推送绝不自行弹出拓扑或打断编辑。
        _labmen = _labmen.Refresh(snapshot.Teams, _labmen.Team?.Id);
        Dirty = true;
    }

    private async Task StopLabmenFeedAsync()
    {
        if (_labmenFeed is { } feed) await feed.DisposeAsync();
        _labmenFeed = null;
    }

    private void EditLabmen(TeamCommand command, string hint)
    {
        _labmenEdit = command;
        _inlineEdit = new("labmen", hint, hint + " · Enter 发送 · Esc 取消", null, null, _composer.ExportDraft());
        _composer.Clear();
        _status = hint;
    }

    private void LabmenClick(string action)
    {
        if (_labmen is not { } view) return;
        if (action.StartsWith("member:", StringComparison.Ordinal) && view.Team?.Members.Any(m => m.Id == action[7..]) == true)
            _labmen = view with { MemberId = action[7..], Inbox = false, ConfirmStop = false };
        else if (action.StartsWith("notice:", StringComparison.Ordinal) && view.Team?.Inbox.Any(n => n.DeliveryId == action[7..]) == true)
            _labmen = view with { NoticeId = action[7..], Inbox = true, ConfirmStop = false, DetailOffset = 0 };
        else if (action is "inbox" or "graph") _labmen = view with { Inbox = action == "inbox", ConfirmStop = false };
        else if (Enum.TryParse<ConsoleKey>(action, out var key)) LabmenKey(key);
    }

    private void LabmenKey(ConsoleKey key)
    {
        if (_labmen is not { } v) return;
        if (key == ConsoleKey.Escape)
        {
            if (_job is { Id: "team", Cancellable: true } pending) pending.Lifetime.Cancel();
            if (_job is not { Id: "team", Cancellable: false }) _labmen = null;
            return;
        }
        var team = v.Team;
        var member = v.Member;
        _labmen = v with { ConfirmStop = false };
        switch (key)
        {
            case ConsoleKey.UpArrow: _labmen = v.Move(-1); return;
            case ConsoleKey.DownArrow: _labmen = v.Move(1); return;
            case ConsoleKey.LeftArrow: _labmen = v.Move(-1, true); return;
            case ConsoleKey.RightArrow: _labmen = v.Move(1, true); return;
            case ConsoleKey.PageUp when v.Inbox:
                _labmen = v with { DetailOffset = Math.Max(0, v.DetailOffset - 1) }; return;
            case ConsoleKey.PageDown when v.Inbox && v.Notice is { } notice:
                var lines = new List<TerminalText.Slice>();
                TerminalText.Wrap(TerminalText.Clean(notice.Body), Math.Max(1, (_lastFrame?.Width ?? 80) - 1), 0, lines);
                _labmen = v with { DetailOffset = Math.Min(lines.Count - 1, v.DetailOffset + 1) }; return;
            case ConsoleKey.Tab: _labmen = v with { Inbox = !v.Inbox, ConfirmStop = false }; return;
        }
        if (_job != null) return;
        switch (key)
        {
            case ConsoleKey.R: RequestLabmen(new("list")); break;
            case ConsoleKey.B when team != null: RequestLabmen(new("bill", team.Id)); break;
            case ConsoleKey.N: EditLabmen(new("summon", MemberId: _active.Id), "调集目标"); break;
            case ConsoleKey.Enter when v.Inbox:
                if (v.ReplyCommand is { } reply)
                    EditLabmen(reply, "回复 " + TerminalText.SingleLine(reply.MemberId!));
                else if (v.Notice is { Delivery: "approval", To: "human" } pendingApproval)
                    FollowLabmen(pendingApproval.From); // 必须在原会话的审批界面查看详情和决策。
                else if (v.Notice is { } other)
                    _status = $"该通知（{other.Delivery}）无需回复 · 按 Tab 返回拓扑图";
                break;
            case ConsoleKey.F2:
            case ConsoleKey.Enter when member != null:
                FollowLabmen(key == ConsoleKey.F2 ? "" : member!.Id);
                break;
            case ConsoleKey.S or ConsoleKey.I when !v.Inbox && team != null && member != null:
                EditLabmen(new(key == ConsoleKey.S ? "send" : "steer", team.Id, member.Id),
                    (key == ConsoleKey.S ? "发送给 " : "插话给 ") + TerminalText.SingleLine(member.Name));
                break;
            case ConsoleKey.P when !v.Inbox && team != null && member is { Workspace: "fork" }:
                RequestLabmen(new("publish", team.Id, member.Id));
                break;
            case ConsoleKey.X when !v.Inbox && team != null && member != null:
                if (v.ConfirmStop) RequestLabmen(new("stop", team.Id, member.Id));
                else _labmen = v with { ConfirmStop = true };
                break;
        }
    }

    private void FollowLabmen(string id)
    {
        if (id.Length != 0)
        {
            var index = _tabs.FindIndex(tab => tab.Session.Id == id);
            if (index >= 0)
            {
                _labmen = null;
                SwitchToTab(index);
                return;
            }
            // 操作者可能仍在等成员完成。另开标签跟随，不能要求它先空闲才能处理成员的审批。
            if (_active is IFuiTabSession)
            {
                _labmen = null;
                StartOpenTab(id);
                return;
            }
        }
        if (FuiCommands.Get(id.Length == 0 ? "new" : "resume") is not { } cmd || !CanRun(cmd, id)) return;
        _labmen = null;
        Run(cmd, id);
    }
}
