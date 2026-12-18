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
        Check(!view.InspectorOpen, "Member Inspector is hidden by default to maximize canvas space");
        Check(FumoTuiSession.IsTeamMember(new([team]), "aa") && FumoTuiSession.IsTeamMember(new([team]), "bb") &&
              !FumoTuiSession.IsTeamMember(new([team]), "unrelated"), "Only standalone sessions may update global defaults");

        var question = team.Inbox.Single();
        var routed = team with { Inbox = [question with { To = "aa" }] };
        Check(LabmenView.CountPendingInbox([team]) == 1 && LabmenView.CountPendingInbox([routed]) == 0,
            "Pending inbox counts only human-directed actionable items, never member-to-member asks");
        var initial = LabmenView.NoticeKeys([team, routed, team with { Id = "second" }]);
        Check(initial.Count == 2 && initial.SetEquals(LabmenView.NoticeKeys([team with { Id = "second" }, team])),
            "Inbox notices are keyed by team and id, independent of snapshot ordering");

        var waiting = view.OpenInspector() with { ConfirmStop = true, InspectorScroll = 3 };
        var newer = team with { Updated = now.AddSeconds(3), Inbox = [] };
        var merged = LabmenView.MergeTeams([newer], [team with { Id = "second" }]);
        Check(merged.Length == 2 && LabmenView.MergeTeams(merged, [team]).Single(t => t.Id == "first") == newer,
            "Summon preserves the other teams and a delayed response cannot replace a newer push");
        var switched = waiting.Refresh(merged, "second");
        Check(switched.Team?.Id == "second" && !switched.InspectorOpen && switched.Member?.Id == "aa" &&
            !switched.ConfirmStop && switched.InspectorScroll == 0,
            "Another team cannot inherit pending stop, scroll, or an unrelated inspector");
        var switchedBack = switched.SwitchTeam("first");
        Check(switchedBack.Team?.Id == "first" && switchedBack.Member?.Id == "bb" && switchedBack.InspectorOpen,
            "Per-team branch memory restores selected member and inspector visibility when switching back");
        var refreshed = waiting.Refresh([team with { Inbox = [], Members = [team.Members[0]] }], team.Id);
        Check(!refreshed.ConfirmStop && refreshed.InspectorScroll == 0 && refreshed.Member?.Id == "aa",
            "A live refresh cannot retarget a pending stop or stale inspector scroll");
        Check(new[] { "doctor", "update-check", "context-refresh", "compact", "plan", "jobs" }.All(TuiController.IsSidebarCommand) &&
            !TuiController.IsSidebarCommand("quit"), "Only supported sidebar commands are bridged");

        // Topology canvas has NO embedded inbox pane; inbox lives in the shared FUI sidebar.
        var frame = view.OpenInspector().Render(128, 24);
        var text = Text(frame);
        Check(text.Contains("▶") && text.Contains("parser") && text.Contains("等待 → operator"),
            "Operator edge and wait details render in topology + floating Inspector");
        Check(!text.Contains("│ 收件箱") && frame.Mouse!.LabmenHits!.All(h => !h.Action.StartsWith("notice:", StringComparison.Ordinal)),
            "Topology canvas must not embed a standalone inbox pane");
        Check(!text.Contains('\u001b'), "Sanitize host output");
        var memberHit = frame.Mouse!.LabmenHits!.First(h => h.Action == "member:bb");
        var hit = MouseInput.HitTest(frame.Mouse, new(0, memberHit.Start, memberHit.Row, false, MouseWheel.None, false, true));
        Check(hit.Kind == MouseHitKind.LabmenAction && hit.Action == "member:bb",
            "Mouse hit test dispatches topology clicks via LabmenAction");

        // Ribbon groups, responsive priority folding, placement, hide/restore pill, and settings persistence.
        RibbonAndSettings(team);

        // Isomorphic workspace shell: approval precedence + sidebars + header + central Labmen composition.
        WorkspaceShell(view, team);

        var forkTeam = new TeamSnapshot("fk", "发布分叉", now,
            [new("op", "root", "", "idle", null, "shared_rw"), new("fw", "worker", "", "idle", "op", "fork")],
            [], [new("res", "fw", "op", "report-done", "result", now)], [],
            new(1, 1, 1, 10, 1, 0, 0, 0, 0));
        var forkInspector = Text(new LabmenView([forkTeam], "fk", "fw").OpenInspector().Render(116, 22));
        Check(forkInspector.Contains("[P 发布]") && forkInspector.Contains("[F 跟随]") && forkInspector.Contains("[T 插话]"),
            "Fork member exposes publish + follow + steer actions in floating Inspector");
        var nonForkInspector = Text(new LabmenView([forkTeam], "fk", "op").OpenInspector().Render(116, 22));
        Check(!nonForkInspector.Contains("[P 发布]"), "Non-fork member hides publish action");
        var check = new TeamNotice("review", "host", "human", "核对验收与版本 g2", "publish_check", now, Refs: ["branch", "g1", "g2", "fw"]);
        var review = forkTeam with { Inbox = [check] };
        HashSet<(string Team, string Id)>? seen = null;
        Check(!LabmenView.UpdateNotices([forkTeam], ref seen) && LabmenView.UpdateNotices([review], ref seen) &&
            !LabmenView.UpdateNotices([review], ref seen), "Seed old results silently and notify once for new items");
        seen = null;
        Check(LabmenView.UpdateNotices([review], ref seen), "An unanswered publication check needs attention at startup");
        Check(new LabmenView([forkTeam], "fk", "fw").PrepareAction(ConsoleKey.A, "ordinary").Pending == null,
            "An isolated fork member cannot attach a human session");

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
        SidebarInbox(forkTeam, review, nested);
        Controller(nested);
        ResumeTeamFilteringFacts(team);
    }

    private static string Text(TerminalFrame frame) => string.Join('\n', frame.Rows.Select(r => r.Text));

    private static void RibbonAndSettings(TeamSnapshot team)
    {
        var view = new LabmenView([team, team with { Id = "second", Inbox = [] }]);
        var wide = view.Render(168, 22);
        var wideRibbon = wide.Rows[0].Text;
        Check(wideRibbon.Contains("[N 调集]") && wideRibbon.Contains("[收件箱 1]") && wideRibbon.Contains("[适应]") &&
            wideRibbon.Contains("[E 展开]") && wideRibbon.Contains("[C 收起]") && wideRibbon.Contains("[⋯]"),
            "Wide terminal renders all 5 semantic Ribbon groups expanded plus right options menu");

        var medium = view.Render(112, 22);
        var medRibbon = medium.Rows[0].Text;
        Check(medRibbon.Contains("[N 调集]") && medRibbon.Contains("[收件箱 1]") &&
            medRibbon.Contains("[视图▾]") && medRibbon.Contains("[层级▾]") && medRibbon.Contains("[⋯]"),
            "Medium width folds Hierarchy (prio 1) and View (prio 2) first while keeping Collaborate & Navigate expanded");

        var narrow = view.Render(64, 22);
        var narrowRibbon = narrow.Rows[0].Text;
        Check(narrowRibbon.Contains("[协作▾]") && narrowRibbon.Contains("[导航(1)▾]") &&
            narrowRibbon.Contains("[视图▾]") && narrowRibbon.Contains("[层级▾]") && narrowRibbon.Contains("[⋯]"),
            "Narrow width folds all 4 collapsible groups in priority order while keeping Team selector and [⋯]");

        // Options dropdown menu & bottom placement & hidden restore pill.
        var optMenu = view.Click("menu:options").Render(112, 22);
        Check(Text(optMenu).Contains("位于顶部") && Text(optMenu).Contains("位于底部") && Text(optMenu).Contains("隐藏命令栏"),
            "Clicking [⋯] opens command bar placement & hide options menu");

        var bottomView = view.WithCommandBar(new(LabmenCommandBarPlacement.Bottom, false));
        var bottomFrame = bottomView.Render(112, 22);
        Check(bottomFrame.Rows[^1].Text.Contains("[N 调集]") && bottomFrame.Rows[^1].Text.Contains("[⋯]"),
            "Bottom placement docks the Ribbon at the bottom row of the Labmen viewport");

        var hiddenView = view.WithCommandBar(new(LabmenCommandBarPlacement.Top, true));
        var hiddenFrame = hiddenView.Render(112, 22);
        Check(!hiddenFrame.Rows[0].Text.Contains("[N 调集]") &&
            hiddenFrame.Mouse!.LabmenHits!.Any(h => h.Action == "bar:show") &&
            Text(hiddenFrame).Contains("[Ctrl+F1 工具栏]"),
            "Hidden Ribbon exposes top-right Ctrl+F1 restore pill");

        // Empty state card renders centered summon CTA.
        var emptyText = Text(new LabmenView([]).Render(76, 14));
        Check(emptyText.Contains("暂无活跃团队") && emptyText.Contains("[N 调集成员]"), "Empty state card offers direct summon CTA");

        // Persistence round-trip of LabmenCommandBar setting.
        var dir = Directory.CreateTempSubdirectory("fui-labmen-settings-");
        try
        {
            var store = FuiSettingsStore.Load(dir.FullName);
            store.Update(s => s with { LabmenCommandBar = new LabmenCommandBarSettings(LabmenCommandBarPlacement.Bottom, true).Serialize() });
            var reloaded = FuiSettingsStore.Load(dir.FullName).Current;
            Check(reloaded.LabmenCommandBar == "bottom-hidden" &&
                LabmenCommandBarSettings.Parse(reloaded.LabmenCommandBar) == new LabmenCommandBarSettings(LabmenCommandBarPlacement.Bottom, true),
                "FuiSettings persists LabmenCommandBar placement and hidden state cleanly");
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }

    private static void WorkspaceShell(LabmenView view, TeamSnapshot team)
    {
        var layout = new TerminalLayout();
        var approval = new TuiView("p", "s", "m", "", [], "", 0, 0, "approve?", Labmen: view);
        Check(layout.Arrange(approval, 100, 24).Mouse?.LabmenHits == null, "Approval takes precedence over Labmen");

        var session = new Session("ordinary");
        var ui = new TuiController(session, CancellationToken.None);
        ui.ApplyLabmen(new(session, new("list"), new([team])));
        // Open right sidebar to Inbox while Labmen is open.
        ui.OpenLabmenInboxSidebar();
        var frame = layout.Arrange(ui.View(), 124, 26);
        var fullText = Text(frame);
        Check(frame.Mouse?.LabmenHits?.Length > 0 && frame.Mouse?.RightSidebarWidth > 0 &&
            frame.Mouse?.HeaderRow == 0 && fullText.Contains("拓扑") && fullText.Contains("收件箱"),
            "Isomorphic workspace shell composes Header, Right Sidebar Inbox, and central Labmen canvas together");

        // Clicking a Labmen node hits LabmenAction; clicking Right Sidebar body hits RightSidebarBody.
        var nodeHit = frame.Mouse!.LabmenHits!.First(h => h.Action == "member:aa");
        var nodeClick = MouseInput.HitTest(frame.Mouse, new(0, nodeHit.Start, nodeHit.Row, false, MouseWheel.None, false, true));
        Check(nodeClick.Kind == MouseHitKind.LabmenAction && nodeClick.Action == "member:aa",
            "Central Labmen clicks stay aligned with sidebar offset");
        var rightClick = MouseInput.HitTest(frame.Mouse, new(0, frame.Mouse.RightSidebarStart + 2, 4, false, MouseWheel.None, false, true));
        Check(rightClick.Kind == MouseHitKind.RightSidebarBody,
            "Right sidebar clicks remain live while Labmen topology is open");
    }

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
        var graph = string.Join('\n', frame.Rows.Skip(2).Take(25).Select(r => r.Text));
        Check(graph.Contains("[▸]") && graph.Contains("子团队 ×2 · 活跃 1 · ! 1") && !graph.Contains("检查者") &&
            graph.Contains('┏') && graph.Contains('╭') && graph.Contains('▶') && graph.Contains('▲') &&
            graph.Contains('▼') && graph.Contains('W') && graph.Contains('P') && graph.Contains('I'),
            "App-aligned canvas draws rounded/selected cards, external fold toggle, subteam summary and directed edges");
        Check(graph.Contains("┄W 等待"), "On-demand edge legend appears when wait/conflict edges exist");

        var plainTeam = team with { Members = [team.Members[0], team.Members[1] with { WaitingFor = null }], Edges = [new("aa", "bb", "summon")] };
        var plainText = Text(new LabmenView([plainTeam]).Render(120, 22));
        Check(!plainText.Contains("┄W 等待") && !plainText.Contains("━! 冲突"),
            "Edge legend stays hidden when there are no wait or conflict edges");

        var fold = frame.Mouse!.LabmenHits!.First(h => h.Action == "fold:bb");
        var click = MouseInput.HitTest(frame.Mouse, new(0, fold.Start, fold.Row, false, MouseWheel.None, false, true));
        var open = collapsed.Click(click.Action!);
        var expanded = open.Render(148, 28);
        Check(expanded.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.Error && s.Text.Contains("检查者")) == true) &&
            expanded.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.Header && s.Text.Contains("parser")) == true),
            "Expand via hit test; keep the selected node accent separate from an exceptional child");

        var expandAll = collapsed.ExpandAllSubteams();
        Check(expandAll.Topology.Nodes.Length == 5, "ExpandAllSubteams reveals all nested subteams");
        var collapseAll = expandAll.Move(1).CollapseAllSubteams();
        Check(collapseAll.Topology.Nodes.Length == 3 && collapseAll.Member?.Id == "bb",
            "CollapseAllSubteams folds nested subteams and lifts focus to ancestor");

        var deep = open.Move(1);
        var refreshed = deep.Refresh([team with { Members = [.. team.Members.Reverse()] }], team.Id);
        Check(refreshed.Member?.Id == "cc" && refreshed.Topology.Nodes.Any(n => n.Member.Id == "cc") &&
            refreshed.Click("fold:bb").Member?.Id == "bb" && collapsed.Topology.Nodes.Length == 3,
            "A reordered push retains focus and expansion without mutating earlier views");

        var implicitWait = team with { Members = [team.Members[0] with { WaitCall = "all" }, .. team.Members.Skip(1)] };
        Check(Text(new LabmenView([implicitWait]).OpenInspector().Render(148, 28)).Contains("等待 → parser"),
            "Implicit wait-all shows active targets in floating Inspector");

        // Zoom levels 50% / 75% / 100% / 125% / 150% and FitZoom.
        var zoomedOut = collapsed.ZoomBy(-1).ZoomBy(-1);
        Check(zoomedOut.ZoomPercent == 50 && Text(zoomedOut.Render(120, 22)).Contains('«'),
            "50% zoom renders compact 1-line pills");
        var zoomedIn = collapsed.ZoomBy(1).ZoomBy(1);
        Check(zoomedIn.ZoomPercent == 150 && zoomedIn.ZoomBy(1).ZoomPercent == 150, "Zoom clamps at 150%");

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
            var clipped = jumped.OpenInspector().Render(width, height);
            Check(clipped.Rows.Length == height && clipped.Rows.All(r => !r.Text.Contains('\u001b') && TerminalText.Width(r.Text) < width),
                $"Clip in terminal cells ({width}x{height}); do not leak ANSI or write the wrap column");
            Check(clipped.Mouse!.LabmenHits!.All(h => h.Row >= 0 && h.Row < height && h.Start >= 0 && h.Start < h.End &&
                h.End <= TerminalText.Width(clipped.Rows[h.Row].Text)),
                $"No mouse targets outside the painted raster ({width}x{height})");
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
        var frame = view.Render(128, 22);
        var full = Text(frame);
        Check(frame.Rows[0].Text.Contains("存活·完成") && full.Contains("读取配置") && !full.Contains("过往结果") && !full.Contains('\u001b'),
            "Ribbon lifetime and node 2nd-line activity render sanitized live activity, distinct from past result");
        var preview = view.Move(1) with { PreviewId = "aa" };
        Check(preview.Render(128, 22).Rows[^1].Text.Contains("预览 · operator · 读取配置") && preview.Member?.Id == "bb",
            "Hover reports the previewed member's activity in status strip without changing the action target");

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
        var view = new LabmenView([team, other], MemberId: "bb");
        var picker = view.PrepareAction(ConsoleKey.L, null);
        var options = picker.Render(108, 22);
        Check(picker.LifetimeIndex == 0 && picker.PickLifetime(ConsoleKey.Enter).Pending == null &&
            picker.PickLifetime(ConsoleKey.Escape) is { EditingLifetime: false } &&
            options.Mouse!.LabmenHits!.All(h => h.Action != "Y") && Text(options).Contains("5 分钟"),
            "Lifetime starts at the current policy, can be canceled and never submits a no-op");
        foreach (var (key, mode) in new[] { (ConsoleKey.D1, "auto"), (ConsoleKey.D2, "finish"),
                     (ConsoleKey.D3, "suspend"), (ConsoleKey.D4, "cancel") })
        {
            var source = mode == "auto" ? team with { KeepAlive = "finish", Headless = true } : team;
            var review = new LabmenView([source]).PrepareAction(ConsoleKey.L, null).PickLifetime(key);
            var command = review.ConfirmedAction(null);
            var frame = review.Render(108, 20);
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
        Check(view.PrepareAction(ConsoleKey.A, "aa").Pending == null && view.PrepareAction(ConsoleKey.A, null).Pending == null,
            "Do not attach an existing team member or observer session");
        var delete = view.PrepareAction(ConsoleKey.D, "standalone");
        var command = delete.ConfirmedAction("standalone");
        Check(command == new TeamCommand("delete", team.Id) && delete.Refresh([other], other.Id).Pending == null &&
            LabmenView.AfterCommand([team, other], command!, new([])).Single().Id == other.Id,
            "Delete targets the whole team only and an empty success response retires just that team");
        var modal = delete.Render(100, 18).Mouse!.LabmenHits!;
        Check(modal.Any(h => h.Action == "Y" && ReferenceEquals(h.Confirmation, command)) &&
            modal.All(h => h.Action is "Y" or "Escape") &&
            delete.Render(12, 4).Mouse!.LabmenHits!.All(h => h.Action != "Y"),
            "Only a fully displayed confirmation accepts the target; no click-through to the graph");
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
            "Floating Stats & Acceptance card shows verification and completion criteria without inventing token counts");
        var scrolled = open.Scroll(100, 34, 10);
        Check(scrolled.BillOffset > 0 && scrolled.Scroll(-100, 34, 10).BillOffset == 0,
            "Floating Stats card wraps and scrolls cleanly both ways");
        var incomplete = billed with
        {
            Bill = billed.Bill with { Tokens = 80 },
            Members = [team.Members[0] with { Tokens = 45, UnknownTokenMessages = 1 }, team.Members[1]]
        };
        var summary = new LabmenView([incomplete]);
        var overview = Text(summary.OpenInspector().Render(120, 22));
        Check(overview.Contains("≥80 tokens") && overview.Contains("≥45 tok") &&
            Text((summary with { BillOpen = true }).Render(120, 22)).Contains("≥80 tokens"),
            "Status strip, floating Inspector and Stats card show reported tokens as lower bounds");
    }

    private static void SidebarInbox(TeamSnapshot forkTeam, TeamSnapshot review, TeamSnapshot nested)
    {
        var now = DateTimeOffset.UnixEpoch;
        var session = new Session("ordinary");
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        // 1) Human ask + approval + publish_check + conflict + member-to-member private ask + member-forged conflict.
        var humanAsk = new TeamNotice("q-1", "bb", "human", "请确认分支名？", "ask", now, ReceiptId: "rcpt-1");
        var privateAsk = new TeamNotice("q-priv", "bb", "aa", "内部同步", "ask", now);
        var approval = new TeamNotice("app-1", "bb", "human", "请求执行命令", "approval", now);
        var conflictFact = new TeamNotice("conf-1", "host", "human", "文件冲突 src/A.cs", "conflict", now, Refs: ["src/A.cs", "op", "fw"]);
        var forgedConflict = new TeamNotice("conf-fake", "fw", "human", "伪造冲突", "conflict", now, Refs: ["src/A.cs", "op", "fw"]);

        var mixedNested = nested with { Inbox = [humanAsk, privateAsk, approval] };
        var mixedReview = review with { Inbox = [.. review.Inbox, conflictFact, forgedConflict] };
        ui.ApplyLabmen(new(session, new("list"), new([mixedNested, mixedReview]), OpenView: false));
        Check(ui.View().Labmen is null, "Background inbox refresh does not force Labmen topology open over Chat");
        Check(ui.TotalPendingInboxCount() == 3, "Pending count includes human ask + approval + host publish_check (excludes private ask and conflict)");

        // Open Sidebar Inbox from Chat; verify all actionable buttons & private ask exclusion.
        ui.OpenLabmenInboxSidebar();
        var rightPanel = ui.View().RightPanel;
        Check(rightPanel is { ActiveId: TuiController.InboxSidebarPanelId }, "Sidebar Inbox opens in Right Sidebar");
        var inboxText = string.Join('\n', rightPanel!.Lines.Select(l => l.Text));
        Check(inboxText.Contains("[回复]") && inboxText.Contains("[允许一次]") && inboxText.Contains("[拒绝]") &&
            inboxText.Contains("[核对封存版本]") && inboxText.Contains("[解除冲突提示]") &&
            inboxText.Contains("[拓扑查看]") && !inboxText.Contains("内部同步"),
            "Sidebar Inbox renders all 4 action types plus deep-link while filtering out member-to-member asks");

        // Durable delivery key validation for human ask replies.
        var validReply = new TeamCommand("reply", mixedNested.Id, "bb", InReplyTo: "rcpt-1");
        var staleReply = new TeamCommand("reply", mixedNested.Id, "bb", InReplyTo: "other-rcpt");
        Check(ui.IsInboxReplyValid(validReply) && !ui.IsInboxReplyValid(staleReply),
            "Sidebar Inbox validates durable delivery keys before submitting a reply");

        // Two-step publish_check arm -> verify warning -> stale snapshot invalidates armed confirmation.
        var frame = layout.Arrange(ui.View(), 124, 28);
        ui.UpdateLayoutMetrics(124, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
            frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
        var armPublishRow = frame.Mouse.RightSidebarBodyZones!
            .First(kv => kv.Value.Any(z => z.Action.StartsWith("inbox:publish-arm:", StringComparison.Ordinal)));
        var armPublishZone = armPublishRow.Value.First(z => z.Action.StartsWith("inbox:publish-arm:", StringComparison.Ordinal));
        var clickArm = new MouseEvent(0, frame.Mouse.RightSidebarStart + armPublishZone.Start, armPublishRow.Key, false, MouseWheel.None, false, true);
        ui.Mouse(clickArm, 24, 0, 0, MouseInput.HitTest(frame.Mouse, clickArm));
        var armedText = string.Join('\n', ui.View().RightPanel!.Lines.Select(l => l.Text));
        Check(armedText.Contains("[确认核验并发布]") && armedText.Contains("不会导出或推送"),
            "Publish check requires explicit two-step verification before submission");

        // Replacing the publish_check invalidates the armed state automatically.
        var replacedReview = mixedReview with { Inbox = [conflictFact] };
        ui.ApplyLabmen(new(session, new("list"), new([mixedNested, replacedReview]), OpenView: false));
        var afterWithdraw = string.Join('\n', ui.View().RightPanel!.Lines.Select(l => l.Text));
        Check(!afterWithdraw.Contains("[确认核验并发布]"),
            "Withdrawn or replaced publication check immediately invalidates armed two-step confirmation");

        // Deep-link from Sidebar Inbox into Topology: selects collapsed child 'cc', expands ancestors, opens Inspector!
        ui.FocusLabmenMember(mixedNested.Id, "cc");
        var focused = ui.View().Labmen;
        Check(focused is { Team.Id: "first", Member.Id: "cc", InspectorOpen: true } &&
            focused.Topology.Nodes.Any(n => n.Member.Id == "cc"),
            "FocusLabmenMember opens topology on target team, expands collapsed ancestors, selects member, and opens Inspector");
    }

    private static void Controller(TeamSnapshot team)
    {
        var dir = Directory.CreateTempSubdirectory("fui-labmen-ctrl-");
        try
        {
            var settingsStore = FuiSettingsStore.Load(dir.FullName);
            var session = new Session("ordinary");
            var ui = new TuiController(session, CancellationToken.None, settings: settingsStore);
            var layout = new TerminalLayout();
            void Key(ConsoleKey key, ConsoleModifiers mods = 0) =>
                ui.Key(new('\0', key, mods.HasFlag(ConsoleModifiers.Shift), mods.HasFlag(ConsoleModifiers.Alt), mods.HasFlag(ConsoleModifiers.Control)), 22, 0);

            ui.ApplyLabmen(new(session, new("list"), new([team])));
            // 2D spatial focus: aa (0,0) -> Right -> bb (1,0) -> Right auto-expands bb into cc (2,0)
            // -> Down -> dd (2,1) -> Down -> ee (1,2) -> Up -> bb (1,0) -> Left -> aa (0,0).
            Key(ConsoleKey.RightArrow);
            Check(ui.View().Labmen?.Member?.Id == "bb", "RightArrow moves 2D focus right to direct child bb");
            Key(ConsoleKey.RightArrow);
            Check(ui.View().Labmen?.Topology.Nodes.Length == 5 && ui.View().Labmen?.Member?.Id == "cc" &&
                ui.LabmenConversationId == session.Id,
                "RightArrow on collapsed subteam expands and enters child without moving window hook");
            Key(ConsoleKey.DownArrow);
            Check(ui.View().Labmen?.Member?.Id == "dd", "DownArrow moves vertically within column 2 to dd");
            Key(ConsoleKey.DownArrow);
            Check(ui.View().Labmen?.Member?.Id == "ee", "DownArrow moves to next lower row ee");
            Key(ConsoleKey.UpArrow);
            Check(ui.View().Labmen?.Member?.Id == "bb", "UpArrow moves straight up column 1 from ee to bb");
            Key(ConsoleKey.LeftArrow);
            Check(ui.View().Labmen?.Member?.Id == "aa", "LeftArrow moves left to operator aa");

            // Trackpad / mouse 2D horizontal & vertical wheel navigation (SGR 66/67 and Alt+Wheel).
            var f2d = layout.Arrange(ui.View(), 128, 26);
            ui.UpdateLayoutMetrics(128, 0, 0, 0, 0, f2d);
            ui.Mouse(new(67, 40, 10, false, MouseWheel.None, false, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmen?.Member?.Id == "bb", "Horizontal wheel right (SGR 67) moves 2D focus right");
            ui.Mouse(new(66, 40, 10, false, MouseWheel.None, false, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmen?.Member?.Id == "aa", "Horizontal wheel left (SGR 66) moves 2D focus left");
            ui.Mouse(new(65 | 8, 40, 10, false, MouseWheel.Down, false, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmen?.Member?.Id == "bb", "Alt+WheelDown moves 2D focus right");

            // Right-clicking #sessionId in header still copies session ID while Labmen topology is open.
            var clipCheck = new MemoryClipboard();
            var topoClipUi = new TuiController(new Session("c1fbf197cf97abcdef123456"), CancellationToken.None, clipboard: clipCheck);
            topoClipUi.ApplyLabmen(new(new Session("ignore"), new("list"), new([team]))); // ignored different owner
            var ownSess = new Session("c1fbf197cf97abcdef123456");
            var topoClipUi2 = new TuiController(ownSess, CancellationToken.None, clipboard: clipCheck);
            topoClipUi2.ApplyLabmen(new(ownSess, new("list"), new([team])));
            var topoFrame = layout.Arrange(topoClipUi2.View(), 128, 26);
            topoClipUi2.UpdateLayoutMetrics(128, 0, 0, 0, 0, topoFrame);
            var topoSessZone = topoFrame.Mouse!.HeaderZones!.First(z => z.Action == "session-id");
            topoClipUi2.Mouse(new(2, topoSessZone.Start + 1, 0, false, MouseWheel.None, false, false), 22, 0, 0, MouseHit.None);
            Check(clipCheck.LastText == ownSess.Id, "Right-clicking header #sessionId works inside Labmen topology");

            // 2D free canvas panning via Shift+Arrows and blank-canvas drag on an overflowing graph.
            var largeTeam = team with
            {
                Members = [team.Members[0], .. Enumerable.Range(0, 28).Select(i =>
                    new TeamMember("m" + i, $"成员{i}", "", "running", "aa", "shared_ro"))],
                Edges = [], Inbox = []
            };
            var panSess = new Session("pan-sess");
            var panUi = new TuiController(panSess, CancellationToken.None);
            panUi.ApplyLabmen(new(panSess, new("list"), new([largeTeam])));
            var panFrame = layout.Arrange(panUi.View(), 96, 20);
            panUi.UpdateLayoutMetrics(96, 0, 0, 0, 0, panFrame);
            panUi.Key(new('\0', ConsoleKey.DownArrow, shift: true, alt: false, control: false), 20, 0);
            Check(panUi.View().Labmen!.PanY > 0, "Shift+DownArrow pans overflowing 2D canvas vertically");
            // Blank-canvas drag pans without closing; plain click+release closes Inspector.
            var blankClick = new MouseEvent(0, 4, 5, false, MouseWheel.None, false, true);
            panUi.Mouse(blankClick, 20, 0, 0, new MouseHit(MouseHitKind.ChatArea));
            panUi.Mouse(new MouseEvent(32, 4, 3, false, MouseWheel.None, true, false), 20, 0, 0, MouseHit.None);
            panUi.Mouse(new MouseEvent(0, 4, 3, true, MouseWheel.None, false, false), 20, 0, 0, MouseHit.None);
            Check(panUi.View().Labmen!.PanY > 2, "Blank-canvas drag pans 2D canvas smoothly");
            panUi.Key(new('\0', ConsoleKey.RightArrow, false, false, false), 20, 0);
            Check(panUi.View().Labmen!.PanX == 0 && panUi.View().Labmen!.PanY == 0,
                "Moving 2D node focus recenters camera and resets pan offset");

            var frame = layout.Arrange(ui.View(), 128, 26);
            ui.UpdateLayoutMetrics(128, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
                frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
            var hover = frame.Mouse!.LabmenHits!.First(h => h.Action == "member:cc");
            ui.Mouse(new(32, hover.Start, hover.Row, false, MouseWheel.None, true, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmen is { PreviewId: "cc", Member.Id: "bb" }, "Drag preview never retargets an action");

            // Enter opens floating Inspector; Esc closes Inspector first, second Esc returns to Chat.
            Key(ConsoleKey.Enter);
            Check(ui.View().Labmen is { InspectorOpen: true, Member.Id: "bb" }, "Enter opens floating Inspector when closed");
            Key(ConsoleKey.Escape);
            Check(ui.View().Labmen is { InspectorOpen: false, Member.Id: "bb" }, "First Esc closes Inspector while staying on topology");

            // Ctrl+F1 hides & persists command bar; Ctrl+F1 again restores it.
            Key(ConsoleKey.F1, ConsoleModifiers.Control);
            Check(ui.View().Labmen is { BarHidden: true } && settingsStore.Current.LabmenCommandBar == "top-hidden",
                "Ctrl+F1 hides topology Ribbon and persists setting");
            Key(ConsoleKey.F1, ConsoleModifiers.Control);
            Check(ui.View().Labmen is { BarHidden: false } && settingsStore.Current.LabmenCommandBar == "top",
                "Second Ctrl+F1 restores topology Ribbon");

            // Anti-stale confirmation gates.
            Key(ConsoleKey.A); Key(ConsoleKey.A); Key(ConsoleKey.Y);
            Check(ui.View().Labmen?.Pending is { Action: "attach", OtherId: "bb", MemberId: "ordinary" },
                "Key repeats and a premature Y before the confirmation is painted cannot submit");
            Key(ConsoleKey.Escape); Key(ConsoleKey.D);
            Check(ui.View().Labmen?.Pending is { Action: "delete", MemberId: null }, "D arms whole-team deletion");
            Key(ConsoleKey.Escape); Key(ConsoleKey.B);
            Check(ui.View().Labmen is { BillOpen: true, Pending: null } && ui.LabmenConversationId == session.Id,
                "Opening floating Stats card cannot remove or acquire a hook");

            // Esc closes Bill; Tab opens Right Sidebar Inbox while keeping Labmen open!
            Key(ConsoleKey.Escape);
            Check(ui.View().Labmen is { BillOpen: false }, "Esc closes floating Stats card");
            Key(ConsoleKey.Tab);
            Check(ui.View().RightPanel is { ActiveId: TuiController.InboxSidebarPanelId, Focused: true } &&
                ui.View().Labmen is not null,
                "Tab from Labmen opens Right Sidebar Inbox without leaving Labmen");
            // Enter on pending human ask inside Sidebar Inbox enters inline edit and preserves hook.
            Key(ConsoleKey.Enter);
            Check(ui.View().InlineEditHint is not null && ui.LabmenConversationId == session.Id,
                "Replying to an inbox ask opens inline edit while keeping live conversation attached");
            Key(ConsoleKey.Escape);

            // F6 toggles back to Chat.
            Key(ConsoleKey.F6);
            Check(ui.View().Labmen is null, "F6 returns cleanly from Labmen topology to Chat");

            var observer = new Session("");
            var watch = new TuiController(observer, CancellationToken.None);
            var other = team with { Id = "other" };
            watch.ApplyLabmen(new(observer, new("list"), new([team, other])));
            Check(watch.LabmenConversationId == null, "The projected operator is not an observer's conversation hook");
            void Press(ConsoleKey key) => watch.Key(new('\0', key, false, false, false), 22, 0);
            void Click(string action)
            {
                var f = layout.Arrange(watch.View(), 120, 24);
                watch.UpdateLayoutMetrics(120, f.Mouse!.SidebarWidth, f.Mouse.SidebarMaxScroll,
                    f.Mouse.RightSidebarWidth, f.Mouse.RightSidebarMaxScroll, f);
                var zone = f.Mouse!.LabmenHits!.First(h => h.Action == action);
                var mouse = new MouseEvent(0, zone.Start, zone.Row, false, MouseWheel.None, false, true);
                watch.Mouse(mouse, 22, 0, 0, MouseInput.HitTest(f.Mouse, mouse));
            }
            Click("cmd:lifetime"); Click("D2"); Press(ConsoleKey.Y);
            Check(watch.View().Labmen?.Pending == new TeamCommand("lifetime", team.Id, Body: "finish") && watch.LabmenConversationId == null,
                "Mouse policy selection needs a painted confirmation, never an observer hook");
            var paintedConfirm = layout.Arrange(watch.View(), 120, 24);
            watch.UpdateLayoutMetrics(120, 0, 0, lastFrame: paintedConfirm);
            watch.Key(new(']', ConsoleKey.Oem6, false, false, false), 22, 0); Press(ConsoleKey.L); Press(ConsoleKey.D2); Press(ConsoleKey.Y);
            Check(watch.View().Labmen?.Pending == new TeamCommand("lifetime", other.Id, Body: "finish"),
                "A previous team's displayed Y cannot confirm the new team's command");
            watch.Key(new('\0', ConsoleKey.LeftArrow, false, true, false), 22, 0);
            Check(watch.View().Labmen?.Team?.Id == team.Id, "Alt+LeftArrow switches back to previous team");
            watch.Key(new('\0', ConsoleKey.RightArrow, false, true, false), 22, 0);
            Check(watch.View().Labmen?.Team?.Id == other.Id, "Alt+RightArrow switches forward to next team");
            watch.ApplyLabmen(new(observer, new("list"), new([other with { KeepAlive = "suspend" }])));
            Press(ConsoleKey.Y);
            Check(watch.View().Labmen is { EditingLifetime: false, Team.KeepAlive: "suspend" } && watch.LabmenConversationId == null,
                "Manual refresh discards the old review and keeps observation read-only");
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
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

    private sealed class MemoryClipboard : IFuiClipboard
    {
        public string? LastText { get; private set; }
        public FuiClipboardResult CopyText(string text) { LastText = text; return new(true, text.Length, text.Length, null); }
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
