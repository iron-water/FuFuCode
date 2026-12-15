using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

/// <summary>External operator only. FumoHost owns the connection's attachments and rechecks grants on each action.</summary>
internal static class LabmenMcpServer
{
    private sealed record TaskInput(string Prompt, string? Name = null, string? Workspace = null, string? Template = null,
        string? OutputSchema = null, string? SchemaMode = null);
    private sealed record Arguments(string Action, string? Goal = null, string? TeamId = null,
        string? MemberId = null, string? Body = null, string[]? Prompts = null,
        TaskInput[]? Tasks = null, string? Workspace = null, string? DoneWhen = null, int? TimeoutSeconds = null,
        string? Id = null);

    private static readonly string[] Workspaces = ["none", "shared_ro", "shared_rw", "fork"];
    private static readonly object WorkspaceSchema = new { type = "string", @enum = Workspaces };

    private static readonly object Tool = new
    {
        name = "team",
        description = "List and inspect existing teams. Use attach with teamId only, or summon a new team in the configured project. " +
            "Then send, steer or stop a direct child of the root if permitted. This connection cannot approve, reply as a human, change permissions or publish.",
        inputSchema = new
        {
            type = "object", additionalProperties = false, required = new[] { "action" },
            properties = new
            {
                action = new { type = "string", @enum = new[] { "list", "status", "observe", "bill", "board_list", "read", "wait", "read_result", "summon", "attach", "send", "steer", "stop" } },
                goal = new { type = "string" },
                prompts = new { type = "array", minItems = 1, items = new { type = "string" } },
                tasks = new
                {
                    type = "array", minItems = 1,
                    items = new
                    {
                        type = "object", additionalProperties = false, required = new[] { "prompt" },
                        properties = new
                        {
                            prompt = new { type = "string" },
                            name = new { type = "string" },
                            workspace = WorkspaceSchema,
                            template = new { type = "string" },
                            outputSchema = new { type = "string" },
                            schemaMode = new { type = "string", @enum = new[] { "Strict", "Permissive" } }
                        }
                    }
                },
                workspace = WorkspaceSchema,
                doneWhen = new { type = "string" },
                timeoutSeconds = new { type = "integer", minimum = 1 },
                teamId = new { type = "string" }, memberId = new { type = "string" }, body = new { type = "string" },
                id = new { type = "string", description = "Board entry ID for read" }
            }
        }
    };

    internal static async Task RunAsync(TextReader input, TextWriter output,
        Func<TeamCommand, CancellationToken, Task<TeamResult>> execute, CancellationToken ct)
    {
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = await HandleAsync(line);
            if (response is null) continue;
            await output.WriteLineAsync(JsonSerializer.Serialize(response, CliTeamCommands.Wire).AsMemory(), ct);
            await output.FlushAsync(ct);
        }

        async Task<object?> HandleAsync(string line)
        {
            JsonElement? id = null;
            object Error(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
            object Result(object result) => new { jsonrpc = "2.0", id, result };
            JsonElement root;
            try { root = JsonSerializer.Deserialize<JsonElement>(line, CliTeamCommands.Wire); }
            catch (JsonException) { return Error(-32700, "Invalid JSON"); }
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("jsonrpc", out var version) ||
                version.ToString() != "2.0" || !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                return Error(-32600, "Invalid request");
            if (!root.TryGetProperty("id", out var requestId)) return null;
            if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return Error(-32600, "Invalid ID");
            id = requestId;
            switch (method.GetString())
            {
                case "ping": return Result(new { });
                case "initialize": return Result(new
                {
                    protocolVersion = "2025-06-18", capabilities = new { tools = new { } },
                    serverInfo = new { name = "fufucode-labmen", version = "1.0.0" }
                });
                case "tools/list": return Result(new { tools = new[] { Tool } });
                case "tools/call": break;
                default: return Error(-32601, "Unknown method");
            }
            if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object ||
                !p.TryGetProperty("name", out var name) || name.ToString() != "team" ||
                !p.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object)
                return Error(-32602, "Expected team arguments");
            Arguments? args;
            try { args = arguments.Deserialize<Arguments>(CliTeamCommands.Wire); }
            catch (JsonException) { return Error(-32602, "Invalid team arguments"); }
            if (args == null || ToCommand(args) is not { } command)
                return Error(-32602, "Invalid external operator action or arguments");
            object Content(string text, bool isError = false) => Result(new { content = new[] { new { type = "text", text } }, isError });
            try
            {
                var result = await execute(command, ct);
                if (command.Action == "list")
                {
                    // Keep teamIds for existing MCP callers, but use the daemon's current external view.
                    return Content(JsonSerializer.Serialize(new
                    {
                        teamIds = result.Teams.Select(t => t.Id), result.Teams
                    }, CliTeamCommands.Wire));
                }
                if (command.Action == "summon" ? result.Teams.Length != 1 : result.Teams.Any(t => t.Id != command.TeamId))
                    return Content("Unexpected team response", true);
                return Content(JsonSerializer.Serialize(result, CliTeamCommands.Wire));
            }
            catch (Exception error) when (error is HostRequestException or HostUnavailableException or IOException or InvalidOperationException)
            {
                return Content(error.Message, true);
            }
        }
    }

    // Never deserialize arbitrary TeamCommand fields from MCP. In particular, attach takes only a team ID;
    // it cannot add a session, choose an operator, supply a policy or answer an outstanding human request.
    private static TeamCommand? ToCommand(Arguments args)
    {
        if (args.Action == "summon")
        {
            if (args.TeamId != null || args.MemberId != null || args.Body != null || args.Id != null ||
                args.TimeoutSeconds != null || string.IsNullOrWhiteSpace(args.Goal) ||
                args.Prompts != null && args.Tasks != null || !ValidWorkspace(args.Workspace) ||
                args.Prompts is [] || args.Prompts?.Any(string.IsNullOrWhiteSpace) == true ||
                args.Tasks is [] || args.Tasks?.Any(t => t == null || string.IsNullOrWhiteSpace(t.Prompt) || !ValidWorkspace(t.Workspace) ||
                    t.SchemaMode is not (null or "Strict" or "Permissive")) == true)
                return null;
            var tasks = args.Tasks?.Select(t => new TeamTask(t.Prompt, t.Name, t.Workspace, t.Template, t.OutputSchema,
                t.SchemaMode == null ? null : Enum.Parse<Core.Backend.MemberSchemaMode>(t.SchemaMode))).ToArray()
                ?? args.Prompts?.Select(prompt => new TeamTask(prompt)).ToArray();
            return new("summon", Goal: args.Goal, Tasks: tasks, Workspace: args.Workspace, DoneWhen: args.DoneWhen);
        }
        if (args.Goal != null || args.Prompts != null || args.Tasks != null || args.Workspace != null || args.DoneWhen != null ||
            args.Body != null && args.Action is not ("send" or "steer") || args.Id != null && args.Action != "read" ||
            args.TimeoutSeconds != null && (args.Action != "wait" || args.TimeoutSeconds <= 0) ||
            args.MemberId != null && string.IsNullOrWhiteSpace(args.MemberId)) return null;
        if (args is { Action: "list", TeamId: null, MemberId: null }) return new("list");
        if (string.IsNullOrWhiteSpace(args.TeamId)) return null;
        return args.Action switch
        {
            "attach" or "status" or "observe" or "bill" or "board_list" when args.MemberId == null
                => new(args.Action, args.TeamId),
            "read" when args.MemberId == null && !string.IsNullOrWhiteSpace(args.Id)
                => new("read", args.TeamId, Id: args.Id),
            "wait" or "read_result" => new(args.Action, args.TeamId, args.MemberId, TimeoutSeconds: args.TimeoutSeconds),
            "stop" when args.MemberId != null => new("stop", args.TeamId, args.MemberId),
            "send" or "steer" when args.MemberId != null && !string.IsNullOrWhiteSpace(args.Body)
                => new(args.Action, args.TeamId, args.MemberId, Body: args.Body),
            _ => null
        };
    }

    private static bool ValidWorkspace(string? value) => value is null || Workspaces.Contains(value);
}
