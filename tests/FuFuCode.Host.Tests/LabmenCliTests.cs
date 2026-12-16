using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmenCliTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        var options = CliOptions.Parse(["team", "send", "t", "m", "hello", "world", "--json"]);
        checks.Equal("team", options.Command, "CLI recognizes team instead of sending chat");
        checks.Equal(new TeamCommand("send", "t", "m", Body: "hello world"), CliTeamCommands.Parse(options.Arguments), "CLI team send");
        checks.Equal("c", CliTeamCommands.Parse(["reply", "t", "c", "yes"]).InReplyTo, "CLI reply targets call ID");
        var batch = CliTeamCommands.Parse(["invoke"], """{"action":"summon","goal":"review","tasks":[{"prompt":"x"},{"prompt":"y"}]}""");
        checks.Equal(2, batch.Tasks?.Length, "CLI team invoke batch");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["invoke"], """{"action":"list","authority":"human"}"""), "reject forged CLI authority");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["stop", "t"]), "stop requires member ID");
        checks.Equal(null, CliTeamCommands.Parse(["wait", "t"]).TimeoutSeconds, "CLI wait has no implicit deadline");
        checks.Equal(30, CliTeamCommands.Parse(["wait", "t", "m", "30"]).TimeoutSeconds, "CLI wait accepts member and explicit timeout");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["wait", "t", "0"]), "zero timeout is not a member ID");
        checks.Equal("board_list", CliTeamCommands.Parse(["board", "list", "t"]).Action, "CLI board list");
        checks.Equal("e1", CliTeamCommands.Parse(["board", "read", "t", "e1"]).Id, "CLI board read");
        var policy = CliTeamCommands.Parse(["invoke"],
            """{"action":"policy","teamId":"t","memberId":"m","policy":{"transferable":"Publish, Introduce","approval":"Rules"}}""");
        checks.Check(policy.Policy?.Transferable == (Core.Backend.AgentGrants.Publish | Core.Backend.AgentGrants.Introduce) &&
            policy.Policy.Approval == Core.Backend.ApprovalLevel.Rules, "human CLI accepts named transfer and approval masks");
        PublishWiring(checks);
        checks.Equal("root", CliTeamCommands.Parse(["attach", "t", "s1", "root"]).OtherId, "CLI attach");
        foreach (var action in new[] { "export", "delete" })
        {
            checks.Equal(new TeamCommand(action, "t"), CliTeamCommands.Parse([action, "t"]), $"CLI {action} entire team");
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse([action, " "]), $"CLI {action} rejects blank team ID");
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse([action]), $"CLI {action} requires team ID");
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse([action, "t", " "]), $"CLI {action} rejects empty target");
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse([action, "t", "m", "extra"]), $"CLI {action} rejects extras");
        }
        checks.Equal(new TeamCommand("export", "t", "m"), CliTeamCommands.Parse(["export", "t", "m"]), "CLI still exports one member");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["delete", "t", "m"]),
            "CLI never widens a member deletion to the whole team");
        checks.Equal(new TeamCommand("delete", "t"), CliTeamCommands.Parse(["invoke"], """{"action":"delete","teamId":"t"}"""),
            "CLI invoke accepts explicit whole-team deletion");
        foreach (var json in new[]
        {
            """{"action":"delete"}""",
            """{"action":"delete","teamId":"t","memberId":"m"}""",
            """{"action":"delete","teamId":"t","memberId":""}""",
            """{"action":"delete","teamId":"t","memberId":null}""",
            """{"action":"delete","teamId":"t","otherId":"m"}"""
        })
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["invoke"], json), "CLI invoke rejects ambiguous deletion: " + json);
        TeamOptions(checks);
        await BatchWaitAsync(checks);
        await IsolatedCommandsAsync(checks);
        await ThroughHostAsync(checks);
        await ExternalOperatorAsync(checks);
    }

    private static void TeamOptions(Checks checks)
    {
        checks.Equal(new TeamCommand("connect", "t", "a", OtherId: "b"), CliTeamCommands.Parse(["connect", "t", "a", "b"]),
            "CLI introductions have no implicit expiry");
        checks.Equal(new TeamCommand("connect", "t", "a", OtherId: "b", TimeoutSeconds: 71),
            CliTeamCommands.Parse(["connect", "t", "a", "b", "--timeout", "71"]), "CLI introduction passes an explicit lifetime");
        var patch = CliTeamCommands.Parse(["policy", "t", "a"],
            """{"requirePublishCheck":true,"transferable":"Publish, Introduce","locks":{"fields":"Approval"},"tools":[]}""");
        checks.Check(patch is { Action: "policy", TeamId: "t", MemberId: "a", Policy: { RequirePublishCheck: true, Tools.Count: 0 } }
            && patch.Policy.Transferable == (Core.Backend.AgentGrants.Publish | Core.Backend.AgentGrants.Introduce)
            && patch.Policy.Locks?.Fields == Core.Backend.AgentPolicyField.Approval, "Human policy reads a bare patch including locks and masks");
        foreach (var json in new[]
        {
            "null", "[]", "{}", "not-json", """{"approval":0}""", """{"maxDepth":"2"}""", """{"Enabled":true}""",
            """{"enabled":false,"enabled":true}""", """{"locks":{"unknown":true}}""", """{"memberId":"b","enabled":false}""",
            """{"action":"policy","teamId":"t","memberId":"a","policy":{"enabled":true}}"""
        })
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["policy", "t", "a"], json), "Reject malformed policy patch: " + json);

        var direct = CliTeamCommands.ParseCall(["summon", "--wait", "read", "this"]);
        checks.Check(direct.Wait && direct.Command is { Goal: "read this", TimeoutSeconds: null },
            "--wait is not prompt text and imposes no default timeout");
        checks.Check(!CliTeamCommands.ParseCall(["summon", "read", "this"]).Wait, "Summon remains asynchronous by default");
        var invoke = CliTeamCommands.ParseCall(["invoke", "--wait", "--timeout", "7201"],
            """{"action":"summon","tasks":[{"prompt":"one"},{"prompt":"two"}]}""");
        checks.Check(invoke.Wait && invoke.Command is { TimeoutSeconds: 7201, Tasks.Length: 2 },
            "CLI invoke supports task batches and accepts long explicit timeouts");
        const string timed = """{"action":"summon","goal":"test","timeoutSeconds":2}""";
        checks.Equal(2, CliTeamCommands.Parse(["invoke", "--wait"], timed).TimeoutSeconds, "Optional invoke timeout is explicit");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["invoke"], timed), "A summon timeout cannot silently be ignored");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["invoke", "--wait"], """{"action":"list"}"""),
            "--wait cannot silently run a different action");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["invoke", "--wait", "--timeout", "1"], timed), "Reject two timeout sources");
        foreach (string[] invalid in new string[][]
        {
            ["summon", "--wait"], ["summon", "--wait", "--wait", "test"], ["summon", "--timeout", "5", "test"],
            ["summon", "--wait", "test", "--timeout"], ["summon", "--wait", "--timeout", "0", "test"],
            ["connect", "t", "a"], ["connect", "t", "a", "a"], ["connect", "t", "a", "b", "--timeout", "-1"]
        })
            checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(invalid), "Reject invalid team arguments: " + string.Join(' ', invalid));
    }

    private static async Task BatchWaitAsync(Checks checks)
    {
        var summon = new TeamCommand("summon", "t", "parent", Tasks: [new("same"), new("same")], TimeoutSeconds: 45);
        TeamMember Child(string id, string state = "running", string? result = null) => new(id, "same", "same", state, "parent", "shared_ro", result);
        var team = new TeamSnapshot("t", "same", DateTimeOffset.UtcNow,
            [new("parent", "owner", "same", "idle", null, "shared_rw"), Child("older", "failed", "old result"),
                Child("b", "suspended"), Child("a"), Child("concurrent")], [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
        var receipt = new TeamResult([team]) { CreatedMemberIds = ["a", "b"] };
        var calls = new List<TeamCommand>();
        Task<TeamResult> Wait(TeamCommand command, CancellationToken token)
        {
            calls.Add(command);
            var first = command.MemberId == "a";
            var next = team with { Members = [.. team.Members.Take(2), Child("a", "idle", first ? "first" : "another turn"),
                first ? Child("b", "waiting") : Child("b", "idle", "second"), Child("concurrent")] };
            return Task.FromResult(new TeamResult([next]));
        }
        using var output = new StringWriter();
        var code = await CliTeamCommands.WriteSummonResultsAsync(summon, receipt, Wait, true, output, default);
        var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        checks.Check(code == 0 && reply.GetProperty("teamId").GetString() == "t" &&
            reply.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("result").GetString()).SequenceEqual(["first", "second"]),
            "Only this receipt's results in task order; later turns do not replace a settled result");
        checks.Check(calls.Select(c => c.MemberId).SequenceEqual(["a", "b"]) &&
            calls.All(c => c is { Action: "wait", TeamId: "t", TimeoutSeconds: > 0 and <= 45 }),
            "Explicit waits target the receipt, not the full team or concurrent same-name siblings");
        foreach (var state in new[] { "failed", "canceled" })
        {
            var finished = receipt with { Teams = [team with { Members = [team.Members[0], Child("a", "idle", "ok"), Child("b", state, "reason")] }] };
            using var text = new StringWriter();
            var result = await CliTeamCommands.WriteSummonResultsAsync(summon, finished, Wait, false, text, default);
            checks.Check(result != 0 && text.ToString().Contains(state) && text.ToString().Contains("reason"), state + " returns nonzero with the final result");
        }
        foreach (var invalid in new[] { new TeamResult([team]), receipt with { CreatedMemberIds = ["a", "a"] },
            receipt with { CreatedMemberIds = ["parent", "a"] }, receipt with { Teams = [team with { Id = "other" }] } })
            await checks.ThrowsAsync<InvalidDataException>(() => CliTeamCommands.WriteSummonResultsAsync(summon, invalid, Wait, true, TextWriter.Null, default),
                "Missing or inconsistent summon receipts never trigger guessed waits");
        checks.Equal(2, calls.Count, "Already settled and invalid batches never trigger another wait");
        var error = await checks.CapturesAsync<HostRequestException>(() => CliTeamCommands.WriteSummonResultsAsync(
            summon with { TimeoutSeconds = null }, receipt, (command, _) =>
            {
                checks.Equal(null, command.TimeoutSeconds, "No implicit timeout reaches the daemon");
                throw new HostRequestException(HostProtocol.Ops.Team, "wait rejected");
            }, false, TextWriter.Null, default));
        checks.Check(error?.Error.Contains("Team t, member a") == true, "A failed wait identifies the batch for later inspection");
        await checks.ThrowsAsync<OperationCanceledException>(() => CliTeamCommands.WriteSummonResultsAsync(summon, receipt, Wait, true,
            TextWriter.Null, new CancellationToken(canceled: true)), "Caller cancellation reaches the CLI exit-code handler");
    }

    private static void PublishWiring(Checks checks)
    {
        static TeamCommand Publish(params string[] args) =>
            CliTeamCommands.Parse(CliOptions.Parse(["team", "publish", .. args, "--json"]).Arguments);

        const string generation = "0123456789abcdefABCDEF0123456789abcdef01";
        checks.Equal(new TeamCommand("publish", "t", "m"), Publish("t", "m"), "CLI publish never invents verification");
        var verified = Publish("t", "m", "--verified-generation", generation);
        checks.Equal(new TeamCommand("publish", "t", "m", VerifiedGeneration: generation), verified,
            "CLI passes the entire verified generation unchanged through global and team options");
        var payload = HostProtocol.SerializeRequest(1, HostProtocol.Ops.Team, verified);
        var request = JsonSerializer.Deserialize<HostRequest>(payload, HostProtocol.Json)!;
        checks.Equal(generation, request.Args.GetProperty("verifiedGeneration").GetString(), "Host wire carries the exact generation");
        checks.Equal(verified, CliTeamCommands.Parse(["invoke"], request.Args.GetRawText()), "CLI invoke accepts the same publish request");

        checks.Throws<ArgumentException>(() => Publish(" ", "m"), "CLI publish requires a team ID");
        checks.Throws<ArgumentException>(() => Publish("t", "--verified-generation"), "Verification flag cannot stand in for the member ID");
        checks.Throws<ArgumentException>(() => Publish("t", "m", "--verified-generation"), "CLI publish rejects a missing generation");
        checks.Throws<ArgumentException>(() => Publish("t", "m", "--verified-generation", " "), "CLI publish rejects a blank generation");
        checks.Throws<ArgumentException>(() => Publish("t", "m", "--verified-generation", generation, "--verified-generation", generation),
            "CLI publish rejects duplicate confirmations");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["invoke"],
            """{"action":"publish","teamId":"t","memberId":"m","verifiedGeneration":" "}"""), "CLI invoke also rejects blank verification");
    }

    private static async Task IsolatedCommandsAsync(Checks checks)
    {
        var temp = Directory.CreateTempSubdirectory("labmen-cli-");
        var previousStart = FuFuCode.Cli.Program.StartHostForTesting;
        FuFuCode.Cli.Program.StartHostForTesting = false;
        try
        {
            var project = temp.CreateSubdirectory("project").FullName;
            var layout = new AppDataLayout(Path.Combine(temp.FullName, "data"));
            CliOptions Trust(string decision) => CliOptions.Parse(["trust", decision, "--project", project, "--app-data", layout.Root, "--json"]);
            checks.Equal("trust", Trust("trusted").Command, "Project trust is a top-level command");
            await checks.ThrowsAsync<ArgumentException>(() => CliTrustCommands.RunAsync(Trust("unknown"), TextWriter.Null, default),
                "Trust requires an explicit decision");
            checks.Check(!File.Exists(layout.DatabasePath), "Invalid trust command has no side effects");
            Task Delete(params string[] extra) => CliTeamCommands.RunAsync(
                CliOptions.Parse(["team", "delete", "t", "--app-data", layout.Root, .. extra]), null, TextWriter.Null, default);
            await checks.ThrowsAsync<ArgumentException>(() => Delete("m"), "Member deletion fails before contacting the host");
            await checks.ThrowsAsync<ArgumentException>(() => Delete("--session", "m"), "A session selector cannot narrow whole-team deletion");
            await checks.ThrowsAsync<HostUnavailableException>(() => CliTrustCommands.RunAsync(Trust("trusted"), TextWriter.Null, default),
                "Trust requires a live FumoHost");
            checks.Check(!File.Exists(layout.DatabasePath), "Trust never falls back to writing the database offline");
            await using var host = await FuFuCode.Daemon.HostRuntime.StartAsync(new(layout)
                { ExtensionRoots = [], SchedulePollInterval = TimeSpan.Zero });
            foreach (var (value, expected) in new[] { ("trusted", ProjectTrustDecision.Trust), ("untrusted", ProjectTrustDecision.DoNotTrust) })
            {
                using var output = new StringWriter();
                await CliTrustCommands.RunAsync(Trust(value), output, default);
                var status = JsonSerializer.Deserialize<ProjectTrustStatus>(output.ToString(), JsonSerializerOptions.Web)!;
                checks.Equal(expected, status.Decision, $"Trust reports {value}");
                var metadata = new DesktopMetadataStore(layout);
                checks.Equal(expected, ProjectTrustState.Inspect(metadata, layout.Root, project).Decision, $"Trust persists {value}");
                checks.Equal(0, metadata.ListSessions(metadata.GetOrCreateProject(project).Id).Count, "Trust opens no session");
            }
            var settings = new AppSettingsStore(layout);
            var snapshot = new TeamResult([new TeamSnapshot("t", "work", DateTimeOffset.UtcNow,
                [new("root", "operator", "work", "idle", null, "shared_rw"), new("m", "member", "test", "idle", "root", "fork")],
                [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0))]);
            checks.Check(CliSettingsCommands.SaveDefaultsIfIndependent(settings, snapshot, "ordinary", "default-model", "high"),
                "Ordinary session still saves the application default");
            checks.Check(!CliSettingsCommands.SaveDefaultsIfIndependent(settings, snapshot, "root", null, "low") &&
                !CliSettingsCommands.SaveDefaultsIfIndependent(settings, snapshot, "m", "member-model", "medium"),
                "Neither the operator nor a child writes application settings");
            checks.Check(new AppSettingsStore(layout).Current is { SelectedModel: "default-model", ThinkingLevel: "high" },
                "Team model and thinking changes leave defaults unchanged on disk");
            Task StartMcp(params string[] extra) => CliTeamCommands.RunAsync(
                CliOptions.Parse(["team", "mcp", "--app-data", layout.Root, .. extra]), null, TextWriter.Null, default);
            await checks.ThrowsAsync<ArgumentException>(() => StartMcp("--session", "m"), "MCP cannot start as an existing session");
            await checks.ThrowsAsync<ArgumentException>(() => StartMcp("--auto-approve"), "MCP rejects automatic approval flags");
            await checks.ThrowsAsync<ArgumentException>(() => StartMcp("--permission-mode", "full"), "MCP rejects permission overrides");
            await checks.ThrowsAsync<FileNotFoundException>(() => CliUiCommands.RunAsync(
                ["snapshot", "--timeout", "601", "--ui-host", Path.Combine(temp.FullName, "missing.exe")], TextWriter.Null, TextWriter.Null),
                "Explicit UI timeout above the previous ceiling passes option validation");
            var standalone = CliOptions.Parse(["browser-relay", "serve", "--standalone", "--app-data", layout.Root]);
            await checks.ThrowsAsync<ArgumentException>(() => CliBrowserRelayCommands.RunAsync(standalone, TextWriter.Null, default),
                "Browser relay cannot start a second session runtime");
        }
        finally
        {
            FuFuCode.Cli.Program.StartHostForTesting = previousStart;
            temp.Delete(recursive: true);
        }
    }

    private static async Task ThroughHostAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmen-cli-test");
        var root = await fixture.CreateSessionAsync(client);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        async Task<(int Code, string Text)> Run(string input, params string[] args)
        {
            var options = CliOptions.Parse(["team", .. args, "--project", fixture.ProjectDirectory, "--app-data", fixture.Layout.Root]);
            using var text = new StringWriter();
            using var stdin = new StringReader(input);
            var code = await CliTeamCommands.RunAsync(options, null, text, ct, stdin);
            return (code, text.ToString());
        }

        var previous = FuFuCode.Cli.Program.StartHostForTesting;
        FuFuCode.Cli.Program.StartHostForTesting = false;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            fixture.Model.Hold = release.Task;
            var launch = await Run("""{"action":"summon","goal":"review","doneWhen":"完成检查"}""",
                "invoke", "--session", root.Id, "--json");
            var initial = JsonSerializer.Deserialize<JsonElement>(launch.Text);
            var team = initial.GetProperty("teams")[0];
            var id = team.GetProperty("id").GetString()!;
            var old = initial.GetProperty("createdMemberIds")[0].GetString()!;
            checks.Check(launch.Code == 0 && team.GetProperty("members").EnumerateArray().Any(m =>
                m.GetProperty("id").GetString() == old && m.GetProperty("state").GetString() == "running"),
                "Without --wait the CLI returns the initial snapshot while the model is held");
            release.TrySetResult();
            await client.TeamAsync(new("wait", id, old), ct);

            fixture.Model.Chunks = ["finished", " reply"];
            var run = await Run("""{"action":"summon","goal":"review","tasks":[{"prompt":"review"},{"prompt":"review"}]}""",
                "invoke", "--session", root.Id, "--wait", "--timeout", "20", "--json");
            var result = JsonSerializer.Deserialize<JsonElement>(run.Text);
            var members = result.GetProperty("members").EnumerateArray().ToArray();
            checks.Check(run.Code == 0 && result.GetProperty("teamId").GetString() == id && members.Length == 2 &&
                members.All(m => m.GetProperty("id").GetString() != old && m.GetProperty("state").GetString() == "idle" &&
                    m.GetProperty("result").GetString() == "finished reply"), "--session --wait returns only both newly summoned results");
            var member = members[0].GetProperty("id").GetString()!;
            var linked = await Run("", "connect", id, old, member, "--timeout", "120", "--json");
            var edges = JsonSerializer.Deserialize<JsonElement>(linked.Text).GetProperty("teams")[0].GetProperty("edges");
            checks.Check(edges.EnumerateArray().Any(e => e.GetProperty("kind").GetString() == "introduction" &&
                e.GetProperty("expires").ValueKind == JsonValueKind.String), "Host persists the explicit CLI introduction expiry");
            var changed = await Run("""{"requirePublishCheck":true}""", "policy", id, member, "--json");
            checks.Check(JsonSerializer.Deserialize<JsonElement>(changed.Text).GetProperty("policy").GetProperty("requirePublishCheck").GetBoolean(),
                "The human CLI policy patch reaches the host");
            foreach (var args in new[] { new[] { "bill", id, "--json" }, new[] { "status", id } })
            {
                var shown = await Run("", args);
                var current = JsonSerializer.Deserialize<JsonElement>(shown.Text).GetProperty("teams")[0];
                var bill = current.GetProperty("bill");
                checks.Check(current.GetProperty("doneWhen").GetString() == "完成检查" &&
                    bill.GetProperty("publishChecks").GetInt32() == 0 && bill.GetProperty("verifiedPublications").GetInt32() == 0,
                    "CLI shows doneWhen and both verification counters in " + args[0]);
            }
            var plain = await Run("", "summon", "--wait", "new headless origin");
            checks.Check(plain.Code == 0 && plain.Text.TrimEnd() == "finished reply", "Single --wait prints plain final text, not a snapshot");
            await checks.ThrowsAsync<ArgumentException>(() => Run("""{"action":"summon","memberId":"another","goal":"review"}""",
                "invoke", "--session", root.Id, "--wait"), "Explicit session conflicts cannot silently redirect a summon");
        }
        finally
        {
            release.TrySetResult();
            FuFuCode.Cli.Program.StartHostForTesting = previous;
        }
    }

    private static async Task ExternalOperatorAsync(Checks checks)
    {
        const string input = """
            {
            {"jsonrpc":"2.0","id":1,"method":"initialize"}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"team","arguments":{"action":"list"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"team","arguments":{"action":"status","teamId":"t"}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"team","arguments":{"action":"send","teamId":"t","memberId":"m","body":"hi"}}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"team","arguments":{"action":"attach","teamId":"t"}}}
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"team","arguments":{"action":"send","teamId":"t","memberId":"m","body":"hi"}}}
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"team","arguments":{"action":"wait","teamId":"t"}}}
            {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"team","arguments":{"action":"wait","teamId":"t","timeoutSeconds":5}}}
            {"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"team","arguments":{"action":"bill","teamId":"t"}}}
            {"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"team","arguments":{"action":"summon","goal":"x","tasks":[{"prompt":"p","workspace":"fork"}]}}}
            {"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"team","arguments":{"action":"read_result","teamId":"t","memberId":"m"}}}
            {"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"team","arguments":{"action":"observe","teamId":"t"}}}
            {"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"team","arguments":{"action":"board_list","teamId":"t"}}}
            {"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"team","arguments":{"action":"read","teamId":"t","id":"e1"}}}
            """;
        var invalid = new[]
        {
            """{"action":"reply","teamId":"t","body":"accept"}""",
            """{"action":"approve","teamId":"t"}""",
            """{"action":"policy","teamId":"t","memberId":"m"}""",
            """{"action":"attach","teamId":"t","memberId":"root"}""",
            """{"action":"attach","teamId":"t","authority":"human"}""",
            """{"action":"summon","goal":"x","from":"human"}""",
            """{"action":"summon","goal":"x","memberId":"root"}""",
            """{"action":"summon","goal":"x","tasks":[{"prompt":"p","policy":{"reset":true}}]}""",
            """{"action":"steer","teamId":"t","memberId":"m","body":"yes","inReplyTo":"ask"}""",
            """{"action":"publish","teamId":"t","memberId":"m"}""",
            """{"action":"delete","teamId":"t"}""",
            """{"action":"export","teamId":"t"}""",
            """{"action":"wait","teamId":"t","timeoutSeconds":0}""",
            """{"action":"send","teamId":"t","memberId":"m","body":"hi","body":"different"}"""
        };
        var rejected = invalid.Select((args, i) => "{\"jsonrpc\":\"2.0\",\"id\":" + (16 + i) +
            ",\"method\":\"tools/call\",\"params\":{\"name\":\"team\",\"arguments\":" + args + "}}");
        var calls = new List<TeamCommand>();
        using var output = new StringWriter();
        await LabmenMcpServer.RunAsync(new StringReader(input + "\n" + string.Join('\n', rejected)), output, (command, _) =>
        {
            calls.Add(command);
            if (command.Action == "send" && !calls.Any(c => c.Action == "attach"))
                throw new HostRequestException("team.external", "attach required");
            var team = new TeamSnapshot("t", "x", DateTimeOffset.UtcNow, [new("m", "test", "x", "idle", "root", "fork")],
                [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
            return Task.FromResult(new TeamResult([team]));
        }, CancellationToken.None);
        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        checks.Equal(16 + invalid.Length, replies.Length, "MCP ignores notifications and recovers after invalid JSON");
        checks.Equal(-32700, replies[0].GetProperty("error").GetProperty("code").GetInt32(), "MCP parse error");
        var tool = replies[2].GetProperty("result").GetProperty("tools")[0];
        checks.Equal("team", tool.GetProperty("name").GetString(), "MCP tool discovery");
        var actions = tool.GetProperty("inputSchema").GetProperty("properties").GetProperty("action").GetProperty("enum")
            .EnumerateArray().Select(a => a.GetString()).ToHashSet();
        checks.Check(actions.Contains("list") && actions.Contains("attach") && !actions.Overlaps(["reply", "approve", "policy", "publish", "delete", "export"]),
            "MCP discovery exposes external operations only");
        var list = JsonSerializer.Deserialize<JsonElement>(replies[3].GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
        checks.Equal("t", list.GetProperty("teamIds")[0].GetString(), "MCP sees existing teams before summoning any");
        checks.Check(replies[5].GetProperty("result").GetProperty("isError").GetBoolean() &&
            !replies[7].GetProperty("result").GetProperty("isError").GetBoolean(), "Host denial is surfaced and the connection can still attach");
        checks.Check(replies[16..^1].All(r => r.GetProperty("error").GetProperty("code").GetInt32() == -32602),
            "MCP rejects human actions, forged authority and invalid targets");
        checks.Equal(-32700, replies[^1].GetProperty("error").GetProperty("code").GetInt32(),
            "MCP rejects duplicate fields while parsing the frame");
        checks.Check(calls.Select(c => c.Action).SequenceEqual(["list", "status", "send", "attach", "send", "wait", "wait", "bill",
            "summon", "read_result", "observe", "board_list", "read"]), "Only valid external commands reach the host");
        checks.Equal(new TeamCommand("attach", "t"), calls.Single(c => c.Action == "attach"), "MCP attaches the connection, not a session");
        checks.Check(calls.Where(c => c.Action == "wait").Select(c => c.TimeoutSeconds).SequenceEqual([null, 5]),
            "MCP never invents a wait deadline");
        checks.Equal("fork", calls.Single(c => c.Action == "summon").Tasks!.Single().Workspace, "MCP forwards structured task workspace");
    }
}
