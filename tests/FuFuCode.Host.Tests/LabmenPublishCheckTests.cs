using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenPublishCheckTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("forged", CapabilityNames.Team,
            """{"action":"publish","memberId":"member","verifiedGeneration":"claimed"}"""), CapabilityNames.Team),
            "a model cannot claim the human verification field");

        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmen-publish-check");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "publication",
            Tasks: [new("prepare a candidate", "writer", "fork")]))).Teams.Single();
        var writer = team.Members.Single(m => m.OperatorId == root.Id).Id;
        await client.TeamAsync(new("wait", team.Id, writer));
        var journal = Directory.EnumerateFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl",
            SearchOption.AllDirectories).Single();
        TeamEvent[] Events() => File.ReadLines(journal).Select(line => JsonSerializer.Deserialize<TeamEvent>(line)!).ToArray();
        string Generation() => Events().Last(e => e.Kind == "checkpoint" && e.Notice?.To == writer).Notice!.Refs![1];
        async Task<string> Edit(string value)
        {
            fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = "candidate.txt", content = value })));
            await client.TeamAsync(new("send", team.Id, writer, Body: "change candidate to " + value));
            await client.TeamAsync(new("wait", team.Id, writer));
            return Generation();
        }

        var policy = await client.TeamAsync(new("policy", team.Id, writer, Policy: new(RequirePublishCheck: true)));
        checks.Check(policy.Policy?.RequirePublishCheck == true, "human can opt into publication checks");
        var first = await Edit("first");
        var publish = new TeamCommand("publish", team.Id, writer);
        var blocked = await checks.CapturesAsync<HostRequestException>(() => client.TeamAsync(publish));
        checks.Check(blocked?.Message.Contains(first, StringComparison.Ordinal) == true,
            "unchecked human publication is blocked and identifies the exact candidate to inspect");
        var current = await Edit("second");
        checks.Check(current != first, "later checkpoint advances the sealed candidate");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish with { VerifiedGeneration = first }),
            "a stale human verification cannot authorize a later generation");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish with { VerifiedGeneration = current[..8] }),
            "a generation prefix is not a verification");
        checks.Check(!Events().Any(e => e.Kind is "publish_check" or "publish_intent" or "publish"),
            "denied attempts never create an authorizing journal entry");
        var success = await client.TeamAsync(publish with { VerifiedGeneration = current });
        var log = Events();
        var check = log.Single(e => e.Kind == "publish_check");
        var intent = log.Single(e => e.Kind == "publish_intent");
        var done = log.Single(e => e.Kind == "publish");
        checks.Check(success.Message?.Contains("已发布") == true && check.Seq < intent.Seq && intent.Seq < done.Seq &&
            check.Notice is { From: "human", Refs: { Length: 3 } refs } notice && notice.To == writer && refs[2] == current &&
            notice.Id == intent.Notice!.Id && notice.Id == done.Notice!.Id && refs.SequenceEqual(intent.Notice.Refs!),
            "one human check is journaled before the matching candidate and CAS intent");
        await Edit("third");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish),
            "checked publication does not grant future unchecked publication");
        checks.Check(!File.Exists(Path.Combine(fixture.ProjectDirectory, "candidate.txt")),
            "verification advances the team branch only, never the user checkout");
    }
}
