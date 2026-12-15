using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmenScribeTests
{
    private const string ScribeModel = "board-scribe-model";
    private const string Summary = "combined facts: alpha, beta, gamma";

    public static async Task RunAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var checks = new Checks();
        var settings = fixture.Runtime.Hub.Manager.Settings;
        checks.Check(settings.Current.BoardScribe is null, "the scribe is opt-in");
        checks.Throws<ArgumentException>(() => settings.Update(s => s with { BoardScribe = new(1, ScribeModel) }),
            "a scribe cannot consolidate a single item");
        checks.Throws<ArgumentException>(() => settings.Update(s => s with { BoardScribe = new(3, " ") }),
            "a threshold alone cannot select the default chat model");

        string teamId, summaryId;
        BoardEntry[] originals;
        await using (var client = await fixture.ConnectAsync("board-scribe"))
        {
            var root = await fixture.CreateSessionAsync(client);
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id,
                Tasks: [new("ordinary turn", "reader", "none")]), token)).Teams.Single();
            teamId = team.Id;
            var reader = team.Members.Single(m => m.OperatorId == root.Id);
            await client.TeamAsync(new("wait", teamId), token);
            var before = fixture.Model.StreamingRequests;
            var old = (await client.TeamAsync(new("post", teamId, Title: "obsolete", Body: "old-body", Refs: ["old.cs"]), token)).Entry!;
            var alpha = (await client.TeamAsync(new("post", teamId, Title: "alpha", Body: "alpha-body-721", Refs: ["a.cs"]), token)).Entry!;
            // Use a real turn as a barrier instead of sleeping to test the absence of a background summon.
            await client.TeamAsync(new("send", teamId, reader.Id, Body: "ordinary followup"), token);
            var idle = (await client.TeamAsync(new("wait", teamId), token)).Teams.Single();
            checks.Check(idle.Members.Length == 2 && !idle.Members.Any(m => m.IsScribe) && idle.Board.Length == 2 &&
                fixture.Model.StreamingRequests == before + 1, "without settings posts start no scribe or unsolicited model turn");

            settings.Update(s => s with { BoardScribe = new(3, ScribeModel),
                Endpoint = s.Endpoint! with { Models = [s.Endpoint!.ModelId, ScribeModel] } });
            before = fixture.Model.StreamingRequests;
            var beta = (await client.TeamAsync(new("post", teamId, Title: "beta", Body: "beta-body",
                Refs: ["b.cs"], Supersedes: [old.Id]), token)).Entry!;
            var below = (await client.TeamAsync(new("board_list", teamId), token)).Teams.Single();
            checks.Check(below.Board.Length == 2 && !below.Members.Any(m => m.IsScribe) && fixture.Model.StreamingRequests == before,
                "three historical posts but only two visible facts do not meet the threshold");

            // FakeModelServer consumes queued tool calls first. FirstChunkSent signals the subsequent text response.
            fixture.Model.ToolCalls.Enqueue(("board", JsonSerializer.Serialize(new { action = "read", id = alpha.Id })));
            fixture.Model.Chunks = ["combined facts: ", "alpha, beta, gamma"];
            fixture.Model.ResetFirstChunk();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Model.Hold = release.Task;
            TeamMember scribe;
            try
            {
                var gamma = (await client.TeamAsync(new("post", teamId, Title: "gamma", Body: "gamma-body", Refs: ["a.cs"]), token)).Entry!;
                originals = [old, alpha, beta, gamma];
                await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
                var active = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
                scribe = active.Members.Single(m => m.IsScribe);
                checks.Check(scribe.OperatorId == root.Id && scribe is { Workspace: "none", Tools: ["board"],
                    Policy.Effects: ToolEffect.Session } && active.Board.Length == 3,
                    "the threshold starts a board-only scribe with no workspace; partial text is not a commit");
                await checks.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Runtime.Hub.Teams.ExecuteAsync(
                    new("post", teamId, Title: "forbidden", Body: "not a host summary"), scribe.Id, token),
                    "the scribe cannot post to its own board");
                var requests = fixture.Model.Requests.Skip(before).ToArray();
                checks.Equal(2, requests.Length, "one scribe read followed by one summary request");
                using var first = JsonDocument.Parse(requests[0]);
                var tools = first.RootElement.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
                checks.Check(first.RootElement.GetProperty("model").GetString() == ScribeModel && tools is ["board"] &&
                    originals.Skip(1).All(e => requests[0].Contains(e.Id, StringComparison.Ordinal)) &&
                    !requests[0].Contains(old.Id, StringComparison.Ordinal) && !requests[0].Contains(alpha.Body!, StringComparison.Ordinal),
                    "explicit scribe model receives only the board tool and visible IDs, not the bodies");
                using var second = JsonDocument.Parse(requests[1]);
                checks.Check(second.RootElement.GetProperty("messages").EnumerateArray().Any(m =>
                    m.GetProperty("role").GetString() == "tool" && m.GetProperty("content").GetString()!.Contains(alpha.Body!, StringComparison.Ordinal)),
                    "a real board read returns the original text to the scribe");
            }
            finally { release.TrySetResult(); fixture.Model.Hold = null; }

            // The host commits after observing the member settle; team(wait) alone can race that append.
            await client.TeamAsync(new("wait", teamId, scribe.Id), token);
            while (!fixture.Runtime.Hub.Teams.List().Single().Board.Any(e => e.Author == scribe.Id))
                await Task.Delay(15, token);
            var merged = (await client.TeamAsync(new("board_list", teamId), token)).Teams.Single();
            var header = merged.Board.Single();
            summaryId = header.Id;
            checks.Check(merged.Members.Count(m => m.IsScribe) == 1 && header.Author == scribe.Id && header.Body == null &&
                header.Supersedes is { Length: 3 } ids && ids.ToHashSet().SetEquals(originals.Skip(1).Select(e => e.Id)) &&
                header.Refs is { Length: 2 } refs && refs.ToHashSet().SetEquals(["a.cs", "b.cs"]),
                "one host commit supersedes exactly the visible batch and deduplicates its references");
        }

        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("board-scribe-replay");
        var visible = (await reopened.TeamAsync(new("board_list", teamId), token)).Teams.Single().Board;
        checks.Equal(summaryId, visible.Single().Id, "replay hides superseded headers without deleting history");
        checks.Equal(Summary, (await reopened.TeamAsync(new("read", teamId, Id: summaryId), token)).Entry?.Body,
            "the persisted summary is the complete fake model response");
        foreach (var original in originals)
            checks.Equal(original.Body, (await reopened.TeamAsync(new("read", teamId, Id: original.Id), token)).Entry?.Body,
                "superseded record remains readable by ID: " + original.Title);
    }
}
