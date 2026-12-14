using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

public sealed record NativeSubagentDescriptor(string Name, string Description, string Mode);

public sealed record NativeSubagentProgress(
    string JobId,
    string Agent,
    string Kind,
    string? Detail,
    string? ParentJobId = null,
    string? Description = null);

/// <summary>后台异步子代理完成通知（用于推式唤醒父会话或在下轮模型请求前尾部注入）。</summary>
public sealed record NativeSubagentNotification(
    string JobId,
    string Agent,
    string Workspace,
    bool Success,
    bool Stopped,
    int Turn,
    string CardContent,
    string? Description = null,
    bool Truncated = false);

/// <summary>宿主用于展示与单作业控制（取消 / 恢复续跑）的子代理线程快照。</summary>
public sealed record NativeSubagentJobSnapshot(
    string JobId,
    string Agent,
    string Workspace,
    string State,
    int TurnCount,
    long ElapsedMs,
    int ToolCalls,
    bool Resumable,
    bool CanStop,
    string? Description = null,
    string? ParentJobId = null,
    string? LastDetail = null,
    DateTimeOffset? FirstAt = null,
    DateTimeOffset? LastAt = null);

/// <summary>宿主单作业控制操作结果（取消 / 恢复续跑）。</summary>
public sealed record NativeSubagentControlResult(bool Accepted, string Message, string? JobId = null);

/// <summary>原生会话与内置 Subagent 内核元工具之间的运行时契约。</summary>
public interface INativeSubagentRuntime : IAsyncDisposable
{
    bool IsActive { get; }
    /// <summary>当前策略生效的交付卡与后台通知单次内联直出字符上限。</summary>
    int InlineResultChars { get; }
    PureToolDefinition ToolDefinition { get; }
    CapabilityDescriptor BuildDescriptor();
    Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default);
    /// <summary>检测项目/用户目录内 *.md 预设是否变更并原子刷新，不丢弃已有结果句柄与对话线程。</summary>
    bool RefreshIfChanged();
    IReadOnlyList<NativeSubagentDescriptor> Agents { get; }
    string BuildPromptSection();
    /// <summary>0 工具单发轻量模型调用（会话自动命名等使用），失败返回 null 由调用方回退。</summary>
    Task<string?> RunUtilityAsync(string prompt, CancellationToken cancellationToken);
    /// <summary>会话热切换模型客户端或默认模型时同步更新，避免仍指向旧客户端/旧模型。</summary>
    void UpdateModelClient(IPureModelClient? modelClient, string? defaultModelId);
    void UpdateDefaultModel(string? defaultModelId);
    /// <summary>取消全部运行中的后台子代理（父会话 Stop/Dispose 时调用），保留已完成历史。</summary>
    void CancelAllBackground();
    /// <summary>列出本会话中所有可观察的子代理线程快照（含已中断、已完成与重启后从磁盘恢复的线程）。</summary>
    IReadOnlyList<NativeSubagentJobSnapshot> ListJobs();
    /// <summary>取消单个运行中的子代理（支持后台任务与同步批跑中的单个任务），保留上下文供恢复。</summary>
    Task<NativeSubagentControlResult> StopJobAsync(string jobId, CancellationToken cancellationToken = default);
    /// <summary>恢复或续聊指定子代理（默认后台异步执行，完成后推送 &lt;subagent_notification&gt; 唤醒父会话）。</summary>
    Task<NativeSubagentControlResult> ResumeJobAsync(string jobId, string? prompt = null, bool background = true, CancellationToken cancellationToken = default);
    Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; set; }
    Func<IReadOnlyList<PureAgentMessage>>? HistoryProvider { get; set; }
    /// <summary>父会话的项目约定段；非 fork 子代理据此获得仓库纪律（精简后注入）。</summary>
    Func<string?>? ProjectInstructionsProvider { get; set; }
    Func<GenerationFrame?>? ParentFrameProvider { get; set; }
    Func<PermissionMode>? ParentMode { get; set; }
    Func<ApprovalLevel>? ParentApprovalLevel { get; set; }
    Func<string?, CancellationToken, Task<long?>>? ContextLengthResolver { get; set; }
    Func<string?, bool?>? ImageInput { get; set; }
    Action<NativeSubagentProgress>? Progress { get; set; }
    Action<PureUsage>? OnUsage { get; set; }
    /// <summary>后台子代理（无人正在 wait 时）完成或失败后的自动推式通知回调。</summary>
    Action<NativeSubagentNotification>? OnBackgroundCompleted { get; set; }
    /// <summary>后台子代理启停状态回调：(jobId, label, isRunning)。</summary>
    Action<string, string, bool>? OnBackgroundStateChanged { get; set; }
}

/// <summary>单一 `subagent` 内核元工具的动态 Schema 构建器（按用户策略裁剪不可用字段）。</summary>
public static class NativeSubagentContract
{
    public const string ToolName = "subagent";

    private const string ResultReaderProperties = """
            "jobId": { "type": "string", "description": "[send/status/wait/stop/read_result] 交付卡或后台启动返回的任务 ID，不是文件路径" },
            "section": { "type": "string", "enum": ["report", "patch", "commands", "files", "trace"], "description": "[仅 read_result] 读取分段，默认 report；commands 为实际捕获的命令输出，不代表验收" },
            "offset": { "type": "integer", "minimum": 0, "description": "[仅 read_result] 续读上一页给出的 nextOffset；默认 0" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 32000, "description": "[仅 read_result] 单页字符数，默认 16000，上限 32000" }
        """;

    /// <summary>仅授权只读转交结果的最小 Schema（给携带 contextRefs 但未开嵌套的子代理）。</summary>
    public static PureToolDefinition ResultReader { get; } = new(
        ToolName,
        "只读父代理明确转交的子代理结果；不能派发或追问子代理。",
        $$"""
        { "type": "object", "required": ["action", "jobId"], "properties": {
            "action": { "type": "string", "enum": ["read_result"], "description": "仅支持 read_result，用于分页读取前序子代理结果" },
            {{ResultReaderProperties}}
        } }
        """);

    /// <summary>默认全功能 Schema（供文档、测试与默认宽松策略复用）。</summary>
    public static PureToolDefinition DefaultDefinition { get; } = BuildDefinition(SubagentPolicy.Default);

    public static PureToolDefinition BuildDefinition(SubagentPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var topTaskProps = BuildTaskProperties(policy, includeSharedContext: false);
        var batchTaskProps = BuildTaskProperties(policy, includeSharedContext: true);
        var topProps = new StringBuilder();
        var actionEnum = policy.AllowBackground
            ? "\"run\", \"send\", \"status\", \"wait\", \"stop\", \"list\", \"read_result\""
            : "\"run\", \"send\", \"list\", \"read_result\"";
        var actionDesc = policy.AllowBackground
            ? "操作类型，默认 run；run 派发子代理（需提供 prompt 或 tasks）；send 按 jobId 追问/纠偏；status 查运行状态；wait 等待后台任务；stop 停止后台任务；list 列出预设；read_result 分页续读"
            : "操作类型，默认 run；run 派发子代理（需提供 prompt 或 tasks）；send 按 jobId 追问已完成任务；list 列出预设；read_result 分页续读";
        topProps.AppendLine($$"""    "action": { "type": "string", "enum": [{{actionEnum}}], "description": "{{actionDesc}}" },""");
        topProps.AppendLine("""    "context": { "type": "string", "description": "[run/tasks/send] 已知线索、契约与文件路径；用 tasks[] 批跑时写在顶层即可全员共享，不必在每项重复" },""");
        if (policy.AllowBackground)
        {
            topProps.AppendLine("""    "background": { "type": "boolean", "description": "[run/tasks/send] true 后台异步执行并立即返回 jobId，完成后自动发送完成通知；默认 false 同步等待" },""");
            topProps.AppendLine("""    "jobIds": { "type": "array", "items": { "type": "string" }, "description": "[status/wait/stop] 指定多个 jobId；省略 jobId 与 jobIds 时作用于全部目标" },""");
            topProps.AppendLine("""    "waitAny": { "type": "boolean", "description": "[仅 wait] true 表示任一目标完成即返回；默认 false 等待全部完成" },""");
            topProps.AppendLine("""    "waitTimeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600, "description": "[仅 wait] 可选等待窗口秒数（1–3600）；超时仅返回当前进展，绝不取消正在运行的子代理；省略则等待直到完成" },""");
        }
        var batchEnabled = policy.MaxBatchSize is null or > 1;
        if (batchEnabled)
        {
            var maxItemsLine = policy.MaxBatchSize is { } maxBatch ? $"      \"maxItems\": {maxBatch},\n" : "";
            topProps.AppendLine($$"""
                "tasks": {
                  "type": "array",
                  "minItems": 1,
            {{maxItemsLine}}      "description": "[仅 action=run] 一次并发派发多个独立子任务（共享顶层 context）；每项仅 prompt 必填，其余参数优先用预设默认即可",
                  "items": {
                    "type": "object",
                    "required": ["prompt"],
                    "properties": {
            {{Indent(batchTaskProps, 10)}}
                    }
                  }
                },
            """);
        }
        topProps.AppendLine(Indent(topTaskProps, 4) + ",");
        topProps.AppendLine(ResultReaderProperties);

        var workspacesDesc = string.Join("/", policy.AllowedWorkspaces.WireNames());
        var schema = $$"""
        {
          "type": "object",
          "properties": {
        {{topProps.ToString().TrimEnd()}}
          }
        }
        """;

        return new PureToolDefinition(
            ToolName,
            $"派发独立上下文子代理并发探索、分片修改或执行后台任务（支持单任务{(batchEnabled ? "、tasks[] 并发批跑" : "")}" +
            $"{(policy.AllowBackground ? "、background=true 异步通知" : "")}及 send 多轮追问）。" +
            $"默认使用 default 预设（shared_rw + 全工具，含 run_command），可选工作区：{workspacesDesc}；高级参数优先保持预设默认，常规任务只传 prompt 即可。超长结果用 read_result 分页查看。",
            schema);
    }

    private static string BuildTaskProperties(SubagentPolicy policy, bool includeSharedContext)
    {
        var lines = new List<string>
        {
            """ "description": { "type": "string", "description": "[run/tasks] 3–8 词简短任务标题，用于进度与状态栏展示" }""",
            """ "name": { "type": "string", "description": "[run/tasks] 可选可读标识（小写字母/数字/-/_，≤32）；省略用默认即可" }""",
            """ "agent": { "type": "string", "description": "[run/tasks] 可选预设名（默认 default，兼容 explore/general，或 .md 预设）；内置预设已开放全工具与 shared_rw，建议用预设，无需手动指定" }""",
            """ "prompt": { "type": "string", "description": "[run/tasks/send 必填] 自包含的任务指令或追问/纠偏消息" }""",
        };
        if (includeSharedContext)
            lines.Add(""" "context": { "type": "string", "description": "[仅 tasks[] 单项] 可选任务私有补充线索，会追加在顶层共享 context 之后" }""");

        var wsNames = policy.AllowedWorkspaces.WireNames();
        if (wsNames.Count > 0)
        {
            var enumJson = string.Join(", ", wsNames.Select(n => $"\"{n}\""));
            lines.Add($$""" "workspace": { "type": "string", "enum": [{{enumJson}}], "description": "[run/tasks] 工作区模式（常规任务用默认即可）：shared_rw=共享直写与全工具（默认；并发修改须分配互不重叠文件）；shared_ro=共享只读（Plan 模式或显式只要只读隔离时传）；none=纯推理零文件工具；worktree=临时隔离副本产出补丁" }""");
        }
        if (policy.AllowedWorkspaces.HasFlag(SubagentWorkspaceFlags.Worktree))
        {
            lines.Add(""" "apply": { "type": "boolean", "description": "[run/tasks/send 且 workspace=worktree] true 时先 git apply --check 再干净合回父工作区（失败不脏树），默认 false" }""");
            lines.Add(""" "baseRef": { "type": "string", "description": "[run/tasks 且 workspace=worktree] 转交前序候选 jobId，校验补丁 SHA-256 后从其 baseHead 开临时副本复测" }""");
        }
        if (policy.AllowFork)
            lines.Add(""" "fork": { "type": "boolean", "description": "[run/tasks] true 完整复用父会话前缀（锁父模型与推理档以命中前缀缓存）；默认 false 轻装启动" }""");
        if (policy.AllowAdHoc)
        {
            lines.Add(""" "systemPrompt": { "type": "string", "description": "[run/tasks 预设覆盖] 可选临时角色系统提示词；常规任务用预设即可，无需手动填写" }""");
            lines.Add(""" "tools": { "type": "array", "items": { "type": "string" }, "description": "[run/tasks 预设覆盖] 可选工具白名单（按描述符效应与父权限求交，只缩不扩）；默认已开放全工具，无需手动指定" }""");
            lines.Add(""" "excludeTools": { "type": "array", "items": { "type": "string" }, "description": "[run/tasks 预设覆盖] 可选工具黑名单；默认无需指定" }""");
        }
        if (policy.AllowModelOverride)
        {
            lines.Add(""" "model": { "type": "string", "description": "[run/tasks 预设覆盖] 可选模型 ID（fork 时忽略；不在允许列表直接报错）；常规任务用默认/预设模型即可，无需手动指定" }""");
            var effortEnum = string.Join("\", \"", SubagentPolicy.ValidEfforts);
            lines.Add($$""" "effort": { "type": "string", "enum": ["{{effortEnum}}"], "description": "[run/tasks 预设覆盖] 可选推理强度（fork 时忽略）；常规任务用默认即可" }""");
        }
        if (policy.AllowMaxTurnsOverride)
            lines.Add(""" "maxTurns": { "type": "integer", "minimum": 1, "description": "[run/tasks/send，极难准确估算，非任务必要通通别改/请省略] 可选最大模型轮次预算；错估极易提前截断导致任务失败，默认无限制" }""");
        if (policy.AllowTimeoutOverride)
            lines.Add(""" "timeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600, "description": "[run/tasks/send，极难准确估算，非任务必要通通别改/请省略] 可选执行硬超时秒数（1–3600，超时即强行中止子代理；wait 等待请使用 waitTimeoutSeconds）" }""");
        if (policy.AllowMaxDepthOverride && policy.MaxDepth is null or > 0)
            lines.Add(""" "maxDepth": { "type": "integer", "minimum": 0, "description": "[run/tasks，极难准确估算，非任务必要通通别改/请省略] 可选剩余嵌套深度上限（只能低于或等于当前剩余深度）；保持默认即可" }""");
        if (policy.AllowApprovalOverride)
            lines.Add(""" "approvalLevel": { "type": "string", "enum": ["Automatic", "Rules", "Human"], "description": "[run/tasks 预设覆盖] 可选审批收紧档（只能比父会话更严，非必要保持默认）" }""");
        if (policy.AllowStructuredOutput)
        {
            lines.Add(""" "outputSchema": { "description": "[run/tasks 预设覆盖] 可选 JSON Schema（对象或 JSON 字符串）；仅在明确要求结构化 JSON 产出时使用" }""");
            lines.Add(""" "schemaMode": { "type": "string", "enum": ["permissive", "strict"], "description": "[run/tasks 配合 outputSchema] 默认 permissive（校验不符时保留原文并警告）；strict 直接判失败" }""");
        }
        if (policy.AllowContextRefs)
            lines.Add(""" "contextRefs": { "type": "array", "items": { "type": "string" }, "description": "[run/tasks] 明确转交给本次子代理的只读 jobId 列表，按需拉取不复制历史，无需时省略" }""");
        return string.Join(",\n", lines.Select(l => l.TrimStart()));
    }

    private static string Indent(string text, int spaces)
    {
        var pad = new string(' ', spaces);
        return string.Join("\n", text.Split('\n').Select(line => pad + line));
    }

    /// <summary>判断一次 subagent 调用是否严格只读（供 Plan 模式与 Rules 审批放行）。</summary>
    public static bool IsReadOnlyCall(
        PureToolCall call,
        AgentRegistry registry,
        Func<string, SubagentWorkspace?>? resolveThreadWorkspace = null)
    {
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "run";
            if (action is "list" or "read_result" or "status" or "wait" or "stop") return true;
            if (action is "send")
            {
                if (!root.TryGetProperty("jobId", out var j) || j.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(j.GetString()))
                    return false;
                var ws = resolveThreadWorkspace?.Invoke(j.GetString()!.Trim());
                return ws is SubagentWorkspace.None or SubagentWorkspace.SharedRo;
            }
            if (action is not "run") return false;
            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind != JsonValueKind.Null)
            {
                if (tasks.ValueKind != JsonValueKind.Array) return false;
                var count = 0;
                foreach (var item in tasks.EnumerateArray())
                {
                    count++;
                    if (item.ValueKind != JsonValueKind.Object || !TaskIsReadOnly(item, registry))
                        return false;
                }
                return count > 0;
            }
            if (!root.TryGetProperty("prompt", out var p) || p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString()))
                return true;
            return TaskIsReadOnly(root, registry);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>判断一次 subagent 调用是否会同步修改父工作区（仅同步 shared_rw 或 worktree+apply=true 需调度屏障）。</summary>
    public static bool MutatesParentWorkspace(
        PureToolCall call,
        AgentRegistry registry,
        Func<string, SubagentWorkspace?>? resolveThreadWorkspace = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "run";
            if (action is "list" or "read_result" or "status" or "wait" or "stop") return false;
            // background=true 立即返回句柄，不阻塞同回合其它工具启动（内部写入仅在前后拍照瞬间经 WorkspaceTimeline._writes 串行）。
            if (root.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.True)
                return false;
            if (action is "send")
            {
                if (!root.TryGetProperty("jobId", out var j) || j.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(j.GetString()))
                    return false;
                var ws = resolveThreadWorkspace?.Invoke(j.GetString()!.Trim());
                if (ws == SubagentWorkspace.SharedRw) return true;
                return ws == SubagentWorkspace.Worktree &&
                       root.TryGetProperty("apply", out var apply) &&
                       apply.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tasks.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && TaskMutatesParent(item, registry))
                        return true;
                return false;
            }
            if (!root.TryGetProperty("prompt", out var p) || p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString()))
                return false;
            return TaskMutatesParent(root, registry);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TaskIsReadOnly(JsonElement item, AgentRegistry registry)
    {
        if (!TryResolveWorkspace(item, registry, out var effective))
            return false;
        return effective is SubagentWorkspace.None or SubagentWorkspace.SharedRo;
    }

    private static bool TaskMutatesParent(JsonElement item, AgentRegistry registry)
    {
        if (!TryResolveWorkspace(item, registry, out var effective))
            return false;
        if (effective == SubagentWorkspace.SharedRw) return true;
        return effective == SubagentWorkspace.Worktree &&
               item.TryGetProperty("apply", out var apply) &&
               apply.ValueKind == JsonValueKind.True;
    }

    private static bool TryResolveWorkspace(JsonElement item, AgentRegistry registry, out SubagentWorkspace effective)
    {
        if (item.TryGetProperty("workspace", out var wsElem) && wsElem.ValueKind != JsonValueKind.Null)
        {
            if (wsElem.ValueKind != JsonValueKind.String ||
                SubagentWorkspaceExtensions.TryParse(wsElem.GetString()) is not { } parsed)
            {
                effective = SubagentWorkspace.SharedRw;
                return false;
            }
            effective = parsed;
            return true;
        }
        var agentName = item.TryGetProperty("agent", out var agElem) && agElem.ValueKind == JsonValueKind.String
            ? agElem.GetString()
            : null;
        if (!string.IsNullOrWhiteSpace(agentName) && registry.TryGet(agentName.Trim(), out var preset))
        {
            effective = preset.Workspace;
            return true;
        }
        effective = registry.Default.Workspace;
        return true;
    }
}
