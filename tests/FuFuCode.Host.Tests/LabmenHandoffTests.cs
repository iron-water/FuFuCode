using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenHandoffTests
{
    private static async Task<TeamSnapshot> UntilAsync(Fixture fixture, Func<TeamSnapshot, bool> predicate, CancellationToken ct)
    {
        while (true)
        {
            var (snapshot, changed) = fixture.Runtime.Hub.Teams.CaptureTeamWatch();
            var team = snapshot.Teams.Single();
            if (predicate(team)) return team;
            await changed.WaitAsync(ct);
        }
    }

    public static async Task ActivityAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var client = await fixture.ConnectAsync("team-activity");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), ct);
        var runtime = fixture.Runtime.Hub.Teams;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Hold = hold.Task;
        fixture.Model.Chunks = ["first-private-chunk", "done"];
        string teamId;
        try
        {
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "stream", Workspace: "shared_ro"), ct)).Teams.Single();
            teamId = team.Id;
            var child = team.Members.Single(m => m.OperatorId == root.Id).Id;
            await fixture.Model.FirstChunkSent.Task.WaitAsync(ct);
            var live = await UntilAsync(fixture, t => t.Members.Single(m => m.Id == child).Activity == "生成回复", ct);
            var durable = runtime.List().Single();
            var status = (await client.TeamAsync(new("status", team.Id), ct)).Teams.Single();
            check.Check(status.Members.Single(m => m.Id == child).Activity == "生成回复" &&
                durable.Members.All(m => m.Activity == null) && durable.Updated == live.Updated &&
                durable.Bill.Messages == status.Bill.Messages && durable.Updated == status.Updated,
                "watch and direct status show only the live phase; the journal and bill did not change");
            var first = runtime.CaptureTeamWatch();
            var second = runtime.CaptureTeamWatch();
            runtime.NotifyTeamWatch();
            await Task.WhenAll(first.Changed, second.Changed).WaitAsync(ct);
            check.Check(runtime.List().Single().Updated == durable.Updated, "phase-only invalidation notifies every observer without a team event");
        }
        finally { fixture.Model.Hold = null; hold.TrySetResult(); }
        var finished = (await client.TeamAsync(new("wait", teamId), ct)).Teams.Single();
        check.Check(finished.Members.All(m => m.Activity == null), "idle members do not retain the last live phase");
    }

    public static async Task ReplyExpiryAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var client = await fixture.ConnectAsync("reply-expiry");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), ct);
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "siblings",
            Tasks: [new("ask", "left", "shared_ro"), new("answer", "right", "shared_ro")]), ct)).Teams.Single();
        var left = team.Members.Single(m => m.Name == "left").Id;
        var right = team.Members.Single(m => m.Name == "right").Id;
        await client.TeamAsync(new("wait", team.Id), ct);
        var intro = (await client.TeamAsync(new("connect", team.Id, left, OtherId: right, TimeoutSeconds: 3), ct)).Teams.Single();
        var expires = intro.Edges.Single(e => e.Kind == "introduction").Expires!.Value;
        fixture.Model.ToolCalls.Enqueue(("msg", JsonSerializer.Serialize(new { action = "ask", memberId = right, body = "unanswered" })));
        await client.TeamAsync(new("send", team.Id, left, Body: "ask sibling"), ct);
        var stuck = await UntilAsync(fixture, t => t.Inbox.Any(n => n.Delivery == "ask" && n.From == left), ct);
        var question = stuck.Inbox.Single(n => n.Delivery == "ask");
        // No input, stop, or status polling is needed after the only reply route expires.
        var done = await UntilAsync(fixture, t => t.Members.All(m => m.State == "idle") && !t.Inbox.Any(n => n.Delivery == "ask"), ct);
        var (session, pin) = await fixture.Runtime.Hub.AcquireAsync(left, ct);
        using (pin)
        {
            var log = (KernelEventLog)((NativeCSharpChatSession)session.Session.Chat).KernelEvents;
            check.Check(done.Updated >= expires && log.PendingSuspensions.Count == 0 &&
                log.Read().Count(e => e.Kind == "resumed" && e.Inbound?.From == "host" && e.Inbound.InReplyTo == question.Id &&
                    e.Inbound.Body.Contains("答复连接已失效", StringComparison.Ordinal)) == 1,
                "expired introduction closes just the unanswered call without stopping either sibling");
        }
    }

    public static async Task BlockedReplayAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        string id, root, child;
        TeamNotice question;
        int baseline;
        await using (var client = await fixture.ConnectAsync("blocked-replay-create"))
        {
            root = (await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), ct)).Id;
            var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "seed", Workspace: "shared_ro"), ct)).Teams.Single();
            id = team.Id;
            child = team.Members.Single(m => m.OperatorId == root).Id;
            await client.TeamAsync(new("wait", id), ct);
            fixture.Model.ToolCalls.Enqueue(("msg", """{"action":"ask","memberId":"human","body":"blocked at restart"}"""));
            await client.TeamAsync(new("send", id, root, Body: "ask human"), ct);
            var blocked = await UntilAsync(fixture, t => t.Members.Single(m => m.Id == root) is
                { State: "suspended", WaitCall: not null, SettledThrough: > 0 }, ct);
            question = blocked.Inbox.Single(n => n.Delivery == "ask");
            while (fixture.Runtime.Hub.AnyBusy) await Task.Delay(10, ct);
            var session = fixture.Runtime.Hub.FindLive(root)!;
            // Crash window A: the member accepted the first message but the sending journal has
            // no receipt. Window B: the second intent has not even reached the member log.
            var native = (NativeCSharpChatSession)session.Session.Chat;
            check.Check(!native.ReceiveInbound(new("accepted", child, "first", Delivery: InboundDelivery.Followup)),
                "K1 remains blocked when a message arrives");
            baseline = fixture.Runtime.Hub.Teams.List().Single().Bill.Messages;
        }
        var requests = fixture.Model.StreamingRequests;
        await fixture.RestartAsync(() =>
        {
            using var store = new TeamStore(fixture.Layout.Root);
            foreach (var (key, body) in new[] { ("accepted", "first"), ("unsent", "second") })
                store.Append(id, "intent", store.Get(id)! with { Updated = DateTimeOffset.UtcNow },
                    new(key, child, root, body, "followup", DateTimeOffset.UtcNow));
        });
        await using var reopened = await fixture.ConnectAsync("blocked-replay-inspect");
        var replayed = await UntilAsync(fixture, t => t.Bill.Messages >= baseline + 2, ct);
        check.Check(replayed.Bill.Messages == baseline + 2 && replayed.Members.Single(m => m.Id == root).WaitCall == question.Id &&
            requests == fixture.Model.StreamingRequests, "recovery repairs both receipts without starting a turn");
        var runtime = fixture.Runtime.Hub.Teams;
        await reopened.TeamAsync(new("lifetime", id, Body: "suspend"), ct);
        await runtime.SetLifetimeAsync(id, "suspend");
        await reopened.TeamAsync(new("reply", id, root, Body: "answer-once", InReplyTo: question.DeliveryId), ct);
        await reopened.TeamAsync(new("send", id, child, Body: "new-work"), ct);
        check.Check(runtime.List().Single().Members.All(m => m.State == "suspended") && requests == fixture.Model.StreamingRequests,
            "neither the inbox answer nor a message to an idle member may bypass the last-window barrier");
        await fixture.RestartAsync();
        await using var final = await fixture.ConnectAsync("blocked-replay-resume");
        await final.TeamAsync(new("lifetime", id, Body: "finish"), ct);
        await final.TeamAsync(new("wait", id, root), ct);
        await final.TeamAsync(new("wait", id, child), ct);
        var (loaded, pin) = await fixture.Runtime.Hub.AcquireAsync(root, ct);
        using (pin)
        {
            var events = ((NativeCSharpChatSession)loaded.Session.Chat).KernelEvents.Read();
            foreach (var key in new[] { "accepted", "unsent" })
                check.Check(events.Count(e => e.Inbound?.Id == key) == 1 && events.Count(e => e.ConsumedInboundId == key) == 1,
                    $"{key} queued and consumed once across two restarts");
            check.Check(events.Count(e => e.Kind == "resumed" && e.Inbound?.Body == "answer-once") == 1 &&
                fixture.Model.StreamingRequests == requests + 2, "one real answer and two resumed members, no replayed prompt");
        }
    }

    public static async Task AsyncQuestionAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var client = await fixture.ConnectAsync("nonblocking-question");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), ct);
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "helper", Workspace: "shared_ro"), ct)).Teams.Single();
        var child = team.Members.Single(m => m.OperatorId != null).Id;
        await client.TeamAsync(new("wait", team.Id), ct);
        fixture.Model.ToolCalls.Enqueue(("msg", JsonSerializer.Serialize(new { action = "ask", memberId = child, body = "async-q", blocking = false })));
        await client.TeamAsync(new("send", team.Id, root.Id, Body: "ask in parallel"), ct);
        var idle = await UntilAsync(fixture, t => t.Members.All(m => m.State == "idle") && t.Inbox.Any(n => n.Delivery == "ask"), ct);
        var question = idle.Inbox.Single(n => n.Delivery == "ask");
        check.Check(question.ReceiptId != null && fixture.Model.Requests.Any(r => r.Contains(question.ReceiptId, StringComparison.Ordinal) &&
            r.Contains("inReplyTo=", StringComparison.Ordinal)), "recipient sees a real question and the host receipt to reply to");
        fixture.Model.ToolCalls.Enqueue(("msg", """{"action":"ask","memberId":"human","body":"another call"}"""));
        await client.TeamAsync(new("send", team.Id, root.Id, Body: "wait for human too"), ct);
        var blocked = await UntilAsync(fixture, t => t.Inbox.Count(n => n.Delivery == "ask") == 2 &&
            t.Members.Single(m => m.Id == root.Id).State == "suspended", ct);
        var other = blocked.Inbox.Single(n => n.To == "human" && n.Delivery == "ask");
        var count = fixture.Model.StreamingRequests;
        await client.TeamAsync(new("stop", team.Id, child), ct);
        var (session, pin) = await fixture.Runtime.Hub.AcquireAsync(root.Id, ct);
        using (pin)
        {
            var log = (KernelEventLog)((NativeCSharpChatSession)session.Session.Chat).KernelEvents;
            while (!log.Read().Any(e => e.Inbound?.InReplyTo == question.Id)) await Task.Delay(10, ct);
            check.Check(log.IsBlocked && log.PendingSuspensions.Single().Call?.Id == other.Id && count == fixture.Model.StreamingRequests,
                "a stopped recipient retires the nonblocking call only, without waking the blocked sender");
            await client.TeamAsync(new("reply", team.Id, root.Id, Body: "continue", InReplyTo: other.DeliveryId), ct);
            var done = (await client.TeamAsync(new("wait", team.Id, root.Id), ct)).Teams.Single();
            check.Check(!done.Inbox.Any(n => n.Delivery == "ask") && log.PendingSuspensions.Count == 0 &&
                log.Read().Count(e => e.Kind == "resumed" && e.Inbound?.From == "host" && e.Inbound.InReplyTo == question.Id) == 1,
                "one host cancellation reply and no dangling question");
        }
    }
}
