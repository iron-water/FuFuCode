using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmenCronTests
{
    public static async Task RunAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var checks = new Checks();
        var hub = fixture.Runtime.Hub;
        var project = fixture.ProjectDirectory;
        hub.Manager.SetProjectTrustDecision(project, ProjectTrustDecision.Trust);
        var root = await hub.CreateAsync(new(project), default);
        var ordinary = await hub.CreateAsync(new(project), default);
        var blocked = await hub.CreateAsync(new(project, Execution: new(BlockAllTools: true)), default);
        var other = Directory.CreateDirectory(Path.Combine(fixture.Root, "revoked")).FullName;
        var revoked = await hub.CreateAsync(new(other, Trust: true), default);
        hub.Manager.SetProjectTrustDecision(other, ProjectTrustDecision.DoNotTrust);
        await hub.UnloadIfIdleAsync(root.Id);

        // Only the storage service is substituted. Exercise the real host timer, RPC codec,
        // cold session load, team journal, kernel delivery and loopback model without a window.
        var store = new InMemoryScheduleStore();
        await using var provider = await fixture.Runtime.Extensions.Services.ProvideAsync<IScheduleStore>(store);
        var api = new RemoteHostClient(fixture.RemoteOptions("fui"));
        var due = DateTimeOffset.UtcNow.AddMinutes(-1);
        var plan = new ScheduledTaskItem("batch", root.Id, due, "scheduled review", AutoRun: true)
        {
            Tasks = [new("cron-alpha", "reader", "shared_ro"), new("cron-beta", "reader", "shared_ro")],
            DoneWhen = "both reviews recorded",
        };
        var legacy = JsonSerializer.Deserialize<ScheduledTaskItem>(JsonSerializer.Serialize(new
        {
            Id = "ordinary", SessionId = ordinary.Id, DueAt = due, Prompt = "cron-ordinary", AutoRun = true,
        }))!;
        checks.Check(legacy is { State: "pending", Tasks: null, DoneWhen: null, TeamId: null, CreatedMemberIds: null },
            "legacy schedules still deserialize without opting in to a team");
        await api.SchedulesSaveAsync([
            plan with { Id = "confirm", AutoRun = false },
            plan with { Id = "empty", Tasks = [], Prompt = "never-fallback" },
            plan with { Id = "missing", SessionId = Guid.NewGuid().ToString("N") },
            plan with { Id = "blocked", SessionId = blocked.Id },
            plan with { Id = "revoked", SessionId = revoked.Id },
            plan,
            plan with { Id = "already-bound", DueAt = due.AddSeconds(1) },
            legacy,
        ]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (store.Tasks.Any(t => t.State is "pending" or "dispatching"))
            await Task.Delay(25, deadline.Token);
        var saved = (await api.SchedulesListAsync()).Tasks.ToDictionary(t => t.Id);
        var receipt = saved[plan.Id];
        checks.Check(receipt is { State: "accepted", TeamId.Length: > 0, CreatedMemberIds.Length: 2 } &&
            receipt.Tasks!.SequenceEqual(plan.Tasks!) && receipt.DoneWhen == plan.DoneWhen,
            $"RPC preserves the batch and its exact receipt: {receipt.State} {receipt.Error}");
        checks.Check(!(await api.SchedulesClaimAsync(plan.Id, "dispatching")).Claimed,
            "an accepted schedule cannot be claimed twice");
        checks.Check(saved["confirm"] is { State: "ready", TeamId: null, CreatedMemberIds: null },
            "a non-automatic team schedule waits for confirmation");
        foreach (var id in new[] { "empty", "missing", "blocked", "revoked", "already-bound" })
            checks.Check(saved[id] is { State: "failed", Error.Length: > 0, TeamId: null, CreatedMemberIds: null },
                $"{id} is rejected instead of sending a user turn or attaching to a team");
        checks.Equal(ProjectTrustDecision.DoNotTrust, hub.Manager.GetProjectTrustStatus(other).Decision,
            "a scheduled batch cannot grant project trust");

        var team = hub.Teams.List().Single();
        checks.Check(team.Headless && team.RunsWithoutWindow && team.Id == receipt.TeamId && team.Goal == plan.Prompt &&
            team.DoneWhen == plan.DoneWhen && team.Members.Single(m => m.OperatorId is null).Id == root.Id,
            "a trusted cold origin starts a fresh headless team without an interactive client");
        var children = team.Members.Where(m => m.OperatorId == root.Id).ToArray();
        checks.Check(children.Length == 2 && children.All(m => m.Workspace == "shared_ro") &&
            receipt.CreatedMemberIds!.SequenceEqual(children.Select(m => m.Id)),
            "the receipt names only this batch, in task order, even with duplicate member names");
        await using var observer = await fixture.ConnectAsync("cron-observer");
        var settled = (await observer.TeamAsync(new("wait", team.Id, TimeoutSeconds: 15))).Teams.Single();
        checks.Check(settled.Members.Count(m => m.OperatorId == root.Id && m.Result?.Contains("Hello world") == true) == 2,
            "both scheduled members complete real model turns");
        var (child, pin) = await hub.AcquireAsync(children[0].Id, deadline.Token);
        using (pin)
        {
            var events = ((NativeCSharpChatSession)child.Session.Chat).KernelEvents.Read();
            checks.Check(events.Any(e => e.Inbound is { Authority: InboundAuthority.Operator, Delivery: InboundDelivery.Wake } input &&
                input.From == root.Id && input.Body.Contains("cron-alpha")),
                "the initial wake comes from the origin operator, not a synthetic human");
        }
        while (hub.AnyBusy) await Task.Delay(25, deadline.Token);
        checks.Check(saved[legacy.Id] is { State: "accepted", TeamId: null, CreatedMemberIds: null } &&
            fixture.Model.Requests.Count(r => r.Contains("cron-ordinary")) == 1 && fixture.Model.StreamingRequests == 3,
            "only the legacy prompt and the two opted-in member tasks reached the model");
    }
}
