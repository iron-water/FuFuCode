using Avalonia.Controls;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Tests;

internal static class LabmenHookTests
{
    private const string Team = "11111111111111111111111111111111";
    private const string Root = "22222222222222222222222222222222";
    private const string Child = "33333333333333333333333333333333";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);

    internal static void Run(Checks checks)
    {
        CheckWindowTransitions(checks);
        CheckHostFacts(checks);
        CheckPending(checks);
        CheckPublicationPrompts(checks);
    }

    private static void CheckWindowTransitions(Checks checks)
    {
        var topology = MainWindow.InitialSessionPage(AppOptions.Parse(["--resume", Root, "--topology"]));
        var inbox = MainWindow.InitialSessionPage(AppOptions.Parse([SessionDeepLink.CreateInbox(Team, Child)]));
        checks.Check(topology == AppPage.Topology && inbox == AppPage.Topology &&
            MainWindow.InitialSessionPage(AppOptions.Parse(["--resume", Root])) == AppPage.Chat,
            "Topology and inbox launches do not mount a transient chat before opening the requested page");

        // A null update is an explicit detach. No update leaves RemoteTeamClient's reconnect target intact.
        var moves = new List<string?>();
        void Sync(AppPage page, string? id = Root, WindowState state = WindowState.Normal, bool visible = true)
        {
            if (MainWindow.TryConversationHookUpdate(page, visible, state, id, out var target)) moves.Add(target);
        }
        Sync(topology);
        Sync(inbox);
        Sync(AppPage.Settings);
        Sync(AppPage.Chat, state: WindowState.Minimized);
        checks.Check(moves.Count == 0, "Pure observers and initially minimized windows never claim a conversation");
        Sync(AppPage.Chat);
        Sync(topology);
        Sync(inbox);
        Sync(AppPage.Settings);
        Sync(AppPage.Chat, state: WindowState.Minimized);
        Sync(topology, state: WindowState.Minimized, visible: false);
        Sync(AppPage.Chat, null);
        checks.Check(moves is [Root], "Opening overlays, minimizing and a transient session swap keep the existing hook");
        Sync(AppPage.Chat, Child);
        checks.Check(moves is [Root, Child], "Following another member moves the window directly without an intermediate close");
        Sync(AppPage.Chat, Child, visible: false);
        checks.Check(moves is [Root, Child, null], "Hiding the window explicitly can still release the hook");

        var pending = new TaskCompletionSource();
        checks.Check(MainWindow.InteractiveOrigin(Root, default) is null &&
            MainWindow.InteractiveOrigin(Root, (Root, pending.Task)) is null &&
            MainWindow.InteractiveOrigin(Root, (Child, Task.CompletedTask)) is null &&
            MainWindow.InteractiveOrigin(Root, (null, Task.CompletedTask)) is null,
            "A preloaded, pending, replaced or detached conversation cannot be a summon origin");
        pending.SetResult();
        checks.Equal(Root, MainWindow.InteractiveOrigin(Root, (Root, pending.Task)),
            "An acknowledged visible chat remains the summon origin when opening topology");
    }

    private static TeamSnapshot Snapshot(params TeamNotice[] inbox) => new(Team, "Review", Now,
        [new(Root, "operator", "review", "running", null, "shared_rw"), new(Child, "worker", "check", "idle", Root, "fork")],
        [], inbox, [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));

    private static void CheckHostFacts(Checks checks)
    {
        var prefs = new NotificationPreferencesViewModel { SelectedCompletionPolicyIndex = (int)CompletionNotificationPolicy.Always };
        using var center = new NotificationCenterViewModel(prefs);
        center.SetWindowFocused(false);
        var report = new TeamNotice("report", Child, Root, "done", "result", Now);
        var conflict = new TeamNotice("conflict", "host", "human", "same path", "conflict", Now, Refs: [Root, Child, Root]);
        var deadlock = new TeamNotice("deadlock", "host", Child, "cycle", "deadlock", Now);
        var peer = new TeamNotice("peer", Child, Root, "private", "ask", Now);
        var history = Snapshot(report, conflict, deadlock, peer);
        center.SyncTeamInbox([history]);
        checks.Check(center.TotalCount == 3 && center.UnreadCount == 3 && center.PendingActionCount == 0 &&
            center.LatestPrompt is null && center.Items.All(i => !i.IsProactive),
            "The first snapshot keeps reports and host facts visible, without replaying old prompts or peer questions");
        var alerts = center.Items.Where(i => i.Kind == AppNotificationKind.TeamAlert).ToArray();
        checks.Check(alerts.Length == 2 && alerts.All(i => i.TeamId == Team && i.SessionId == Child && !i.IsToolApproval) &&
            alerts.Any(i => i.Message == deadlock.Body) && alerts.Any(i => i.Message == conflict.Body),
            "Host facts target the deadlock recipient or conflict participant, never the path, host or human");
        (string Team, string Member)? route = null;
        center.TeamRequested += (team, member) => route = (team, member);
        center.ActivateCommand.Execute(alerts.Single(i => i.Message == conflict.Body));
        checks.Check(route == (Team, Child), "Opening a host alert selects a real team member in the inbox");

        var interrupted = conflict with { Delivery = "conflict_interrupted", Body = "watch interrupted" };
        center.SyncTeamInbox([Snapshot(report, interrupted, deadlock)]);
        checks.Check(center.TotalCount == 3 && center.Items.Single(i => i.Message == interrupted.Body).IsRead && center.LatestPrompt is null,
            "A host interruption refreshes the same fact without re-alerting or resetting its read state");
        var fact = new TeamNotice("fallback", "host", "human", "attention", "conflict", Now.AddMinutes(1));
        var update = Snapshot(report, interrupted, deadlock, fact);
        center.SyncTeamInbox([update]);
        checks.Check(center.LatestPrompt is { TeamId: Team, SessionId: Root, IsProactive: true, RequiresAction: false },
            "New host facts can alert, using the team root when no participant is known");
        center.ClearCompletedCommand.Execute(null);
        center.SyncTeamInbox([update]);
        checks.Check(center.TotalCount == 0 && center.LatestPrompt is null, "A reconnect does not resurrect cleared notifications");
        using var reopened = new NotificationCenterViewModel(prefs);
        reopened.SyncTeamInbox([update]);
        checks.Check(reopened.TotalCount == 4 && reopened.LatestPrompt is null && reopened.Items.All(i => !i.IsProactive),
            "Reopening a window rehydrates history silently even under the Always notification policy");
    }

    private static void CheckPublicationPrompts(Checks checks)
    {
        using var center = new NotificationCenterViewModel(new NotificationPreferencesViewModel());
        center.SetWindowFocused(false);
        var request = new TeamNotice("check", "host", "human", "review generation", "publish_check", Now,
            Refs: ["team", "old", "sealed", Child]);
        var invalid = request with { Id = "invalid", Refs = ["team", "old", "sealed", Root] };
        var other = request with { Id = "internal", To = Child };
        var review = new TeamNotice("review", "host", "human", "complete", "review", Now);
        var history = Snapshot(request, invalid, other, review);
        center.SyncTeamInbox([history]);
        checks.Check(center.TotalCount == 4 && center.PendingActionCount == 1 && center.Items.Count(i => i.IsProactive) == 1 &&
            center.LatestPrompt is { SessionId: Child, RequiresAction: true, IsToolApproval: false },
            "Only a valid human-directed host publication check prompts on hydration, not historical facts or malformed checks");
        center.SyncTeamInbox([Snapshot(invalid, other, review)]);
        checks.Check(center.PendingActionCount == 0 && center.LatestPrompt is null,
            "When the publication check is resolved its pending human prompt clears");
    }

    private static void CheckPending(Checks checks)
    {
        var ask = new TeamNotice("call", Child, "human", "question", "ask", Now, ReceiptId: "first");
        var approval = new TeamNotice("approval", Child, "human", "approve", "approval", Now.AddSeconds(1));
        var report = new TeamNotice("report", Child, Root, "done", "result", Now.AddSeconds(2));
        var snapshot = Snapshot(ask, approval, report);
        using var center = new NotificationCenterViewModel(new NotificationPreferencesViewModel());
        center.SetWindowFocused(false);
        center.SyncTeamInbox([snapshot]);
        checks.Check(center.PendingActionCount == 2 && center.Items.Count(i => i.IsProactive) == 2 &&
            center.LatestPrompt?.Message == approval.Body, "Unresolved human questions and approvals still prompt ahead of historical reports");
        center.DismissPromptCommand.Execute(null);
        center.SyncTeamInbox([snapshot]);
        checks.Check(center.LatestPrompt is null, "Replaying a pending inbox does not repeat an acknowledged prompt");
        var next = ask with { ReceiptId = "second", Body = "another question" };
        center.SyncTeamInbox([Snapshot(next, report)]);
        checks.Check(center.PendingActionCount == 1 && center.LatestPrompt?.Message == next.Body &&
            center.Items.Count(i => i.IsApproval && !i.RequiresAction && i.IsRead) == 2,
            "Resolved requests clear and a reused call ID with a new receipt can alert again");
        using var muted = new NotificationCenterViewModel(new NotificationPreferencesViewModel { NotifyApprovals = false });
        muted.SetWindowFocused(false);
        muted.SyncTeamInbox([snapshot]);
        checks.Check(muted.LatestPrompt is null && muted.PendingActionCount == 2, "Muted pending items stay visible but silent");
        muted.SyncTeamInbox([Snapshot(report, report with { Id = "new", Body = "new report" })]);
        checks.Check(muted.PendingActionCount == 0 && muted.LatestPrompt?.Message == "new report",
            "A new result arriving after the initial snapshot follows the usual completion policy");
    }
}
