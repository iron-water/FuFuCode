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
        var marker = Path.Combine(fixture.Root, "condition-must-not-run");
        const string criterion = "核对交付报告";
        var doneWhen = $"{criterion}\necho unexpected > \"{marker}\"";
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "publication", DoneWhen: doneWhen,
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
        var additional = await client.TeamAsync(new("summon", MemberId: root.Id, DoneWhen: "only this batch",
            Tasks: [new("read only", "reviewer", "none")]));
        var reviewer = additional.CreatedMemberIds!.Single();
        checks.Check(additional.Teams.Single().DoneWhen == doneWhen &&
            additional.Teams.Single().Members.Single(m => m.Id == reviewer).BatchDoneWhen == "only this batch" &&
            additional.Teams.Single().Members.Single(m => m.Id == writer).BatchDoneWhen == null,
            "a later summon can add a criterion only to its own batch");
        await client.TeamAsync(new("wait", team.Id, reviewer, TimeoutSeconds: int.MaxValue));
        var first = await Edit("first");
        var publish = new TeamCommand("publish", team.Id, writer);
        var blocked = await checks.CapturesAsync<HostRequestException>(() => client.TeamAsync(publish));
        checks.Check(blocked != null && blocked.Message.Contains(first) && blocked.Message.Contains(criterion),
            "unchecked publication shows the human both the sealed candidate and the acceptance text");
        var waiting = (await client.TeamAsync(new("status", team.Id))).Teams.Single();
        var prompt = waiting.Inbox.Single(n => n.Delivery == "publish_check");
        checks.Check(prompt is { From: "host", To: "human", Refs: [_, _, var generation, var target] } &&
            generation == first && target == writer && prompt.Body.Contains(first) && prompt.Body.Contains(criterion) &&
            !prompt.Body.Contains('\n') && prompt.Body.Contains("echo unexpected") && waiting.Bill.PublishChecks == 1,
            "pending human review binds the member, generation and quoted multiline doneWhen");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish), "repeating a request is not approval");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Runtime.Hub.Teams.ExecuteAsync(
            publish with { VerifiedGeneration = first }, writer, default), "a member cannot use the host attestation field");
        checks.Check(Events().Single(e => e.Kind == "publish_check_requested").Notice is
            { From: "host", To: "human", Delivery: "publish_check" } waitingNotice && waitingNotice.Id == prompt.Id,
            "retries do not inflate pending check counts and requests are not journaled as approvals");
        var current = await Edit("second");
        checks.Check(current != first && !(await client.TeamAsync(new("status", team.Id))).Teams.Single().Inbox.Any(n => n.Id == prompt.Id),
            "a new checkpoint withdraws the stale prompt, not its journal history");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish with { VerifiedGeneration = first }),
            "a stale human verification cannot authorize a later generation");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish with { VerifiedGeneration = current[..8] }),
            "a generation prefix is not a verification");
        checks.Check(!Events().Any(e => e.Kind is "publish_check" or "publish_intent" or "publish"),
            "denied attempts never create an authorizing journal entry");
        var success = await client.TeamAsync(publish with { VerifiedGeneration = current });
        var log = Events();
        var requested = log.Last(e => e.Kind == "publish_check_requested");
        var check = log.Single(e => e.Kind == "publish_check");
        var intent = log.Single(e => e.Kind == "publish_intent");
        var done = log.Single(e => e.Kind == "publish");
        checks.Check(success.Message?.Contains("已发布") == true && check.Seq < intent.Seq && intent.Seq < done.Seq &&
            check.Notice is { From: "human", Refs: { Length: 3 } refs } notice && notice.To == writer && refs[2] == current &&
            notice.Id == intent.Notice!.Id && notice.Id == done.Notice!.Id && refs.SequenceEqual(intent.Notice.Refs!),
            "one human check is journaled before the matching candidate and CAS intent");
        checks.Check(requested.Seq < check.Seq && requested.Notice is { From: "host", To: "human", Delivery: "publish_check",
                Refs: [_, _, var requestedGeneration, var recipient] } request && requestedGeneration == current && recipient == writer &&
            request.Id == check.Notice!.Id && check.Notice.Body.Contains(criterion) && done.Notice!.Delivery == "verified",
            "the host request is distinct from, and linked to, the human check and verified publication");
        checks.Check(success.Teams.Single().Bill is { PublishChecks: 2, VerifiedPublications: 1, Publications: 1 } &&
            !success.Teams.Single().Inbox.Any(n => n.Delivery == "publish_check"),
            "only a committed publication counts as verified, and it consumes the prompt");
        var third = await Edit("third");
        var confirm = publish with { VerifiedGeneration = third };
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(confirm),
            "knowing a fresh generation does not bypass presenting doneWhen to the human");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(publish),
            "checked publication does not grant future unchecked publication");
        var pending = Events().Last(e => e.Kind == "publish_check_requested").Notice!;
        await fixture.RestartAsync();
        await using var resumed = await fixture.ConnectAsync("labmen-publish-replay");
        var replayed = (await resumed.TeamAsync(new("status", team.Id))).Teams.Single();
        checks.Check(replayed.Inbox.Single(n => n.Delivery == "publish_check").Id == pending.Id &&
            replayed.Bill is { PublishChecks: 3, VerifiedPublications: 1 }, "pending criteria and publication counts survive journal replay");

        // Change the same path in a real independent workspace between preview and verification.
        var workspace = LabmenWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, team.Id, initialize: false);
        using (var competitor = workspace.Fork("parallel-publisher"))
        {
            File.WriteAllText(Path.Combine(competitor.Root, "candidate.txt"), "parallel");
            competitor.Checkpoint();
            checks.Check(workspace.PublishRetained(competitor, workspace.Head).Published, "the competing branch advances the CAS target");
            competitor.Destroy();
        }
        var advanced = workspace.Head;
        await checks.ThrowsAsync<HostRequestException>(() => resumed.TeamAsync(confirm),
            "a changed CAS target invalidates the old review even for the same sealed candidate");
        var prior = replayed.PublicationConfirmation(replayed.Inbox.Single(n => n.Id == pending.Id))!;
        await checks.ThrowsAsync<HostRequestException>(() => resumed.TeamAsync(prior),
            "an old confirmation button cannot attest a new CAS target for the same candidate");
        var refreshed = (await resumed.TeamAsync(new("status", team.Id))).Teams.Single();
        var conflict = await resumed.TeamAsync(refreshed.PublicationConfirmation(refreshed.Inbox.Single(n => n.Delivery == "publish_check"))!);
        var failed = Events().Single(e => e.Kind == "publish_conflict").Notice!;
        checks.Check(conflict.Message?.Contains("冲突") == true && failed.Refs is [_, var basis, var draft, var observed, "candidate.txt"] &&
            basis == advanced && observed == advanced && draft == third && workspace.Head == advanced &&
            Events().Last(e => e.Kind == "publish_check").Notice?.Id == failed.Id &&
            conflict.Teams.Single().Bill is { PublishChecks: 4, VerifiedPublications: 1, Publications: 1, Conflicts: 1 },
            "an attested conflicting attempt records the actual paths but no verified publication");
        workspace.CollectGarbage();
        using var preserved = workspace.Resume(fixture.Runtime.Hub.Teams.Binding(writer)!.ForkKey!);
        checks.Check(preserved.Current == third && File.ReadAllText(Path.Combine(preserved.Root, "candidate.txt")) == "third",
            "a failed publication leaves the losing checkpoint and working files available for inspection");
        checks.Check(!File.Exists(marker) && !File.Exists(Path.Combine(fixture.ProjectDirectory, "candidate.txt")),
            "doneWhen is never executed and publishing never changes the user checkout");
    }
}
