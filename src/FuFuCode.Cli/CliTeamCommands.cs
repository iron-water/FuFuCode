using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static class CliTeamCommands
{
    internal const string Usage = """
        fufucode team list | status <team> | bill <team>
        fufucode team summon [--session ID] [--project PATH] <goal...>
        fufucode team send|steer <team> <member> <text...>
        fufucode team stop <team> <member>
        fufucode team reply <team> <callId> <text...>
        fufucode team invoke [--session ID]                 Read a TeamCommand JSON object from stdin
        fufucode team mcp [--project PATH]                  MCP stdio for teams started by this connection

        Summon creates a headless origin in the selected project unless a session is selected.
        Example input for invoke
          {"action":"summon","goal":"review","tasks":[{"prompt":"read parser"},{"prompt":"read tests"}]}
        Use --json for compact JSON output. Summon returns team IDs for subsequent status checks.
        """;

    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false
    };

    internal static TeamCommand Parse(IReadOnlyList<string> args, string? json = null)
    {
        string Text(int start) => string.Join(' ', args.Skip(start));
        try
        {
            var command = args switch
            {
                ["list"] => new TeamCommand("list"),
                ["status" or "bill", var team] => new TeamCommand(args[0], team),
                ["summon", _, ..] => new TeamCommand("summon", Goal: Text(1)),
                ["send" or "steer", var team, var member, _, ..] => new TeamCommand(args[0], team, member, Body: Text(3)),
                ["stop", var team, var member] => new TeamCommand("stop", team, member),
                ["reply", var team, var call, _, ..] => new TeamCommand("reply", team, Body: Text(3), InReplyTo: call),
                ["invoke"] when json != null => JsonSerializer.Deserialize<TeamCommand>(json, Wire),
                _ => null
            };
            if (command is null || string.IsNullOrWhiteSpace(command.Action)) throw new ArgumentException(Usage);
            if (command.Action == "summon" && (string.IsNullOrWhiteSpace(command.Goal) ||
                command.Tasks?.Any(task => task is null || string.IsNullOrWhiteSpace(task.Prompt)) == true))
                throw new ArgumentException("Expected a goal and non-empty task prompts.");
            return command;
        }
        catch (JsonException e) { throw new ArgumentException(e.Message, e); }
    }

    public static async Task<int> RunAsync(CliOptions options, string? active, TextWriter output, CancellationToken ct)
    {
        var args = options.Arguments;
        if (args is [] or ["help"])
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }
        bool mcp = args is ["mcp"];
        if (mcp && (options.SessionId != null || active != null))
            throw new ArgumentException("Start team mcp outside a session.");
        var command = mcp ? null : Parse(args, args is ["invoke"] ? await Console.In.ReadToEndAsync(ct) : null);
        var layout = new AppDataLayout(options.AppDataRoot);
        string clientName = mcp ? "labmen-mcp" : "cli-team";
        await using var client = Program.StartHostForTesting
            ? await HostLauncher.ConnectOrStartAsync(layout, clientName, cancellationToken: ct)
            : await FumoHostClient.ConnectAsync(layout, clientName, ct);

        async Task<TeamResult> ExecuteAsync(TeamCommand request, CancellationToken token)
        {
            if (request.Action == "summon")
            {
                var origin = mcp ? null : options.SessionId ?? request.MemberId ?? active;
                if (origin is null)
                {
                    var info = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                        new HostCreateArgs(AppDataLayout.NormalizeProjectPath(options.ProjectPath),
                            CheckpointsMode: options.CheckpointsMode, MaxIterations: options.MaxIterations), token);
                    origin = info.Id;
                }
                request = request with { MemberId = origin };
            }
            return await client.TeamAsync(request, token);
        }

        if (mcp)
        {
            var utf8 = new UTF8Encoding(false);
            using var reader = new StreamReader(Console.OpenStandardInput(), utf8, leaveOpen: true);
            await using var writer = new StreamWriter(Console.OpenStandardOutput(), utf8, leaveOpen: true);
            await LabmenMcpServer.RunAsync(reader, writer, ExecuteAsync, ct);
        }
        else
        {
            var result = await ExecuteAsync(command!, ct);
            await output.WriteLineAsync(JsonSerializer.Serialize(result, options.Json ? Wire : new JsonSerializerOptions(Wire) { WriteIndented = true }));
        }
        return 0;
    }
}
