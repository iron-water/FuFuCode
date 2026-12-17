namespace FuFuCode.Core.Backend;

/// <summary>每回合的输入和观测点；不允许在回调里扩张已声明的工具集合。</summary>
public sealed record LoopOptions
{
    public Func<CancellationToken,Task>? EndRound { get; init; }
    public Action<PureAgentMessage>? OnMessageAppended { get; init; }
    public ModelStreamCallbacks? StreamCallbacks { get; init; }
    public Action<PureToolCall>? OnToolStarting { get; init; }
    /// <summary>单条工具在调度器内实际完成时立即回调（先于批次按序落盘，供 UI 并行实时更新与精确计时）。</summary>
    public Action<PureToolCall, PureToolResult>? OnToolSettled { get; init; }
    public Action<PureToolCall, PureToolResult>? OnToolCompleted { get; init; }
    public IReadOnlyList<PureToolDefinition>? ToolDefinitions { get; init; }
    public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; init; }
    internal Func<bool, PureAgentMessage?>? TakeInbound { get; init; }
    internal Func<bool>? IsBlocked { get; init; }
    /// <summary>独立驱动循环时接入日志的未决查询，跨回合防重并允许答复后复用；缺省只保护本轮。</summary>
    public Func<string, bool>? IsPending { get; init; }
    internal string? BatchId { get; init; }
    internal bool Guarded { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool NativeWebSearch { get; init; }
    public Func<CancellationToken, Task>? PrepareRequest { get; init; }
    public Action<PureUsage>? OnModelUsage { get; init; }
    public Func<CancellationToken, Task<bool>>? RecoverFromContextOverflow { get; init; }
    public Func<PermissionMode>? CurrentMode { get; init; }
    public Func<CancellationToken, Task>? WaitForSteering { get; init; }
    public Func<PureToolCall, CancellationToken>? ToolCancellationProvider { get; init; }
    internal Action<string, PureToolCall, Task<PureToolResult>, int?>? ResumeBackground { get; init; }
    public Func<string?, bool?>? ImageInput { get; init; }
    public Func<string, CapabilityDescriptor> Describe { get; init; } = KernelToolDefaults.Describe;
    public string Workspace { get; init; } = Environment.CurrentDirectory;
    public IToolScheduler Scheduler { get; init; } = new ResourceScheduler();
    public KernelScheduler? Execution { get; init; }
    public Func<GenerationFrame?>? Frame { get; init; }
    public Func<string?, long?>? ContextCapacity { get; init; }
    public KernelParameters Parameters { get; init; } = new();
    public KernelBudget Budget { get; init; } = new();
    public Func<KernelEvent, long>? RecordEvent { get; init; }
    /// <summary>同步引擎实时历史列表追加的可选锁对象，避免并发读取快照（GetState）读到扩容半写状态。</summary>
    public object? HistorySync { get; init; }
}
