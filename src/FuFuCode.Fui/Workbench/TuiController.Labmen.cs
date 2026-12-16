using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal sealed record LabmenResponse(ITuiSession Owner, TeamCommand Command, TeamResult Result);
    private LabmenView? _labmen;
    private TeamCommand? _labmenEdit;
    private FuiLabmenFeed? _labmenFeed;
    private HashSet<(string Team, string Id)>? _labmenNotices;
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

    internal void ApplyLabmen(LabmenResponse response)
    {
        if (response.Owner != _active) return;
        var command = response.Command;
        var result = response.Result;
        _labmenTeams = LabmenView.AfterCommand(_labmenTeams, command, result);
        var focus = command.Action == "summon" ? result.Teams.SingleOrDefault()?.Id : _labmen?.Team?.Id;
        _labmen = (_labmen ?? new LabmenView([])).Refresh(_labmenTeams, focus).ClearConfirmation() with
        {
            Message = result.Message ?? (command.Action == "attach" ? "当前会话已接入团队。" : null)
        };
        Dirty = true;
    }

    // The live tab owns the only hook. A topology, inbox, bill or modal has neither an ID nor a lifetime of its own.
    internal string? LabmenConversationId => string.IsNullOrWhiteSpace(_active.Id) ? null : _active.Id;

    // 只在前台标签恢复后执行，后台标签排空事件的临时切换不改变窗口挂钩。
    private void ObserveLabmen()
    {
        var client = (_active as IFuiExtensionSession)?.TeamClient;
        if (_labmenFeed?.Client != client)
        {
            if (_labmenFeed is { } old) _closingTabs.Add(old.DisposeAsync().AsTask());
            _labmenNotices = null;
            _labmenTeams = [];
            _labmen = null;
            _labmenFeed = client is null ? null : new(client, _wake, token);
        }
        if (_labmenFeed is not { } feed) return;
        feed.SetConversation(LabmenConversationId);
        if (feed.TakeError() is { } error)
        {
            _status = "Labmen · " + TerminalText.SingleLine(error);
            Dirty = true;
        }
        if (feed.TakeSnapshot() is not { } snapshot) return;
        if (LabmenView.UpdateNotices(snapshot.Teams, ref _labmenNotices))
            NotifyEvent(FuiNotificationEventKind.Attention, "Labmen 收件箱有新消息 · /team");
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

    private void LabmenMouse(MouseEvent mouse, MouseHit hit)
    {
        if (_labmen is not { } view) return;
        if (mouse.Wheel != MouseWheel.None)
        {
            LabmenKey(mouse.Wheel == MouseWheel.Up ? ConsoleKey.UpArrow : ConsoleKey.DownArrow);
            return;
        }
        if (mouse.LeftClick && !mouse.Release && !mouse.Motion && hit.Action is { } action)
        {
            if (Enum.TryParse<ConsoleKey>(action, out var key)) LabmenKey(key);
            else _labmen = view.Click(action);
            return;
        }
        // DEC 1002 reports motion while dragging. A preview never changes the target of an action or the hook.
        if (view.Inbox || view.Pending != null || view.LifetimeIndex != null || view.BillOpen) return;
        if (mouse.IsLeftRelease) _labmen = view with { PreviewId = null };
        else if (mouse.Motion || mouse.IsRightClick)
        {
            var over = _lastFrame?.Mouse?.LabmenHits?.FirstOrDefault(h => h.Row == mouse.Row &&
                mouse.Column >= h.Start && mouse.Column < h.End).Action;
            var id = over != null && (over.StartsWith("member:", StringComparison.Ordinal) ||
                over.StartsWith("map:", StringComparison.Ordinal)) ? over[(over.IndexOf(':') + 1)..] : null;
            _labmen = view with { PreviewId = id };
        }
    }

    private void LabmenKey(ConsoleKey key)
    {
        if (_labmen is not { } v) return;
        var width = _lastFrame?.Width ?? 80;
        var height = _lastFrame?.Rows.Length ?? 24;
        var team = v.Team;
        var member = v.Member;
        var clear = v.ClearConfirmation();
        // A deliberate refresh or team switch cancels the policy review before handling the key.
        if (v.EditingLifetime && key is ConsoleKey.R or ConsoleKey.LeftArrow or ConsoleKey.RightArrow) v = clear;
        if (v.LifetimeIndex != null)
        {
            _labmen = v.PickLifetime(key);
            return;
        }
        if (v.Pending != null)
        {
            if (key == ConsoleKey.Escape) _labmen = clear;
            // Reject queued keystrokes, clipped confirmations and clicks left over from another target.
            if (key == ConsoleKey.Y && _job == null && _lastFrame?.Mouse?.LabmenHits?.Any(h =>
                    ReferenceEquals(h.Confirmation, v.Pending)) == true)
            {
                _labmen = clear;
                if (v.ConfirmedAction(LabmenConversationId) is not { } command)
                    _labmen = clear with { Message = "确认目标已变更，未执行。" };
                else if (command.Action == "attach" && (_busy || _send != null))
                    _labmen = clear with { Message = "请等待当前会话空闲后再接入。" };
                else RequestLabmen(command);
            }
            return;
        }
        if (v.BillOpen)
        {
            var page = Math.Max(1, height - 2);
            _labmen = key switch
            {
                ConsoleKey.B or ConsoleKey.Escape => clear with { BillOpen = false, BillOffset = 0 },
                ConsoleKey.UpArrow => clear.Scroll(-1, width, height),
                ConsoleKey.DownArrow => clear.Scroll(1, width, height),
                ConsoleKey.PageUp => clear.Scroll(-page, width, height),
                ConsoleKey.PageDown => clear.Scroll(page, width, height),
                ConsoleKey.Home => clear with { BillOffset = 0 },
                _ => clear
            };
            if (key == ConsoleKey.R && team != null) RequestLabmen(new("bill", team.Id));
            return;
        }
        if (key == ConsoleKey.Escape)
        {
            if (_job is { Id: "team", Cancellable: true } pending) pending.Lifetime.Cancel();
            if (_job is not { Id: "team", Cancellable: false }) _labmen = null;
            return;
        }
        _labmen = clear;
        switch (key)
        {
            case ConsoleKey.UpArrow: _labmen = clear.Move(-1); return;
            case ConsoleKey.DownArrow: _labmen = clear.Move(1); return;
            case ConsoleKey.LeftArrow: _labmen = clear.Move(-1, true); return;
            case ConsoleKey.RightArrow: _labmen = clear.Move(1, true); return;
            case ConsoleKey.PageUp: _labmen = clear.Scroll(-1, width, height); return;
            case ConsoleKey.PageDown: _labmen = clear.Scroll(1, width, height); return;
            case ConsoleKey.Tab: _labmen = clear.Click(v.Inbox ? "graph" : "inbox"); return;
            case ConsoleKey.Spacebar when !v.Inbox && member != null:
                _labmen = clear.Click("fold:" + member.Id); return;
            case ConsoleKey.B when team != null:
                _labmen = clear with { BillOpen = true, BillOffset = 0 };
                if (_active is IFuiExtensionSession { TeamClient: not null }) RequestLabmen(new("bill", team.Id));
                return;
        }
        if (_job != null) return;
        switch (key)
        {
            case ConsoleKey.R: RequestLabmen(new("list")); break;
            case ConsoleKey.L when team != null:
            case ConsoleKey.A or ConsoleKey.D when !v.Inbox && team != null:
                _labmen = key == ConsoleKey.A && (_busy || _send != null)
                    ? clear with { Message = "请等待当前会话空闲后再接入。" }
                    : clear.PrepareAction(key, LabmenConversationId);
                break;
            case ConsoleKey.N: EditLabmen(new("summon", MemberId: _active.Id), "调集目标"); break;
            case ConsoleKey.Enter when v.Inbox:
                if (v.ReplyCommand is { } reply)
                    EditLabmen(reply, "回复 " + TerminalText.SingleLine(reply.MemberId!));
                else if (v.Notice is { Delivery: "approval", To: "human" } pendingApproval)
                    FollowLabmen(pendingApproval.From); // 必须在原会话的审批界面查看详情和决策。
                else if (v.InboxAction != null)
                    _labmen = clear.PrepareAction(key, LabmenConversationId);
                else if (v.Notice is { } other)
                    _labmen = clear with { Message = $"该通知（{other.Delivery}）无需回复 · 按 Tab 返回拓扑图" };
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
                else _labmen = clear with { ConfirmStop = true };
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
