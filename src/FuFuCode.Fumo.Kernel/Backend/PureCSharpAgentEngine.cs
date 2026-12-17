using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;


using FuFuCode.Core.Diagnostics;

namespace FuFuCode.Core.Backend;

/// <summary>纯 C# 模型客户端契约。</summary>
public interface IPureModelClient
{
    Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// 纯 C# 原生 Agent 执行引擎实现（NATIVE-CS）：
/// 全程托管运行，零外部 Python/Node.js/RPC 进程依赖。
/// 由 NativeAgentLoop 状态机驱动多轮工具循环、结果回填与上下文维护。
/// 同一时刻只允许一个回合运行；历史通过回合级工作副本合并，读取方不会看到半写状态。
/// </summary>
public sealed partial class PureCSharpAgentEngine : IObservablePureCSharpAgentEngine
{
    private readonly IPureToolDispatcher? _toolDispatcher;
    public IPureToolDispatcher? ToolDispatcher => _toolDispatcher;

    private volatile PermissionMode _mode = PermissionMode.Default;
    public PermissionMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            ResolvePrimitives()?.Mode = value;
        }
    }

    /// <summary>执行变更类工具前的人工审批门；null 表示不审批。</summary>
    public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; set; }

    /// <summary>宿主可撤回的本地队列在安全点交付入站事件。已持久投递的消息直接走 Events.DeliverInbound。</summary>
    public Func<KernelInbound?>? PollInbound { get; set; }

    /// <summary>等待实时插话信号；用于在长命令运行期间立即将命令转入后台并响应用户插话。</summary>
    public Func<CancellationToken, Task>? WaitForSteeringAsync { get; set; }

    /// <summary>为可转入后台的工具调用提供独立于单回合释放的取消令牌。</summary>
    public Func<PureToolCall, CancellationToken>? ToolCancellationProvider { get; set; }

    /// <summary>挂起后通知宿主跟踪任务与取消生命周期；任务在 resumed 落盘后完成，宿主不再补写结果消息。</summary>
    public Action<PureToolCall, Task<PureToolResult>>? OnToolSuspendedToBackground { get; set; }

    /// <summary>
    /// 按模型判断能否接收图片：false 时发送层把历史里的图片换成文字说明（工具照常读取、事件日志照常保存原图），
    /// null 表示未知，照常发送。
    /// </summary>
    public Func<string?, bool?>? ImageInput { get; set; }

    private IPureModelClient _modelClient;
    private readonly NativeAgentLoop _loop;
    public KernelScheduler Scheduler { get; } = new();
    // 当前代的可丢弃视图；持久真源只有 Events。回合闸门只允许一个渲染写者。
    private readonly List<PureAgentMessage> _history = [];
    private readonly ContextRenderer _renderer = new();
    public RenderPolicySlot Rendering { get; } = new();
    public void StageRenderer(IContextRenderer candidate, ModelAuthority authority) { authority.Demand(ModelGrant.Renderer); Rendering.Stage(candidate); }
    public KernelParameters Parameters { get; init; } = new();
    public IWorkspaceTimeline? Workspace { get; init; }
    private GenerationFrame? _requestedFrame;
    private IPureModelClient? _pendingClient;
    public Func<PureAgentMessage?>? GenerationPrefix { get; set; }
    private void ActivatePendingClient()
    {
        if (_pendingClient is null) return;
        _modelClient = _pendingClient;
        _loop.SetModelClient(_modelClient);
        _pendingClient = null;
        _contextResolved = false;
        _lastPromptTokens = 0;
    }
    public void RefreshView()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能刷新历史。");
            _history.Clear();
            _history.AddRange(_renderer.Render(Events.Read()));
        }
    }
    private KernelEvent NewGeneration(string reason, IReadOnlyList<PureAgentMessage> view, GenerationFrame? frame = null)
    {
        var chosen = reason is "compact" or "reload" ? Rendering.AtBoundary(Events, view, Host?.ApplicationServices?.Get<IContextRenderer>()) : view;
        // 新会话可能从首帧、导入历史或手动重载开始。首次只标记种子代，不跳到第二代。
        var generation = Events.CurrentGeneration;
        if (generation != 1 || Events.HasGeneration || Events.Frame is not null) generation++;
        var entry = Events.Append(new("generation", Detail: reason)
            { Generation = generation, View = chosen.ToArray(), Frame = frame, Agent = Host?.EffectiveAgent });
        if (!ReferenceEquals(chosen, view)) { _history.Clear(); _history.AddRange(chosen); }
        return entry;
    }

    public void ReloadGeneration()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能换代。");
            ActivatePendingClient();
            if (GenerationPrefix?.Invoke() is { } prefix && _history.Count > 0 && _history[0].Role == PureAgentRole.System)
                _history[0] = prefix;
            NewGeneration("reload", _history);
        }
    }
    private readonly object _gate = new();
    private readonly SemaphoreSlim _turnGate = new(1, 1);

    private string? _modelId;
    private volatile bool _isRunning;
    public ContextSnapshot InspectContext() => Events.InspectContext(_isRunning);
    public long? LastResolvedContextTokens => _contextResolved ? _resolvedContextTokens : null;
    public string? LastResolvedContextModel => _resolvedContextModel;
    public long? LatestPromptTokens => Events.InspectContext(_isRunning).PromptTokens is { } live
        ? live
        : (_lastPromptTokens > 0 ? _lastPromptTokens : null);

    /// <summary>
    /// 模型声明的上下文窗口（tokens）。由宿主按模型目录注入；返回 null 表示未知。
    /// 这是压缩阈值的真实依据，不用固定字符数猜测模型能力。
    /// </summary>
    public Func<string?, CancellationToken, Task<long?>>? ContextLengthResolver { get; set; }

    /// <summary>上下文使用率达到该比例时触发压缩（默认 0.85，与主流 Harness 的自动压缩区间一致）。</summary>
    public double CompactionThreshold { get; set; } = 0.85;

    /// <summary>最近一次模型请求实际报告的 prompt tokens；用于下一次请求前的压缩判断。</summary>
    private long _lastPromptTokens;

    /// <summary>压缩后到下一次真实 usage 返回前，不再重复压缩。</summary>
    private bool _compactionDeferred;

    private long? _resolvedContextTokens;
    private string? _resolvedContextModel;
    private bool _contextResolved;

    /// <summary>无法获知模型窗口时的物理内存保护，不是产品级上下文限制。</summary>
    private long PhysicalHistoryChars => Parameters.PhysicalHistoryChars;

    public int? MaxIterations
    {
        get => _loop.MaxIterations;
        set => _loop.MaxIterations = value;
    }

    public PureCSharpAgentEngine(
        IPureToolDispatcher? toolDispatcher = null,
        IPureModelClient? modelClient = null,
        int? maxIterations = null)
    {
        _toolDispatcher = toolDispatcher;
        // 生产路径不允许静默回退到“确定性假模型”：没有配置端点时明确失败。
        _modelClient = modelClient ?? new UnconfiguredModelClient();
        _loop = new NativeAgentLoop(_modelClient, _toolDispatcher, maxIterations);
    }

    public PureAgentState GetState()
    {
        lock (_gate)
        {
            return new PureAgentState(_modelId, _history.Count, _isRunning, _history.ToArray());
        }
    }

    /// <summary>
    /// Hot-swaps the model endpoint for an idle session. History, tools, approval
    /// gates and compaction state remain owned by this engine; token accounting is
    /// reset because the new model has a different context window and pricing.
    /// </summary>
    public async Task UpdateModelClientAsync(IPureModelClient modelClient,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_isRunning) throw new InvalidOperationException("运行中的回合不能切换模型端点。");
                _pendingClient = modelClient;
                ActivatePendingClient();
                _lastPromptTokens = 0;
                _resolvedContextTokens = null;
                _resolvedContextModel = null;
                _contextResolved = false;
                _compactionDeferred = false;
            }
        }
        finally { _turnGate.Release(); }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能清空上下文。");
            NewGeneration("reset", []);
            _history.Clear();
        }
    }

    public void RestoreHistory(IReadOnlyList<PureAgentMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中的回合不能被历史恢复覆盖。");
            // Choosing a checkpoint provider can journal diagnostics before importing a legacy
            // transcript. They are not conversational history. Preserve them and reject any other
            // pre-existing event, including an inbound or pending call with no visible message.
            if (Events.Count != 0 && Events.ReadFull().Any(e => e.Kind is not ("history-backend" or "history-compare")))
                throw new InvalidOperationException("非空事件日志不能用消息数组覆盖。");
            var seed = messages.ToList();
            RepairToolCallPairing(seed, Events);
            if (seed.Count > 0) NewGeneration("start", []);
            foreach (var message in seed) Events.Append(new("message", Message: message));
            _history.AddRange(seed);
        }
    }

    /// <summary>
    /// 修复恢复历史中的工具调用配对：为缺失结果的调用补合成结果，并移除孤立工具结果。
    /// 只处理协议结构，不改写已有内容；合法历史保持原样。
    /// </summary>
    public static void RepairToolCallPairing(List<PureAgentMessage> history) => RepairToolCallPairing(history, null);

    /// <summary>按批次和调用 ID 恢复真实回执或挂起占位；不把已派发的工具误报为未执行。</summary>
    public static void RepairToolCallPairing(List<PureAgentMessage> history, KernelEventLog? events)
    {
        IReadOnlyList<KernelEvent>? journal = null;
        for (int i = 0; i < history.Count; i++)
        {
            if (history[i].Role == PureAgentRole.Tool) { history.RemoveAt(i--); continue; }
            if (history[i] is not { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 } message) continue;
            int start = i + 1, end = start;
            var answers = new Dictionary<string, PureAgentMessage>(StringComparer.Ordinal);
            while (end < history.Count && history[end].Role == PureAgentRole.Tool)
            {
                if (history[end].ToolCallId is { } id) answers.TryAdd(id, history[end]);
                end++;
            }
            history.RemoveRange(start, end - start);
            foreach (var call in message.ToolCalls)
                history.Insert(++i, answers.GetValueOrDefault(call.Id) ??
                    MissingToolMessage(journal ??= events?.ReadFull(), message.EntryId, call));
        }
    }

    private static PureAgentMessage MissingToolMessage(IReadOnlyList<KernelEvent>? journal, string batchId,
        PureToolCall call, PureCSharpAgentEngine? engine = null)
    {
        KernelEvent? marker = null;
        bool inBatch = false;
        foreach (var e in journal ?? [])
        {
            // 旧 result 与总线标记未必带 BatchId，只能在同一助手消息的协议组内关联，不能跨组复用 ID。
            if (e.Kind == "turn-started") inBatch = false;
            if (e.Kind == "message" && e.Message is { Role: not PureAgentRole.Tool } message)
                inBatch = message.EntryId == batchId;
            if ((e.BatchId is null ? !inBatch : e.BatchId != batchId) || (e.Call?.Id ?? e.Result?.Id) != call.Id) continue;
            if (e.Kind == "suspended" && e.Result?.Suspension is { } wait)
                return new(PureAgentRole.Tool, wait.Placeholder, ToolCallId: call.Id) { ToolIsError = false };
            if (e.Kind == "result" && e.Result is { } result)
                return NativeAgentLoop.ToolMessage(result with { Id = call.Id }, engine?.Parameters, e.Sequence,
                    engine?.Describe(call.Name).MaxResultChars);
            if (e.Kind is "dispatched" or "executed" or "interrupted") marker = e;
        }
        if (marker is not null)
        {
            var outcome = marker.Kind == "executed" ? marker.Result : null;
            var status = outcome is null ? "已派发，完成状态未知" : outcome.Success ? "已执行成功，输出未保存" : "已执行但未成功，输出未保存";
            return NativeAgentLoop.ToolMessage(new(call.Id, outcome?.Success == true, $"[工具{status}。请先核实实际结果，勿重复执行。]")
                { Cancelled = outcome?.Cancelled == true, ExitCode = outcome?.ExitCode }, null, null, null);
        }
        return new(PureAgentRole.Tool, "<tool_use_error>canceled before completion</tool_use_error>", ToolCallId: call.Id)
            { ToolIsError = true, ToolCancelled = true };
    }

    public bool StreamingEnabled => _loop.StreamingEnabled;

    // 崩溃或从批次中途分叉：只在尾部补齐；绝不重跑副作用或修改旧行。
    private void CompleteInterruptedBatch()
    {
        var index = _history.Count - 1;
        while (index >= 0 && _history[index].Role == PureAgentRole.Tool) index--;
        if (index < 0 || _history[index] is not { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 } assistant) return;
        int answered = _history.Count - index - 1;
        if (answered > assistant.ToolCalls.Count || !_history.Skip(index + 1).Select(m => m.ToolCallId)
            .SequenceEqual(assistant.ToolCalls.Take(answered).Select(c => c.Id)))
            throw new InvalidDataException("工具调用批次历史失序，拒绝继续写入。");
        if (answered == assistant.ToolCalls.Count) return;
        // 文件日志内存里的 result 已瘦身；只有确实缺配对时才读一次磁盘原文。
        var journal = Events.ReadFull();
        foreach (var call in assistant.ToolCalls.Skip(answered))
        {
            var message = MissingToolMessage(journal, assistant.EntryId, call, this);
            Events.Append(new("message", Message: message));
            _history.Add(message);
        }
    }

    /// <summary>当前计划的结构化提示片段（由工具调度器维护）；没有计划时为 null。</summary>
    public string? CurrentPlanSnippet => ResolvePrimitives()?.FormatPlanSnippet();

    public KernelEventLog Events { get; init; } = new();
    public string RollbackGeneration()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能退代。");
            if (Rendering.Rollback(Events, "用户发起种子退回指令。") is { } restored)
            {
                NewGeneration("rollback", restored, Events.Frame); _history.Clear(); _history.AddRange(restored);
                return "已恢复默认渲染，事件与工作区未改动。";
            }
            var all = Events.ReadFull();
            var index = Array.FindLastIndex(all.ToArray(), e => e.Kind == "generation");
            if (index < 0 || all[index].Generation == 1) return "当前为种子代，没有可退回的上一代。";
            var previous = all.Take(index).ToArray();
            var view = _renderer.Render(previous).Concat(ContextRenderer.Transcript(all.Skip(index + 1))).ToArray();
            NewGeneration("rollback", view, previous.LastOrDefault(e => e.Frame is not null)?.Frame);
            _history.Clear(); _history.AddRange(view);
            return $"已退回上一代渲染；事件和工作区未改动（当前代 {Events.CurrentGeneration}）。";
        }
    }
    public KernelHost? Host { get; init; }
    public ICapabilityBus? Bus { get; init; }
    public CapabilityDescriptor Describe(string name) =>
        Bus?.Find(name) ?? _toolDispatcher?.DescribeTool(name) ?? Primitives?.DescribeTool(name) ?? KernelToolDefaults.Describe(name);
    public IPrimitivesDispatcher? Primitives { get; init; }
    private IPrimitivesDispatcher? ResolvePrimitives() => Primitives ?? _toolDispatcher as IPrimitivesDispatcher;

    public Task<PureAgentTurnResult> RunTurnAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        => RunTurnCoreAsync(request, null, cancellationToken);

    public Task<PureAgentTurnResult> RunObservedTurnAsync(
        PureModelRequest request,
        NativeAgentCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        return RunTurnCoreAsync(request, callbacks, cancellationToken);
    }

    private async Task<PureToolResult> ResumeBackgroundAsync(string batch, PureToolCall call, Task<PureToolResult> task, int? maxChars)
    {
        PureToolResult result;
        try
        {
            result = await task.ConfigureAwait(false);
            result = result.Suspension is null ? result with { Id = call.Id } : new(call.Id, false, "后台任务不能再次挂起。");
        }
        catch (OperationCanceledException e)
        {
            result = new(call.Id, false, (e as ToolCanceledWithReceiptException)?.Receipt ?? "后台任务已取消。") { Cancelled = true };
        }
        catch (Exception e) { result = new(call.Id, false, e.GetBaseException().Message); }
        Events.ResumeBackground(batch, call, result, Parameters, maxChars);
        return result;
    }

    private async Task<PureAgentTurnResult> RunTurnCoreAsync(
        PureModelRequest request,
        NativeAgentCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var turnSpan = PerfTracer.Step("engine.turn", "model", request.ModelId);
        turnSpan.Tag("historyMessages", request.Messages.Count);
        turnSpan.Tag("toolSchema", request.ToolDefinitions?.Count ?? request.ToolNames.Count);
        var waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        turnSpan.Tag("gateWaitMs", (long)System.Diagnostics.Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);

        // 回合直接推进实时历史：回合闸门保证同一时刻只有一个写者，读取方（GetState）在锁内取副本。
        // 不复制整段历史，也不再在结束时合并副本。
        try
        {
            if (Workspace is { } workspace && Events.CurrentCheckpoint is null)
            {
                try { await workspace.EnsureBaseline(cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or NotSupportedException or System.ComponentModel.Win32Exception)
                { Events.Append(new("history-unavailable", Detail: error.Message)); }
            }
            lock (_gate)
            {
                if (_isRunning) throw new InvalidOperationException("已有回合在运行。");
                _isRunning = true;
                ActivatePendingClient();
                var effectiveRequestModel = string.IsNullOrWhiteSpace(request.ModelId) ? _modelId : request.ModelId;
                var modelSwitched = !string.IsNullOrWhiteSpace(_modelId) &&
                    !string.IsNullOrWhiteSpace(effectiveRequestModel) &&
                    !string.Equals(effectiveRequestModel, _modelId, StringComparison.Ordinal);
                // 切换模型后，旧模型的 prompt token 数和上下文窗口缓存不能拿来判断新模型的窗口占用。
                if (request.ModelId is { Length: > 0 } requested && requested != _modelId)
                    _lastPromptTokens = 0;
                if (modelSwitched)
                {
                    _resolvedContextTokens = null;
                    _resolvedContextModel = null;
                    _contextResolved = false;
                    _compactionDeferred = false;
                }
                _modelId = effectiveRequestModel;
                CompleteInterruptedBatch();
                if (Events.IsBlocked)
                    return new(PureAgentTurnStatus.Suspended, PureModelResponse.FromText(""), []);
                _requestedFrame = new(effectiveRequestModel, request.ReasoningEffort, request.ToolNames.ToArray(), request.ToolDefinitions?.ToArray(), request.NativeWebSearch);
                bool first = Events.Frame is null;
                if (first && !Events.HasGeneration) NewGeneration("start", _history, _requestedFrame);
                else if (first) Events.Append(new("frame") { Frame = _requestedFrame, Agent = Host?.EffectiveAgent });
                else if (Events.Frame is { } prior && (
                    !string.Equals(prior.Model, _requestedFrame.Model, StringComparison.Ordinal) ||
                    !string.Equals(prior.Reasoning, _requestedFrame.Reasoning, StringComparison.Ordinal) ||
                    prior.NativeWebSearch != _requestedFrame.NativeWebSearch ||
                    !prior.Names.SequenceEqual(_requestedFrame.Names, StringComparer.Ordinal)))
                {
                    // 代内模型、思考等级、原生联网或工具集变了：补一条新帧，让下一轮请求和
                    // ToolsVersion / Prefix 审计快照立刻按新选择生效，避免旧帧锁死模型。
                    Events.Append(new("frame") { Frame = _requestedFrame, Agent = Host?.EffectiveAgent });
                }
                Events.Append(new("turn-started", Detail: Host?.Identity));
                foreach (var msg in request.Messages)
                {
                    if (msg.Role == PureAgentRole.System && _history.FirstOrDefault()?.Role == PureAgentRole.System)
                    {
                        if (first && _history[0].Content != msg.Content)
                        {
                            _history[0] = msg;
                            NewGeneration("prefix", _history, _requestedFrame);
                        }
                        continue;
                    }
                    Events.Append(new("message", Message: msg));
                    _history.Add(msg);
                }
            }

            using (var compactSpan = PerfTracer.Step("context.compact"))
            {
                compactSpan.Tag("historyMessages", _history.Count);
                await PrepareRequestAsync(request.ModelId ?? _modelId, cancellationToken).ConfigureAwait(false);
                compactSpan.Tag("historyAfter", _history.Count);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var effectiveModel = request.ModelId ?? _modelId;
            int preceding = Events.Count; int callsBefore = _loop.CompletedModelCalls;
            var result = await _loop.ExecuteLoopAsync(_history, request.ToolNames, request.ModelId, new LoopOptions
            {
                OnMessageAppended = message => { Events.Append(new("message", Message: message)); callbacks?.OnMessageAppended?.Invoke(message); },
                Frame = () => Events.Frame,
                ContextCapacity = model => model == _resolvedContextModel ? _resolvedContextTokens : null,
                Execution = Scheduler,
                Parameters = Parameters,
                StreamCallbacks = callbacks?.Stream,
                OnToolStarting = callbacks?.OnToolStarting,
                OnToolSettled = callbacks?.OnToolSettled,
                OnToolCompleted = callbacks?.OnToolCompleted,
                ToolDefinitions = request.ToolDefinitions,
                ApprovalGate = ApprovalGate,
                TakeInbound = start =>
                {
                    while (PollInbound?.Invoke() is { } pending) Events.DeliverInbound(pending);
                    var input = Events.ConsumeInbound(start, Rendering);
                    if (input is not null) callbacks?.OnMessageAppended?.Invoke(input);
                    return input;
                },
                IsBlocked = () => Events.IsBlocked,
                IsPending = Events.IsPending,
                ReasoningEffort = request.ReasoningEffort,
                NativeWebSearch = request.NativeWebSearch,
                PrepareRequest = ct => PrepareRequestAsync(effectiveModel, ct),
                OnModelUsage = OnModelUsage,
                EndRound = Workspace is { } timeline ? timeline.EndRound : null,
                RecoverFromContextOverflow = ct => RecoverFromContextOverflowAsync(effectiveModel, ct),
                CurrentMode = () => Mode,
                WaitForSteering = WaitForSteeringAsync,
                ToolCancellationProvider = ToolCancellationProvider,
                ResumeBackground = OnToolSuspendedToBackground is { } observe
                    ? (batch, call, task, maxChars) => observe(call, ResumeBackgroundAsync(batch, call, task, maxChars)) : null,
                ImageInput = ImageInput,
                Describe = Describe,
                Workspace = Host?.Workspace ?? Primitives?.WorkspaceRoot ?? Environment.CurrentDirectory,
                Budget = Host?.Budget ?? new(),
                RecordEvent = e => Events.Append(e).Sequence,
                HistorySync = _gate
            }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (result.Status == PureAgentTurnStatus.Completed && Rendering.ObserveTurn(Events, _loop.CompletedModelCalls - callsBefore,
                Events.Read(preceding).Where(e => e.Kind == "message" && e.Usage is not null).Select(e => e.Usage!).ToArray()) is { } fallback)
            {
                lock (_gate)
                {
                    NewGeneration("automatic-rollback", fallback, Events.Frame);
                    _history.Clear();
                    _history.AddRange(fallback);
                }
            }
            return result;
        }
        finally
        {
            lock (_gate) _isRunning = false;
            _turnGate.Release();
        }
    }
}
