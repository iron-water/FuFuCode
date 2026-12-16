using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmenWaitDeadlineTests
{
    public static async Task RunAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = guard.Token;
        Task<TeamResult> Run(TeamCommand command) => fixture.Runtime.Hub.Teams.ExecuteAsync(command, null, token);
        TeamMember Current(string id) => fixture.Runtime.Hub.Teams.Binding(id)!;
        string root;
        TeamSnapshot team;
        await using (var client = await fixture.ConnectAsync("wait-deadlines"))
        {
            root = (await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"))).Id;
            team = (await Run(new("summon", MemberId: root, Goal: "deadline test", Tasks:
                [new("one", "timed", "shared_ro"), new("two", "untimed", "shared_ro"), new("three", "stop", "shared_ro")]))).Teams.Single();
            await Run(new("wait", team.Id));
        }
        string Child(string name) => team.Members.Single(m => m.Name == name).Id;
        var timed = Child("timed");
        var untimed = Child("untimed");
        var stopped = Child("stop");
        await fixture.RestartAsync(); // Bind the originating session as a full member with msg.

        // One real tool call per response. The target asks a human, so it stays suspended
        // without a held socket, sleeps in a fake model, or a turn slot across restart.
        async Task<TeamMember> Suspend(string id, string name, object arguments)
        {
            var before = Current(id).SettledThrough;
            fixture.Model.ToolCalls.Enqueue((name, JsonSerializer.Serialize(arguments)));
            await Run(new("send", team.Id, id, Body: "perform " + name));
            while (true)
            {
                var member = Current(id);
                if (member.SettledThrough > before && member is { State: "suspended", WaitCall: not null }) return member;
                if (member.State is "failed" or "canceled" || member.SettledThrough > before && member.State == "idle")
                    throw new CheckFailed($"{name} did not suspend: {member.State}, {member.Result}");
                await Task.Delay(10, token);
            }
        }

        async Task<KernelEvent> Receipt(TeamMember waiting)
        {
            var (live, pin) = await fixture.Runtime.Hub.AcquireAsync(waiting.Id, token);
            using (pin)
            {
                var history = ((NativeCSharpChatSession)live.Session.Chat).KernelEvents.Read();
                var call = history.Single(e => e.Kind == "suspended" && e.Call?.Id == waiting.WaitCall);
                var receipt = history.Single(e => e.Kind == "resumed" && e.Call?.Id == waiting.WaitCall);
                check.Check(call.BatchId != null && receipt.BatchId == call.BatchId, "one K1 receipt for the original batch");
                if (receipt.Inbound is { } input)
                    check.Check(input.Delivery == InboundDelivery.Reply && input.InReplyTo == waiting.WaitCall &&
                        input.BatchId == call.BatchId && history.Count(e => e.ConsumedInboundId == input.Id) == 1,
                        "reply consumed exactly once, not a replacement prompt");
                return receipt;
            }
        }

        var target = await Suspend(root, "msg", new { action = "ask", memberId = "human", body = "hold target" });
        var open = await Suspend(untimed, "team", new { action = "wait", memberId = root });
        check.Check(open.WaitDeadline == null && target.WaitDeadline == null, "omitted wait timeout and ask have no deadline");
        var canceled = await Suspend(stopped, "team", new { action = "wait", memberId = root, timeoutSeconds = 1 });
        await Run(new("stop", team.Id, stopped));
        var timedWait = await Suspend(timed, "team", new { action = "wait", memberId = root, timeoutSeconds = 1 });
        await Run(new("wait", team.Id, timed));
        check.Check(timedWait.WaitDeadline <= DateTimeOffset.UtcNow && Current(timed) is
            { State: "idle", WaitCall: null, WaitingFor: null, WaitDeadline: null }, "deadline wakes only the waiter");
        check.Check((await Receipt(timedWait)).Inbound is { Authority: InboundAuthority.Host, From: "host" } timeout &&
            timeout.Body.Contains("超时") && timeout.Body.Contains(root), "explicit host timeout for the requested member");
        check.Check(Current(stopped) is { State: "canceled", WaitCall: null, WaitDeadline: null } &&
            (await Receipt(canceled)) is { Inbound: null, Result.Success: false }, "stop beats the timer without a late reply");
        check.Check(Current(root).WaitCall == target.WaitCall && Current(untimed).WaitCall == open.WaitCall,
            "timeout neither stops the target nor releases an unrelated waiter");

        await Run(new("lifetime", team.Id, Body: "suspend"));
        var owner = new object();
        const string window = "wait-window";
        await fixture.Runtime.Hub.Teams.Hooks.SubscribeAsync(owner, window, root, true);
        var paused = await Suspend(timed, "team", new { action = "wait", memberId = root, timeoutSeconds = 2 });
        await fixture.Runtime.Hub.Teams.Hooks.DisconnectAsync(owner, window);
        var requests = fixture.Model.StreamingRequests;
        await fixture.RestartAsync();
        var remaining = paused.WaitDeadline!.Value - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromMilliseconds(50), token);
        check.Check(Current(timed).WaitDeadline == paused.WaitDeadline && Current(timed).WaitCall == paused.WaitCall &&
            fixture.Model.StreamingRequests == requests, "closed window preserves the absolute deadline and blocks recovery");
        await fixture.Runtime.Hub.Teams.Hooks.SubscribeAsync(new object(), window, root, true);
        await Run(new("wait", team.Id, timed));
        check.Check((await Receipt(paused)).Inbound?.Body.Contains("超时") == true && fixture.Model.StreamingRequests == requests + 1,
            "overdue wait resumes once after reopening, without resubmitting the old task");

        var normal = await Suspend(timed, "team", new { action = "wait", memberId = root, timeoutSeconds = int.MaxValue });
        await Run(new("reply", team.Id, root, Body: "done", InReplyTo: target.WaitCall));
        await Run(new("wait", team.Id));
        foreach (var waiting in new[] { open, normal })
            check.Check(Current(waiting.Id).WaitDeadline == null && (await Receipt(waiting)).Inbound?.Body.Contains("Hello world") == true,
                "target completion wins for an unlimited wait and a wait longer than the platform timer range");
        // Keep a real child stream open until the wait-all dependency is durable. Let stop win
        // the journal transition, then release the in-flight response while cancellation settles.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = release.Task;
        TeamMember all;
        try
        {
            await Run(new("send", team.Id, untimed, Body: "hold this stream"));
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            all = await Suspend(root, "team", new { action = "wait", timeoutSeconds = 60 });
            var stop = Run(new("stop", team.Id, untimed));
            while (Current(untimed).State != "canceled")
            {
                if (stop.IsCompleted) await stop;
                await Task.Delay(10, token);
            }
            release.TrySetResult();
            await stop;
        }
        finally
        {
            fixture.Model.Hold = null;
            release.TrySetResult();
        }
        await Run(new("wait", team.Id, root));
        check.Check(Current(root).WaitDeadline == null && (await Receipt(all)).Inbound?.Body.Contains($"({untimed}) · canceled") == true,
            "wait-all gets the stopping target's terminal state, not a second timeout");
        _ = await Receipt(timedWait);
        _ = await Receipt(paused);

        // The final active member can have settled by the time the last-window callback runs.
        var runtime = fixture.Runtime.Hub.Teams;
        await runtime.SetLifetimeAsync(team.Id, "suspend");
        check.Check(runtime.HasWindowBarrier(team.Id) && runtime.List().Single().Members.All(m => m.State != "suspended"),
            "window barrier may outlive the final turn");
        await Run(new("lifetime", team.Id, Body: "finish"));
        check.Check(!runtime.HasWindowBarrier(team.Id), "switching to finish releases the barrier even on an idle team");
    }
}
