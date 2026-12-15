using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static class CliTeamCommands
{
    internal const string Usage = """
        fufucode team list | status <team> | bill <team> | observe <team>
        fufucode team summon [--session ID] [--project PATH] <goal...>
        fufucode team send|steer <team> <member> <text...>
        fufucode team stop <team> <member>
        fufucode team publish <team> <member> [--verified-generation ID]
        fufucode team export <teamId> [memberId]           Export to the project working tree
        fufucode team delete <teamId>                      Delete the entire team only
        fufucode team wait <team> [member] [timeoutSeconds]
        fufucode team read_result <team> [member]
        fufucode team attach <team> <sessionId> [ownerId]
        fufucode team board list <team> | board read <team> <entryId> | board post <team> <title> <body...>
        fufucode team reply <team> <receiptId-or-callId> <text...>
        fufucode team lifetime <team> auto|finish|suspend|cancel
        fufucode team resolve-conflict <team> <noticeId>
        fufucode team invoke [--session ID]                 Read a TeamCommand JSON object from stdin
        fufucode team mcp [--project PATH]                  MCP stdio for new and existing teams (non-human operator)

        Summon creates a headless origin in the selected project unless a session is selected.
        MCP: list teams, then attach using teamId only. This does not grant human control.
        Humans: use team reply for questions; use approve --session <member> accept|reject <id> for approvals.
        Example input for invoke
          {"action":"summon","goal":"review","tasks":[{"prompt":"read parser"},{"prompt":"read tests"}]}
          {"action":"policy","teamId":"t","memberId":"m","policy":{"transferable":"Publish, Introduce"}}
        Use --json for compact JSON output. Summon returns team IDs for subsequent status checks.
        """;

    private const string DeleteUsage = "Usage: fufucode team delete <teamId>. Only whole teams can be deleted; do not specify a member or session.";

    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<Core.Backend.MemberSchemaMode>() },
        PropertyNameCaseInsensitive = false
    };

    internal static TeamCommand Parse(IReadOnlyList<string> args, string? json = null)
    {
        string Text(int start) => string.Join(' ', args.Skip(start));
        static bool MissingPublishId(string? value) => string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal);
        try
        {
            var command = args switch
            {
                ["list"] => new TeamCommand("list"),
                ["status" or "bill" or "observe", var team] => new TeamCommand(args[0], team),
                ["read_result" or "export" or "delete", var team] => new TeamCommand(args[0], team),
                ["delete", ..] => throw new ArgumentException(DeleteUsage),
                ["read_result" or "export", var team, var member] => new TeamCommand(args[0], team, member),
                ["wait", var team] => new TeamCommand("wait", team),
                ["wait", var team, var arg] when int.TryParse(arg, out var secs) =>
                    new TeamCommand("wait", team, TimeoutSeconds: secs),
                ["wait", var team, var member] => new TeamCommand("wait", team, member),
                ["wait", var team, var member, var timeout] when int.TryParse(timeout, out var secs) && secs > 0 =>
                    new TeamCommand("wait", team, member, TimeoutSeconds: secs),
                ["summon", _, ..] => new TeamCommand("summon", Goal: Text(1)),
                ["send" or "steer", var team, var member, _, ..] => new TeamCommand(args[0], team, member, Body: Text(3)),
                ["publish", var team, var member, "--verified-generation", var generation] =>
                    new TeamCommand("publish", team, member, VerifiedGeneration: generation),
                ["stop" or "publish", var team, var member] => new TeamCommand(args[0], team, member),
                ["attach", var team, var session] => new TeamCommand("attach", team, session),
                ["attach", var team, var session, var owner] => new TeamCommand("attach", team, session, OtherId: owner),
                ["board", "list", var team] => new TeamCommand("board_list", team),
                ["board", "read", var team, var id] => new TeamCommand("read", team, Id: id),
                ["board", "post", var team, var title, _, ..] => new TeamCommand("post", team, Title: title, Body: Text(4)),
                ["lifetime", var team, "finish" or "suspend" or "cancel" or "auto"] => new TeamCommand("lifetime", team, Body: args[2]),
                ["resolve-conflict", var team, var id] => new TeamCommand("resolve_conflict", team, Id: id),
                ["reply", var team, var call, _, ..] => new TeamCommand("reply", team, Body: Text(3), InReplyTo: call),
                ["invoke"] when json != null => ParseInvocation(json),
                _ => null
            };
            if (command is null || string.IsNullOrWhiteSpace(command.Action)) throw new ArgumentException(Usage);
            if (command.Action == "delete" && (string.IsNullOrWhiteSpace(command.TeamId) || command.MemberId != null))
                throw new ArgumentException(DeleteUsage);
            if (command.Action == "export" && (string.IsNullOrWhiteSpace(command.TeamId) ||
                command.MemberId is not null && string.IsNullOrWhiteSpace(command.MemberId)))
                throw new ArgumentException(Usage);
            if (command.Action == "publish" && (MissingPublishId(command.TeamId) || MissingPublishId(command.MemberId) ||
                command.VerifiedGeneration is { } generationId && MissingPublishId(generationId)))
                throw new ArgumentException("Usage: fufucode team publish <team> <member> [--verified-generation ID]");
            if (command is { Action: "wait", TimeoutSeconds: <= 0 })
                throw new ArgumentException("timeoutSeconds must be positive when specified.");
            if (command.Action == "summon" && (string.IsNullOrWhiteSpace(command.Goal) ||
                command.Tasks?.Any(task => task is null || string.IsNullOrWhiteSpace(task.Prompt)) == true))
                throw new ArgumentException("Expected a goal and non-empty task prompts.");
            return command;
        }
        catch (JsonException e) { throw new ArgumentException(e.Message, e); }
    }

    // Let humans name permission flags in commands without changing the existing JSON output format.
    private static readonly JsonSerializerOptions Invocation = new(Wire) { Converters = { new JsonStringEnumConverter() } };

    private static TeamCommand? ParseInvocation(string json)
    {
        var input = JsonSerializer.Deserialize<JsonElement>(json, Wire);
        var command = input.Deserialize<TeamCommand>(Invocation);
        // Reject even a null memberId: a missing member variable must never broaden deletion to a whole team.
        if (command?.Action == "delete" && input.EnumerateObject().Any(p => p.Name is not ("action" or "teamId")))
            throw new ArgumentException(DeleteUsage);
        return command;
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
        if (mcp && (options.SessionId != null || active != null || options.AutoApprove || options.PermissionMode != null))
            throw new ArgumentException("Start team mcp outside a session, without permission or approval overrides.");
        var command = mcp ? null : Parse(args, args is ["invoke"] ? await Console.In.ReadToEndAsync(ct) : null);
        if (command?.Action == "delete" && options.SessionId != null)
            throw new ArgumentException(DeleteUsage);
        var layout = new AppDataLayout(options.AppDataRoot);
        string clientName = mcp ? "labmen-mcp" : "cli-team";
        await using var client = Program.StartHostForTesting
            ? await HostLauncher.ConnectOrStartAsync(layout, clientName, cancellationToken: ct)
            : await FumoHostClient.ConnectAsync(layout, clientName, ct);

        async Task<TeamResult> ExecuteAsync(TeamCommand request, CancellationToken token)
        {
            if (request.Action == "summon")
            {
                var origin = mcp ? null : options.SessionId ?? active ?? request.MemberId;
                if (origin is null)
                {
                    try
                    {
                        var info = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                            new HostCreateArgs(AppDataLayout.NormalizeProjectPath(options.ProjectPath),
                                CheckpointsMode: options.CheckpointsMode, MaxIterations: options.MaxIterations), token);
                        origin = info.Id;
                    }
                    catch (HostRequestException ex) when (ex.Error == "project-trust-required")
                    {
                        throw new InvalidOperationException(mcp
                            ? "该项目需要人类先确认信任。MCP 不能代为授权。"
                            : CliTrustCommands.RequiredMessage, ex);
                    }
                }
                request = request with { MemberId = origin };
            }
            // The external RPC is connection-scoped. Never fall back to the human channel on error.
            return mcp ? await client.TeamExternalAsync(request, token) : await client.TeamAsync(request, token);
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
