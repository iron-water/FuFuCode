using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

/// <summary>One stdio connection owns only the teams it summoned. Never delegate a human reply or global list.</summary>
internal static class LabmenMcpServer
{
    private sealed record TaskInput(string Prompt, string? Name = null, string? Workspace = null, string? Template = null);
    private sealed record Arguments(string Action, string? Goal = null, string? TeamId = null,
        string? MemberId = null, string? Body = null, string[]? Prompts = null,
        TaskInput[]? Tasks = null, string? Workspace = null, string? DoneWhen = null, int? TimeoutSeconds = null);

    private static readonly object WorkspaceSchema = new { type = "string", @enum = new[] { "none", "shared_ro", "shared_rw", "fork" } };

    private static readonly object Tool = new
    {
        name = "team",
        description = "Summon a new team in the configured project and wait/coordinate/publish its members. Use returned teamId and memberId for follow-up operations within this connection.",
        inputSchema = new
        {
            type = "object", additionalProperties = false, required = new[] { "action" },
            properties = new
            {
                action = new { type = "string", @enum = new[] { "summon", "list", "status", "bill", "send", "steer", "wait", "read_result", "stop", "publish" } },
                goal = new { type = "string" },
                prompts = new { type = "array", items = new { type = "string" } },
                tasks = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object", additionalProperties = false, required = new[] { "prompt" },
                        properties = new
                        {
                            prompt = new { type = "string" },
                            name = new { type = "string" },
                            workspace = WorkspaceSchema,
                            template = new { type = "string" }
                        }
                    }
                },
                workspace = WorkspaceSchema,
                doneWhen = new { type = "string" },
                timeoutSeconds = new { type = "integer", minimum = 1 },
                teamId = new { type = "string" }, memberId = new { type = "string" }, body = new { type = "string" }
            }
        }
    };

    internal static async Task RunAsync(TextReader input, TextWriter output,
        Func<TeamCommand, CancellationToken, Task<TeamResult>> execute, CancellationToken ct)
    {
        var owned = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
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
            if (args == null) return Error(-32602, "Missing arguments");
            object Content(string text, bool isError = false) => Result(new { content = new[] { new { type = "text", text } }, isError });
            try
            {
                TeamResult result;
                if (args.Action == "summon" && args.TeamId == null && args.MemberId == null && args.Body == null &&
                    args.TimeoutSeconds == null && !string.IsNullOrWhiteSpace(args.Goal) &&
                    !(args.Prompts != null && args.Tasks != null) &&
                    args.Prompts?.Any(string.IsNullOrWhiteSpace) != true &&
                    (args.Tasks == null || args.Tasks.Length > 0 && args.Tasks.All(t => t != null && !string.IsNullOrWhiteSpace(t.Prompt))))
                {
                    var tasks = args.Tasks?.Select(t => new TeamTask(t.Prompt, t.Name, t.Workspace, t.Template)).ToArray()
                        ?? args.Prompts?.Select(prompt => new TeamTask(prompt)).ToArray();
                    result = await execute(new("summon", Goal: args.Goal, Tasks: tasks,
                        Workspace: args.Workspace, DoneWhen: args.DoneWhen), ct);
                    if (result.Teams.Length > 1) return Content("Unexpected summon response", true);
                }
                else if (args.Action == "list")
                {
                    return Content(JsonSerializer.Serialize(new { teamIds = owned.Keys }, CliTeamCommands.Wire));
                }
                else if (args.TeamId is { } team && owned.TryGetValue(team, out var members))
                {
                    var command = args.Action switch
                    {
                        "status" or "bill" => new TeamCommand(args.Action, team),
                        "wait" when (args.MemberId == null || members.Contains(args.MemberId)) &&
                            (args.TimeoutSeconds == null || args.TimeoutSeconds > 0)
                            => new TeamCommand("wait", team, args.MemberId, TimeoutSeconds: args.TimeoutSeconds),
                        "read_result" when args.MemberId == null || members.Contains(args.MemberId)
                            => new TeamCommand("read_result", team, args.MemberId),
                        "stop" or "publish" when args.MemberId != null && members.Contains(args.MemberId)
                            => new TeamCommand(args.Action, team, args.MemberId),
                        "send" or "steer" when args.MemberId != null && members.Contains(args.MemberId) && !string.IsNullOrWhiteSpace(args.Body)
                            => new TeamCommand(args.Action, team, args.MemberId, Body: args.Body),
                        _ => null
                    };
                    if (command == null) return Error(-32602, "Invalid action or target");
                    result = await execute(command, ct);
                    if (result.Teams.Any(t => t.Id != team)) return Content("Unexpected team response", true);
                }
                else return Error(-32602, "Invalid action or team outside this connection");
                foreach (var snapshot in result.Teams)
                    owned[snapshot.Id] = snapshot.Members.Where(m => m.OperatorId != null).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                return Content(JsonSerializer.Serialize(result, CliTeamCommands.Wire));
            }
            catch (Exception error) when (error is HostRequestException or HostUnavailableException or IOException)
            {
                return Content(error.Message, true);
            }
        }
    }
}
