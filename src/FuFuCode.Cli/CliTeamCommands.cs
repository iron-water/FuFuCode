using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static partial class CliTeamCommands
{
    internal const string Usage = """
        fufucode team list | status <team> | bill <team> | observe <team>
        fufucode team summon [--session ID] [--project PATH] [--wait [--timeout SECONDS]] <goal...>
        fufucode team send|steer <team> <member> <text...>
        fufucode team stop <team> <member>
        fufucode team publish <team> <member> [--verified-generation ID]
        fufucode team batch <team> <member>              Read a JSON array of PowerShell steps from stdin (Windows, human only)
        fufucode team export <teamId> [memberId]           Export to the project working tree
        fufucode team delete <teamId>                      Delete the entire team only
        fufucode team wait <team> [member] [timeoutSeconds]
        fufucode team read_result <team> [member]
        fufucode team attach <team> <sessionId> [ownerId]
        fufucode team connect <team> <member> <other> [--timeout SECONDS]  Introduce two members; no expiry by default
        fufucode team policy <team> <member>                Read a TeamPolicy JSON patch from stdin
        fufucode team board list <team> | board read <team> <entryId> | board post <team> <title> <body...>
        fufucode team reply <team> <receiptId-or-callId> <text...>
        fufucode team lifetime <team> auto|finish|suspend|cancel
        fufucode team resolve-conflict <team> <noticeId>
        fufucode team invoke [--session ID] [--wait [--timeout SECONDS]]  Read a TeamCommand JSON object from stdin
        fufucode team mcp [--project PATH]                  MCP stdio for new and existing teams (non-human operator)

        Summon creates a headless origin in the selected project unless a session is selected.
        --wait is for summon only. It prints just the new members' results in task order and returns nonzero
        on failure or cancellation. No deadline unless --timeout (or invoke's timeoutSeconds) is given.
        Timing out stops waiting, not the members. Policy patches use named permission flags.
        --wait --json returns {teamId,members:[{id,name,state,result,outputWarning}]}.
        Batch is a human opt-in for a fork member: one complete PowerShell 7 script runs as a single
        foreground run_command in that member's view, every finished step seals a checkpoint and
        nothing is published. Steps are never spliced from model tool calls.
        Status and bill include doneWhen, bill.publishChecks and bill.verifiedPublications.
        Policy patch example: {"requirePublishCheck":true,"transferable":"Publish, Introduce"}
        MCP: list teams, then attach using teamId only. This does not grant human control.
        Humans: use team reply for questions; use approve --session <member> accept|reject <id> for approvals.
        Example input for invoke
          {"action":"summon","goal":"review","tasks":[{"prompt":"read parser"},{"prompt":"read tests"}]}
          {"action":"policy","teamId":"t","memberId":"m","policy":{"transferable":"Publish, Introduce"}}
        Use --json for compact JSON output. Without --wait, summon returns the initial snapshot immediately.
        """;

    private const string DeleteUsage = "Usage: fufucode team delete <teamId>. Only whole teams can be deleted; do not specify a member or session.";
    private const string BatchUsage = "Usage: fufucode team batch <team> <member>. Read a JSON array of complete PowerShell step scripts from stdin.";

    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<Core.Backend.MemberSchemaMode>() },
        PropertyNameCaseInsensitive = false
    };

    private static readonly JsonSerializerOptions Pretty = new(Wire)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    internal static TeamCommand Parse(IReadOnlyList<string> args, string? json = null) => ParseCall(args, json).Command;

    internal static (TeamCommand Command, bool Wait) ParseCall(IReadOnlyList<string> args, string? json = null, bool literal = false)
    {
        var wait = false;
        int? timeout = null;
        if (args is ["invoke", ..] || !literal && args is ["summon", ..])
            args = ExtractWaitOptions(args, out wait, out timeout);
        string Text(int start) => string.Join(' ', args.Skip(start));
        static bool MissingId(string? value) => string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal);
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
                ["wait", var team, var member, var duration] when int.TryParse(duration, out var secs) && secs > 0 =>
                    new TeamCommand("wait", team, member, TimeoutSeconds: secs),
                ["summon", _, ..] => new TeamCommand("summon", Goal: Text(1)),
                ["send" or "steer", var team, var member, _, ..] => new TeamCommand(args[0], team, member, Body: Text(3)),
                ["publish", var team, var member, "--verified-generation", var generation] =>
                    new TeamCommand("publish", team, member, VerifiedGeneration: generation),
                ["batch", var team, var member] when json != null =>
                    new TeamCommand("batch", team, member) { Steps = ParseBatchSteps(json) },
                ["stop" or "publish", var team, var member] => new TeamCommand(args[0], team, member),
                ["attach", var team, var session] => new TeamCommand("attach", team, session),
                ["attach", var team, var session, var owner] => new TeamCommand("attach", team, session, OtherId: owner),
                ["connect", var team, var a, var b] => new TeamCommand("connect", team, a, OtherId: b),
                ["connect", var team, var a, var b, "--timeout", var lifetime] =>
                    new TeamCommand("connect", team, a, OtherId: b, TimeoutSeconds: PositiveSeconds(lifetime)),
                ["policy", var team, var member] when json != null =>
                    new TeamCommand("policy", team, member, Policy: JsonSerializer.Deserialize<TeamPolicy>(json, PolicyPatch)),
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
            if (command.Action == "publish" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                command.VerifiedGeneration is { } generationId && MissingId(generationId)))
                throw new ArgumentException("Usage: fufucode team publish <team> <member> [--verified-generation ID]");
            if (command.Action == "batch" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                command.Steps is not { Length: > 0 } batchSteps || batchSteps.Any(string.IsNullOrWhiteSpace)))
                throw new ArgumentException(BatchUsage);
            if (command.Action == "connect" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                MissingId(command.OtherId) || command.MemberId == command.OtherId))
                throw new ArgumentException("Expected a team ID and two different member IDs.");
            if (command.Action == "policy" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                command.Policy == null || command.Policy == new TeamPolicy()))
                throw new ArgumentException("Expected a team ID, a member ID and a non-empty policy patch.");
            if (wait && command.Action != "summon") throw new ArgumentException("--wait requires a summon command.");
            if (timeout != null && command.TimeoutSeconds != null)
                throw new ArgumentException("Specify the timeout only once.");
            if (timeout != null) command = command with { TimeoutSeconds = timeout };
            if (!wait && command is { Action: "summon", TimeoutSeconds: not null })
                throw new ArgumentException("A summon timeout requires --wait.");
            if (command is { Action: "wait" or "connect" or "summon", TimeoutSeconds: <= 0 })
                throw new ArgumentException("timeoutSeconds must be positive when specified.");
            if (command.Action == "summon" && (command.Tasks is [] || command.Tasks == null && string.IsNullOrWhiteSpace(command.Goal) ||
                command.Tasks?.Any(task => task is null || string.IsNullOrWhiteSpace(task.Prompt)) == true))
                throw new ArgumentException("Expected a goal or non-empty task prompts.");
            return (command, wait);
        }
        catch (JsonException e) { throw new ArgumentException(e.Message, e); }
    }

    // Let humans name permission flags in commands without changing the existing JSON output format.
    private static readonly JsonSerializerOptions Invocation = new(Wire) { Converters = { new JsonStringEnumConverter() } };
    private static readonly JsonSerializerOptions PolicyPatch = new(Wire)
    {
        NumberHandling = JsonNumberHandling.Strict,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static TeamCommand? ParseInvocation(string json)
    {
        var input = JsonSerializer.Deserialize<JsonElement>(json, Wire);
        var command = input.Deserialize<TeamCommand>(Invocation);
        // Reject even a null memberId: a missing member variable must never broaden deletion to a whole team.
        if (command?.Action == "delete" && input.EnumerateObject().Any(p => p.Name is not ("action" or "teamId")))
            throw new ArgumentException(DeleteUsage);
        return command;
    }

    // One explicit list of complete PowerShell steps from the human; nothing is split or merged.
    private static string[] ParseBatchSteps(string json)
    {
        var steps = JsonSerializer.Deserialize<string[]>(json, Invocation) ?? [];
        if (steps.Length == 0 || steps.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("batch 需要 stdin 中的非空 PowerShell 步骤数组。");
        return steps;
    }

    public static async Task<int> RunAsync(CliOptions options, string? active, TextWriter output, CancellationToken ct,
        TextReader? input = null)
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
        TeamCommand? command = null;
        var wait = false;
        if (!mcp)
        {
            var json = args is ["invoke", ..] or ["policy", _, _] or ["batch", _, _] ? await (input ?? Console.In).ReadToEndAsync(ct) : null;
            (command, wait) = ParseCall(args, json, options.LiteralArguments);
            if (command.Action == "delete" && options.SessionId != null) throw new ArgumentException(DeleteUsage);
            if (command.Action == "summon")
            {
                var selected = options.SessionId ?? active;
                if (command.MemberId is { } origin && (string.IsNullOrWhiteSpace(origin) || selected != null && selected != origin))
                    throw new ArgumentException("The summon memberId must match the selected session.");
                command = command with { MemberId = selected ?? command.MemberId };
                if (command.TeamId != null && (string.IsNullOrWhiteSpace(command.TeamId) || command.MemberId == null))
                    throw new ArgumentException("Summoning into a team requires its ID and an existing origin session.");
            }
        }
        var layout = new AppDataLayout(options.AppDataRoot);
        string clientName = mcp ? "labmen-mcp" : "cli-team";
        await using var client = Program.StartHostForTesting
            ? await HostLauncher.ConnectOrStartAsync(layout, clientName, cancellationToken: ct)
            : await FumoHostClient.ConnectAsync(layout, clientName, ct);

        async Task<TeamCommand> WithOriginAsync(TeamCommand request, CancellationToken token)
        {
            if (request.Action != "summon" || !mcp && request.MemberId != null) return request;
            try
            {
                var info = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                    new HostCreateArgs(AppDataLayout.NormalizeProjectPath(options.ProjectPath),
                        CheckpointsMode: options.CheckpointsMode, MaxIterations: options.MaxIterations), token);
                return request with { MemberId = info.Id };
            }
            catch (HostRequestException ex) when (ex.Error == "project-trust-required")
            {
                throw new InvalidOperationException(mcp
                    ? "该项目需要人类先确认信任。MCP 不能代为授权。"
                    : CliTrustCommands.RequiredMessage, ex);
            }
        }

        if (mcp)
        {
            var utf8 = new UTF8Encoding(false);
            using var reader = new StreamReader(Console.OpenStandardInput(), utf8, leaveOpen: true);
            await using var writer = new StreamWriter(Console.OpenStandardOutput(), utf8, leaveOpen: true);
            // The external RPC is connection-scoped. Never fall back to the human channel on error.
            await LabmenMcpServer.RunAsync(reader, writer, async (request, token) =>
                await client.TeamExternalAsync(await WithOriginAsync(request, token), token), ct);
            return 0;
        }

        command = await WithOriginAsync(command!, ct);
        var result = await client.TeamAsync(wait ? command with { TimeoutSeconds = null } : command, ct);
        if (wait) return await WriteSummonResultsAsync(command, result, client.TeamAsync, options.Json, output, ct);
        await output.WriteLineAsync(JsonSerializer.Serialize(result, options.Json ? Wire : Pretty));
        return 0;
    }
}
