using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Extensions;

public sealed record SidebarUsageSnapshot(
    long? Input,
    long? Output,
    long? Total,
    long? CacheRead,
    long? CacheWrite,
    string? Summary = null);

public sealed record SidebarToolCount(string Name, int Count);

public sealed record SidebarQueuedItem(string Text, bool Steering);

public sealed record SidebarAttachmentItem(string Path, string? MimeType, long? ByteCount);

public enum SidebarPlanItemState
{
    Pending,
    InProgress,
    Completed,
}

public sealed record SidebarPlanItem(int Number, string Title, SidebarPlanItemState State);

public enum SidebarAgentState
{
    Running,
    Completed,
    Failed,
    Cancelled,
    Truncated,
    Unknown,
}

public sealed record SidebarAgentJob(
    string JobId,
    string Agent,
    SidebarAgentState State,
    int ToolCompleted,
    int ToolStarted,
    int EventCount,
    string? LastDetail = null);

public sealed record SidebarBackgroundCommand(string Command);

/// <summary>
/// 面向侧栏扩展的当前活跃会话只读状态快照（纯数据、无端 UI 依赖）。
/// FUI、App 与无头宿主各自经 <see cref="ISidebarSessionStateProvider"/> 提供实时投影。
/// </summary>
public sealed record SidebarSessionSnapshot
{
    public string SessionId { get; init; } = "";
    public string? SessionTitle { get; init; }
    public string ProjectPath { get; init; } = "";
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string ExecutionMode { get; init; } = "未知";
    public bool IsBusy { get; init; }
    public string StatusText { get; init; } = "";

    public long? ContextTokens { get; init; }
    public long? ContextWindow { get; init; }
    public string? ContextWindowSource { get; init; }
    public string? ContextWindowUnknownReason { get; init; }
    public double CompactionThreshold { get; init; } = 0.85;
    public bool ContextSampling { get; init; }
    public ContextSnapshot? Round { get; init; }
    public SidebarUsageSnapshot? Usage { get; init; }
    public double? LiveTokensPerSecond { get; init; }
    public double? PeakTokensPerSecond { get; init; }
    public double? LastTurnTokensPerSecond { get; init; }

    public int UserTurns { get; init; }
    public int UserMessages { get; init; }
    public int AssistantMessages { get; init; }
    public int ThinkingBlocks { get; init; }
    public int ToolCalls { get; init; }
    public int Errors { get; init; }
    public IReadOnlyList<SidebarToolCount> TopTools { get; init; } = [];
    public int ImageCount { get; init; }
    public bool HistoryPartial { get; init; }

    public IReadOnlyList<SidebarQueuedItem> QueuedItems { get; init; } = [];
    public int ExternalQueuedCount { get; init; }
    public int RecoverableQueueCount { get; init; }
    public IReadOnlyList<SidebarAttachmentItem> Attachments { get; init; } = [];

    public IReadOnlyList<SidebarPlanItem> PlanItems { get; init; } = [];
    public string? PlanNotes { get; init; }

    public IReadOnlyList<SidebarAgentJob> AgentJobs { get; init; } = [];
    public IReadOnlyList<SidebarBackgroundCommand> BackgroundCommands { get; init; } = [];

    public string? BuildLabel { get; init; }
    public string? LatestBuildLabel { get; init; }
    public bool UpdateAvailable { get; init; }
    public string? TerminalLabel { get; init; }
    public string? ShellLabel { get; init; }
    public string? WorkspaceLabel { get; init; }
    public bool WorkspaceIsReFS { get; init; }
    public int ActiveExtensionCount { get; init; }
    public int TotalExtensionCount { get; init; }
    public int FailedExtensionCount { get; init; }
    public string? SettingsLoadIssue { get; init; }
    public bool CanInspectContext { get; init; }
    public string? OutcomeText { get; init; }
    public bool WaitingForApproval { get; init; }
    public bool Failed { get; init; }
    public string? BranchName { get; init; }
    public string? BackendId { get; init; }
    public string? BackendName { get; init; }

    public static SidebarSessionSnapshot Empty { get; } = new();
}

/// <summary>
/// 宿主向侧栏扩展提供的当前会话状态源与通用命令分派器。
/// 侧栏面板扩展仅依赖此纯数据契约，不引用 FUI 或 App 宿主类型。
/// </summary>
public interface ISidebarSessionStateProvider
{
    event Action? Changed;

    SidebarSessionSnapshot ReadSnapshot();

    ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default);
}
