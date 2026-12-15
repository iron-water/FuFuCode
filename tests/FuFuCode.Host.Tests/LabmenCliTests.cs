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
        await IsolatedCommandsAsync(checks);
        await ExternalOperatorAsync(checks);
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
