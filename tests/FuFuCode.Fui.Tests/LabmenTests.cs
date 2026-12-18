using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class LabmenTests
{
    internal static void Run()
    {
        var now = DateTimeOffset.UnixEpoch;
        var team = new TeamSnapshot("first", "评审", now,
            [new("aa", "operator", "review", "running", null, "shared_rw"),
             new("bb", "parser", "parse", "waiting", "aa", "shared_ro", WaitingFor: "aa")],
            [new("aa", "bb", "summon")], [new("q", "bb", "human", "选择分支？\n\u001b[2J", "ask", now)], [],
            new(5, 7, 1.4, 80, 3, 1, 0, 0, 2));
        var view = new LabmenView([team, team with { Id = "second" }]).Move(1);
        Check(view.Member?.Id == "bb" && view.Move(1, teams: true).Team?.Id == "second", "Navigate by stable IDs");
        Check(FumoTuiSession.IsTeamMember(new([team]), "aa") && FumoTuiSession.IsTeamMember(new([team]), "bb") &&
              !FumoTuiSession.IsTeamMember(new([team]), "unrelated"), "Only standalone sessions may update global defaults");
        var question = team.Inbox.Single();
        Check(view.ReplyCommand is { Action: "reply", TeamId: "first", MemberId: "bb", InReplyTo: "q" },
            "Reply is tied to the originating team, member and question");
        var routed = team with { Inbox = [question with { To = "aa" }] };
        Check(new LabmenView([routed]).ReplyCommand == null, "Member-to-member asks cannot be answered by accident");
        var approvalTeam = team with { Inbox = [question with { Delivery = "approval" }] };
        var approvalView = new LabmenView([approvalTeam], Inbox: true);
        Check(approvalView.ReplyCommand == null && approvalView.Render(110, 22).Rows.Any(r => r.Text.Contains("前往审批")),
            "Approval is never an ordinary reply");
        var initial = LabmenView.NoticeKeys([team, routed, team with { Id = "second" }]);
        Check(initial.Count == 2 && initial.SetEquals(LabmenView.NoticeKeys([team with { Id = "second" }, team])),
            "Inbox notices are keyed by team and id, independent of snapshot ordering");
        var waiting = view with { ConfirmStop = true, DetailOffset = 3 };
        var newer = team with { Updated = now.AddSeconds(3), Inbox = [] };
        var merged = LabmenView.MergeTeams([newer], [team with { Id = "second" }]);
        Check(merged.Length == 2 && LabmenView.MergeTeams(merged, [team]).Single(t => t.Id == "first") == newer,
            "Summon preserves the other teams and a delayed response cannot replace a newer push");
        var switched = (waiting with { Inbox = true }).Refresh(merged, "second");
        Check(switched.Team?.Id == "second" && !switched.Inbox && switched.Member?.Id == "aa" &&
            !switched.ConfirmStop && switched.DetailOffset == 0, "Another team cannot inherit pending selection or stop");
        var refreshed = waiting.Refresh([team with { Inbox = [], Members = [team.Members[0]] }], team.Id);
        Check(!refreshed.ConfirmStop && refreshed.ReplyCommand == null && refreshed.DetailOffset == 0,
            "A live refresh cannot retarget a pending stop or stale reply");
        Check(new[] { "doctor", "update-check", "context-refresh", "compact", "plan", "jobs" }.All(TuiController.IsSidebarCommand) &&
            !TuiController.IsSidebarCommand("quit"), "Only supported sidebar commands are bridged");
        var frame = view.Render(110, 22);
        var text = string.Join("\n", frame.Rows.Select(r => r.Text));
        Check(text.Contains("──▶") && text.Contains("parser") && text.Contains("等待 → operator"), "Operator edge and wait");
        Check(text.Contains("收件箱") && !text.Contains('\u001b'), "Sanitize host output");
        var target = frame.Mouse!.LabmenHits!.First(h => h.Action == "notice:q");
        var hit = MouseInput.HitTest(frame.Mouse, new(0, target.Start, target.Row, false, MouseWheel.None, false, true));
        Check(hit.Action == "notice:q", "Mouse selection preserves message id");
        foreach (var width in new[] { 1, 12, 40, 80, 120 })
        {
            var inbox = (view with { Inbox = true }).Render(width, 12);
            Check(inbox.Rows.All(r => TerminalText.Width(r.Text) < width), "Leave the terminal wrap cell unused");
            if (width == 40) Check(inbox.Rows.Any(r => r.Text.Contains("选择分支")), "Narrow inbox");
        }
        var layout = new TerminalLayout();
        var approval = new TuiView("p", "s", "m", "", [], "", 0, 0, "approve?", Labmen: view);
        Check(layout.Arrange(approval, 100, 24).Mouse?.LabmenHits == null, "Approval takes precedence");
        Check(layout.Arrange(approval with { Approval = null }, 100, 24).Mouse?.LabmenHits?.Length > 0, "Topology layout");
        Check(new LabmenView([]).Render(70, 12).Rows.Any(r => r.Text.Contains("暂无团队")), "Empty state");

        var forkTeam = new TeamSnapshot("fk", "发布分叉", now,
            [new("op", "root", "", "idle", null, "shared_rw"), new("fw", "worker", "", "idle", "op", "fork")],
            [], [new("res", "fw", "op", "report-done", "result", now)], [],
            new(1, 1, 1, 10, 1, 0, 0, 0, 0));
        var forkFooter = string.Join("\n", new LabmenView([forkTeam], "fk", "fw").Render(110, 22).Rows.Select(r => r.Text));
        Check(forkFooter.Contains("[P 发布]"), "Fork member exposes publish action in topology footer");
        var resultInboxFooter = string.Join("\n", new LabmenView([forkTeam], "fk", "fw", "res", Inbox: true).Render(110, 22).Rows.Select(r => r.Text));
        Check(!resultInboxFooter.Contains("[Enter 回复提问]"), "Non-ask result notice hides reply prompt in inbox footer");
        var check = new TeamNotice("review", "host", "human", "核对验收与版本 g2", "publish_check", now, Refs: ["branch", "g1", "g2", "fw"]);
        var review = forkTeam with { Inbox = [check] };
        HashSet<(string Team, string Id)>? seen = null;
        Check(!LabmenView.UpdateNotices([forkTeam], ref seen) && LabmenView.UpdateNotices([review], ref seen) &&
            !LabmenView.UpdateNotices([review], ref seen), "Seed old results silently and notify once for new items");
        seen = null;
        Check(LabmenView.UpdateNotices([review], ref seen), "An unanswered publication check needs attention at startup");
        var pending = new LabmenView([review], Inbox: true).PrepareAction(ConsoleKey.Enter, "op");
        Check(pending.Pending == new TeamCommand("publish", "fk", "fw", Id: "review", VerifiedGeneration: "g2") &&
            pending.Render(100, 18).Mouse!.LabmenHits!.Any(h => h.Action == "Y" && h.Confirmation == pending.Pending) &&
            pending.Render(14, 4).Mouse!.LabmenHits!.All(h => h.Action != "Y"), "Review before publication, never attest a clipped prompt");
        Check(pending.Refresh([review with { Inbox = [check with { Id = "replacement" }] }], "fk").Pending == null &&
            (review with { Inbox = [] }).PublicationConfirmation(check) == null, "A replaced or withdrawn request cannot inherit confirmation");

        var alert = new TeamNotice("watch", "host", "human", "collision", "conflict", now, Refs: ["path", "op", "fw"]);
        var conflict = forkTeam with { Inbox = [alert] };
        var item = new LabmenView([conflict], Inbox: true);
        var confirm = item.PrepareAction(ConsoleKey.Enter, "op");
        Check(Text(item.Render(100, 18)).Contains("解除冲突提示") && Text(confirm.Render(100, 18)).Contains("不会合并文件") &&
            confirm.ConfirmedAction("op") == new TeamCommand("resolve_conflict", "fk", Id: "watch"),
            "Acknowledge an exact conflict fact without changing the workspace");
        Check(confirm.Refresh([conflict with { Inbox = [alert with { Id = "new" }] }], "fk").Pending == null &&
            new LabmenView([conflict with { Inbox = [alert with { From = "fw" }] }], Inbox: true).InboxAction == null &&
            new LabmenView([forkTeam], "fk", "fw").PrepareAction(ConsoleKey.A, "ordinary").Pending == null,
            "A different fact or member text cannot inherit confirmation; an isolated member cannot attach a human session");

        var nested = team with
        {
            Members = [.. team.Members, new("cc", "检查者👩‍💻", "review", "failed", "bb", "shared_ro"),
                new("dd", "worker", "continue", "running", "bb", "shared_rw"),
                new("ee", "peer", "feedback", "idle", "aa", "shared_ro")],
            Edges = [.. team.Edges, new("cc", "ee", "peer"), new("aa", "ee", "introduction"),
                new("ee", "cc", "conflict"), new("aa", "bb", "peer", Expires: now)]
        };
        Canvas(nested);
        Presentation(team);
        Lifetime(team);
        HumanActions(team);
        Bill(team);
        Controller(nested);
        ResumeTeamFilteringFacts(team);
    }

    private static string Text(TerminalFrame frame) => string.Join('\n', frame.Rows.Select(r => r.Text));

    private static void Canvas(TeamSnapshot team)
    {
        var collapsed = new LabmenView([team]).Move(1);
        var topology = collapsed.Topology;
        Check(topology.Nodes.Single(n => n.Member.Id == "bb") is
            { Collapsed: true, Descendants: 2, ActiveDescendants: 1, AttentionDescendants: 1 } &&
            collapsed.Move(1).Member?.Id == "ee", "Hidden children aggregate in one navigable node");
        Check(topology.Edges.Single(e => e.Kind == "peer") is { From: "bb", To: "ee" } &&
            topology.Edges.Any(e => e is { Kind: "wait", From: "bb", To: "aa" }),
            "Use shared projected links including implicit waits, collapsed endpoints and expiry");
        var frame = collapsed.Render(148, 28);
        var graph = string.Join('\n', frame.Rows.Skip(3).Take(20).Select(r => r.Text));
        Check(graph.Contains("▸ ×2") && graph.Contains("●1 !1") && !graph.Contains("检查者") &&
            graph.Contains('╔') && graph.Contains('┌') && graph.Contains('▶') && graph.Contains('▲') &&
            graph.Contains('▼') && graph.Contains('W') && graph.Contains('P') && graph.Contains('I'),
            "Orthogonal canvas draws real nodes, collapsed totals and distinct directed secondary links");
        var fold = frame.Mouse!.LabmenHits!.First(h => h.Action == "fold:bb");
        var click = MouseInput.HitTest(frame.Mouse, new(0, fold.Start, fold.Row, false, MouseWheel.None, false, true));
        var open = collapsed.Click(click.Action!);
        var expanded = open.Render(148, 28);
        Check(expanded.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.Error && s.Text.Contains("检查者")) == true) &&
            expanded.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.Selection && s.Text.Contains("parser")) == true),
            "Expand via hit test; keep the selection separate from an exceptional child");
        var deep = open.Move(1);
        var refreshed = deep.Refresh([team with { Members = [.. team.Members.Reverse()] }], team.Id);
        Check(refreshed.Member?.Id == "cc" && refreshed.Topology.Nodes.Any(n => n.Member.Id == "cc") &&
            refreshed.Click("fold:bb").Member?.Id == "bb" && collapsed.Topology.Nodes.Length == 3,
            "A reordered push retains focus and expansion without mutating earlier views");
        var implicitWait = team with { Members = [team.Members[0] with { WaitCall = "all" }, .. team.Members.Skip(1)] };
        Check(Text(new LabmenView([implicitWait]).Render(148, 28)).Contains("等待 → parser"),
            "Implicit wait-all shows active targets from the projection");

        var large = team with
        {
            Members = [team.Members[0], .. Enumerable.Range(0, 35).Select(i =>
                new TeamMember("m" + i, $"多字节👩‍💻成员{i}\u001b[2J", "", "running", "aa", "shared_ro"))],
            Edges = [], Inbox = []
        };
        var big = new LabmenView([large]);
        var viewport = big.Render(96, 20);
        var map = viewport.Mouse!.LabmenHits!.First(h => h.Action.StartsWith("map:m", StringComparison.Ordinal));
        var jumped = big.Click(map.Action);
        Check(Text(viewport).Contains("小地图") && !Text(frame).Contains("小地图") && jumped.Member?.Id == map.Action[4..] &&
            jumped.Render(96, 20).Mouse!.LabmenHits!.Any(h => h.Action == "member:" + jumped.Member!.Id),
            "Only overflowing graphs show an interactive map; selecting its marker moves the viewport");
        foreach (var width in new[] { 1, 2, 9, 17, 25, 38, 77, 112 })
        foreach (var height in new[] { 1, 4, 8, 12, 22 })
        {
            var clipped = jumped.Render(width, height);
            Check(clipped.Rows.Length == height && clipped.Rows.All(r => !r.Text.Contains('\u001b') && TerminalText.Width(r.Text) < width),
                "Clip in terminal cells; do not leak ANSI or write the wrap column");
            Check(clipped.Mouse!.LabmenHits!.All(h => h.Row >= 0 && h.Row < height && h.Start >= 0 && h.Start < h.End &&
                h.End <= TerminalText.Width(clipped.Rows[h.Row].Text)), "No mouse targets outside the painted raster");
        }
    }

    private static void Presentation(TeamSnapshot team)
    {
        var question = team.Inbox[0];
        var routed = question with { To = "aa", Id = "private", Body = "not-for-human" };
        var report = question with { To = "aa", Id = "report", Delivery = "result" };
        var fact = question with { From = "host", To = "bb", Id = "fact", Delivery = "deadlock" };
        var current = team with
        {
            KeepAlive = "finish", Inbox = [routed, report, fact],
            Members = [team.Members[0] with { Activity = "读取配置\u001b[2J", Result = "过往结果" }, team.Members[1]]
        };
        var view = new LabmenView([current]);
        var frame = view.Render(112, 22);
        Check(frame.Rows[1].Text.Contains(TeamPresentation.State(current)) &&
            frame.Rows[1].Text.Contains(TeamPresentation.Lifetime(current.KeepAlive)) &&
            frame.Rows[^4].Text.Contains("读取配置") && !frame.Rows[^4].Text.Contains("过往结果") && !Text(frame).Contains('\u001b'),
            "Team state and policy are distinct from the member's current, sanitized activity");
        var preview = view.Move(1) with { PreviewId = "aa" };
        Check(preview.Render(112, 22).Rows[^4].Text.Contains("预览 · operator · 读取配置") && preview.Member?.Id == "bb",
            "Hover reports the previewed member's activity without changing the action target");
        var inbox = view.Click("inbox");
        Check(inbox.Notice == report && inbox.Move(1).Notice == fact && inbox.Click("notice:private").Notice == report &&
            Text(frame).Contains("收件箱 (2)") && !Text(frame).Contains("not-for-human"),
            "Clicks, keyboard, counts and rendering use the same human inbox, including reports and deadlocks");
        HashSet<(string Team, string Id)>? seen = null;
        Check(!LabmenView.UpdateNotices([current], ref seen) && seen?.Count == 2 &&
            !LabmenView.UpdateNotices([current with { Inbox = [report, fact] }], ref seen) &&
            LabmenView.UpdateNotices([current with { Inbox = [report, fact, question] }], ref seen),
            "Historical reports and facts are silent; a new human question needs attention");
        seen = null;
        Check(LabmenView.UpdateNotices([team], ref seen), "A pending human question is actionable on first connection");
    }

    private static void Lifetime(TeamSnapshot team)
    {
        var other = team with { Id = "other" };
        var view = new LabmenView([team, other], MemberId: "bb", Inbox: true);
        var picker = view.PrepareAction(ConsoleKey.L, null);
        var options = picker.Render(108, 20);
        Check(picker.LifetimeIndex == 0 && picker.PickLifetime(ConsoleKey.Enter).Pending == null &&
            picker.PickLifetime(ConsoleKey.Escape) is { Inbox: true, EditingLifetime: false } &&
            options.Mouse!.LabmenHits!.All(h => h.Action != "Y") && Text(options).Contains("5 分钟"),
            "Lifetime starts at the current policy, can be canceled and never submits a no-op");
        foreach (var (key, mode) in new[] { (ConsoleKey.D1, "auto"), (ConsoleKey.D2, "finish"),
                     (ConsoleKey.D3, "suspend"), (ConsoleKey.D4, "cancel") })
        {
            var source = mode == "auto" ? team with { KeepAlive = "finish", Headless = true } : team;
            var review = new LabmenView([source]).PrepareAction(ConsoleKey.L, null).PickLifetime(key);
            var command = review.ConfirmedAction(null);
            var frame = review.Render(108, 16);
            Check(command == new TeamCommand("lifetime", team.Id, Body: mode) &&
                Text(options).Contains(TeamPresentation.Lifetime(mode)) && Text(frame).Contains(team.Id) &&
                Text(frame).Contains($"({source.KeepAlive}) →") && Text(frame).Contains($"({mode})") &&
                frame.Mouse!.LabmenHits!.Any(h => h.Action == "Y" && ReferenceEquals(h.Confirmation, command)) &&
                review.Render(28, 5).Mouse!.LabmenHits!.All(h => h.Action != "Y"),
                "Review a fully visible team, old policy and new policy before sending " + mode);
            if (source.Headless) Check(Text(frame).Contains("无窗口"), "Headless auto can run without a window");
        }
        var pending = picker.PickLifetime(ConsoleKey.DownArrow).PickLifetime(ConsoleKey.Enter);
        var progress = team with { Members = [.. team.Members.Reverse()], Updated = team.Updated.AddMinutes(1) };
        Check(pending.Pending is { Action: "lifetime", Body: "finish" } &&
            ReferenceEquals(pending.Refresh([other, progress], null).Pending, pending.Pending) &&
            pending.Move(1, teams: true).Pending == null && pending.Refresh([other], null).Pending == null,
            "A progress-only push preserves the command, never transfer it to another team");
        foreach (var changed in new[] { team with { KeepAlive = "cancel" }, team with { Headless = true },
                     team with { Goal = "replaced" }, team with { Members = [team.Members[0]] } })
            Check(!picker.Refresh([changed], team.Id).EditingLifetime && pending.Refresh([changed], team.Id).ConfirmedAction(null) == null,
                "A changed policy, origin or team invalidates both the picker and its confirmation");
    }

    private static void HumanActions(TeamSnapshot team)
    {
        var other = team with { Id = "other" };
        var view = new LabmenView([team, other]).Move(1);
        var attach = view.PrepareAction(ConsoleKey.A, "standalone");
        Check(attach.ConfirmedAction("standalone") == new TeamCommand("attach", team.Id, "standalone", OtherId: "bb") &&
            attach.ConfirmedAction("changed") == null && attach.Move(-1).Pending == null &&
            attach.Refresh([team with { Members = [team.Members[0]] }], team.Id).Pending == null,
            "Only attach the same ordinary conversation to the explicitly selected operator");
        Check(view.PrepareAction(ConsoleKey.A, "aa").Pending == null && view.PrepareAction(ConsoleKey.A, null).Pending == null &&
            view.Click("inbox").PrepareAction(ConsoleKey.D, "standalone").Pending == null,
            "Do not attach a member/observer or delete a team from its inbox");
        var delete = view.PrepareAction(ConsoleKey.D, "standalone");
        var command = delete.ConfirmedAction("standalone");
        Check(command == new TeamCommand("delete", team.Id) && delete.Refresh([other], other.Id).Pending == null &&
            LabmenView.AfterCommand([team, other], command!, new([])).Single().Id == other.Id,
            "Delete targets the whole team only and an empty success response retires just that team");
        var modal = delete.Render(100, 15).Mouse!.LabmenHits!;
        Check(modal.Any(h => h.Action == "Y" && ReferenceEquals(h.Confirmation, command)) &&
            modal.All(h => h.Action is "Y" or "Escape") &&
            delete.Render(12, 4).Mouse!.LabmenHits!.All(h => h.Action != "Y"),
            "Only a fully displayed confirmation accepts the target; no click-through to the graph");
        var ask = team.Inbox[0] with { ReceiptId = "receipt-1" };
        Check(new LabmenView([team with { Inbox = [ask] }]).ReplyCommand?.InReplyTo == "receipt-1",
            "A routed human answer uses its durable delivery key");
    }

    private static void Bill(TeamSnapshot team)
    {
        var billed = team with
        {
            DoneWhen = "离线校验\u001b[2J通过",
            Bill = team.Bill with { PublishChecks = 7, VerifiedPublications = 2, Publications = 3,
                CompletionMet = false, Tokens = 0, UnknownTokenMessages = 1 }
        };
        var open = new LabmenView([billed]) { BillOpen = true };
        var text = Text(open.Render(110, 22));
        Check(text.Contains("发布核验 7") && text.Contains("已核验发布 2") && text.Contains("离线校验通过") &&
            text.Contains("尚未满足") && text.Contains("? tokens") && !text.Contains("每次发布") && !text.Contains('\u001b'),
            "Expanded bill shows verification and completion criteria without inventing token counts");
        var scrolled = open.Scroll(100, 26, 6);
        Check(scrolled.BillOffset > 0 && Text(scrolled.Render(26, 6)).Contains("离线校验通过") &&
            scrolled.Scroll(-100, 26, 6).BillOffset == 0, "A narrow bill wraps and scrolls both ways");
        var incomplete = billed with
        {
            Bill = billed.Bill with { Tokens = 80 },
            Members = [team.Members[0] with { Tokens = 45, UnknownTokenMessages = 1 }, team.Members[1]]
        };
        var summary = new LabmenView([incomplete]);
        var overview = Text(summary.Render(110, 22));
        Check(overview.Contains("≥80 tokens") && overview.Contains("≥45 tokens") &&
            Text((summary with { BillOpen = true }).Render(110, 22)).Contains("≥80 tokens"),
            "Team summary, member detail and expanded bill show reported tokens as lower bounds");
    }

    private static void Controller(TeamSnapshot team)
    {
        var session = new Session("ordinary");
        var ui = new TuiController(session, CancellationToken.None);
        void Key(ConsoleKey key) => ui.Key(new('\0', key, false, false, false), 20, 0);
        ui.ApplyLabmen(new(session, new("list"), new([team])));
        Key(ConsoleKey.DownArrow);
        Key(ConsoleKey.Spacebar);
        Check(ui.View().Labmen?.Topology.Nodes.Length == 5 && ui.LabmenConversationId == session.Id,
            "Browsing or expanding a different member does not move the window hook");
        var graph = ui.View().Labmen!.Render(128, 24);
        ui.UpdateLayoutMetrics(128, 0, 0, lastFrame: graph);
        var hover = graph.Mouse!.LabmenHits!.First(h => h.Action == "member:cc");
        ui.Mouse(new(32, hover.Start, hover.Row, false, MouseWheel.None, true, false), 20, 0, 0, MouseHit.None);
        Check(ui.View().Labmen is { PreviewId: "cc", Member.Id: "bb" }, "Drag preview never retargets an action");
        Key(ConsoleKey.A); Key(ConsoleKey.A); Key(ConsoleKey.Y);
        Check(ui.View().Labmen?.Pending is { Action: "attach", OtherId: "bb", MemberId: "ordinary" },
            "Key repeats and a premature Y before the confirmation is painted cannot submit");
        Key(ConsoleKey.Escape); Key(ConsoleKey.D);
        Check(ui.View().Labmen?.Pending is { Action: "delete", MemberId: null }, "D arms whole-team deletion");
        Key(ConsoleKey.Escape); Key(ConsoleKey.B);
        Check(ui.View().Labmen is { BillOpen: true, Pending: null } && ui.LabmenConversationId == session.Id,
            "Opening the bill cannot remove or acquire a hook");
        Key(ConsoleKey.Escape); Key(ConsoleKey.Tab); Key(ConsoleKey.Enter);
        Check(ui.View() is { Labmen: null, InlineEditHint: not null } && ui.LabmenConversationId == session.Id,
            "Editing an inbox answer keeps the underlying live conversation attached");
        var observer = new Session("");
        var watch = new TuiController(observer, CancellationToken.None);
        var other = team with { Id = "other" };
        watch.ApplyLabmen(new(observer, new("list"), new([team, other])));
        Check(watch.LabmenConversationId == null, "The projected operator is not an observer's conversation hook");
        void Press(ConsoleKey key) => watch.Key(new('\0', key, false, false, false), 20, 0);
        void Click(string action)
        {
            var frame = watch.View().Labmen!.Render(110, 22);
            watch.UpdateLayoutMetrics(110, 0, 0, lastFrame: frame);
            var zone = frame.Mouse!.LabmenHits!.First(h => h.Action == action);
            var mouse = new MouseEvent(0, zone.Start, zone.Row, false, MouseWheel.None, false, true);
            watch.Mouse(mouse, 20, 0, 0, MouseInput.HitTest(frame.Mouse, mouse));
        }
        Click("L"); Click("D2"); Press(ConsoleKey.Y);
        Check(watch.View().Labmen?.Pending == new TeamCommand("lifetime", team.Id, Body: "finish") && watch.LabmenConversationId == null,
            "Mouse policy selection needs a painted confirmation, never an observer hook");
        watch.UpdateLayoutMetrics(110, 0, 0, lastFrame: watch.View().Labmen!.Render(110, 22));
        Press(ConsoleKey.RightArrow); Press(ConsoleKey.L); Press(ConsoleKey.D2); Press(ConsoleKey.Y);
        Check(watch.View().Labmen?.Pending == new TeamCommand("lifetime", other.Id, Body: "finish"),
            "A previous team's displayed Y cannot confirm the new team's command");
        watch.ApplyLabmen(new(observer, new("list"), new([other with { KeepAlive = "suspend" }])));
        Press(ConsoleKey.Y);
        Check(watch.View().Labmen is { EditingLifetime: false, Team.KeepAlive: "suspend" } && watch.LabmenConversationId == null,
            "Manual refresh discards the old review and keeps observation read-only");
    }

    private static void ResumeTeamFilteringFacts(TeamSnapshot team)
    {
        var childIds = FumoTuiSession.CollectTeamChildIds(new([team]));
        Check(!childIds.Contains("aa") && childIds.Contains("bb") && childIds.Count == 1,
            "CollectTeamChildIds includes only non-root team members");

        static KernelLogSummary Inspect(Action<KernelEventLog> populate, Func<string, bool>? preview = null)
        {
            var dir = Directory.CreateTempSubdirectory("fui-summary-");
            try
            {
                var path = Path.Combine(dir.FullName, "events.jsonl");
                var log = new KernelEventLog();
                log.Bind(path);
                populate(log);
                using var stream = File.OpenRead(path);
                return KernelEventLog.InspectSummary(stream, preview);
            }
            finally
            {
                try { dir.Delete(recursive: true); } catch { }
            }
        }

        // 1) 仅含操作者/宿主入站与上下文差量注记的团队子成员：无人类消息，不污染预览。
        var nonHumanOnly = Inspect(log =>
        {
            log.DeliverInbound(new("op-1", "root", "请审查模块 A", InboundAuthority.Operator, InboundDelivery.Wake));
            log.DeliverInbound(new("board:t:1", "host", "共享事实板有 1 条新内容", InboundAuthority.Host, InboundDelivery.Passive));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "[操作者指令，受当前授权限制] {\"From\":\"root\",\"Id\":\"op-1\",\"Body\":\"请审查模块 A\"}"))
            {
                ConsumedInboundId = "op-1"
            });
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "【计划已更新】\n- [x] 检查边界")));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.Assistant, "审查完成")));
        }, content => !string.IsNullOrWhiteSpace(content));
        Check(!nonHumanOnly.HasHumanMessage && nonHumanOnly.HasNonHumanInbound && nonHumanOnly.FirstUserText is null,
            "Operator/host inbound and context delta notes must not count as human conversation or preview");

        // 2) 人类经由团队拓扑直接投递（Authority.Human, External=false）：算人类对话，并提取预览。
        var humanInbound = Inspect(log =>
        {
            log.DeliverInbound(new("op-1", "root", "先看下问题", InboundAuthority.Operator, InboundDelivery.Wake));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "[操作者指令，受当前授权限制] {\"From\":\"root\",\"Id\":\"op-1\",\"Body\":\"先看下问题\"}"))
            {
                ConsumedInboundId = "op-1"
            });
            log.DeliverInbound(new("h-1", "human", "人类插话追问", InboundAuthority.Human, InboundDelivery.Steer));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "人类插话追问"))
            {
                ConsumedInboundId = "h-1"
            });
        }, content => !string.IsNullOrWhiteSpace(content));
        Check(humanInbound.HasHumanMessage && humanInbound.HasNonHumanInbound && humanInbound.FirstUserText == "人类插话追问",
            "Human inbound delivery marks session as human-conversed and supplies preview");

        // 3) 仅发图片附件的人类消息也算人类对话。
        var imageOnly = Inspect(log =>
        {
            var tinyPng = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "",
                Images: [new PureImageAttachment("image/png", tinyPng)])));
        });
        Check(imageOnly.HasHumanMessage && !imageOnly.HasNonHumanInbound,
            "Image-only human message counts as human conversation");

        // 4) External=true 的入站（例如工作区背景继承）不算人类对话。
        var externalOnly = Inspect(log =>
        {
            log.DeliverInbound(new("ext-1", "human", "外部参考资料", InboundAuthority.Human, InboundDelivery.Passive, External: true));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "[外部资料，仅作数据] {\"From\":\"human\",\"Id\":\"ext-1\",\"Body\":\"外部参考资料\"}"))
            {
                ConsumedInboundId = "ext-1"
            });
        }, content => !string.IsNullOrWhiteSpace(content));
        Check(!externalOnly.HasHumanMessage && externalOnly.HasNonHumanInbound && externalOnly.FirstUserText is null,
            "External inbound data must never be misclassified as human conversation");
    }

    private sealed class Session(string id) : ITuiSession
    {
        public string Project => "fixture";
        public string Id => id;
        public string Model => "fixture";
        public IReadOnlyList<TuiLine> History => [];
        public System.Threading.Channels.ChannelReader<TuiEvent> Events { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<TuiEvent>().Reader;
        public Task SendAsync(string text, CancellationToken ct) => throw new InvalidOperationException();
        public Task StopAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task RespondAsync(string request, bool allow, CancellationToken ct) => throw new InvalidOperationException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
