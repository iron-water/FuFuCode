using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private sealed record LabmenResponse(ITuiSession Owner, TeamCommand Command, TeamResult Result);
    private LabmenView? _labmen;
    private TeamCommand? _labmenEdit;
    private double _labmenRefreshAt;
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
        if (_active is not IFuiExtensionSession { HostClient: { } host })
        {
            Error("当前会话没有连接 FumoHost。");
            return;
        }
        var owner = _active;
        Begin("team", async ct =>
        {
            await using var client = await FumoHostClient.ConnectAsync(host.Options.Layout, host.Options.ClientName, ct);
            var result = await client.TeamAsync(command, ct);
            return new(Labmen: new(owner, command, result));
        }, cancellable: command.Action is "list" or "status" or "bill");
    }

    private void ApplyLabmen(LabmenResponse response)
    {
        if (response.Owner != _active) return;
        var old = _labmen;
        var result = response.Result;
        var teams = response.Command.Action == "list" || old is null ? result.Teams :
            result.Teams.Concat(old.Teams).DistinctBy(t => t.Id).ToArray();
        teams = teams.OrderByDescending(t => t.Updated).ToArray();
        var focus = response.Command.Action == "summon" ? result.Teams.FirstOrDefault()?.Id : old?.Team?.Id;
        var next = new LabmenView(teams, focus, old?.Member?.Id, old?.Notice?.Id, old?.Inbox ?? false,
            Message: result.Message, DetailOffset: old?.DetailOffset ?? 0);
        if (old != null)
        {
            var previous = old.Teams.SelectMany(t => t.Inbox).Select(n => n.Id).ToHashSet();
            if (result.Teams.SelectMany(t => t.Inbox).Any(n => !previous.Contains(n.Id)))
                NotifyEvent(FuiNotificationEventKind.Attention, "Labmen 收件箱有新消息");
        }
        if (response.Command.Action == "bill" && next.Team is { Bill: var b })
            next = next with { Message = $"活跃 {b.ActiveSeconds:F1}s · 消息 {b.Messages} · 取消 {b.Cancellations} · 失败 {b.Failures}" };
        _labmen = next;
        _labmenRefreshAt = NowSeconds() + 5;
        Dirty = true;
    }

    private void RefreshLabmen()
    {
        if (_job is null && VisibleLabmen is { ConfirmStop: false } && NowSeconds() >= _labmenRefreshAt)
            RequestLabmen(new("list"));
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
        else if (action.StartsWith("notice:", StringComparison.Ordinal) && view.Team?.Inbox.Any(n => n.Id == action[7..]) == true)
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
                if (v.Notice is { Delivery: "ask" } n && team != null)
                    EditLabmen(new("reply", team.Id, InReplyTo: n.Id), "回复 " + TerminalText.SingleLine(n.From));
                else if (v.Notice is { } other)
                    _status = $"该通知（{other.Delivery}）无需回复 · 按 Tab 返回拓扑图";
                break;
            case ConsoleKey.F2:
            case ConsoleKey.Enter when member != null:
                var id = key == ConsoleKey.F2 ? "" : member!.Id;
                if (FuiCommands.Get(key == ConsoleKey.F2 ? "new" : "resume") is { } cmd && CanRun(cmd, id))
                {
                    _labmen = null;
                    Run(cmd, id);
                }
                else
                {
                    Error("当前状态暂不可切换会话，请等待回合空闲后再试。");
                }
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
}
