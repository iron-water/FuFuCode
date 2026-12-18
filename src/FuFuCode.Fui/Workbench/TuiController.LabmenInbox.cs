using System.Globalization;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal const string InboxSidebarPanelId = "inbox";
    private const string InboxActionPrefix = "inbox:";

    private static readonly SidebarPanelDescriptor InboxSidebarDescriptor = new(
        Id: InboxSidebarPanelId,
        Title: "收件箱",
        ShortTitle: "收",
        Icon: "◉",
        AppIconKey: "Alert",
        DefaultZone: SidebarZone.Right,
        Order: 55,
        Source: SidebarPanelSource.Core,
        Aliases: ["notifications", "收件箱", "通知"]);

    private sealed record InboxArmedAction(string TeamId, string DeliveryId, TeamCommand Command, string Kind);
    private sealed record InboxEntry(
        string Key,
        TeamSnapshot Team,
        TeamNotice Notice,
        TeamMember? TargetMember,
        string MemberName,
        bool RequiresAction,
        TeamCommand? ReplyCommand,
        TeamCommand? PublishCommand,
        TeamCommand? ConflictCommand);

    private string? _inboxSelectedKey;
    private InboxArmedAction? _inboxArmed;
    private string? _inboxStatusError;
    private Task<(bool Allow, string? Error, TeamSnapshot[]? Teams)>? _inboxApprovalTask;
    private readonly HashSet<ISidebarPanelRegistry> _inboxRegisteredRegistries = new(ReferenceEqualityComparer.Instance);

    private void EnsureInboxSidebarPanelRegistered()
    {
        var registry = SidebarRegistry;
        if (_inboxRegisteredRegistries.Contains(registry)) return;
        _inboxRegisteredRegistries.Add(registry);
        if (registry.Find(InboxSidebarPanelId) is null)
            registry.Register(InboxSidebarDescriptor);
    }

    internal int TotalPendingInboxCount() => LabmenView.CountPendingInbox(_labmenTeams);

    private string? ResolveInboxSidebarBadge()
    {
        var pending = TotalPendingInboxCount();
        if (pending <= 0) return null;
        return pending > 99 ? "99+" : pending.ToString(CultureInfo.InvariantCulture);
    }

    private List<InboxEntry> CollectHumanInboxEntries()
    {
        var list = new List<InboxEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var team in _labmenTeams)
        {
            var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
            foreach (var notice in team.Inbox)
            {
                if (!TeamPresentation.InInbox(notice)) continue;
                var key = $"{team.Id}|{notice.DeliveryId}";
                if (!seen.Add(key)) continue;
                var hostFact = notice.From == "host";
                var target = LabmenView.InboxTarget(team, notice);
                var publish = notice.To == "human" ? team.PublicationConfirmation(notice) : null;
                var conflict = notice.To == "human" ? team.ConflictResolution(notice) : null;
                var reply = notice is { Delivery: "ask", To: "human" }
                    ? new TeamCommand("reply", team.Id, notice.From, InReplyTo: notice.DeliveryId)
                    : null;
                var requiresAction = TeamPresentation.NeedsAction(notice) && (!hostFact || publish is not null);
                var fromName = hostFact
                    ? "宿主"
                    : members.GetValueOrDefault(notice.From)?.Name ?? target?.Name ?? notice.From;
                list.Add(new(key, team, notice, target, fromName, requiresAction, reply, publish, conflict));
            }
        }
        list.Sort((a, b) =>
        {
            var actCmp = b.RequiresAction.CompareTo(a.RequiresAction);
            if (actCmp != 0) return actCmp;
            var timeCmp = b.Notice.Time.CompareTo(a.Notice.Time);
            if (timeCmp != 0) return timeCmp;
            return string.CompareOrdinal(a.Key, b.Key);
        });
        return list;
    }

    private void RevalidateArmedInboxAction()
    {
        if (_inboxArmed is not { } armed) return;
        var team = _labmenTeams.FirstOrDefault(t => t.Id == armed.TeamId);
        var notice = team?.Inbox.FirstOrDefault(n => n.DeliveryId == armed.DeliveryId);
        if (team is null || notice is null)
        {
            _inboxArmed = null;
            return;
        }
        var current = armed.Kind == "publish"
            ? team.PublicationConfirmation(notice)
            : team.ConflictResolution(notice);
        if (current != armed.Command)
            _inboxArmed = null;
    }

    private static string InboxDeliveryLabel(string delivery) => delivery switch
    {
        "conflict" => "冲突提示",
        "conflict_interrupted" => "监测中断",
        "deadlock" => "循环等待",
        "publish_check" => "待核验发布",
        "review" => "完成评估",
        "ask" => "提问",
        "approval" => "待审批",
        "result" => "成员报告",
        _ => "消息"
    };

    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions, IReadOnlyList<MouseZone[]?> Zones)
        BuildInboxSidebarLines()
    {
        RevalidateArmedInboxAction();
        var entries = CollectHumanInboxEntries();
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        var zones = new List<MouseZone[]?>();

        void AddRow(ScreenRow row, string? action = null, MouseZone[]? rowZones = null)
        {
            lines.Add(row);
            actions.Add(action);
            zones.Add(rowZones);
        }

        void AddButtons(params (string Text, Ink Ink, string Action)[] buttons)
        {
            var spans = new List<StyledSpan>(buttons.Length * 2);
            var rowZones = new List<MouseZone>(buttons.Length);
            var col = 0;
            for (var i = 0; i < buttons.Length; i++)
            {
                if (i > 0)
                {
                    spans.Add(new(" ", Ink.Plain));
                    col += 1;
                }
                var (text, ink, act) = buttons[i];
                var w = TerminalText.Width(text);
                rowZones.Add(new(col, col + w, act));
                spans.Add(new(text, ink));
                col += w;
            }
            var spanList = StyledSpanList.From(spans);
            AddRow(new(spanList.Text, Ink.Info, Spans: spanList), rowZones: [.. rowZones]);
        }

        var pendingCount = entries.Count(e => e.RequiresAction);
        AddRow(new(
            pendingCount > 0 ? $"团队收件箱 · {pendingCount} 项待处理" : $"团队收件箱 · 共 {entries.Count} 条",
            pendingCount > 0 ? Ink.Approval : Ink.Header));

        if (!string.IsNullOrWhiteSpace(_inboxStatusError))
            AddRow(new("⚠ " + TerminalText.SingleLine(_inboxStatusError), Ink.Error));

        if (entries.Count == 0)
        {
            AddRow(new(""));
            AddRow(new("暂无团队收件或待办。", Ink.Quiet));
            AddRow(new("团队成员提问、审批、发布核验与冲突提示会汇集在此。", Ink.Quiet));
            AddRow(new(""));
            AddButtons(("[↻ 刷新]", Ink.Info, InboxActionPrefix + "refresh"),
                ("[打开拓扑]", Ink.Header, InboxActionPrefix + "open-topo"));
            return (lines, actions, zones);
        }

        if (_inboxSelectedKey is null || !entries.Any(e => e.Key == _inboxSelectedKey))
            _inboxSelectedKey = entries[0].Key;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var selected = string.Equals(entry.Key, _inboxSelectedKey, StringComparison.Ordinal);
            var selectAct = InboxActionPrefix + "select:" + entry.Key;
            var label = InboxDeliveryLabel(entry.Notice.Delivery);
            var tagInk = entry.RequiresAction ? Ink.Approval : entry.Notice.Delivery switch
            {
                "conflict" or "conflict_interrupted" or "deadlock" => Ink.Error,
                _ => Ink.Info
            };
            var marker = selected ? "▸ " : "  ";
            var headerSpans = StyledSpanList.From([
                new(marker, selected ? Ink.Header : Ink.Quiet),
                new($"[{label}] ", tagInk),
                new(TerminalText.SingleLine(entry.MemberName), selected ? Ink.Header : Ink.Plain)
            ]);
            AddRow(new(headerSpans.Text, selected ? Ink.Header : Ink.Plain, Spans: headerSpans), selectAct);

            var meta = $"  {entry.Notice.Time.ToLocalTime():HH:mm} · {TerminalText.Clip(TerminalText.SingleLine(entry.Team.Goal), 24)}";
            AddRow(new(meta, Ink.Quiet), selectAct);

            var cleanBody = TerminalText.Clean(entry.Notice.Body ?? "").Trim();
            if (cleanBody.Length > 0)
            {
                var bodyLines = cleanBody.Split('\n');
                var maxShow = selected ? 6 : 2;
                for (var b = 0; b < Math.Min(bodyLines.Length, maxShow); b++)
                {
                    var text = bodyLines[b].Trim();
                    if (text.Length == 0) continue;
                    AddRow(new("  " + text, selected ? Ink.Plain : Ink.Quiet), selectAct);
                }
                if (bodyLines.Length > maxShow)
                    AddRow(new($"  … 还有 {bodyLines.Length - maxShow} 行", Ink.Quiet), selectAct);
            }

            var focusAct = entry.TargetMember is { } tm
                ? $"{InboxActionPrefix}focus:{entry.Team.Id}|{tm.Id}"
                : null;
            var isArmedPublish = _inboxArmed is { Kind: "publish" } ap &&
                ap.TeamId == entry.Team.Id && ap.DeliveryId == entry.Notice.DeliveryId;
            var isArmedConflict = _inboxArmed is { Kind: "conflict" } ac &&
                ac.TeamId == entry.Team.Id && ac.DeliveryId == entry.Notice.DeliveryId;

            if (isArmedPublish)
            {
                AddRow(new("  仅授权此版本发布到团队分支，不会导出或推送。", Ink.Approval));
                AddButtons(
                    ("[确认核验并发布]", Ink.Approval, $"{InboxActionPrefix}publish-confirm:{entry.Key}"),
                    ("[取消]", Ink.Quiet, InboxActionPrefix + "cancel-arm"));
            }
            else if (isArmedConflict)
            {
                AddRow(new("  仅解除此提示，不会合并文件或更改工作区。", Ink.Approval));
                AddButtons(
                    ("[确认解除]", Ink.Approval, $"{InboxActionPrefix}conflict-confirm:{entry.Key}"),
                    ("[取消]", Ink.Quiet, InboxActionPrefix + "cancel-arm"));
            }
            else
            {
                var rowBtns = new List<(string Text, Ink Ink, string Action)>(4);
                if (entry.ReplyCommand is not null)
                    rowBtns.Add(("[回复]", Ink.Header, $"{InboxActionPrefix}reply:{entry.Key}"));
                else if (entry.Notice is { Delivery: "approval", To: "human" })
                {
                    rowBtns.Add(("[允许一次]", Ink.ToolSuccess, $"{InboxActionPrefix}approve:{entry.Key}"));
                    rowBtns.Add(("[拒绝]", Ink.Error, $"{InboxActionPrefix}deny:{entry.Key}"));
                    rowBtns.Add(("[会话]", Ink.Info, $"{InboxActionPrefix}follow:{entry.Notice.From}"));
                }
                else if (entry.PublishCommand is not null)
                    rowBtns.Add(("[核对封存版本]", Ink.Approval, $"{InboxActionPrefix}publish-arm:{entry.Key}"));
                else if (entry.ConflictCommand is not null)
                    rowBtns.Add(("[解除冲突提示]", Ink.ToolWarn, $"{InboxActionPrefix}conflict-arm:{entry.Key}"));

                if (focusAct is not null)
                    rowBtns.Add(("[拓扑查看]", Ink.Info, focusAct));

                if (rowBtns.Count > 0)
                    AddButtons([.. rowBtns]);
            }

            if (i + 1 < entries.Count)
                AddRow(new("────────────────────────", Ink.ToolBorder));
        }

        AddRow(new(""));
        AddButtons(("[↻ 刷新 (r)]", Ink.Quiet, InboxActionPrefix + "refresh"));
        return (lines, actions, zones);
    }

    internal void OpenLabmenInboxSidebar()
    {
        EnsureInboxSidebarPanelRegistered();
        _inboxStatusError = null;
        if (_active is IFuiExtensionSession { TeamClient: not null } && _job is null)
            RequestLabmen(new("list"), openView: false);

        // Prefer right sidebar (matching App), never closing an already-open inbox panel.
        var minForRight = _sidePanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth <= 0 || _lastTerminalWidth >= minForRight)
        {
            _rightPanelOpen = true;
            _rightPanelId = InboxSidebarPanelId;
            _rightPanelFocused = true;
            _sidePanelFocused = false;
            _rightPanelScroll = 0;
            PersistSidePanelSettings();
            _status = "右侧栏 · 收件箱与通知";
            Dirty = true;
            return;
        }
        if (_lastTerminalWidth >= FuiSidePanelCatalog.MinTotalColumns)
        {
            // Narrower than dual-panel threshold: switch to single right panel with inbox.
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            _rightPanelOpen = true;
            _rightPanelId = InboxSidebarPanelId;
            _rightPanelFocused = true;
            _rightPanelScroll = 0;
            PersistSidePanelSettings();
            _status = "右侧栏 · 收件箱与通知";
            Dirty = true;
            return;
        }

        // Ultra-narrow terminal (< 76 cols): open interactive picker overlay so inbox stays reachable.
        OpenNarrowInboxPicker();
    }

    private void OpenNarrowInboxPicker()
    {
        var entries = CollectHumanInboxEntries();
        if (entries.Count == 0)
        {
            _status = "团队收件箱为空";
            if (_labmen is not null) _labmen = _labmen with { Message = "团队收件箱为空" };
            Dirty = true;
            return;
        }
        var choices = new List<FuiChoice>(entries.Count);
        foreach (var e in entries)
        {
            var tag = InboxDeliveryLabel(e.Notice.Delivery);
            var actionHint = e.ReplyCommand is not null ? "Enter 回复提问"
                : e.Notice is { Delivery: "approval", To: "human" } ? "Enter 前往审批"
                : e.PublishCommand is not null ? "Enter 核对封存版本"
                : e.ConflictCommand is not null ? "Enter 解除冲突提示"
                : "Enter 在拓扑中查看";
            choices.Add(new(e.Key, $"[{tag}] {e.MemberName} · {TerminalText.Clip(TerminalText.SingleLine(e.Notice.Body), 36)}",
                $"{e.Team.Goal}\n{e.Notice.Body}\n\n{actionHint}"));
        }
        OpenPicker("labmen-inbox", "团队收件箱与通知", choices, options: new(PreserveOrder: true));
    }

    private void ApplyNarrowInboxPickerChoice(string key)
    {
        var entry = CollectHumanInboxEntries().FirstOrDefault(e => e.Key == key);
        if (entry is null) return;
        TriggerInboxEntryPrimaryAction(entry);
    }

    private bool HandleInboxSidebarKey(ConsoleKeyInfo key, FuiSidePanelSide side)
    {
        var activeId = side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId;
        if (!string.Equals(activeId, InboxSidebarPanelId, StringComparison.OrdinalIgnoreCase))
            return false;

        var entries = CollectHumanInboxEntries();
        if (entries.Count == 0)
        {
            if (key.Key is ConsoleKey.R)
            {
                ActivateInboxSidebarAction(InboxActionPrefix + "refresh");
                return true;
            }
            return false;
        }

        var idx = entries.FindIndex(e => e.Key == _inboxSelectedKey);
        if (idx < 0) idx = 0;

        switch (key.Key)
        {
            case ConsoleKey.UpArrow when idx > 0:
                _inboxSelectedKey = entries[idx - 1].Key;
                _inboxArmed = null;
                Dirty = true;
                return true;
            case ConsoleKey.DownArrow when idx + 1 < entries.Count:
                _inboxSelectedKey = entries[idx + 1].Key;
                _inboxArmed = null;
                Dirty = true;
                return true;
            case ConsoleKey.Enter:
                TriggerInboxEntryPrimaryAction(entries[idx]);
                return true;
            case ConsoleKey.Y when _inboxArmed is { } armed:
                ActivateInboxSidebarAction(
                    armed.Kind == "publish"
                        ? $"{InboxActionPrefix}publish-confirm:{armed.TeamId}|{armed.DeliveryId}"
                        : $"{InboxActionPrefix}conflict-confirm:{armed.TeamId}|{armed.DeliveryId}");
                return true;
            case ConsoleKey.Escape when _inboxArmed is not null:
                _inboxArmed = null;
                Dirty = true;
                return true;
            case ConsoleKey.F when entries[idx].TargetMember is { } tm:
                FocusLabmenMember(entries[idx].Team.Id, tm.Id);
                return true;
            case ConsoleKey.R:
                ActivateInboxSidebarAction(InboxActionPrefix + "refresh");
                return true;
        }
        return false;
    }

    private void TriggerInboxEntryPrimaryAction(InboxEntry entry)
    {
        _inboxSelectedKey = entry.Key;
        if (_inboxArmed is { } armed && armed.TeamId == entry.Team.Id && armed.DeliveryId == entry.Notice.DeliveryId)
        {
            ActivateInboxSidebarAction(armed.Kind == "publish"
                ? $"{InboxActionPrefix}publish-confirm:{entry.Key}"
                : $"{InboxActionPrefix}conflict-confirm:{entry.Key}");
            return;
        }
        if (entry.ReplyCommand is not null)
        {
            ActivateInboxSidebarAction($"{InboxActionPrefix}reply:{entry.Key}");
            return;
        }
        if (entry.Notice is { Delivery: "approval", To: "human" })
        {
            ActivateInboxSidebarAction($"{InboxActionPrefix}follow:{entry.Notice.From}");
            return;
        }
        if (entry.PublishCommand is not null)
        {
            ActivateInboxSidebarAction($"{InboxActionPrefix}publish-arm:{entry.Key}");
            return;
        }
        if (entry.ConflictCommand is not null)
        {
            ActivateInboxSidebarAction($"{InboxActionPrefix}conflict-arm:{entry.Key}");
            return;
        }
        if (entry.TargetMember is { } tm)
            FocusLabmenMember(entry.Team.Id, tm.Id);
    }

    private bool ActivateInboxSidebarAction(string action)
    {
        if (!action.StartsWith(InboxActionPrefix, StringComparison.Ordinal))
            return false;
        var rest = action[InboxActionPrefix.Length..];
        _inboxStatusError = null;

        if (rest == "refresh")
        {
            if (_active is IFuiExtensionSession { TeamClient: not null })
                RequestLabmen(new("list"), openView: _labmen is not null);
            _status = "正在刷新团队收件箱…";
            Dirty = true;
            return true;
        }
        if (rest == "open-topo")
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            OpenLabmen("");
            return true;
        }
        if (rest == "cancel-arm")
        {
            _inboxArmed = null;
            _status = "已取消确认";
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("select:", StringComparison.Ordinal))
        {
            _inboxSelectedKey = rest["select:".Length..];
            Dirty = true;
            return true;
        }
        if (rest.StartsWith("follow:", StringComparison.Ordinal))
        {
            var memberId = rest["follow:".Length..];
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            FollowLabmen(memberId);
            return true;
        }
        if (rest.StartsWith("focus:", StringComparison.Ordinal))
        {
            var parts = rest["focus:".Length..].Split('|', 2);
            if (parts.Length == 2)
                FocusLabmenMember(parts[0], parts[1]);
            return true;
        }

        var colon = rest.IndexOf(':');
        if (colon < 0) return true;
        var verb = rest[..colon];
        var key = rest[(colon + 1)..];
        var entry = CollectHumanInboxEntries().FirstOrDefault(e => e.Key == key);
        if (entry is null)
        {
            _inboxArmed = null;
            _inboxStatusError = "该收件条目已失效或已处理。";
            Dirty = true;
            return true;
        }
        _inboxSelectedKey = entry.Key;

        switch (verb)
        {
            case "reply":
                if (entry.ReplyCommand is not { } reply)
                {
                    _inboxStatusError = "该通知无需回复。";
                    Dirty = true;
                    return true;
                }
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                EditLabmen(reply, "回复 " + TerminalText.SingleLine(entry.MemberName), isInboxReply: true);
                return true;

            case "approve" or "deny":
                if (entry.Notice is not { Delivery: "approval", To: "human" } approvalNotice)
                {
                    _inboxStatusError = "该审批请求已失效。";
                    Dirty = true;
                    return true;
                }
                SubmitInboxApproval(approvalNotice, allow: verb == "approve");
                return true;

            case "publish-arm":
                if (entry.PublishCommand is not { } pubCmd)
                {
                    _inboxStatusError = "发布核验请求已过期，请刷新核对。";
                    Dirty = true;
                    return true;
                }
                _inboxArmed = new(entry.Team.Id, entry.Notice.DeliveryId, pubCmd, "publish");
                _status = "请核对封存版本后点击「确认核验并发布」";
                Dirty = true;
                return true;

            case "publish-confirm":
                if (_inboxArmed is not { Kind: "publish" } armedPub ||
                    armedPub.TeamId != entry.Team.Id ||
                    armedPub.DeliveryId != entry.Notice.DeliveryId)
                    return true;
                _inboxArmed = null;
                if (entry.PublishCommand != armedPub.Command)
                {
                    _inboxStatusError = "封存版本或请求已变更，已撤销确认，请重新核对。";
                    Dirty = true;
                    return true;
                }
                RequestLabmen(armedPub.Command, openView: _labmen is not null);
                return true;

            case "conflict-arm":
                if (entry.ConflictCommand is not { } confCmd)
                {
                    _inboxStatusError = "冲突提示已失效或已解除。";
                    Dirty = true;
                    return true;
                }
                _inboxArmed = new(entry.Team.Id, entry.Notice.DeliveryId, confCmd, "conflict");
                _status = "仅解除提示、不合并文件，点击「确认解除」执行";
                Dirty = true;
                return true;

            case "conflict-confirm":
                if (_inboxArmed is not { Kind: "conflict" } armedConf ||
                    armedConf.TeamId != entry.Team.Id ||
                    armedConf.DeliveryId != entry.Notice.DeliveryId)
                    return true;
                _inboxArmed = null;
                if (entry.ConflictCommand != armedConf.Command)
                {
                    _inboxStatusError = "冲突事实已变化，已撤销确认。";
                    Dirty = true;
                    return true;
                }
                RequestLabmen(armedConf.Command, openView: _labmen is not null);
                return true;
        }
        return true;
    }

    private void SubmitInboxApproval(TeamNotice notice, bool allow)
    {
        if (_inboxApprovalTask is { IsCompleted: false }) return;
        if (_active is not IFuiExtensionSession { HostClient: { } host })
        {
            // Fallback when HostClient is unavailable: follow the member's conversation to approve there.
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            FollowLabmen(notice.From);
            return;
        }
        var decision = allow ? "approve" : "deny";
        var teamClient = (_active as IFuiExtensionSession)?.TeamClient;
        _status = allow ? "正在发送审批允许…" : "正在发送审批拒绝…";
        Dirty = true;
        _inboxApprovalTask = Task.Run<(bool Allow, string? Error, TeamSnapshot[]? Teams)>(async () =>
        {
            try
            {
                var client = new RemoteHostClient(host.Options with { StartHost = false });
                await client.ApproveAsync(notice.From, notice.Id, decision, token).ConfigureAwait(false);
                TeamSnapshot[]? refreshedTeams = null;
                if (teamClient is not null)
                {
                    var refreshed = await teamClient.TeamAsync(new("list"), token).ConfigureAwait(false);
                    refreshedTeams = refreshed.Teams;
                }
                return (allow, null, refreshedTeams);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (allow, ex.GetBaseException().Message, null);
            }
            finally
            {
                _wake?.Invoke();
            }
        }, token);
    }

    private void ObserveInboxApproval()
    {
        if (_inboxApprovalTask is not { IsCompleted: true } done) return;
        _inboxApprovalTask = null;
        try
        {
            var (allow, error, teams) = done.GetAwaiter().GetResult();
            if (error is not null)
            {
                _inboxStatusError = error;
                _status = "审批失败：" + TerminalText.SingleLine(error);
            }
            else
            {
                _inboxStatusError = null;
                _status = allow ? "已允许该审批请求" : "已拒绝该审批请求";
                if (teams is not null)
                {
                    _labmenTeams = teams;
                    if (_labmen is { } cur)
                        _labmen = cur.Refresh(teams, cur.Team?.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on shutdown.
        }
        catch (Exception ex)
        {
            _inboxStatusError = ex.GetBaseException().Message;
            _status = "审批失败：" + TerminalText.SingleLine(_inboxStatusError);
        }
        Dirty = true;
    }

    internal bool IsInboxReplyValid(TeamCommand command)
    {
        if (command.Action != "reply") return false;
        return CollectHumanInboxEntries().Any(e => e.ReplyCommand == command);
    }

    internal void FocusLabmenMember(string teamId, string memberId)
    {
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        var baseView = _labmen ?? CreateLabmenView(_labmenTeams, teamId);
        _labmen = baseView.FocusMember(teamId, memberId, openInspector: true);
        if (_active is IFuiExtensionSession { TeamClient: not null } && _job is null)
            RequestLabmen(new("list"), openView: true);
        Dirty = true;
    }
}
