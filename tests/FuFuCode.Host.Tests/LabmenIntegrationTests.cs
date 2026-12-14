using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmenIntegrationTests
{
    public static async Task ParallelMembersAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmen-parallel");
        var root = await fixture.CreateSessionAsync(client);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Hold = gate.Task;
        var checks = new Checks();
        TeamSnapshot team;
        try
        {
            // Neither response can finish before both requests arrive. Serial execution must time out here.
            var summon = client.TeamAsync(new("summon", MemberId: root.Id, Goal: "parallel review", Blocking: false,
                Tasks: [new("inspect-alpha", "alpha", "shared_ro"), new("inspect-beta", "beta", "shared_rw")]));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (fixture.Model.Requests.Count < 2)
            {
                if (summon.IsFaulted) await summon;
                await Task.Delay(25, deadline.Token);
            }
            team = (await summon.WaitAsync(deadline.Token)).Teams.Single();
            var children = team.Members.Where(m => m.OperatorId == root.Id).ToArray();
            checks.Equal(2, children.Select(m => m.Id).Distinct().Count(), "two distinct child identities");
            checks.Check(team.Members.Any(m => m.Id == root.Id), "origin appears in topology");
            var live = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null);
            checks.Check(children.All(m => live.Sessions.Any(s => s.Id == m.Id && s.Busy)), "two busy sessions coexist in SessionHub");
            checks.Check(!team.Edges.Any(e => children.Any(m => m.Id == e.From) && children.Any(m => m.Id == e.To)),
                "sibling connectivity defaults off");
            foreach (var prompt in new[] { "inspect-alpha", "inspect-beta" })
                checks.Equal(1, fixture.Model.Requests.Count(r => r.Contains(prompt, StringComparison.Ordinal)), "independent context for " + prompt);
            var reader = fixture.Model.Requests.Single(r => r.Contains("inspect-alpha", StringComparison.Ordinal));
            using var request = JsonDocument.Parse(reader);
            var tools = request.RootElement.GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
            checks.Check(tools.Contains("read_file") && !tools.Contains("write_file") && !tools.Contains("run_command"),
                "shared_ro excludes editing and shell execution");
        }
        finally { gate.TrySetResult(); }

        var settled = await WaitAsync(client, team.Id);
        checks.Equal(2, settled.Members.Count(m => m.OperatorId == root.Id && m.Result?.Contains("Hello world") == true),
            "both independent results are available");
        var bill = (await client.TeamAsync(new("bill", team.Id))).Teams.Single().Bill;
        checks.Check(bill.ActiveSeconds > 0 && bill.WallSeconds > 0 && bill.Tokens > 0, "bill reflects completed model turns");
    }

    public static async Task BoardAndRoutingAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var checks = new Checks();
        string id, child, entryId;
        await using (var client = await fixture.ConnectAsync("labmen-board"))
        {
            var root = await fixture.CreateSessionAsync(client);
            var unrelated = await fixture.CreateSessionAsync(client);
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "review",
                Tasks: [new("first-turn", "reviewer")]))).Teams.Single();
            id = team.Id;
            child = team.Members.Single(m => m.OperatorId == root.Id).Id;
            await WaitAsync(client, id);
            var before = fixture.Model.StreamingRequests;
            await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("send", id, unrelated.Id, Body: "forbidden")),
                "a valid session outside the team is not a recipient");
            await client.TeamAsync(new("post", id, Title: "contract", Body: "summary-741", Tags: ["api"], Refs: ["src/api.cs"]));
            var headers = (await client.TeamAsync(new("board_list", id))).Teams.Single().Board;
            entryId = headers.Single(e => e.Title == "contract").Id;
            checks.Equal(before, fixture.Model.StreamingRequests, "board and rejected delivery did not wake a model");
            await client.TeamAsync(new("send", id, child, Body: "second-turn"));
            await WaitAsync(client, id);
            checks.Check(fixture.Model.Requests.Any(r => r.Contains("first-turn", StringComparison.Ordinal) &&
                r.Contains("second-turn", StringComparison.Ordinal)), "followup reuses member history");
        }

        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("labmen-reopened");
        checks.Check((await reopened.TeamAsync(new("list"))).Teams.Any(t => t.Id == id), "team reappears after restart");
        var snapshot = (await reopened.TeamAsync(new("status", id))).Teams.Single();
        checks.Check(snapshot.Members.Any(m => m.Id == child), "member identity survives restart");
        var entry = (await reopened.TeamAsync(new("read", id, Id: entryId))).Entry;
        checks.Check(entry is { Body: "summary-741", Tags: ["api"], Refs: ["src/api.cs"] }, "full board entry survives replay");
        var subscription = await reopened.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(child));
        checks.Check(subscription.Snapshot is { Timeline.Count: > 0 } restored && restored.Session.Id == child,
            "member can be followed as a persistent kernel session");
    }

    private static async Task<TeamSnapshot> WaitAsync(FumoHostClient client, string id)
    {
        var snapshot = (await client.TeamAsync(new("wait", id, TimeoutSeconds: 15))).Teams.Single();
        if (snapshot.Members.Any(m => m.OperatorId is not null && m.State is not ("idle" or "ended")))
            throw new InvalidOperationException("Unexpected member state after wait: " + string.Join(", ", snapshot.Members.Select(m => m.State)));
        return snapshot;
    }
}
