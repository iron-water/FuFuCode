using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class TeamClientTests
{
    public static async Task StreamAndReconnectAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var checks = new Checks();
        var options = fixture.RemoteOptions("team-window");
        await using var teams = new RemoteTeamClient(options);
        await using var updates = teams.WatchAsync(token).GetAsyncEnumerator();
        checks.Check(await updates.MoveNextAsync() && updates.Current.Teams.Length == 0,
            "a team feed publishes an initial snapshot without an active conversation");

        string first, second;
        await using (var local = await fixture.ConnectAsync(options.ClientName))
        {
            first = (await fixture.CreateSessionAsync(local)).Id;
            second = (await fixture.CreateSessionAsync(local)).Id;
            var hooks = fixture.Runtime.Hub.Teams.Hooks;
            await using var retained = await RemoteSession.OpenAsync(options, first, token);
            checks.Check(!hooks.HasInteractiveSubscriber(first), "retained and observing sessions are not interactive");
            await StaleTransportsAsync(fixture, checks, first, second, token);
            await teams.SetConversationHookAsync(first, token);
            await teams.SetConversationHookAsync(second, token);
            checks.Check(!hooks.HasInteractiveSubscriber(first) && hooks.HasInteractiveSubscriber(second),
                "the old session may stay open after a hook transfer");
            await checks.ThrowsAsync<HostRequestException>(() => teams.SetConversationHookAsync("missing", token),
                "invalid conversation target rejected before detaching the active hook");
            await using var other = new RemoteTeamClient(options);
            await other.SetConversationHookAsync(first, token);
            checks.Check(hooks.HasInteractiveSubscriber(first) && hooks.HasInteractiveSubscriber(second),
                "two windows with the same hello label have independent hooks");
            await other.SetConversationHookAsync(null, token);
            checks.Check(!hooks.HasInteractiveSubscriber(first) && hooks.HasInteractiveSubscriber(second),
                "explicitly closing one conversation does not detach another window");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await checks.ThrowsAsync<OperationCanceledException>(() => teams.SetConversationHookAsync(first, canceled.Token),
                "a pre-canceled switch cannot replace the confirmed conversation");
        }

        await fixture.RestartAsync();
        checks.Check(await updates.MoveNextAsync() && updates.Current.Teams.Length == 0 &&
            fixture.Runtime.Hub.Teams.Hooks.HasInteractiveSubscriber(second),
            "reconnect restores the visible conversation before publishing the replacement snapshot");
        // Publish a new target while the host is unavailable. A rejected target must not wedge
        // the replacement projection or forget the last confirmed conversation.
        Task? rejected = null;
        await fixture.RestartAsync(() => { rejected = teams.SetConversationHookAsync("missing-during-restart", token); });
        try { await rejected!; }
        catch (Exception e) when (e is HostUnavailableException or HostRequestException) { }
        checks.Check(await updates.MoveNextAsync() && updates.Current.Teams.Length == 0 &&
            fixture.Runtime.Hub.Teams.Hooks.HasInteractiveSubscriber(second),
            "a rejected switch during reconnect restores the previous hook and does not poison the feed");

        await using var writer = await fixture.ConnectAsync("team-writer");
        var teamId = await TopologyAsync(fixture, checks, teams, second, token);
        var posted = await writer.TeamAsync(new("post", teamId, Title: "changed by another connection", Body: "detail"), token);
        var entry = posted.Entry!;
        TeamSnapshot? observed = null;
        while (await updates.MoveNextAsync())
        {
            observed = updates.Current.Teams.FirstOrDefault(t => t.Id == teamId && t.Board.Any(e => e.Id == entry.Id));
            if (observed != null) break;
        }
        checks.Check(observed != null && observed.Board.Single(e => e.Id == entry.Id).Body == null,
            "a change from a second socket arrives without polling and respects the board projection");
        checks.Equal("detail", (await teams.TeamAsync(new("read", teamId, Id: entry.Id), token)).Entry?.Body,
            "the same connection handles commands while streaming");
        await teams.SetConversationHookAsync(null, token);
        checks.Check(!fixture.Runtime.Hub.Teams.Hooks.HasInteractiveSubscriber(second),
            "the projection remains subscribed without keeping the conversation alive");
    }

    private static async Task StaleTransportsAsync(Fixture fixture, Checks checks, string first, string second, CancellationToken token)
    {
        var hooks = fixture.Runtime.Hub.Teams.Hooks;
        var id = Guid.NewGuid();
        await using var delayed = await fixture.ConnectAsync("not-yet-bound");
        await using var old = await fixture.ConnectAsync("old-transport");
        await using var fresh = await fixture.ConnectAsync("new-transport");
        Task Change(FumoHostClient client, string? session) =>
            client.RequestAsync(HostProtocol.Ops.TeamHook, new HostTeamHookArgs(id, session), token);
        await Change(old, first);
        await Change(fresh, second);
        await checks.ThrowsAsync<HostRequestException>(() => Change(delayed, first),
            "the older socket's first hook cannot displace a newer transport");
        await checks.ThrowsAsync<HostRequestException>(() => Change(old, second),
            "an expired owner cannot reclaim the replacement's session");
        await Change(old, null);
        checks.Check(!hooks.HasInteractiveSubscriber(first) && hooks.HasInteractiveSubscriber(second),
            "late moves and releases leave the replacement bound to the right conversation");
        await Change(fresh, null);
        await checks.ThrowsAsync<HostRequestException>(() => Change(old, first),
            "a late old hook is still rejected after an explicit release");
        checks.Check(!hooks.HasInteractiveSubscriber(first) && !hooks.HasInteractiveSubscriber(second),
            "no stale hook survives release of the actual window");
    }

    private static async Task<string> TopologyAsync(Fixture fixture, Checks checks, RemoteTeamClient teams, string root,
        CancellationToken token)
    {
        var hooks = fixture.Runtime.Hub.Teams.Hooks;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold.Task;
        TeamSnapshot created;
        Task<TeamResult> wait;
        try
        {
            // A topology/overlay refresh is not a conversation release. A pure observer shares
            // neither a conversation nor the window's hook, even when reading the same team.
            await teams.SetConversationHookAsync(root, token);
            await teams.TeamAsync(new("list"), token);
            created = (await teams.TeamAsync(new("summon", MemberId: root, Goal: "stream-test"), token)).Teams.Single();
            var child = created.Members.Single(m => m.OperatorId == root).Id;
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            wait = teams.TeamAsync(new("wait", created.Id), token);
            await using (var observer = new RemoteTeamClient(fixture.RemoteOptions("topology-only")))
            {
                await using var snapshot = observer.WatchAsync(token).GetAsyncEnumerator();
                checks.Check(await snapshot.MoveNextAsync() && snapshot.Current.Teams.Single().Id == created.Id,
                    "a pure topology window can observe a running team");
                await observer.TeamAsync(new("observe", created.Id, child), token);
                checks.Check(!created.Headless && hooks.HasInteractiveSubscriber(root) && !hooks.HasInteractiveSubscriber(child),
                    "topology summon retains the real origin; observing a member creates no hook");
            }
            await teams.SetConversationHookAsync(child, token);
            await teams.SetConversationHookAsync(root, token);
            var current = (await teams.TeamAsync(new("status", created.Id), token)).Teams.Single();
            checks.Check(!wait.IsCompleted && hooks.HasInteractiveSubscriber(root) && !hooks.HasInteractiveSubscriber(child) &&
                current.Members.Single(m => m.Id == child).State == "running",
                "following teammates and returning during wait do not trigger last-window cancellation");
        }
        finally { hold.TrySetResult(); }
        await wait;
        return created.Id;
    }

    public static async Task ExternalChannelAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var checks = new Checks();
        await using var external = await fixture.ConnectAsync("app:human");
        await external.TeamExternalAsync(new("list"));
        var trust = new HostProjectTrustArgs(fixture.ProjectDirectory, ProjectTrustDecision.Trust);
        await checks.ThrowsAsync<HostRequestException>(() => external.RequestAsync(HostProtocol.Ops.ProjectTrust, trust),
            "MCP cannot decide project trust");
        await checks.ThrowsAsync<HostRequestException>(() => external.RequestAsync(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true)), "MCP cannot decide trust by creating an origin");
        await checks.ThrowsAsync<HostRequestException>(() => external.TeamExternalAsync(new("list", Policy: new(Reset: true))),
            "a permitted request cannot carry an external policy override");
        foreach (var action in new[] { "reply", "approve", "policy", "publish", "delete", "connect", "post" })
        {
            var error = await checks.CapturesAsync<HostRequestException>(() => external.TeamExternalAsync(new(action)));
            checks.Check(error?.Error.Contains("不向外部操作者开放", StringComparison.Ordinal) == true,
                "external action denied before looking up the team: " + action);
        }
        await checks.ThrowsAsync<HostRequestException>(() => external.TeamAsync(new("list")),
            "a human-looking display name cannot promote an external connection to the local operator channel");
        await checks.ThrowsAsync<HostRequestException>(() => external.RequestAsync(HostProtocol.Ops.TeamSubscribe, null),
            "an external operator cannot subscribe to the local inbox");
        await checks.ThrowsAsync<HostRequestException>(() => external.RequestAsync(HostProtocol.Ops.TeamHook,
            new HostTeamHookArgs(Guid.NewGuid(), null)), "a hook cannot convert an external operator into a window");
        await using var local = await fixture.ConnectAsync("app:human");
        var trusted = await local.RequestAsync<ProjectTrustStatus>(HostProtocol.Ops.ProjectTrust, trust);
        checks.Check(trusted.Decision == ProjectTrustDecision.Trust && trusted.ProjectPath == fixture.ProjectDirectory,
            "project trust can be decided before opening any conversation");
        var denied = await local.RequestAsync<ProjectTrustStatus>(HostProtocol.Ops.ProjectTrust,
            trust with { Decision = ProjectTrustDecision.DoNotTrust });
        checks.Check(denied.Decision == ProjectTrustDecision.DoNotTrust && fixture.Runtime.Status().Sessions.Count == 0,
            "changing project trust does not create a session");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var ordinary = await fixture.CreateSessionAsync(local);
        await checks.ThrowsAsync<HostRequestException>(() => external.TeamExternalAsync(new("summon", MemberId: ordinary.Id,
            Goal: "unrelated conversation"), token), "an external connection cannot appropriate an arbitrary unbound conversation");
        var own = await external.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create, new HostCreateArgs(fixture.ProjectDirectory), token);
        var team = (await external.TeamExternalAsync(new("summon", MemberId: own.Id, Goal: "external origin",
            Tasks: [new("ordinary child", Workspace: "none")]), token)).Teams.Single();
        var child = team.Members.Single(m => m.OperatorId == own.Id);
        checks.Check(team.Headless && team.Inbox.Length == 0 && team.Members.All(m => m.Policy == null && m.PolicyCeiling == null &&
            m.PolicyPrefill == null && m.Project == null && m.Identity == null && m.OutputSchema == null && m.Tools == null),
            "external projections omit host authorization, workspace and local inbox details");
        await external.TeamExternalAsync(new("wait", team.Id), token);
        await using var another = await fixture.ConnectAsync("external-observer");
        await checks.ThrowsAsync<HostRequestException>(() => another.TeamExternalAsync(new("send", team.Id, child.Id, Body: "before attach"), token),
            "a second connection must first attach");
        await another.TeamExternalAsync(new("attach", team.Id), token);
        await another.TeamExternalAsync(new("send", team.Id, child.Id, Body: "after attach"), token);
        await another.TeamExternalAsync(new("wait", team.Id), token);
        var (worker, pin) = await fixture.Runtime.Hub.AcquireAsync(child.Id, token);
        using (pin)
        {
            var log = ((NativeCSharpChatSession)worker.Session.Chat).KernelEvents;
            checks.Check(log.Read().Single(e => e.Inbound?.Body == "after attach").Inbound is
                { From: "mcp", Authority: InboundAuthority.Operator, Delivery: InboundDelivery.Followup } &&
                !log.Read().Any(e => e.Inbound?.Body == "before attach"),
                "only an attached external operator can direct the child; it never becomes the human or root");
        }
        var first = await local.RequestAsync<HostTeamSubscription>(HostProtocol.Ops.TeamSubscribe, null);
        await local.RequestAsync(HostProtocol.Ops.TeamUnsubscribe, null);
        var second = await local.RequestAsync<HostTeamSubscription>(HostProtocol.Ops.TeamSubscribe, null);
        checks.Check(first.Epoch != second.Epoch && first.Seq == 0 && second.Seq == 0,
            "new subscriptions never inherit stale frame sequences");
    }
}
