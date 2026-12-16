using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// Opted-in logical refs fork for a real Labmen member: with FUFUCODE_LOGICAL_FORK=1 the member's own
/// native session reads and writes through the production tool chain without ever materializing a
/// working tree, the daemon seals those logical generations, a human publishes one, and a host
/// restarted with the switch off keeps serving the durable logical binding while new forks fall back
/// to materialized views.
/// </summary>
internal static class LabmenLogicalWorkspaceTests
{
    private const string Switch = "FUFUCODE_LOGICAL_FORK";

    public static async Task RunAsync()
    {
        var checks = new Checks();
        // The switch is process-wide; the host test process must get its own environment back.
        var previous = Environment.GetEnvironmentVariable(Switch);
        Environment.SetEnvironmentVariable(Switch, "1");
        try
        {
            await using var fixture = await Fixture.CreateAsync();
            if (!LogicalForkAvailable(fixture))
            {
                Console.WriteLine("SKIP labmen logical workspace requires the FuFuReFS.Store logical materialization component");
                return;
            }

            const string baseText = "base-content-7161";
            const string note = "logical-write-4117";
            var basePath = Path.Combine(fixture.ProjectDirectory, "base.txt");
            var userNote = Path.Combine(fixture.ProjectDirectory, "logical-note.txt");
            File.WriteAllText(basePath, baseText);

            string teamId, rootId, writerId, forkKey, memberRoot, sealedGeneration;
            await using (var client = await fixture.ConnectAsync("labmen-logical"))
            {
                var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                    new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
                rootId = root.Id;
                var team = (await client.TeamAsync(new("summon", MemberId: rootId, Goal: "logical workspace",
                    Tasks: [new("inspect the project", "logicalWriter", "fork")]))).Teams.Single();
                teamId = team.Id;
                writerId = team.Members.Single(m => m.OperatorId == rootId).Id;
                await SettledAsync(client, teamId);

                var workspace = LabmenWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, teamId, initialize: false);
                checks.Equal(CheckpointBackends.Refs, workspace.Backend, "the team workspace uses the refs backend");
                forkKey = fixture.Runtime.Hub.Teams.Binding(writerId)!.ForkKey!;
                memberRoot = workspace.MemberRoot(forkKey);
                using (var lease = workspace.Resume(forkKey))
                    checks.Check(lease.IsLogical, "an opted-in host hands the member an unmaterialized logical view");
                checks.Check(!Directory.Exists(memberRoot), "the logical member view has no directory on disk");

                var journal = Directory.EnumerateFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl",
                    SearchOption.AllDirectories).Single();
                TeamEvent[] Events() => File.ReadLines(journal).Select(line => JsonSerializer.Deserialize<TeamEvent>(line)!).ToArray();
                string[] Generations() => Events().Where(e => e.Kind == "checkpoint" && e.Notice?.To == writerId)
                    .Select(e => e.Notice!.Refs![1]).ToArray();
                var seeded = Generations();

                // 1. One model tool call in the member's own native session writes inside the logical tree.
                var writes = await ResultsAsync(fixture, writerId, "write_file");
                fixture.Model.ToolCalls.Enqueue(("write_file", $$"""{"path":"logical-note.txt","content":"{{note}}"}"""));
                await client.TeamAsync(new("send", teamId, writerId, Body: "write the logical note"));
                await SettledAsync(client, teamId);
                var wrote = (await ResultsAsync(fixture, writerId, "write_file")).Skip(writes.Length).ToArray();
                checks.Check(wrote.Length == 1 && wrote[0].Success &&
                    wrote[0].Content.Contains("已成功写入文件", StringComparison.Ordinal) &&
                    wrote[0].Content.Contains("logical-note.txt", StringComparison.Ordinal),
                    "the member native session writes through the logical tool chain: " + string.Join("; ", wrote.Select(w => w.Content)));
                var afterWrite = Generations();
                checks.Check(afterWrite.Length > seeded.Length && !seeded.Contains(afterWrite[^1]),
                    "the daemon seals the advanced logical head as a new checkpoint generation");
                sealedGeneration = afterWrite[^1];
                checks.Check(!Directory.Exists(memberRoot) && !File.Exists(userNote) && File.ReadAllText(basePath) == baseText,
                    "the logical write materializes neither the member view nor the user checkout");

                // 2. The same session reads its own logical write and the baseline it forked from.
                var reads = await ResultsAsync(fixture, writerId, "read_file");
                fixture.Model.ToolCalls.Enqueue(("read_file", """{"path":"logical-note.txt"}"""));
                await client.TeamAsync(new("send", teamId, writerId, Body: "read the logical note"));
                await SettledAsync(client, teamId);
                var readOwn = (await ResultsAsync(fixture, writerId, "read_file")).Skip(reads.Length).ToArray();
                checks.Check(readOwn.Length == 1 && readOwn[0].Success && readOwn[0].Content.Trim() == note,
                    "the member native session reads the file it wrote logically");
                var afterRead = Generations();
                checks.Check(afterRead.Length > afterWrite.Length && afterRead[^1] == sealedGeneration,
                    "a read-only turn seals no new generation");

                fixture.Model.ToolCalls.Enqueue(("read_file", """{"path":"base.txt"}"""));
                await client.TeamAsync(new("send", teamId, writerId, Body: "read the inherited file"));
                await SettledAsync(client, teamId);
                var readBase = (await ResultsAsync(fixture, writerId, "read_file")).Skip(reads.Length + 1).ToArray();
                checks.Check(readBase.Length == 1 && readBase[0].Success && readBase[0].Content.Trim() == baseText,
                    "the logical view is seeded from the team baseline tree");

                // 3. The human publishes the sealed logical generation; no working tree was ever needed.
                var head = workspace.Head;
                var published = await client.TeamAsync(new("publish", teamId, writerId));
                checks.Check(published.Message is { } publishText && publishText.Contains("已发布") &&
                    publishText.Contains(sealedGeneration) && workspace.Head != head,
                    "a human publishes the unmaterialized logical checkpoint");
                checks.Check(!Directory.Exists(memberRoot) && !File.Exists(userNote),
                    "publication advances the team branch without materializing the member view");
                using (var verify = workspace.Fork("published-tree"))
                {
                    checks.Equal(note, File.ReadAllText(Path.Combine(verify.Root, "logical-note.txt")).Trim(),
                        "the published team tree carries the logical write");
                    verify.Destroy();
                }
            }

            // 4. The switch only decides creation: a switch-off host still serves the durable binding,
            //    and only a fork created now returns to a materialized view.
            Environment.SetEnvironmentVariable(Switch, null);
            await fixture.RestartAsync();
            await using (var reopened = await fixture.ConnectAsync("labmen-logical-off"))
            {
                var workspace = LabmenWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, teamId, initialize: false);
                using (var lease = workspace.Resume(forkKey))
                    checks.Check(lease.IsLogical, "the restarted switch-off host keeps the durable logical view");
                var reads = await ResultsAsync(fixture, writerId, "read_file");
                fixture.Model.ToolCalls.Enqueue(("read_file", """{"path":"logical-note.txt"}"""));
                await reopened.TeamAsync(new("send", teamId, writerId, Body: "read after the switch off"));
                await SettledAsync(reopened, teamId);
                var readOff = (await ResultsAsync(fixture, writerId, "read_file")).Skip(reads.Length).ToArray();
                checks.Check(readOff.Length == 1 && readOff[0].Success && readOff[0].Content.Trim() == note &&
                    !Directory.Exists(memberRoot),
                    "the switch-off host still serves that logical view through the native session without materializing it");

                var plain = (await reopened.TeamAsync(new("summon", teamId, MemberId: rootId, Goal: "physical fallback",
                    Tasks: [new("inspect the project", "physicalWriter", "fork")]))).Teams.Single();
                var plainId = plain.Members.Single(m => m.Name == "physicalWriter").Id;
                await SettledAsync(reopened, teamId);
                var plainKey = fixture.Runtime.Hub.Teams.Binding(plainId)!.ForkKey!;
                checks.Check(Directory.Exists(workspace.MemberRoot(plainKey)) && !Directory.Exists(memberRoot),
                    "a fork created with the switch off materializes a physical view again");
            }
        }
        finally { Environment.SetEnvironmentVariable(Switch, previous); }
    }

    /// <summary>
    /// The logical fork path is compile-time optional (#if FUFUREFS_LOGICAL). A withheld component has to
    /// skip this case instead of silently passing without ever producing an unmaterialized view.
    /// </summary>
    private static bool LogicalForkAvailable(Fixture fixture)
    {
        var probe = Path.Combine(fixture.Root, "logical-probe");
        var source = Directory.CreateDirectory(Path.Combine(probe, "repo")).FullName;
        File.WriteAllText(Path.Combine(source, "probe.txt"), "probe");
        var branch = LabmenWorkspace.Open(Path.Combine(probe, "data"), source, "probe");
        try { return branch.SupportsLogicalFork; }
        finally { branch.RetireStorage(); }
    }

    // Model requests repeat earlier tool arguments and results, so the kernel's own recorded tool
    // result is the only per-turn evidence of what the member's native session really executed.
    private static async Task<PureToolResult[]> ResultsAsync(Fixture fixture, string memberId, string tool)
    {
        var (reader, pin) = await fixture.Runtime.Hub.AcquireAsync(memberId, default);
        using (pin)
        {
            // Read() may retain only the event headers after a turn has settled.
            var events = ((NativeCSharpChatSession)reader.Session.Chat).KernelEvents.ReadFull();
            return events.Where(e => e.Kind == "result" && e.Call?.Name == tool && e.Result is not null)
                .Select(e => e.Result!).ToArray();
        }
    }

    private static async Task<TeamSnapshot> SettledAsync(FumoHostClient client, string teamId)
    {
        var snapshot = (await client.TeamAsync(new("wait", teamId, TimeoutSeconds: 20))).Teams.Single();
        if (snapshot.Members.Any(m => m.OperatorId is not null && m.State is not ("idle" or "ended" or "canceled")))
            throw new InvalidOperationException("Unexpected member state after wait: " +
                string.Join(", ", snapshot.Members.Select(m => m.State)));
        return snapshot;
    }
}
