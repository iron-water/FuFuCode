using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Authenticated model entry point. Only TeamRuntime resolves membership, edges and grants.</summary>
internal sealed class TeamTools(TeamRuntime runtime, string sessionId, bool member) : ICapabilityProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    private static readonly Surface Team = new(CapabilityNames.Team,
        "召集用 summon + goal 或 tasks[]，每项可选 model/effort。list/status 查团队，send/steer 发消息，wait 等待（可设 timeoutSeconds），reply 用 inReplyTo 答复。publish 发布，stop 停止。connect 需 memberId 和 otherId，attach 将空闲同项目会话接入（需 memberId）。policy 在宿主授权内调整空闲下属未锁项，未指定项保持，标志用逗号分隔。",
        ["summon", "send", "steer", "wait", "stop", "status", "list", "read_result", "connect", "attach", "observe", "bill", "policy", "reply", "publish"],
        ["memberId", "goal", "tasks", "workspace", "doneWhen", "body", "inReplyTo", "otherId", "timeoutSeconds", "refs", "policy"]);
    private static readonly Surface Msg = new(CapabilityNames.Msg,
        "沿连接边给 memberId 发 body。ask 默认阻塞，可设 blocking=false。reply 用 inReplyTo 关联问题。",
        ["send", "ask", "reply"], ["memberId", "body", "inReplyTo", "blocking", "refs"]);
    private static readonly Surface Board = new(CapabilityNames.Board,
        "共享事实板。post 追加 title 和 body，不唤醒成员。list 查标题，read 按 id 读全文。",
        ["post", "list", "read"], ["title", "body", "id", "refs", "tags", "supersedes"]);

    public IEnumerable<Capability> Capabilities
    {
        get
        {
            yield return Bind(Team);
            if (!member) yield break;
            yield return Bind(Msg);
            yield return Bind(Board);
        }
    }

    internal static bool IsReadOnly(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("action", out var action) ||
                action.ValueKind != JsonValueKind.String)
                return false;
            var name = action.GetString()?.Trim();
            return call.Name switch
            {
                CapabilityNames.Team => name is "list" or "status" or "observe" or "bill" or "read_result",
                CapabilityNames.Board => name is "list" or "read",
                _ => false,
            };
        }
        catch (JsonException) { return false; }
    }

    private Capability Bind(Surface surface)
    {
        var descriptor = CapabilityDescriptor.Meta(surface.Definition, ToolEffect.Session, origin: "host:labmen") with
        {
            Suspendable = surface != Board,
            IsReadOnlyCall = IsReadOnly,
            CustomClaim = (call, _) => new("labmen:" + sessionId,
                IsReadOnly(call) ? ResourceAccess.Read : ResourceAccess.Exclusive),
        };
        return new(descriptor, async (call, token) =>
        {
            try
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
                var command = Parse(call, surface.Definition.Name);
                var result = await runtime.ExecuteAsync(command, sessionId, token).ConfigureAwait(false);
                return Render(call.Id, command, result);
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException
                or UnauthorizedAccessException or KeyNotFoundException or NotSupportedException or TimeoutException)
            {
                return new(call.Id, false, e.Message);
            }
        });
    }

    internal static TeamCommand Parse(PureToolCall call, string expectedName)
    {
        if (call.Name != expectedName) throw new UnauthorizedAccessException("工具名与路由不符。");
        var surface = call.Name switch
        {
            CapabilityNames.Team => Team,
            CapabilityNames.Msg => Msg,
            CapabilityNames.Board => Board,
            _ => throw new UnauthorizedAccessException("未知协作工具。"),
        };
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        foreach (var field in doc.RootElement.EnumerateObject())
            if (!surface.Fields.Contains(field.Name)) throw new ArgumentException($"不允许的参数 {field.Name}。");
        var command = doc.RootElement.Deserialize<TeamCommand>(Json) ?? throw new JsonException();
        if (!surface.Actions.Contains(command.Action)) throw new ArgumentException("该工具不支持此动作。");
        if (doc.RootElement.TryGetProperty("policy", out var policy) &&
            (policy.ValueKind != JsonValueKind.Object || policy.TryGetProperty("locks", out _) || policy.TryGetProperty("reset", out _) ||
             policy.TryGetProperty("transferable", out _) || policy.TryGetProperty("nonTransferable", out _) ||
             command.Policy is { } patch && (patch.Restore & AgentPolicyField.Transferable) != 0))
            throw new ArgumentException("模型不能提交锁、传递掩码或重置预填值。");
        if ((command.Action == "policy") != (command.Policy != null) || command.Policy == new TeamPolicy())
            throw new ArgumentException("仅 policy 动作可提交非空的权限补丁。");
        if (command.TimeoutSeconds is <= 0) throw new ArgumentException("timeoutSeconds 必须为正整数。");
        if (command.Tasks is { } tasks && (tasks.Length == 0 || tasks.Any(t => string.IsNullOrWhiteSpace(t?.Prompt))))
            throw new ArgumentException("tasks 必须包含有效的 prompt。");
        if (command.Action is "ask" or "wait")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(call.Id);
            command = command with { Id = call.Id };
        }
        if (command.Action == "summon" && command.MemberId is not null)
            throw new ArgumentException("调集者由宿主确定。");
        return surface == Board && command.Action == "list" ? command with { Action = "board_list" } : command;
    }

    internal static PureToolResult Render(string callId, TeamCommand command, TeamResult result)
    {
        if (command.Action is "ask" or "wait" && result.Message == "suspended")
            return new(callId, true, result.Message) { Suspension = new(command.MemberId ?? "team", command.Blocking) };
        // Avoid injecting every member's transcript, inbox and board bodies on a simple acknowledgement.
        object output = command.Action switch
        {
            "board_list" => result.Teams.SelectMany(t => t.Board).Select(e => e with { Body = null }),
            "post" or "read" => new { result.Entry, result.Message },
            "send" or "steer" or "ask" or "reply" or "publish" => new { result.Message },
            "policy" => new { result.Policy },
            "status" or "observe" => new { result.Message, teams = result.Teams.Select(t => new
            {
                t.Id, t.Goal, t.DoneWhen, t.Edges, members = t.Members.Select(m => new
                {
                    m.Id, m.Name, m.State, m.OperatorId, m.WaitingFor, m.WaitDeadline, m.BatchDoneWhen, m.Policy, m.PolicyPrefill,
                }),
            }) },
            "bill" => result.Teams.Select(t => new { t.Id, t.Bill }),
            "list" => result.Teams.Select(t => new { t.Id, t.Goal, t.Updated }),
            "read_result" or "wait" => result.Teams.SelectMany(t => t.Members)
                .Where(m => command.MemberId is null || m.Id == command.MemberId)
                .Select(m => new { m.Id, m.Name, m.State, m.Result, m.OutputWarning, m.Tokens, m.UnknownTokenMessages }),
            _ => new { result.Message, result.CreatedMemberIds, teams = result.Teams.Select(t => new
            {
                t.Id, t.Goal, t.Edges, members = t.Members.Select(m => new { m.Id, m.Name, m.State, m.OperatorId, m.WaitingFor }),
            }) },
        };
        return new(callId, true, JsonSerializer.Serialize(output, Json));
    }

    // One field set drives both the advertised schema and the dispatch allowlist.
    private sealed class Surface(string name, string description, string[] actions, string[] fields)
    {
        public string[] Actions { get; } = actions;
        public HashSet<string> Fields { get; } = ["action", "teamId", .. fields];
        public PureToolDefinition Definition { get; } = new(name, description, Schema(actions, fields));

        private static string Schema(string[] actions, string[] fields)
        {
            static object Flags<T>() where T : struct, Enum => new { type = "string", description = string.Join(", ", Enum.GetNames<T>()) };
            var toggle = new { type = "boolean" };
            var positive = new { type = "integer", minimum = 1 };
            var text = new { type = "string" };
            var workspace = new { type = "string", @enum = new[] { "none", "shared_ro", "shared_rw", "fork" } };
            var properties = new Dictionary<string, object>
            {
                ["action"] = new { type = "string", @enum = actions }, ["teamId"] = text,
            };
            foreach (var field in fields)
                properties[field] = field switch
                {
                    "policy" => new
                    {
                        type = "object", additionalProperties = false, minProperties = 1,
                        properties = new
                        {
                            approval = new { type = "string", @enum = Enum.GetNames<ApprovalLevel>() },
                            effects = Flags<ToolEffect>(), grants = Flags<AgentGrants>(), edges = Flags<AgentEdges>(),
                            modelGrants = Flags<ModelGrant>(), allowModelOverride = toggle,
                            defaultModel = text, defaultEffort = text, allowedModels = new { type = "array", items = text },
                            maxTurnsCeiling = positive,
                            restore = new { type = "string", description = "恢复到宿主授权上限，可用逗号分隔 Tools, MaxDepth, MaxConcurrency, MaxBatchSize, MaxTurnsCeiling, DefaultModel, DefaultEffort" },
                            workspaces = Flags<MemberWorkspaceFlags>(), tools = new { type = "array", items = text },
                            enabled = toggle, allowAttach = toggle, allowFork = toggle, requirePublishCheck = toggle,
                            allowMcp = toggle, allowSkills = toggle, allowScripts = toggle, allowExtensions = toggle,
                            maxDepth = new { type = "integer", minimum = 0 }, maxConcurrency = positive, maxBatchSize = positive,
                        },
                    },
                    "workspace" => workspace,
                    "tasks" => new { type = "array", minItems = 1, items = new
                    {
                        type = "object", additionalProperties = false, required = new[] { "prompt" },
                        properties = new { prompt = text, name = text, workspace, template = text, model = text, effort = text,
                            outputSchema = text, schemaMode = new { type = "string", @enum = new[] { "Permissive", "Strict" } } },
                    } },
                    "blocking" => new { type = "boolean" },
                    "timeoutSeconds" => new { type = "integer", minimum = 1 },
                    "refs" or "tags" or "supersedes" => new { type = "array", items = text },
                    _ => text,
                };
            return JsonSerializer.Serialize(new { type = "object", additionalProperties = false, properties,
                required = new[] { "action" } }, Json);
        }
    }
}
