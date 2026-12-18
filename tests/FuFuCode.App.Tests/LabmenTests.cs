using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using Chat = FuFuCode.App.Abstractions;

namespace FuFuCode.App.Tests;

internal static class LabmenTests
{
    internal static void Run(Checks checks)
    {
        LabmenHookTests.Run(checks);
        var now = DateTimeOffset.UtcNow;
        TeamMember root = new("root", "operator", "build", "running", null, "shared_rw");
        TeamMember child = new("child", "parser", "parse", "suspended", root.Id, "shared_ro");
        TeamSnapshot snapshot = new("one", "test", now, [root, child], [new(root.Id, child.Id, "summon")],
            [new("question", child.Id, "human", "Proceed?", "ask", now)], [], new(2, 3, 1.5, 123, 1, 1, 0, 0, 1));
        var unrelated = snapshot with { Id = "other", Updated = now.AddMinutes(1), Members = [root with { Id = "other-root" }], Edges = [], Inbox = [] };
        checks.Equal(snapshot.Id, LabmenView.SummonedTeamId(new("summon", MemberId: root.Id), new([unrelated, snapshot])),
            "Labmen does not select the most recently updated unrelated team");
        checks.Check(MainWindow.SessionModelOnly(null, root.Id) && MainWindow.SessionModelOnly([snapshot], child.Id) &&
            !MainWindow.SessionModelOnly([unrelated], child.Id), "Labmen unknown or member sessions do not edit global model defaults");
        var commands = new List<TeamCommand>();
        string? opened = null;
        var inboxOpened = 0;
        var barSettings = new LabmenCommandBarSettings();
        var view = new LabmenView((command, _) =>
        {
            commands.Add(command);
            return Task.FromResult(new TeamResult([snapshot]));
        }, () => root.Id, id => { opened = id; return Task.CompletedTask; }, () => Task.CompletedTask,
            openInbox: () => { inboxOpened++; return Task.CompletedTask; }, barSettings: barSettings);
        view.RefreshAsync().GetAwaiter().GetResult();
        IEnumerable<T> Find<T>() => view.GetLogicalDescendants().OfType<T>();
        Button ById(string id) => Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == id);
        void Click(string text) => Find<Button>().Single(b =>
            (b.Content as TextBlock)?.Text == text || Equals(b.Content, text) || AutomationProperties.GetName(b) == text)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checks.Equal(1, Find<Avalonia.Controls.Shapes.Path>().Count(p => p.Classes.Contains("labmenEdge")),
            "Labmen displays smooth connection path");
        checks.Check(!Find<TextBox>().Any(t => t.PlaceholderText == "在此答复") &&
            !Find<Button>().Any(b => Equals(b.Content, "允许一次") || Equals(b.Content, "核对封存版本") || Equals(b.Content, "解除冲突提示")),
            "Main topology view no longer embeds inbox controls");
        checks.Check(!view.IsInspectorOpenForTesting, "Inspector stays hidden until a member node is clicked or focused");
        checks.Check(Find<Border>().Any(b => AutomationProperties.GetAutomationId(b) == "LabmenToolbar") &&
            Find<Border>().Count(b => AutomationProperties.GetAutomationId(b)?.StartsWith("LabmenGroup", StringComparison.Ordinal) == true) == 5,
            "Ribbon toolbar groups team, collaborate, navigate, view and hierarchy controls");
        checks.Check(Find<TextBlock>().Any(t => t.Text == "收件箱 · 1"), "Toolbar inbox button shows pending human count");
        LabmenTests.Click(ById("LabmenOpenInbox"));
        checks.Equal(1, inboxOpened, "Toolbar inbox button routes to sidebar inbox");
        LabmenTests.Click(ById("LabmenZoomIn"));
        checks.Check(view.ScaleForTesting > 1.0 && Find<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == "LabmenZoomLevel").Text == "120%",
            "Toolbar zoom updates scale readout");
        LabmenTests.Click(ById("LabmenZoomOut"));
        checks.Check(Math.Abs(view.ScaleForTesting - 1.0) < 0.01, "Zoom out returns to 100%");
        barSettings.Placement = LabmenCommandBarPlacement.Bottom;
        checks.Equal(2, Grid.GetRow(view.ToolbarForTesting), "Ribbon can dock at bottom");
        barSettings.IsHidden = true;
        checks.Check(!view.ToolbarForTesting.IsVisible && ById("LabmenRestoreToolbar").IsVisible, "Hiding ribbon reveals restore button");
        LabmenTests.Click(ById("LabmenRestoreToolbar"));
        checks.Check(view.ToolbarForTesting.IsVisible, "Restore button brings ribbon back");
        var hostWindow = new Window { Width = 1400, Height = 720, Content = new LabmenView((_, _) => Task.FromResult(new TeamResult([snapshot])), () => root.Id, _ => Task.CompletedTask, () => Task.CompletedTask) };
        hostWindow.Show();
        var mounted = (LabmenView)hostWindow.Content!;
        mounted.UpdateLayout();
        mounted.ToolbarForTesting.ArrangeForWidth(1400);
        checks.Check(!mounted.ToolbarForTesting.IsGroupCollapsed("LabmenGroupHierarchy"), "Wide bar keeps all ribbon groups expanded");
        mounted.ToolbarForTesting.ArrangeForWidth(420);
        checks.Check(mounted.ToolbarForTesting.IsGroupCollapsed("LabmenGroupHierarchy"), "Narrow bar collapses lowest-priority ribbon group");
        hostWindow.Close();
        checks.Check(LabmenCommandBarSettings.Parse(barSettings.Serialize()).Placement == LabmenCommandBarPlacement.Bottom,
            "Command bar placement round-trips");

        var parser = ById("labmen-node-child");
        checks.Check(parser.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == child.Name) &&
            parser.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == TeamPresentation.Activity(child)),
            "Node keeps its name and activity");
        Click("◌ parser");
        checks.Check(view.IsInspectorOpenForTesting, "Clicking a member node opens the floating inspector card");
        LabmenTests.Click(ById("labmen-member-follow"));
        checks.Equal(child.Id, opened, "Labmen follows member session from inspector");
        Find<TextBox>().Single(t => t.PlaceholderText == "给选中的成员发消息").Text = "check";
        LabmenTests.Click(ById("labmen-member-steer"));
        checks.Check(commands[^2] is { Action: "steer", TeamId: "one", MemberId: "child", Body: "check" }, "Labmen steers selected member");
        LabmenTests.Click(ById("labmen-inspector-close"));
        checks.Check(!view.IsInspectorOpenForTesting, "Close button dismisses inspector card");

        LabmenTests.Click(ById("LabmenSummon"));
        checks.Check(view.IsSummonOpenForTesting, "Summon toolbar button opens popover");
        Find<TextBox>().Single(t => t.PlaceholderText?.Contains("调集") == true).Text = "verify";
        LabmenTests.Click(ById("labmen-summon-confirm"));
        checks.Check(commands[^2] is { Action: "summon", TeamId: "one", MemberId: "root", Goal: "verify" } && !view.IsSummonOpenForTesting,
            "Labmen summons from the shown conversation and its team, closing popover on success");
        var points = LabmenView.Positions(TeamTopology.Project(snapshot with { Members = [child, root, child with { Id = "peer" }] }));
        checks.Check(points["root"].X < points["child"].X && points["peer"].Y != points["child"].Y, "Labmen topology respects depth and sibling rows");

        var approval = new TeamNotice("approval", child.Id, "human", "Proceed?", "approval", now);
        var inbox = snapshot with
        {
            Inbox = [.. snapshot.Inbox, approval, new("report", child.Id, root.Id, "done", "result", now),
                new("internal", child.Id, root.Id, "private", "ask", now)],
        };
        var routed = new LabmenView((_, _) => Task.FromResult(new TeamResult([unrelated, inbox])), () => null,
            id => { opened = id; return Task.CompletedTask; }, () => Task.CompletedTask);
        routed.FocusTeam(inbox.Id, child.Id);
        routed.RefreshAsync().GetAwaiter().GetResult();
        checks.Check(routed.IsInspectorOpenForTesting, "Focusing a team member from a notification opens its inspector");
        opened = null;
        LabmenTests.Click(routed.GetLogicalDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "labmen-member-follow"));
        checks.Equal(child.Id, opened, "Labmen focus selects the requested member on the requested team");
        var teamId = Guid.NewGuid().ToString("N");
        var memberId = Guid.NewGuid().ToString("N");
        var link = SessionDeepLink.CreateInbox(teamId, memberId);
        checks.Check(SessionDeepLink.TryParseInbox(link, out var selected, out var sender) && selected == teamId && sender == memberId &&
            AppOptions.Parse([link]).ActivationPayload == link && !SessionDeepLink.TryParseInbox(link + "?project=unexpected", out _, out _),
            "A system inbox notification routes to a team and sender, without a project switch");
        CheckTopology(checks, snapshot);
        CheckHumanActions(checks, snapshot, unrelated);
        CheckLifetime(checks, snapshot, unrelated);
        CheckSummonOrigin(checks, snapshot, unrelated);
        CheckInbox(checks, inbox, child.Id);
        CheckSidebar(checks);
        CheckModelScope(checks);
        checks.Check(MainWindow.VisibleConversation(AppPage.Chat, true, WindowState.Normal, root.Id) == root.Id &&
            MainWindow.VisibleConversation(AppPage.Topology, true, WindowState.Normal, root.Id) is null &&
            MainWindow.VisibleConversation(AppPage.Settings, true, WindowState.Normal, root.Id) is null &&
            MainWindow.VisibleConversation(AppPage.Chat, false, WindowState.Normal, root.Id) is null &&
            MainWindow.VisibleConversation(AppPage.Chat, true, WindowState.Minimized, root.Id) is null,
            "Conversation hook follows only a visible conversation");
        checks.Check(AppOptions.Parse(["--resume", child.Id, "--topology"]) is { SessionId: "child", StartTopology: true } &&
            AppOptions.Parse(["--new-session", "--session", child.Id]) is { SessionId: null, NewSession: true },
            "Desktop resume and fresh-thread options are distinct");
    }

    private static void CheckTopology(Checks checks, TeamSnapshot sample)
    {
        var root = sample.Members[0] with { WaitCall = "join", UnknownTokenMessages = 1 };
        var branch = sample.Members[1] with { State = "idle" };
        TeamMember failed = new("leaf", "build failure", "compile", "failed", branch.Id, "shared_ro");
        TeamMember worker = new("worker", "busy", "check", "running", branch.Id, "shared_ro", Tokens: 45)
            { UnknownTokenMessages = 1, Activity = "执行工具：read_file" };
        TeamMember peer = new("peer", "reviewer", "review", "running", root.Id, "shared_ro", WaitingFor: failed.Id);
        var team = sample with
        {
            Members = [failed, root, branch, peer, worker], Inbox = [], DoneWhen = "green checks",
            Edges = [new(failed.Id, peer.Id, "introduction"), new(peer.Id, root.Id, "peer", DateTimeOffset.UnixEpoch)],
            Bill = sample.Bill with { PublishChecks = 4, VerifiedPublications = 2, Publications = 2, UnknownTokenMessages = 1, CompletionMet = false },
        };
        var alternate = team with { Id = "second", Updated = sample.Updated.AddMinutes(-1) };
        string? followed = null;
        var view = new LabmenView((_, _) => Task.FromResult(new TeamResult([team, alternate])), () => null,
            id => { followed = id; return Task.CompletedTask; }, () => Task.CompletedTask);
        view.RefreshAsync().GetAwaiter().GetResult();
        IEnumerable<T> Find<T>() => view.GetLogicalDescendants().OfType<T>();
        Button? Node(string id) => Find<Button>().SingleOrDefault(b => AutomationProperties.GetAutomationId(b) == "labmen-node-" + id);
        bool Has(string text) => Find<TextBlock>().Any(t => t.Text?.Contains(text, StringComparison.Ordinal) == true);
        void Toggle() => Click(Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "labmen-toggle-" + branch.Id));
        void Follow() => Click(Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "labmen-member-follow"));
        var picker = Find<ComboBox>().Single();
        checks.Check(Node(branch.Id) is not null && Node(failed.Id) is null && Has("子团队 ×2 · 活跃 1 · ! 1"),
            "Labmen defaults to a folded subteam, surfacing active descendants and hidden failures");
        var edges = Find<Avalonia.Controls.Shapes.Path>().Where(p => p.Classes.Contains("labmenEdge"))
            .Select(l => ToolTip.GetTip(l) as string).ToArray();
        checks.Check(edges.Count(e => e?.EndsWith("· wait") == true) == 2 &&
            edges.Contains("parser → reviewer · introduction") && edges.Contains("reviewer → parser · wait") &&
            edges.All(e => e?.EndsWith("· peer") != true), "Labmen uses projected waits and folded endpoints but not expired edges");
        checks.Check(picker.SelectedItem?.ToString()?.Contains(TeamPresentation.State(team)) == true &&
            Has(TeamPresentation.State(team)) && Has("存活：" + TeamPresentation.Lifetime("auto")),
            "Current team and team picker expose the shared state and effective window policy");
        Click(Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "LabmenStats"));
        checks.Check(view.IsStatsOpenForTesting && Has("状态与存活") && Has("结果") && Has("速度") && Has("活跃") &&
            Has("未报告 1 条") && !Has("每次发布") && Has("验收条件：green checks") && Has("评估参考：未满足") &&
            Has("发布核验 4") && Has("已核验发布 2") && Has("≥123 tokens"),
            "Stats popover surfaces metric groups, team completion condition and verified bill without fabricating unit cost");
        checks.Check(ToolTip.GetTip(Node(peer.Id)!) is StackPanel card &&
            card.Children.OfType<TextBlock>().Any(t => t.Text == "目标：review") &&
            card.Children.OfType<TextBlock>().Any(t => t.Text == "等待：build failure"),
            "Member hover card resolves the actual wait target even under a collapsed branch");
        checks.Check(Has("? tokens"), "An unknown member total is not reported as zero");
        Toggle();
        Click(Node(worker.Id)!);
        checks.Check(view.IsInspectorOpenForTesting && Has("≥45 tokens") && !Has("tokens tokens") &&
            Node(worker.Id)!.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == worker.Activity) &&
            ToolTip.GetTip(Node(worker.Id)!) is StackPanel preview &&
            preview.Children.OfType<TextBlock>().Any(t => t.Text == "活动：" + worker.Activity) &&
            Has("活动：" + worker.Activity), "Live activity and partial usage are visible in node, hover card and inspector");
        Click(Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "LabmenCollapseAll"));
        checks.Check(Node(worker.Id) is null && Node(failed.Id) is null, "Collapse all folds expanded subteams even when a leaf is selected");
        Click(Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "LabmenExpandAll"));
        checks.Check(Node(worker.Id) is not null && Node(failed.Id) is not null, "Expand all reveals nested subteams");
        Click(Node(worker.Id)!);
        alternate = alternate with { Updated = sample.Updated.AddMinutes(1), Bill = sample.Bill with { Tokens = 200, Publications = 2 } };
        team = team with { Members = [peer, worker, root, failed, branch] };
        view.RefreshAsync().GetAwaiter().GetResult();
        Follow();
        checks.Check(picker.SelectedIndex == 1 && followed == worker.Id && Node(failed.Id) is not null,
            "Reordering both snapshot arrays preserves team, selected member and expansion by stable IDs");
        picker.SelectedIndex = 0;
        Follow();
        checks.Check(followed == root.Id && Node(worker.Id) is null, "Another team does not inherit the selected member or open branches");
        checks.Check(Has("每次发布 100 tokens"), "The stats popover follows team changes and shows known unit costs");
        Click(Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "labmen-stats-close"));
        picker.SelectedIndex = 1;
        Follow();
        checks.Check(followed == worker.Id && Node(worker.Id) is not null, "Returning to a team restores its own display state");
        Toggle();
        Follow();
        checks.Check(Node(worker.Id) is null && followed == branch.Id, "Folding a selected subtree selects its visible operator");
        view.FocusTeam(team.Id, failed.Id);
        Follow();
        checks.Check(Node(failed.Id) is not null && followed == failed.Id, "A deep link reveals the ancestor path and follows the precise member");
    }

    private static void CheckHumanActions(Checks checks, TeamSnapshot sample, TeamSnapshot other)
    {
        var team = sample with { Members = sample.Members.Select(m => m with { State = "idle" }).ToArray(), Inbox = [] };
        string? origin = "ordinary";
        var sent = new List<TeamCommand>();
        var opens = 0;
        var view = new LabmenView((command, _) =>
        {
            if (command.Action != "list") sent.Add(command);
            if (command.Action == "attach")
                team = team with { Members = [.. team.Members, new(command.MemberId!, "connected", "test", "idle", command.OtherId, "shared_ro")] };
            return Task.FromResult(new TeamResult([team, other]));
        }, () => origin, _ => { opens++; return Task.CompletedTask; }, () => Task.CompletedTask);
        view.FocusTeam(team.Id, "child");
        view.RefreshAsync().GetAwaiter().GetResult();
        Button ActionButton(string caption) => view.GetLogicalDescendants().OfType<Button>().Single(b =>
            Equals(b.Content, caption) || AutomationProperties.GetName(b) == caption);
        Click(ActionButton("接入当前对话"));
        checks.Check(sent.Count == 0 && opens == 0, "Preparing to attach does not send a command or open another conversation");
        origin = "different";
        Click(ActionButton("确认接入"));
        checks.Equal(0, sent.Count, "Switching current conversations invalidates attach confirmation");
        origin = "ordinary";
        Click(ActionButton("接入当前对话"));
        Click(ActionButton("确认接入"));
        checks.Check(sent is [{ Action: "attach", TeamId: "one", MemberId: "ordinary", OtherId: "child" }] && opens == 0 &&
            !ActionButton("接入当前对话").IsEnabled, "Human attach binds the current conversation to the selected operator, never follows or double-attaches");
        Click(ActionButton("删除整队"));
        var stale = ActionButton("确认删除整队");
        Click(ActionButton("取消"));
        Click(stale);
        checks.Equal(1, sent.Count, "Dismissing a whole-team deletion sends nothing and expires the old button");
        Click(ActionButton("删除整队"));
        stale = ActionButton("确认删除整队");
        view.GetLogicalDescendants().OfType<ComboBox>().Single().SelectedIndex = 0;
        Click(stale);
        checks.Equal(1, sent.Count, "Changing teams invalidates a pending deletion");
        view.FocusTeam(team.Id, "child");
        Click(ActionButton("删除整队"));
        view.ReceiveSnapshot([team with { Members = [.. team.Members, new("late", "late", "test", "idle", "root", "shared_ro")] }, other]);
        Click(ActionButton("确认删除整队"));
        checks.Equal(1, sent.Count, "A deferred membership change cannot extend an earlier deletion confirmation");
        view.RefreshAsync().GetAwaiter().GetResult();
        Click(ActionButton("删除整队"));
        checks.Equal(1, sent.Count, "A first click never deletes a team");
        var confirm = ActionButton("确认删除整队");
        Click(confirm);
        Click(confirm);
        checks.Check(sent.Count == 2 && sent[^1] == new TeamCommand("delete", team.Id),
            "A confirmed deletion sends exactly one team ID, without the selected member");
    }

    private static void CheckLifetime(Checks checks, TeamSnapshot sample, TeamSnapshot other)
    {
        var team = sample with { Headless = true };
        var sent = new List<TeamCommand>();
        var view = new LabmenView((command, _) =>
        {
            if (command.Action != "list") sent.Add(command);
            if (command.Action == "lifetime") team = team with { KeepAlive = command.Body! };
            return Task.FromResult(new TeamResult([team, other]));
        }, () => null, _ => Task.CompletedTask, () => Task.CompletedTask);
        view.FocusTeam(team.Id, "child");
        view.RefreshAsync().GetAwaiter().GetResult();
        IEnumerable<T> Find<T>() => view.GetLogicalDescendants().OfType<T>();
        Button Action(string label) => Find<Button>().Single(b => Equals(b.Content, label) || AutomationProperties.GetName(b) == label);
        Button Option(string value) => Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "labmen-lifetime-" + value);
        Button Choose(string value)
        {
            Click(Action("存活策略"));
            Click(Option(value));
            return Action("确认更改存活策略");
        }
        checks.Check(Find<TextBlock>().Any(t => t.Text is { } text && text.Contains("无窗起源") && text.Contains("无窗继续")),
            "The selected team shows its actual windowless behavior even without a local chat");
        Click(Action("存活策略"));
        var staleChoice = Option("cancel");
        checks.Check(!Option("auto").IsEnabled && sent.Count == 0, "Viewing policies disables the current value and sends nothing");
        Click(Action("取消"));
        Click(staleChoice);
        checks.Check(!Find<Button>().Any(b => Equals(b.Content, "确认更改存活策略")), "An expired choice cannot open another review");
        var confirm = Choose("cancel");
        checks.Check(sent.Count == 0 && Find<SelectableTextBlock>().Any(t => t.Text?.Contains("不会立即停止") == true),
            "Changing the last-window behavior requires explicit confirmation and explains that it is not stop");
        Find<ComboBox>().Single().SelectedIndex = 0;
        Click(confirm);
        view.FocusTeam(team.Id, "child");
        confirm = Choose("finish");
        view.ReceiveSnapshot([team with { KeepAlive = "suspend" }, other]);
        Click(confirm);
        view.RefreshAsync().GetAwaiter().GetResult();
        confirm = Choose("suspend");
        view.ReceiveSnapshot([team with { Headless = false }, other]);
        Click(confirm);
        view.RefreshAsync().GetAwaiter().GetResult();
        confirm = Choose("suspend");
        view.RefreshAsync().GetAwaiter().GetResult();
        Click(confirm);
        checks.Equal(0, sent.Count, "Switching teams, delayed policy/origin changes and manual refresh expire lifetime confirmations");
        foreach (var value in new[] { "finish", "suspend", "cancel", "auto" })
        {
            var before = sent.Count;
            confirm = Choose(value);
            checks.Check(sent.Count == before && Find<SelectableTextBlock>().Any(t => t.Text?.Contains($"({value})") == true),
                "Review shows the chosen wire value before sending: " + value);
            Click(confirm);
            Click(confirm);
            checks.Check(sent.Count == before + 1 && sent[^1] == new TeamCommand("lifetime", team.Id, Body: value) &&
                Find<TextBlock>().Any(t => t.Text?.Contains("存活：" + TeamPresentation.Lifetime(value)) == true),
                "A confirmed lifetime change targets only the reviewed team and refreshes once: " + value);
        }
    }

    private static void CheckSummonOrigin(Checks checks, TeamSnapshot team, TeamSnapshot other)
    {
        string? origin = null;
        var sent = new List<TeamCommand>();
        var view = new LabmenView((command, _) =>
        {
            if (command.Action != "list") sent.Add(command);
            return Task.FromResult(new TeamResult([team, other]));
        }, () => origin, _ => Task.CompletedTask, () => Task.CompletedTask);
        view.RefreshAsync().GetAwaiter().GetResult();
        IEnumerable<T> Find<T>() => view.GetLogicalDescendants().OfType<T>();
        var toolbarSummon = Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "LabmenSummon");
        var summon = Find<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "labmen-summon-confirm");
        Find<TextBox>().Single(t => t.PlaceholderText?.Contains("调集") == true).Text = "verify";
        Click(summon);
        checks.Check(!toolbarSummon.IsEnabled && !summon.IsEnabled && sent.Count == 0 && Find<TextBlock>().Any(t => t.Text?.Contains("返回对话") == true),
            "A topology-only window cannot use a preloaded chat, even when a click is raised manually");
        origin = "root";
        view.RefreshTeamActions();
        checks.Check(toolbarSummon.IsEnabled && summon.IsEnabled && Find<TextBlock>().Any(t => t.Text?.Contains("调集起源：对话 root · 团队 one") == true),
            "The conversation, not the selected team, defines the visible summon origin");
        origin = "other-root";
        Click(summon);
        origin = "root";
        view.ReceiveSnapshot([other]);
        Click(summon);
        checks.Equal(0, sent.Count, "A changed session or deferred change to its team does not silently retarget a summon");
        view.RefreshAsync().GetAwaiter().GetResult();
        Click(summon);
        checks.Check(sent is [{ Action: "summon", TeamId: "one", MemberId: "root", Goal: "verify" }],
            "After returning to an interactive chat the original draft can be explicitly dispatched");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void CheckInbox(Checks checks, TeamSnapshot snapshot, string sender)
    {
        var root = Directory.CreateTempSubdirectory("fufucode-labmen-inbox-");
        try
        {
            var store = new NotificationPreferencesStore(System.IO.Path.Combine(root.FullName, "preferences.json"));
            using var center = new NotificationCenterViewModel(new NotificationPreferencesViewModel(store));
            center.SetWindowFocused(false);
            center.Attach(sender, Guid.Empty, new ScriptedChatSession());
            center.SyncTeamInbox([snapshot]);
            checks.Check(center.Items.Count == 3 && center.PendingActionCount == 2 && center.UnreadCount == 3 &&
                center.LatestPrompt?.TeamId == snapshot.Id, "Initial inbox delivers questions, approvals and member results, not peer questions");
            center.DismissPromptCommand.Execute(null);
            center.SyncTeamInbox([snapshot]);
            checks.Check(center.Items.Count == 3 && center.LatestPrompt is null, "Repeating a full snapshot does not re-notify");
            var normalRoute = false;
            (string? Team, string? Sender) route = default;
            center.SessionRequested += _ => normalRoute = true;
            center.TeamRequested += (team, member) => route = (team, member);
            center.ActivateCommand.Execute(center.Items.First(i => i.RequiresAction));
            center.Detach();
            checks.Check(!normalRoute && route == (snapshot.Id, sender) && center.PendingActionCount == 2,
                "Activating an inbox row follows its team and changing chats does not clear it");
            center.SetFilterCommand.Execute("actionable");
            center.SyncTeamInbox([snapshot with { Inbox = [] }]);
            checks.Check(center.FilteredItems.Count == 0 && center.PendingActionCount == 0 && center.UnreadCount == 1,
                "Resolved questions and approvals leave only an unread report");

            // 侧栏收件箱直接承接 ask / approval / conflict / publish_check 四类人工操作。
            var sent = new List<TeamCommand>();
            var decisions = new List<(string Id, bool Allow)>();
            using var actions = new NotificationCenterViewModel(new NotificationPreferencesViewModel(store))
            {
                TeamCommandHandler = (cmd, _) => { sent.Add(cmd); return Task.CompletedTask; },
                TeamApprovalHandler = (notice, allow, _) => { decisions.Add((notice.Id, allow)); return Task.CompletedTask; },
            };
            actions.SetWindowFocused(true);
            var conflictNotice = new TeamNotice("fact", "host", "human", "shared path", "conflict", snapshot.Updated);
            var publishNotice = new TeamNotice("check", "host", "human", "核对版本 g2", "publish_check", snapshot.Updated, Refs: ["team", "g1", "g2", sender]);
            var actionTeam = snapshot with
            {
                Members = snapshot.Members.Select(m => m.Id == sender ? m with { Workspace = "fork" } : m).ToArray(),
                Inbox = [.. snapshot.Inbox, conflictNotice, publishNotice],
            };
            actions.SyncTeamInbox([actionTeam]);
            var askRow = actions.Items.Single(i => i.CanReplyToTeam);
            askRow.ReplyDraft = "yes";
            actions.ReplyToTeamAsync(askRow).GetAwaiter().GetResult();
            checks.Equal(new TeamCommand("reply", snapshot.Id, sender, InReplyTo: "question", Body: "yes"), sent.Last(),
                "Sidebar inbox correlates team reply");
            checks.Check(!askRow.CanReplyToTeam && askRow.ReplyDraft.Length == 0, "Replied ask clears draft and pending state");

            var approvalRow = actions.Items.Single(i => i.CanApproveTeam);
            actions.DecideTeamApprovalAsync(approvalRow, true).GetAwaiter().GetResult();
            checks.Check(decisions.Last() == ("approval", true) && !approvalRow.CanApproveTeam,
                "Sidebar inbox approves team request via approval callback");
            var denyNotice = new TeamNotice("approval-deny", sender, "human", "Deny?", "approval", snapshot.Updated);
            actions.SyncTeamInbox([actionTeam with { Inbox = [denyNotice, conflictNotice, publishNotice] }]);
            actions.DecideTeamApprovalAsync(actions.Items.Single(i => i.CanApproveTeam), false).GetAwaiter().GetResult();
            checks.Check(decisions.Last() == ("approval-deny", false), "Sidebar inbox denial routes to approval callback");

            var conflictRow = actions.Items.Single(i => i.CanResolveConflict);
            actions.ResolveTeamConflictAsync(conflictRow).GetAwaiter().GetResult();
            checks.Equal(new TeamCommand("resolve_conflict", snapshot.Id, Id: "fact"), sent.Last(),
                "Sidebar inbox acknowledges host conflict fact");
            checks.Check(!conflictRow.CanResolveConflict, "Resolved conflict hides action button");

            var publishRow = actions.Items.Single(i => i.CanReviewPublish);
            actions.BeginTeamPublishReview(publishRow);
            checks.Check(publishRow.CanConfirmPublish && !sent.Any(c => c.Action == "publish"),
                "Opening sidebar publication review never submits publish on first click");
            var replacement = publishNotice with { Id = "replacement" };
            actions.SyncTeamInbox([actionTeam with { Inbox = [replacement] }]);
            actions.ConfirmTeamPublishAsync(publishRow).GetAwaiter().GetResult();
            checks.Check(!sent.Any(c => c.Action == "publish"), "A stale sidebar publication review cannot confirm its replacement");
            var latestPublishRow = actions.Items.Single(i => i.CanReviewPublish);
            actions.BeginTeamPublishReview(latestPublishRow);
            actions.ConfirmTeamPublishAsync(latestPublishRow).GetAwaiter().GetResult();
            checks.Equal(new TeamCommand("publish", snapshot.Id, sender, Id: "replacement", VerifiedGeneration: "g2"), sent.Last(),
                "Confirmed sidebar publication targets the exact verified generation");
        }
        finally { root.Delete(true); }
    }

    private static void CheckSidebar(Checks checks)
    {
        static UsageCounter Count(long n) => new(n, n, 1, 0);
        var usage = new UsageTotals(1, Count(10), Count(4), Count(2), Count(0), Count(14));
        var state = new HostSessionState(Chat.SessionConnection.Connected, Chat.SessionActivity.Running, null,
            true, false, true, "test", "high", "manual", "title", [new("later", false), new("now", true)], ["retry"],
            "[x] 步骤 1: first (completed)\n[>] 步骤 2: work (in_progress)\n[ ] 步骤 3: next (pending)\n备注：review",
            [new("cmd", "dotnet test", DateTimeOffset.UtcNow)], false, true, null, usage, 43, 0.75);
        var round = ContextSnapshot.Empty with { Request = new("response", "prefix", 1024, [new("user", "user", 43)]) };
        var inspection = new HostInspection(null, 2, null, "model", null, round);
        Chat.ToolCallBlock plan = new("call", "update_plan", "{}", Chat.ToolCallStatus.Completed, null, "[x] 1. recovered", false);
        Chat.ChatMessage[] messages = [new("user", Chat.MessageRole.User, null, [], null, true),
            new("reply", Chat.MessageRole.Assistant, "test", [new Chat.ThinkingBlock("reason"), plan], null, true)];
        var view = SidebarProjection.Project(SidebarSessionSnapshot.Empty, state, inspection, messages);
        checks.Check(view is { IsBusy: true, UserTurns: 1, AssistantMessages: 1, ThinkingBlocks: 1, ToolCalls: 1, ImageCount: 2,
                Usage.Total: 14, ContextTokens: 43, ContextWindow: 1024, ContextWindowSource: "model", CompactionThreshold: 0.75 } &&
            ReferenceEquals(view.Round, round) && view.TopTools.Single().Name == "update_plan", "Sidebar projects host context, usage and real transcript counters");
        checks.Check(view.QueuedItems is [{ Steering: false }, { Steering: true }] && view.RecoverableQueueCount == 1 &&
            WindowSidebarStateProvider.Describe("jobs", view).Text == "dotnet test", "Sidebar jobs contain only background commands, not queued prompts");
        checks.Check(view.PlanItems is [{ State: SidebarPlanItemState.Completed }, { Title: "work", State: SidebarPlanItemState.InProgress },
            { State: SidebarPlanItemState.Pending }] && view.PlanNotes == "review", "Live plan states and notes are preserved");
        var history = SidebarProjection.Project(SidebarSessionSnapshot.Empty, state with { PlanSnippet = null }, null, messages);
        checks.Check(history.PlanItems is [{ Title: "recovered", State: SidebarPlanItemState.Completed }], "Restored plan falls back to the tool receipt");
    }

    private static void CheckModelScope(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("fufucode-labmen-model-");
        try
        {
            var store = new AppSettingsStore(new AppDataLayout(root.FullName));
            store.Update(s => s with { AutoCheckUpdates = false, SelectedModel = "default", ThinkingLevel = "low" });
            var current = "worker";
            var thinking = "medium";
            var busy = false;
            var member = true;
            var vm = new SettingsPageViewModel();
            vm.Attach(new(store, false, () => current, null, null, root.FullName, null, () => null, () => null, () => null,
                () => root.FullName, _ => Task.CompletedTask, _ => Task.CompletedTask, IsTurnActive: () => busy,
                SetModel: (_, model, _) => { current = model; return Task.FromResult(new RpcResponse("test", "model", true, null, null)); },
                SetThinkingLevel: (level, _) => { thinking = level; return Task.FromResult(new RpcResponse("test", "level", true, null, null)); },
                UsesEndpointModelIds: true, SessionModelOnly: () => member, CurrentThinkingLevel: () => thinking));
            var saved = File.ReadAllText(System.IO.Path.Combine(root.FullName, "settings.json"));
            vm.SelectedModel = new("local", "local");
            vm.SelectedThinking = new("high", "high");
            checks.Check(current == "local" && thinking == "high" && saved == File.ReadAllText(System.IO.Path.Combine(root.FullName, "settings.json")),
                "Changing a team member's model and effort never modifies settings.json");
            busy = true;
            vm.SelectedModel = new("busy", "busy");
            vm.SelectedThinking = new("off", "off");
            checks.Check(vm.SelectedModel?.Value == "local" && vm.SelectedThinking?.Value == "high" && store.Current.SelectedModel == "default" &&
                store.Current.ThinkingLevel == "low", "A busy member cannot accidentally set global defaults");
            busy = false;
            member = false;
            vm.SyncModelScope();
            vm.SelectedModel = new("normal", "normal");
            checks.Equal("normal", store.Current.SelectedModel, "Standalone chat still saves its default model");
        }
        finally { root.Delete(true); }
    }
}
