using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal sealed record LabmenResponse(ITuiSession Owner, TeamCommand Command, TeamResult Result, bool OpenView = true);

    private LabmenView? _labmen;
    private TeamCommand? _labmenEdit;
    private bool _labmenEditFromInbox;
    private bool _draggingLabmenCanvas;
    private bool _labmenCanvasDragged;
    private int _labmenDragLastCol;
    private int _labmenDragLastRow;
    private FuiLabmenFeed? _labmenFeed;
    private HashSet<(string Team, string Id)>? _labmenNotices;
    private TeamSnapshot[] _labmenTeams = [];

    private LabmenView? VisibleLabmen =>
        _approvals.Count == 0 && _dialog is null && (_inlineEdit is null || _inlineEdit.Kind == "labmen")
            ? _labmen
            : null;

    private LabmenView CreateLabmenView(TeamSnapshot[] teams, string? focus = null)
    {
        var bar = LabmenCommandBarSettings.Parse(_settings.LabmenCommandBar);
        return new LabmenView([]).WithCommandBar(bar).Refresh(teams, focus);
    }

    private void ToggleLabmen()
    {
        if (_labmen is not null)
        {
            CloseLabmen();
            return;
        }
        OpenLabmen("");
    }

    private void CloseLabmen()
    {
        if (_job is { Id: "team", Cancellable: true } pending) pending.Lifetime.Cancel();
        if (_job is { Id: "team", Cancellable: false }) return;
        _labmen = null;
        _status = "已返回对话";
        Dirty = true;
    }

    private void OpenLabmen(string argument)
    {
        if (argument.Length == 0) RequestLabmen(new("list"), openView: true);
        else if (argument.StartsWith("summon ", StringComparison.OrdinalIgnoreCase) && argument[7..].Trim().Length > 0)
            RequestLabmen(new("summon", MemberId: _active.Id, Goal: argument[7..].Trim()), openView: true);
        else Error("用法 /team 或 /team summon 目标");
    }

    private void RequestLabmen(TeamCommand command, bool openView = true)
    {
        if (_job != null) return;
        if (_active is not IFuiExtensionSession { TeamClient: { } client })
        {
            Error("当前会话没有连接 FumoHost。");
            return;
        }
        var owner = _active;
        Begin(openView ? "team" : "team-bg",
            async ct => new(Labmen: new(owner, command, await client.TeamAsync(command, ct), openView)),
            cancellable: command.Action is "list" or "status" or "bill");
    }

    internal void ApplyLabmen(LabmenResponse response)
    {
        if (response.Owner != _active) return;
        var command = response.Command;
        var result = response.Result;
        _labmenTeams = LabmenView.AfterCommand(_labmenTeams, command, result);
        var message = result.Message ?? (command.Action == "attach" ? "当前会话已接入团队。" : null);
        if (!response.OpenView && _labmen is null)
        {
            if (!string.IsNullOrWhiteSpace(message)) _status = TerminalText.SingleLine(message);
            Dirty = true;
            return;
        }
        var focus = command.Action == "summon" ? result.Teams.SingleOrDefault()?.Id : _labmen?.Team?.Id;
        var baseView = _labmen ?? CreateLabmenView([]);
        _labmen = baseView.Refresh(_labmenTeams, focus).ClearConfirmation() with { Message = message };
        if (!string.IsNullOrWhiteSpace(message)) _status = TerminalText.SingleLine(message);
        Dirty = true;
    }

    // The live tab owns the only hook. A topology, inbox, bill or modal has neither an ID nor a lifetime of its own.
    internal string? LabmenConversationId => string.IsNullOrWhiteSpace(_active.Id) ? null : _active.Id;

    // 只在前台标签恢复后执行，后台标签排空事件的临时切换不改变窗口挂钩。
    private void ObserveLabmen()
    {
        ObserveInboxApproval();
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
            NotifyEvent(FuiNotificationEventKind.Attention, "Labmen 收件箱有新消息 · /panel r inbox");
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

    private void EditLabmen(TeamCommand command, string hint, bool isInboxReply = false)
    {
        _labmenEdit = command;
        _labmenEditFromInbox = isInboxReply;
        _inlineEdit = new("labmen", hint, hint + " · Enter 发送 · Esc 取消", null, null, _composer.ExportDraft());
        _composer.Clear();
        _status = hint;
        Dirty = true;
    }

    private void SubmitLabmenInlineEdit(InlineEditSession edit, string raw, TeamCommand command)
    {
        if (_job is not null) return;
        var fromInbox = _labmenEditFromInbox;
        _inlineEdit = null;
        _labmenEdit = null;
        _labmenEditFromInbox = false;
        _composer.ImportDraft(edit.SavedDraft);
        if (raw.Length == 0)
        {
            _status = "已取消输入";
            Dirty = true;
            return;
        }
        if (command.Action == "reply" && !IsInboxReplyValid(command))
        {
            _inboxStatusError = "该提问已失效或已被回复，未发送。";
            _status = _inboxStatusError;
            if (_labmen is not null) _labmen = _labmen with { Message = _inboxStatusError };
            Dirty = true;
            return;
        }
        var payload = command.Action == "summon"
            ? command with { Goal = raw }
            : command with { Body = raw };
        RequestLabmen(payload, openView: !fromInbox || _labmen is not null);
    }

    private void PersistLabmenCommandBar(LabmenView view)
    {
        var serialized = view.CommandBarSettings.Serialize();
        _settings = _settings with { LabmenCommandBar = serialized };
        _ = _settingsStore.Update(s => s with { LabmenCommandBar = serialized });
    }

    private (int Cols, int Rows, int TopRow, int OffsetX) CurrentLabmenViewport()
    {
        var mouse = _lastFrame?.Mouse;
        var cols = mouse?.ChatWidth > 0 ? mouse.ChatWidth : Math.Max(1, (_lastFrame?.Width ?? 80) - 1);
        var topRow = mouse?.TranscriptTopRow >= 0 ? mouse.TranscriptTopRow : 0;
        var rows = mouse is { TranscriptTopRow: >= 0, TranscriptBottomRow: >= 0 } && mouse.TranscriptBottomRow >= mouse.TranscriptTopRow
            ? mouse.TranscriptBottomRow - mouse.TranscriptTopRow + 1
            : Math.Max(1, _lastFrame?.Rows.Length ?? 24);
        var offsetX = mouse?.ChatOffsetX ?? 0;
        return (cols, rows, topRow, offsetX);
    }

    private (int GraphCols, int GraphRows) CurrentLabmenGraphSize(LabmenView view, int cols, int rows)
    {
        var (_, _, canvasTop, canvasRows, _) = view.ComputeBands(rows);
        var insp = view.ComputeInspectorRect(cols, rows);
        var wideInspector = insp.Width > 0 && insp.Left > cols / 3;
        var graphCols = wideInspector ? Math.Clamp(insp.Left - 1, 0, cols) : cols;
        var graphRows = !wideInspector && insp.Height > 0
            ? Math.Clamp(insp.Top - canvasTop, 0, canvasRows)
            : canvasRows;
        return (Math.Max(1, graphCols), Math.Max(1, graphRows));
    }

    private void LabmenMouse(MouseEvent mouse, MouseHit hit)
    {
        if (_labmen is not { } view) return;
        var (cols, rows, topRow, offsetX) = CurrentLabmenViewport();
        var (graphCols, graphRows) = CurrentLabmenGraphSize(view, cols, rows);

        var horiz = mouse.HorizontalWheel != 0
            ? mouse.HorizontalWheel
            : (mouse.Wheel != MouseWheel.None && (mouse.Shift || mouse.Alt)
                ? (mouse.Wheel == MouseWheel.Up ? -1 : 1)
                : 0);
        if (horiz != 0)
        {
            if (view.Pending != null || view.LifetimeIndex != null || view.BillOpen) return;
            var movedX = view.MoveSpatial(horiz, 0, expandOnRight: false);
            _labmen = movedX.Member?.Id == view.Member?.Id
                ? view.Pan(horiz * 6, 0, graphCols, graphRows)
                : movedX;
            return;
        }

        if (mouse.Wheel != MouseWheel.None)
        {
            var localRow = mouse.Row - topRow;
            var localCol = mouse.Column - offsetX;
            if (view.BillOpen || view.IsPointInScrollableCard(localRow, localCol, cols, rows))
            {
                _labmen = view.Scroll(mouse.Wheel == MouseWheel.Up ? -2 : 2, cols, rows);
                return;
            }
            if (view.Pending != null || view.LifetimeIndex != null)
            {
                LabmenKey(new('\0', mouse.Wheel == MouseWheel.Up ? ConsoleKey.UpArrow : ConsoleKey.DownArrow, false, false, false));
                return;
            }
            var dirY = mouse.Wheel == MouseWheel.Up ? -1 : 1;
            var movedY = view.MoveSpatial(0, dirY);
            _labmen = movedY.Member?.Id == view.Member?.Id
                ? view.Pan(0, dirY * 2, graphCols, graphRows)
                : movedY;
            return;
        }

        if (mouse.LeftClick && !mouse.Release && !mouse.Motion)
        {
            if (hit.Kind == MouseHitKind.ChatArea)
            {
                if (view.Pending is null && view.LifetimeIndex is null)
                {
                    _draggingLabmenCanvas = true;
                    _labmenCanvasDragged = false;
                    _labmenDragLastCol = mouse.Column;
                    _labmenDragLastRow = mouse.Row;
                }
                return;
            }
            if (hit.Action is { Length: > 0 } action)
            {
                ExecuteLabmenAction(action);
                return;
            }
        }

        if (mouse.IsLeftDrag && _draggingLabmenCanvas)
        {
            var dx = _labmenDragLastCol - mouse.Column;
            var dy = _labmenDragLastRow - mouse.Row;
            if (dx != 0 || dy != 0)
            {
                _labmenCanvasDragged = true;
                _labmenDragLastCol = mouse.Column;
                _labmenDragLastRow = mouse.Row;
                _labmen = view.Pan(dx, dy, graphCols, graphRows);
            }
            return;
        }

        if (mouse.IsLeftRelease && _draggingLabmenCanvas)
        {
            var dragged = _labmenCanvasDragged;
            _draggingLabmenCanvas = false;
            _labmenCanvasDragged = false;
            if (!dragged && view.Pending is null && view.LifetimeIndex is null)
                _labmen = view.Click("canvas-blank");
            return;
        }

        // DEC 1002 reports motion while dragging. A preview never changes the target of an action or the hook.
        if (view.Pending != null || view.LifetimeIndex != null || view.BillOpen || view.OpenMenu != null) return;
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

    private void ExecuteLabmenAction(string action)
    {
        if (_labmen is not { } v) return;
        var (cols, rows, _, _) = CurrentLabmenViewport();

        switch (action)
        {
            case "bar:top":
                _labmen = v.WithCommandBar(new(LabmenCommandBarPlacement.Top, false));
                PersistLabmenCommandBar(_labmen);
                _status = "拓扑命令栏：位于顶部";
                return;
            case "bar:bottom":
                _labmen = v.WithCommandBar(new(LabmenCommandBarPlacement.Bottom, false));
                PersistLabmenCommandBar(_labmen);
                _status = "拓扑命令栏：位于底部";
                return;
            case "bar:hide":
                _labmen = v.WithCommandBar(new(v.BarPlacement, true));
                PersistLabmenCommandBar(_labmen);
                _status = "拓扑命令栏已隐藏（按 Ctrl+F1 恢复）";
                return;
            case "bar:show":
                _labmen = v.WithCommandBar(new(v.BarPlacement, false));
                PersistLabmenCommandBar(_labmen);
                _status = "拓扑命令栏已恢复";
                return;
            case "cmd:summon":
                LabmenKey(new('\0', ConsoleKey.N, false, false, false));
                return;
            case "cmd:lifetime":
                LabmenKey(new('\0', ConsoleKey.L, false, false, false));
                return;
            case "cmd:attach":
                LabmenKey(new('\0', ConsoleKey.A, false, false, false));
                return;
            case "cmd:delete":
                LabmenKey(new('\0', ConsoleKey.D, false, false, false));
                return;
            case "cmd:inbox":
                _labmen = v with { OpenMenu = null };
                OpenLabmenInboxSidebar();
                return;
            case "cmd:back":
                CloseLabmen();
                return;
            case "cmd:new-chat":
                LabmenKey(new('\0', ConsoleKey.F2, false, false, false));
                return;
            case "cmd:zoom-out":
                _labmen = v.ZoomBy(-1);
                return;
            case "cmd:zoom-in":
                _labmen = v.ZoomBy(1);
                return;
            case "cmd:zoom-fit":
                var (_, _, _, canvasRows, _) = v.ComputeBands(rows);
                _labmen = v.FitZoom(cols, canvasRows);
                return;
            case "cmd:refresh":
                LabmenKey(new('\0', ConsoleKey.R, false, false, false));
                return;
            case "cmd:bill":
                if (v.BillOpen) _labmen = v with { BillOpen = false, BillOffset = 0, OpenMenu = null };
                else LabmenKey(new('\0', ConsoleKey.B, false, false, false));
                return;
            case "cmd:bill-refresh":
                if (_job is null && v.Team is { } billTeam) RequestLabmen(new("bill", billTeam.Id));
                return;
            case "cmd:expand-all":
                _labmen = v.ExpandAllSubteams();
                return;
            case "cmd:collapse-all":
                _labmen = v.CollapseAllSubteams();
                return;
            case "cmd:follow":
                LabmenKey(new('\0', ConsoleKey.F, false, false, false));
                return;
            case "cmd:send":
                LabmenKey(new('\0', ConsoleKey.S, false, false, false));
                return;
            case "cmd:steer":
                LabmenKey(new('\0', ConsoleKey.T, false, false, false));
                return;
            case "cmd:publish":
                LabmenKey(new('\0', ConsoleKey.P, false, false, false));
                return;
            case "cmd:stop":
                LabmenKey(new('\0', ConsoleKey.X, false, false, false));
                return;
        }

        if (Enum.TryParse<ConsoleKey>(action, out var key))
            LabmenKey(new('\0', key, false, false, false));
        else
            _labmen = v.Click(action);
    }

    private void LabmenKey(ConsoleKeyInfo keyInfo)
    {
        if (_labmen is not { } v) return;
        var ctrl = keyInfo.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = keyInfo.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var shift = keyInfo.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var key = keyInfo.Key;

        // Ctrl+F1 toggles command bar visibility (matches App Ctrl+F1).
        if (ctrl && !alt && key == ConsoleKey.F1)
        {
            ExecuteLabmenAction(v.BarHidden ? "bar:show" : "bar:hide");
            return;
        }
        // Alt+Left/Right switches teams cleanly (matching '[' / ']').
        if (alt && !ctrl && key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
        {
            _labmen = v.ClearConfirmation().Move(key == ConsoleKey.LeftArrow ? -1 : 1, teams: true);
            return;
        }
        if (ctrl || alt) return;

        var (cols, rows, _, _) = CurrentLabmenViewport();
        var (graphCols, graphRows) = CurrentLabmenGraphSize(v, cols, rows);
        var team = v.Team;
        var member = v.Member;
        var clear = v.ClearConfirmation();

        // F6 immediately toggles back to Chat.
        if (key == ConsoleKey.F6)
        {
            CloseLabmen();
            return;
        }

        // A deliberate refresh or team switch cancels the policy review before handling the key.
        if (v.EditingLifetime && (key == ConsoleKey.R || keyInfo.KeyChar is '[' or ']')) v = clear;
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
            var rect = v.ComputeBillRect(cols, rows);
            var page = Math.Max(1, rect.Height - 3);
            _labmen = key switch
            {
                ConsoleKey.B or ConsoleKey.Escape => clear with { BillOpen = false, BillOffset = 0 },
                ConsoleKey.UpArrow => clear.Scroll(-1, cols, rows),
                ConsoleKey.DownArrow => clear.Scroll(1, cols, rows),
                ConsoleKey.PageUp => clear.Scroll(-page, cols, rows),
                ConsoleKey.PageDown => clear.Scroll(page, cols, rows),
                ConsoleKey.Home => clear with { BillOffset = 0 },
                _ => clear
            };
            if (key == ConsoleKey.R && team != null && _job == null) RequestLabmen(new("bill", team.Id));
            return;
        }
        if (key == ConsoleKey.Escape)
        {
            var next = v.DismissTopOverlay(out var closed);
            if (closed)
            {
                _labmen = next;
                return;
            }
            CloseLabmen();
            return;
        }

        _labmen = clear;
        if (keyInfo.KeyChar == '[') { _labmen = clear.Move(-1, true); return; }
        if (keyInfo.KeyChar == ']') { _labmen = clear.Move(1, true); return; }
        if (keyInfo.KeyChar is '-' or '_') { _labmen = clear.ZoomBy(-1); return; }
        if (keyInfo.KeyChar is '+' or '=') { _labmen = clear.ZoomBy(1); return; }
        if (keyInfo.KeyChar == '0')
        {
            var (_, _, _, canvasRows, _) = clear.ComputeBands(rows);
            _labmen = clear.FitZoom(cols, canvasRows);
            return;
        }

        if (shift && key is ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
        {
            var dx = key == ConsoleKey.LeftArrow ? -6 : key == ConsoleKey.RightArrow ? 6 : 0;
            var dy = key == ConsoleKey.UpArrow ? -2 : key == ConsoleKey.DownArrow ? 2 : 0;
            _labmen = clear.Pan(dx, dy, graphCols, graphRows);
            return;
        }

        switch (key)
        {
            case ConsoleKey.UpArrow: _labmen = clear.MoveSpatial(0, -1); return;
            case ConsoleKey.DownArrow: _labmen = clear.MoveSpatial(0, 1); return;
            case ConsoleKey.LeftArrow: _labmen = clear.MoveSpatial(-1, 0); return;
            case ConsoleKey.RightArrow: _labmen = clear.MoveSpatial(1, 0, expandOnRight: true); return;
            case ConsoleKey.PageUp: _labmen = clear.Scroll(-4, cols, rows); return;
            case ConsoleKey.PageDown: _labmen = clear.Scroll(4, cols, rows); return;
            case ConsoleKey.Home when clear.InspectorOpen: _labmen = clear with { InspectorScroll = 0 }; return;
            case ConsoleKey.Tab or ConsoleKey.I:
                OpenLabmenInboxSidebar();
                return;
            case ConsoleKey.Spacebar when member != null:
                _labmen = clear.Click("fold:" + member.Id);
                return;
            case ConsoleKey.E:
                _labmen = clear.ExpandAllSubteams();
                return;
            case ConsoleKey.C:
                _labmen = clear.CollapseAllSubteams();
                return;
            case ConsoleKey.OemMinus or ConsoleKey.Subtract:
                _labmen = clear.ZoomBy(-1);
                return;
            case ConsoleKey.OemPlus or ConsoleKey.Add:
                _labmen = clear.ZoomBy(1);
                return;
            case ConsoleKey.D0 or ConsoleKey.NumPad0:
                var (_, _, _, fitRows, _) = clear.ComputeBands(rows);
                _labmen = clear.FitZoom(cols, fitRows);
                return;
            case ConsoleKey.B when team != null:
                _labmen = clear with { BillOpen = true, BillOffset = 0, InspectorOpen = false, OpenMenu = null };
                if (_active is IFuiExtensionSession { TeamClient: not null } && _job == null)
                    RequestLabmen(new("bill", team.Id));
                return;
            case ConsoleKey.Enter when member != null && !v.InspectorOpen:
                _labmen = clear.OpenInspector();
                return;
        }

        if (_job != null) return;
        switch (key)
        {
            case ConsoleKey.R: RequestLabmen(new("list")); break;
            case ConsoleKey.L when team != null:
            case ConsoleKey.A or ConsoleKey.D when team != null:
                _labmen = key == ConsoleKey.A && (_busy || _send != null)
                    ? clear with { Message = "请等待当前会话空闲后再接入。" }
                    : clear.PrepareAction(key, LabmenConversationId);
                break;
            case ConsoleKey.N:
                EditLabmen(new("summon", MemberId: _active.Id), "调集目标");
                break;
            case ConsoleKey.F2:
                FollowLabmen("");
                break;
            case ConsoleKey.F or ConsoleKey.Enter when member != null:
                FollowLabmen(member.Id);
                break;
            case ConsoleKey.S or ConsoleKey.T when team != null && member != null:
                EditLabmen(new(key == ConsoleKey.S ? "send" : "steer", team.Id, member.Id),
                    (key == ConsoleKey.S ? "发送给 " : "插话给 ") + TerminalText.SingleLine(member.Name));
                break;
            case ConsoleKey.P when team != null && member is { Workspace: "fork" }:
                RequestLabmen(new("publish", team.Id, member.Id));
                break;
            case ConsoleKey.X when team != null && member != null:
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
