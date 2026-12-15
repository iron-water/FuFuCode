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
        var view = new LabmenView((command, _) =>
        {
            commands.Add(command);
            return Task.FromResult(new TeamResult([snapshot]));
        }, () => root.Id, id => { opened = id; return Task.CompletedTask; }, () => Task.CompletedTask);
        view.RefreshAsync().GetAwaiter().GetResult();
        IEnumerable<T> Find<T>() => view.GetLogicalDescendants().OfType<T>();
        void Click(string text) => Find<Button>().Single(b => (b.Content as TextBlock)?.Text == text || Equals(b.Content, text))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checks.Equal(1, Find<Line>().Count(), "Labmen displays connection");
        Click("◌ parser");
        Click("跟随");
        checks.Equal(child.Id, opened, "Labmen follows member session");
        Find<TextBox>().Single(t => t.PlaceholderText == "给选中的成员发消息").Text = "check";
        Click("插话");
        checks.Check(commands[^2] is { Action: "steer", TeamId: "one", MemberId: "child", Body: "check" }, "Labmen steers selected member");
        Find<TextBox>().Single(t => t.PlaceholderText == "在此答复").Text = "yes";
        Click("回复");
        checks.Check(commands[^2] is { Action: "reply", InReplyTo: "question", Body: "yes" }, "Labmen correlates reply");
        Find<TextBox>().Single(t => t.PlaceholderText?.Contains("调集") == true).Text = "verify";
        Click("调集");
        checks.Check(commands[^2] is { Action: "summon", MemberId: "root", Goal: "verify" }, "Labmen summons from current session");
        var points = LabmenView.Positions([child, root, child with { Id = "peer" }]);
        checks.Check(points["root"].X < points["child"].X && points["peer"].Y != points["child"].Y, "Labmen topology respects depth and sibling rows");

        var approval = new TeamNotice("approval", child.Id, "human", "Proceed?", "approval", now);
        var inbox = snapshot with
        {
            Inbox = [.. snapshot.Inbox, approval, new("report", child.Id, root.Id, "done", "result", now),
                new("internal", child.Id, root.Id, "private", "ask", now)],
        };
        (string? Id, bool Allowed) decision = default;
        var routed = new LabmenView((_, _) => Task.FromResult(new TeamResult([unrelated, inbox])), () => null,
            id => { opened = id; return Task.CompletedTask; }, () => Task.CompletedTask,
            approve: (notice, allow, _) => { decision = (notice.Id, allow); return Task.CompletedTask; });
        routed.FocusTeam(inbox.Id, child.Id);
        routed.RefreshAsync().GetAwaiter().GetResult();
        void ClickRouted(string name) => routed.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, name))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        opened = null;
        ClickRouted("跟随");
        checks.Equal(child.Id, opened, "Labmen inbox selects the sender on the requested team");
        checks.Equal(1, routed.GetLogicalDescendants().OfType<TextBox>().Count(t => t.PlaceholderText == "在此答复"),
            "Only a human-directed question has a reply editor");
        ClickRouted("允许一次");
        checks.Check(decision is ("approval", true), "Labmen approvals use the approval callback");
        ClickRouted("拒绝");
        checks.Check(decision is ("approval", false), "Labmen denial is not a textual team reply");
        var teamId = Guid.NewGuid().ToString("N");
        var memberId = Guid.NewGuid().ToString("N");
        var link = SessionDeepLink.CreateInbox(teamId, memberId);
        checks.Check(SessionDeepLink.TryParseInbox(link, out var selected, out var sender) && selected == teamId && sender == memberId &&
            AppOptions.Parse([link]).ActivationPayload == link && !SessionDeepLink.TryParseInbox(link + "?project=unexpected", out _, out _),
            "A system inbox notification routes to a team and sender, without a project switch");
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
