using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenRetirementTests
{
    internal static Task DeleteAfterStopAsync() => DeleteAfterStopAsync(new Checks());
    internal static Task WaitAndCloseWindowAsync() => WaitAndCloseWindowAsync(new Checks());
    internal static Task RootRemainsReusableAsync() => RootRemainsReusableAfterInterruptStopFailureAndLegacyReplayAsync(new Checks());

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(10, token);
    }

    private static Task<HostSessionInfo> CreateAsync(Fixture fixture, FumoHostClient client, CancellationToken token) =>
        client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), token);

    private static NativeCSharpChatSession Chat(Fixture fixture, string id) =>
        (NativeCSharpChatSession)fixture.Runtime.Hub.FindLive(id)!.Session.Chat;

    private static bool HasWorkspace(string request)
    {
        using var doc = JsonDocument.Parse(request);
        return doc.RootElement.GetProperty("tools").EnumerateArray().Any(t =>
            t.TryGetProperty("function", out var tool) && tool.GetProperty("name").GetString() == "workspace");
    }

    private static async Task DeleteAfterStopAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var source = Path.Combine(fixture.ProjectDirectory, "user.txt");
        File.WriteAllText(source, "original");
        string root, attached, shared, fork, id, privateDir;
        await using (var client = await fixture.ConnectAsync("retirement-create"))
        {
            root = (await CreateAsync(fixture, client, token)).Id;
            attached = (await CreateAsync(fixture, client, token)).Id;
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(attached, "pre-existing history"), token);
            await UntilAsync(() => !fixture.Runtime.Hub.AnyBusy, token);
            var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "shared worker", Workspace: "shared_rw"), token)).Teams.Single();
            id = team.Id;
            shared = team.Members.Single(m => m.OperatorId == root).Id;
            await client.TeamAsync(new("wait", id), token);
            checks.Check(!HasWorkspace(fixture.Model.Requests.Last()), "shared member has no implicit shared rollback grant");

            // Put an attach between two summons: replay must not attribute all children to the last summon.
            await client.TeamAsync(new("attach", id, attached), token);
            fixture.Model.ToolCalls.Enqueue(("write_file", """{"path":"private.txt","content":"unpublished"}"""));
            team = (await client.TeamAsync(new("summon", id, root, Goal: "private worker", Workspace: "fork"), token)).Teams.Single();
            fork = team.Members.Single(m => m.Workspace == "fork").Id;
            team = (await client.TeamAsync(new("wait", id), token)).Teams.Single();
            privateDir = Chat(fixture, fork).Host!.Workspace;
            checks.Check(team.Members.All(m => m.State == "idle") && File.Exists(Path.Combine(privateDir, "private.txt")) &&
                !File.Exists(Path.Combine(fixture.ProjectDirectory, "private.txt")), "unpublished edit exists only in the isolated member view");
            await UntilAsync(() => !fixture.Runtime.Hub.AnyBusy, token);
            await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("delete", id, shared), token),
                "delete rejects a member ID even when the entire team is idle");
        }

        await fixture.RestartAsync();
        await using (var client = await fixture.ConnectAsync("retirement-reload"))
        {
            var hub = fixture.Runtime.Hub;
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Model.ResetFirstChunk();
            fixture.Model.Hold = hold.Task;
            try
            {
                // This turn starts outside the team router. The live hub, not just the journal, must veto deletion.
                await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "root after reload"), token);
                await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
                checks.Check(HasWorkspace(fixture.Model.Requests.Last()), "reloaded operator still advertises workspace to the model");
                await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("delete", id), token),
                    "a busy root prevents retirement");
                checks.Check(hub.FindLive(root)!.State.Busy, "refused retirement does not interrupt the root turn");
            }
            finally { hold.TrySetResult(); }
            await UntilAsync(() => !hub.AnyBusy, token);

            fixture.Model.ToolCalls.Enqueue(("msg", $$$"""{"action":"ask","memberId":"{{{root}}}","body":"pending question"}"""));
            await client.TeamAsync(new("send", id, shared, Body: "ask operator"), token);
            await UntilAsync(() => hub.Teams.List().Single().Members.Single(m => m.Id == shared).WaitCall != null, token);
            var log = (KernelEventLog)Chat(fixture, shared).KernelEvents;
            await UntilAsync(() => log.IsBlocked && !hub.AnyBusy &&
                hub.Teams.List().Single().Members.Single(m => m.Id == root).State == "idle", token);
            var call = log.PendingSuspensions.Single().Call!.Id;
            await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("delete", id), token),
                "an unanswered K1 call prevents retirement even with no busy sessions");
            var pending = (await client.TeamAsync(new("status", id), token)).Teams.Single();
            checks.Check(log.IsBlocked && pending.Inbox.Any(n => n.From == shared && n.Id == call && n.Delivery == "ask"),
                "refused retirement preserves the exact pending question");
            var stopped = (await client.TeamAsync(new("stop", id, shared), token)).Teams.Single();
            checks.Check(!log.IsBlocked && stopped.Members.Single(m => m.Id == shared).State == "canceled" &&
                !stopped.Inbox.Any(n => n.Id == call), "explicit stop releases the K1 call and removes the unanswered question");

            File.WriteAllText(source, "user edit after fork");
            var childFiles = new[] { shared, fork }.Select(key => hub.Manager.Metadata.GetSession(key).FilePath).ToArray();
            checks.Check(childFiles.All(File.Exists), "both summoned sessions exist on disk before retirement");
            await client.TeamAsync(new("delete", id), token);
            checks.Check((await client.TeamAsync(new("list"), token)).Teams.Length == 0 && !childFiles.Any(File.Exists),
                "whole-team retirement drops the live team and both summoned transcripts");
        }

        // Host shutdown drains deferred workspace collection before the second replay.
        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("retirement-replay");
        checks.Check((await reopened.TeamAsync(new("list"), token)).Teams.Length == 0, "deleted team does not reappear on restart");
        var sessions = await reopened.RequestAsync<HostSessionInfo[]>(HostProtocol.Ops.List, new HostListArgs(fixture.ProjectDirectory), token);
        checks.Check(sessions.Select(s => s.Id).ToHashSet().SetEquals([root, attached]),
            "replayed session catalog retains only the operator and the pre-existing attached session");
        foreach (var key in new[] { root, attached })
        {
            var sub = await reopened.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(key), token);
            checks.Check(sub.Snapshot is { Timeline.Count: > 0 } && Chat(fixture, key).Host!.Agent!.TeamId == null,
                "retained history reopens as an ordinary conversation: " + key);
        }
        checks.Check(!Directory.Exists(privateDir) && File.ReadAllText(source) == "user edit after fork" &&
            !File.Exists(Path.Combine(fixture.ProjectDirectory, "private.txt")), "retirement collects only the fork and preserves user edits");
    }

    private static async Task WaitAndCloseWindowAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        new SecurityPolicyStore(fixture.Layout.Root).Update(s => s with { Dispatch = s.Dispatch with { MaxConcurrency = 1 } });
        await using var control = await fixture.ConnectAsync("retirement-observer");
        await using var window = await fixture.ConnectAsync("retirement-window");
        var root = (await CreateAsync(fixture, control, token)).Id;
        await window.RequestAsync(HostProtocol.Ops.TeamHook, new HostTeamHookArgs(Guid.NewGuid(), root), token);
        var team = (await control.TeamAsync(new("summon", MemberId: root, Goal: "first worker", Workspace: "shared_ro"), token)).Teams.Single();
        var waiter = team.Members.Single(m => m.OperatorId == root).Id;
        await control.TeamAsync(new("wait", team.Id), token);
        var hub = fixture.Runtime.Hub;
        var log = (KernelEventLog)Chat(fixture, waiter).KernelEvents;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold.Task;
        try
        {
            // Keep the operator on a real streaming turn so team(wait) must suspend rather than complete immediately.
            await control.TeamAsync(new("send", team.Id, root, Body: "keep operator running"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            fixture.Model.ToolCalls.Enqueue(("team", $$$"""{"action":"wait","memberId":"{{{root}}}"}"""));
            await control.TeamAsync(new("send", team.Id, waiter, Body: "wait for operator"), token);
            await UntilAsync(() => log.IsBlocked && !hub.FindLive(waiter)!.Busy, token);
            var waiting = (await control.TeamAsync(new("status", team.Id), token)).Teams.Single();
            var resources = await control.RequestAsync<HostResourceSnapshot>(HostProtocol.Ops.Resources, null, token);
            checks.Check(!waiting.Headless && waiting.Members.Single(m => m.Id == waiter).WaitingFor == root &&
                waiting.ActiveSlots == 1 && resources.ActiveTurns == 1, "K1 team(wait) releases its turn; only the operator occupies a slot");

            fixture.Model.ResetFirstChunk();
            var another = new TeamCommand("summon", team.Id, root, Goal: "second worker", Workspace: "shared_ro");
            var running = (await control.TeamAsync(another, token)).Teams.Single();
            var worker = running.Members.Single(m => m.OperatorId == root && m.Id != waiter).Id;
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            checks.Check(log.IsBlocked && hub.FindLive(worker)!.State.Busy, "a suspended child frees the sole dispatch slot for another worker");
            await checks.ThrowsAsync<HostRequestException>(() => control.TeamAsync(another, token),
                "the running worker still consumes the configured single dispatch slot");

            await window.DisposeAsync();
            await UntilAsync(() => !log.IsBlocked && !hub.FindLive(worker)!.Busy &&
                hub.Teams.List().Single().Members.Where(m => m.OperatorId == root).All(m => m.State == "canceled"), token);
            var closed = (await control.TeamAsync(new("status", team.Id), token)).Teams.Single();
            checks.Check(!hub.Teams.Hooks.HasInteractiveSubscriber(root) && closed.Members.Single(m => m.Id == root).State == "running" &&
                hub.FindLive(root)!.State.Busy, "closing the last conversation cancels waiting and running children, not the root");
        }
        finally { hold.TrySetResult(); }
        await UntilAsync(() => !hub.AnyBusy, token);
        checks.Check(hub.FindLive(root)!.State.LastOutcome == SessionOutcome.Completed,
            "the original operator turn completes normally after window cancellation");
    }

    private static async Task RootRemainsReusableAfterInterruptStopFailureAndLegacyReplayAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        string root, attachable, id;
        await using (var client = await fixture.ConnectAsync("root-lifecycle"))
        {
            var hub = fixture.Runtime.Hub;
            root = (await CreateAsync(fixture, client, token)).Id;
            attachable = (await CreateAsync(fixture, client, token)).Id;
            var initial = (await client.TeamAsync(new("summon", MemberId: root, Goal: "seed worker", Workspace: "shared_ro"), token)).Teams.Single();
            id = initial.Id;
            var seedChild = initial.Members.Single(m => m.OperatorId == root).Id;
            await client.TeamAsync(new("wait", id), token);
            await UntilAsync(() => !hub.AnyBusy, token);

            // 1. Interrupting an active root chat turn (Esc/Ctrl+C -> SessionOutcome.Interrupted) must leave root idle, never canceled.
            var rootHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Model.ResetFirstChunk();
            fixture.Model.Hold = rootHold.Task;
            try
            {
                await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "turn to interrupt"), token);
                await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
                await client.RequestAsync(HostProtocol.Ops.Stop, new HostSessionArgs(root), token);
            }
            finally
            {
                fixture.Model.Hold = null;
                rootHold.TrySetResult();
            }
            await UntilAsync(() => !hub.AnyBusy, token);
            var afterInterrupt = (await client.TeamAsync(new("status", id), token)).Teams.Single();
            checks.Check(hub.FindLive(root)!.State.LastOutcome == SessionOutcome.Interrupted &&
                afterInterrupt.Members.Single(m => m.Id == root).State == "idle",
                "interrupting the root conversation settles root to idle instead of permanent canceled");

            // Model-driven summon on the next root turn must succeed (reproduces FUI screenshot regression).
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"summon","goal":"after-interrupt","tasks":[{"prompt":"work after interrupt","name":"after-interrupt","workspace":"shared_ro"}]}"""));
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "summon after interrupt"), token);
            await UntilAsync(() => !hub.AnyBusy &&
                hub.Teams.List().Single().Members.Any(m => m.Name == "after-interrupt" && m.State == "idle"), token);

            // Interrupting a subordinate session directly still cancels that subordinate.
            var childHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Model.ResetFirstChunk();
            fixture.Model.Hold = childHold.Task;
            try
            {
                await client.TeamAsync(new("send", id, seedChild, Body: "child turn to interrupt"), token);
                await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
                await client.RequestAsync(HostProtocol.Ops.Stop, new HostSessionArgs(seedChild), token);
            }
            finally
            {
                fixture.Model.Hold = null;
                childHold.TrySetResult();
            }
            await UntilAsync(() => !hub.AnyBusy, token);
            checks.Equal("canceled", (await client.TeamAsync(new("status", id), token)).Teams.Single()
                .Members.Single(m => m.Id == seedChild).State,
                "interrupting a subordinate session still cancels the subordinate");

            // 2. Explicit team stop on root stops the root turn and cancels children, while keeping root idle and reusable.
            var stopHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Model.ResetFirstChunk();
            fixture.Model.Hold = stopHold.Task;
            string activeChild;
            try
            {
                var runningTeam = (await client.TeamAsync(new("summon", id, root, Goal: "active child", Workspace: "shared_ro"), token)).Teams.Single();
                activeChild = runningTeam.Members.Single(m => m.OperatorId == root && m.State == "running").Id;
                await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
                await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "root running during team stop"), token);
                await UntilAsync(() => hub.FindLive(root)!.State.Busy, token);
                var stopped = (await client.TeamAsync(new("stop", id, root), token)).Teams.Single();
                checks.Check(stopped.Members.Single(m => m.Id == root).State == "idle" &&
                    stopped.Members.Single(m => m.Id == activeChild).State == "canceled",
                    "explicit team stop on root cancels descendants while returning root to idle");
            }
            finally
            {
                fixture.Model.Hold = null;
                stopHold.TrySetResult();
            }
            await UntilAsync(() => !hub.AnyBusy, token);
            checks.Equal("idle", (await client.TeamAsync(new("status", id), token)).Teams.Single()
                .Members.Single(m => m.Id == root).State,
                "root stays idle after its stopped turn finishes settling");

            await client.TeamAsync(new("attach", id, attachable), token);
            await client.TeamAsync(new("summon", id, root, Goal: "after root stop", Workspace: "shared_ro"), token);
            await client.TeamAsync(new("wait", id), token);
            await UntilAsync(() => !hub.AnyBusy, token);

            // 3. A transient failed root turn (e.g. HTTP 400) must not lock root out of summoning.
            fixture.Model.ErrorStatuses.Enqueue(400);
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "transient failure"), token);
            await UntilAsync(() => !hub.AnyBusy &&
                hub.Teams.List().Single().Members.Single(m => m.Id == root).State == "failed", token);
            var afterFailureSummon = (await client.TeamAsync(new("summon", id, root, Goal: "after root failure", Workspace: "shared_ro"), token)).Teams.Single();
            checks.Equal("idle", afterFailureSummon.Members.Single(m => m.Id == root).State,
                "summoning from a failed root succeeds and restores root to idle");
            await client.TeamAsync(new("wait", id), token);
            await UntilAsync(() => !hub.AnyBusy, token);
        }

        // 4. Legacy team.jsonl on disk where root was persisted as "canceled" self-heals on daemon startup without reviving canceled children.
        string teamLogPath = "";
        await fixture.RestartAsync(() =>
        {
            teamLogPath = Directory.GetFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl", SearchOption.AllDirectories).Single();
            using var store = new TeamStore(fixture.Layout.Root);
            var snapshot = store.Get(id)!;
            var poisoned = snapshot with
            {
                Members = snapshot.Members.Select(m => m.Id == root ? m with { State = "canceled" } : m).ToArray(),
            };
            store.Append(id, "canceled", poisoned);
        });
        await using (var reopened = await fixture.ConnectAsync("root-repaired"))
        {
            var hub = fixture.Runtime.Hub;
            var repaired = (await reopened.TeamAsync(new("status", id), token)).Teams.Single();
            checks.Check(repaired.Members.Single(m => m.Id == root).State == "idle" &&
                repaired.Members.Any(m => m.OperatorId == root && m.State == "canceled"),
                "startup repairs a legacy canceled root to idle while leaving canceled subordinates canceled");
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"summon","goal":"after-repair","tasks":[{"prompt":"work after repair","name":"after-repair","workspace":"shared_ro"}]}"""));
            await reopened.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "summon after legacy repair"), token);
            await UntilAsync(() => !hub.AnyBusy &&
                hub.Teams.List().Single().Members.Any(m => m.Name == "after-repair" && m.State == "idle"), token);
        }

        // Idempotent second restart must not append another root-restored event.
        var restoredBefore = File.ReadLines(teamLogPath).Count(line => line.Contains("\"Kind\":\"root-restored\"", StringComparison.Ordinal));
        await fixture.RestartAsync();
        var restoredAfter = File.ReadLines(teamLogPath).Count(line => line.Contains("\"Kind\":\"root-restored\"", StringComparison.Ordinal));
        checks.Check(restoredBefore == 1 && restoredAfter == 1, "legacy root repair appends once and stays idempotent across restarts");
    }
}
