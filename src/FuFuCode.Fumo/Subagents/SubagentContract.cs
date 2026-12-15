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
            "jobId": { "type": "string", "description": "[send/status/wait/stop/read_result] 任务 ID（支持 job_id/id）" },
            "section": { "type": "string", "enum": ["report", "patch", "commands", "files", "trace"], "description": "[read_result] 分段，默认 report" },
            "offset": { "type": "integer", "minimum": 0, "description": "[read_result] 字符偏移（续读填 nextOffset），默认 0" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 32000, "description": "[read_result] 单页字符数（1–32000），默认 16000" }
        """;

    /// <summary>仅授权只读转交结果的最小 Schema（给携带 contextRefs 但未开嵌套的子代理）。</summary>
    public static PureToolDefinition ResultReader { get; } = new(
        ToolName,
        "只读父代理明确转交的子代理结果；不能派发或追问子代理。",
        $$"""
        { "type": "object", "required": ["action", "jobId"], "properties": {
            "action": { "type": "string", "enum": ["read_result"], "description": "固定 read_result，分页读取转交的子代理结果" },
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
            ? "操作（默认 run）：run 派发 | send 追问 | status 查状态 | wait 等完成 | stop 停止 | list 列预设 | read_result 分页读结果"
            : "操作（默认 run）：run 派发 | send 追问 | list 列预设 | read_result 分页读结果";
        topProps.AppendLine($$"""    "action": { "type": "string", "enum": [{{actionEnum}}], "description": "{{actionDesc}}" },""");
        topProps.AppendLine("""    "context": { "type": "string", "description": "[run/tasks/send] 已知线索与路径；tasks[] 时写顶层即可共享" },""");
        if (policy.AllowBackground)
        {
            topProps.AppendLine("""    "background": { "type": "boolean", "description": "[run/tasks/send] true 后台执行并返回 jobId；默认 false" },""");
            topProps.AppendLine("""    "jobIds": { "type": ["string", "array"], "items": { "type": "string" }, "description": "[status/wait/stop] 目标 jobId（支持单串、数组或 job_ids；省略作用于全部）" },""");
            topProps.AppendLine("""    "waitAny": { "type": "boolean", "description": "[wait] true 任一完成即返回；默认 false" },""");
            topProps.AppendLine("""    "waitTimeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600, "description": "[wait] 等待秒数（1–3600），默认一直等" },""");
        }
        var batchEnabled = policy.MaxBatchSize is null or > 1;
        if (batchEnabled)
        {
            var maxItemsLine = policy.MaxBatchSize is { } maxBatch ? $"      \"maxItems\": {maxBatch},\n" : "";
            topProps.AppendLine($$"""
                "tasks": {
                  "type": "array",
                  "minItems": 1,
            {{maxItemsLine}}      "description": "[run] 并发派发多任务（共享顶层 context）；每项仅 prompt 必填",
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
            $"派发独立子代理并发探索、分片改动或异步执行（支持{(batchEnabled ? " tasks[] 批跑、" : "")}{(policy.AllowBackground ? "background=true 后台通知、" : "")}send 追问）。" +
            $"默认 default 预设（shared_rw + 全工具），可选工作区：{workspacesDesc}；常规仅传 prompt，高级参数保持预设默认，超长结果用 read_result。",
            schema);
    }

    private static string BuildTaskProperties(SubagentPolicy policy, bool includeSharedContext)
    {
        var lines = new List<string>
        {
            """ "description": { "type": "string", "description": "[run/tasks] 3–8 词简短标题" }""",
            """ "name": { "type": "string", "description": "[run/tasks] 可选展示名（任意可读文本，建议 ≤48 字）" }""",
            """ "agent": { "type": "string", "description": "[run/tasks] 预设名（默认 default，兼容 explore/general，或 .md 预设）；优先用预设" }""",
            """ "prompt": { "type": "string", "description": "[run/tasks/send 必填] 自包含任务指令或追问内容" }""",
        };
        if (includeSharedContext)
            lines.Add(""" "context": { "type": "string", "description": "[tasks[] 单项] 私有线索，追加在顶层 context 后" }""");

        var wsNames = policy.AllowedWorkspaces.WireNames();
        if (wsNames.Count > 0)
        {
            var enumJson = string.Join(", ", wsNames.Select(n => $"\"{n}\""));
            lines.Add($$""" "workspace": { "type": "string", "enum": [{{enumJson}}], "description": "[run/tasks] 工作区（默认 shared_rw）：shared_rw 共享直写；shared_ro 只读；none 无文件工具；worktree 隔离产出补丁" }""");
        }
        if (policy.AllowedWorkspaces.HasFlag(SubagentWorkspaceFlags.Worktree))
        {
            lines.Add(""" "apply": { "type": "boolean", "description": "[worktree] true 检查并合回父工作区，默认 false" }""");
            lines.Add(""" "baseRef": { "type": "string", "description": "[worktree] 前序候选 jobId，基于其 baseHead 复测" }""");
        }
        if (policy.AllowFork)
            lines.Add(""" "fork": { "type": "boolean", "description": "[run/tasks] true 复用父前缀与模型以命中缓存；默认 false" }""");
        if (policy.AllowAdHoc)
        {
            lines.Add(""" "systemPrompt": { "type": "string", "description": "[覆盖] 临时系统提示词；常规省略" }""");
            lines.Add(""" "tools": { "type": ["string", "array"], "items": { "type": "string" }, "description": "[覆盖] 工具白名单（默认全工具）；常规省略" }""");
            lines.Add(""" "excludeTools": { "type": ["string", "array"], "items": { "type": "string" }, "description": "[覆盖] 工具黑名单；常规省略" }""");
        }
        if (policy.AllowModelOverride)
        {
            lines.Add(""" "model": { "type": "string", "description": "[覆盖] 模型 ID（可用 kernel models 查询）；常规省略" }""");
            lines.Add(""" "effort": { "type": "string", "description": "[覆盖] 推理强度（如 low/medium/high/xhigh/persistent，见 kernel inspect/models）" }""");
        }
        if (policy.AllowMaxTurnsOverride)
            lines.Add(""" "maxTurns": { "type": "integer", "minimum": 1, "description": "[非任务必要通通别改] 最大轮次预算；默认无限制" }""");
        if (policy.AllowTimeoutOverride)
            lines.Add(""" "timeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600, "description": "[非任务必要通通别改] 执行硬超时（1–3600 秒）；wait 用 waitTimeoutSeconds" }""");
        if (policy.AllowMaxDepthOverride && policy.MaxDepth is null or > 0)
            lines.Add(""" "maxDepth": { "type": "integer", "minimum": 0, "description": "[非任务必要通通别改] 剩余嵌套深度上限（仅能缩紧）；保持默认" }""");
        if (policy.AllowApprovalOverride)
            lines.Add(""" "approvalLevel": { "type": "string", "enum": ["Automatic", "Rules", "Human"], "description": "[覆盖] 审批收紧档；常规省略" }""");
        if (policy.AllowStructuredOutput)
        {
            lines.Add(""" "outputSchema": { "description": "[覆盖] 结构化输出 JSON Schema（对象或字符串）" }""");
            lines.Add(""" "schemaMode": { "type": "string", "enum": ["permissive", "strict"], "description": "[配合 outputSchema] permissive 默认；strict 严格判失败" }""");
        }
        if (policy.AllowContextRefs)
            lines.Add(""" "contextRefs": { "type": ["string", "array"], "items": { "type": "string" }, "description": "[run/tasks] 转交只读结果引用的 jobId（支持单串或数组）" }""");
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
            var action = (ReadNonEmptyString(root, "action") ?? "run").ToLowerInvariant();
            if (action is "list" or "read_result" or "status" or "wait" or "stop") return true;
            if (action is "send")
            {
                var jobId = ReadNonEmptyString(root, "jobId", "job_id", "id");
                if (jobId is null)
                    return false;
                var ws = resolveThreadWorkspace?.Invoke(jobId);
                return ws is SubagentWorkspace.None or SubagentWorkspace.SharedRo;
            }
            if (action is not "run") return false;
            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array && tasks.GetArrayLength() > 0)
            {
                foreach (var item in tasks.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !TaskIsReadOnly(item, registry))
                        return false;
                }
                return true;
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
            var action = (ReadNonEmptyString(root, "action") ?? "run").ToLowerInvariant();
            if (action is "list" or "read_result" or "status" or "wait" or "stop") return false;
            // background=true 立即返回句柄，不阻塞同回合其它工具启动（内部写入仅在前后拍照瞬间经 WorkspaceTimeline._writes 串行）。
            if (root.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.True)
                return false;
            if (action is "send")
            {
                var jobId = ReadNonEmptyString(root, "jobId", "job_id", "id");
                if (jobId is null)
                    return false;
                var ws = resolveThreadWorkspace?.Invoke(jobId);
                if (ws == SubagentWorkspace.SharedRw) return true;
                return ws == SubagentWorkspace.Worktree &&
                       root.TryGetProperty("apply", out var apply) &&
                       apply.ValueKind == JsonValueKind.True;
            }
            if (action is not "run") return false;
            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array && tasks.GetArrayLength() > 0)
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

    private static string? ReadNonEmptyString(JsonElement obj, string primary, string? alias1 = null, string? alias2 = null)
    {
        if (obj.TryGetProperty(primary, out var p) && p.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(p.GetString()))
            return p.GetString()!.Trim();
        if (alias1 is not null && obj.TryGetProperty(alias1, out var a) && a.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(a.GetString()))
            return a.GetString()!.Trim();
        if (alias2 is not null && obj.TryGetProperty(alias2, out var b) && b.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(b.GetString()))
            return b.GetString()!.Trim();
        return null;
    }

    private static bool TryResolveWorkspace(JsonElement item, AgentRegistry registry, out SubagentWorkspace effective)
    {
        if (item.TryGetProperty("workspace", out var wsElem) && wsElem.ValueKind != JsonValueKind.Null &&
            !(wsElem.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(wsElem.GetString())))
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
