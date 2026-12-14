using System.Text.Json;
using FuFuCode.Cli;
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

        const string input = """
            {
            {"jsonrpc":"2.0","id":1,"method":"initialize"}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"team","arguments":{"action":"status","teamId":"t"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"team","arguments":{"action":"summon","goal":"x","from":"human"}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"team","arguments":{"action":"summon","goal":"x"}}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"team","arguments":{"action":"send","teamId":"t","memberId":"other","body":"hi"}}}
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"team","arguments":{"action":"send","teamId":"t","memberId":"m","body":"hi"}}}
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"team","arguments":{"action":"list"}}}
            {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"team","arguments":{"action":"reply","teamId":"t","body":"accept"}}}
            {"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"team","arguments":{"action":"bill","teamId":"t"}}}
            """;
        var calls = new List<TeamCommand>();
        using var output = new StringWriter();
        await LabmenMcpServer.RunAsync(new StringReader(input), output, (command, _) =>
        {
            calls.Add(command);
            var team = new TeamSnapshot("t", "x", DateTimeOffset.UtcNow, [new("m", "test", "x", "idle", "root", "shared_rw")],
                [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
            return Task.FromResult(new TeamResult([team]));
        }, CancellationToken.None);
        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        checks.Equal(11, replies.Length, "MCP ignores notifications and recovers after invalid JSON");
        checks.Equal(-32700, replies[0].GetProperty("error").GetProperty("code").GetInt32(), "MCP parse error");
        checks.Equal("team", replies[2].GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString(), "MCP tool discovery");
        checks.Check(new[] { 3, 4, 6, 9 }.All(i => replies[i].TryGetProperty("error", out _)), "MCP rejects unowned targets, human actions and forged authors");
        checks.Check(calls.Select(c => c.Action).SequenceEqual(["summon", "send", "bill"]), "MCP only forwards authorized commands, never global list");
    }
}
