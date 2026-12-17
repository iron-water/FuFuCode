using System.Collections.Concurrent;
using System.Diagnostics;

namespace FuFuCode.Core.Backend;

public sealed record CapacityClaim(string Name, int Limit);
public sealed record CapacityPoolSnapshot(string Name, int Limit, int InUse, int Available);
public sealed record SchedulingRules(bool SkipWritesAfterFailure = false, TimeSpan? DefaultTimeout = null);

/// <summary>容量是进程全局的；相同资源不能因两个会话声明不同容量而悄悄分裂成两个池。</summary>
public static class ProcessCapacity
{
    private sealed class Pool(int limit) { public readonly int Limit = limit; public readonly SemaphoreSlim Gate = new(limit, limit); }
    private static readonly ConcurrentDictionary<string, Pool> Pools = new(StringComparer.Ordinal);
    public static async ValueTask<IDisposable> EnterAsync(CapacityClaim claim, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claim.Name);
        ArgumentOutOfRangeException.ThrowIfLessThan(claim.Limit, 1);
        var pool = Pools.GetOrAdd(claim.Name, static (_, limit) => new(limit), claim.Limit);
        if (pool.Limit != claim.Limit) throw new ArgumentException($"容量池 {claim.Name} 已按 {pool.Limit} 创建。");
        await pool.Gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(pool.Gate);
    }

    public static IReadOnlyList<CapacityPoolSnapshot> Snapshot() =>
        Pools.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p =>
            {
                var available = p.Value.Gate.CurrentCount;
                return new CapacityPoolSnapshot(p.Key, p.Value.Limit, Math.Max(0, p.Value.Limit - available), available);
            })
            .ToArray();

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    { private SemaphoreSlim? _gate = gate; public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release(); }
}

/// <summary>一次调用只有一个超时 CTS；原语提供初值，明确重设后不能再被原语覆盖。审批交互期间可暂停倒计时。</summary>
public sealed class InvocationDeadline : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _timer = new();
    private readonly CancellationToken _parent;
    private bool _hasDefault, _overridden, _disposed, _paused;
    private TimeSpan? _remaining;
    private long _armedAtTicks;
    private int _suspendDepth;

    internal InvocationDeadline(TimeSpan? initial, CancellationToken parent = default)
    {
        _parent = parent;
        if (initial is { } time) ArmLocked(time, isOverride: false);
    }

    public CancellationToken Token => _timer.Token;
    /// <summary>当前异步执行上下文关联的调度超时控制器；未经过 <see cref="KernelScheduler"/> 调度时为 null。</summary>
    public static InvocationDeadline? Active => Current.Value;
    /// <summary>仅当本次调用自身超时到期且父取消令牌未触发时为 true。</summary>
    public bool IsTimedOut => _timer.IsCancellationRequested && !_parent.IsCancellationRequested;
    public bool WasOverridden { get { lock (_gate) return _overridden; } }
    internal static readonly AsyncLocal<InvocationDeadline?> Current = new();

    private void ArmLocked(TimeSpan value, bool isOverride)
    {
        var effective = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        _hasDefault = true;
        if (isOverride) _overridden = true;
        _remaining = effective;
        _armedAtTicks = Stopwatch.GetTimestamp();
        if (!_paused) _timer.CancelAfter(effective);
    }

    public void SetDefault(TimeSpan value)
    {
        lock (_gate)
        {
            if (_disposed || _overridden || _hasDefault || _timer.IsCancellationRequested) return;
            ArmLocked(value, isOverride: false);
        }
    }

    public bool Reset(TimeSpan value)
    {
        lock (_gate)
        {
            if (_disposed || _timer.IsCancellationRequested) return false;
            ArmLocked(value, isOverride: true);
            return true;
        }
    }

    /// <summary>在等待人工交互（审批弹窗等）期间暂停超时倒计时，退出作用域后恢复剩余时间。</summary>
    public IDisposable Suspend()
    {
        lock (_gate)
        {
            if (_disposed || _timer.IsCancellationRequested) return NoopDisposable.Instance;
            if (_suspendDepth == 0)
            {
                if (_remaining is { } configured)
                {
                    var left = configured - Stopwatch.GetElapsedTime(_armedAtTicks);
                    if (left <= TimeSpan.Zero)
                    {
                        _timer.Cancel();
                        return NoopDisposable.Instance;
                    }
                    _remaining = left;
                    _timer.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                _paused = true;
            }
            _suspendDepth++;
            return new SuspendScope(this);
        }
    }

    private void Resume()
    {
        lock (_gate)
        {
            if (_suspendDepth <= 0 || --_suspendDepth != 0 || !_paused) return;
            _paused = false;
            if (_disposed || _timer.IsCancellationRequested) return;
            if (_remaining is { } rem)
            {
                _armedAtTicks = Stopwatch.GetTimestamp();
                _timer.CancelAfter(rem);
            }
        }
    }

    public void Dispose() { lock (_gate) { _disposed = true; _timer.Dispose(); } }

    private sealed class SuspendScope(InvocationDeadline owner) : IDisposable
    {
        private InvocationDeadline? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Resume();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>不同路径可以越过被挡住的等待者；同一资源必须尊重之前的等待者，未知效应两侧都不能越过。</summary>
public sealed class KernelScheduler
{
    // 派发完成与插话交接竞争同一终态所有权。只有移交获胜时，延迟的 resumed 才替代总线的执行标记。
    private sealed class Handoff(string id)
    {
        private int _claimed;
        internal string Id => id;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;
    }
    private static readonly AsyncLocal<Handoff?> CurrentHandoff = new();
    internal static void MarkDispatched(PureToolCall call)
    {
        if (CurrentHandoff.Value is { } handoff && handoff.Id == call.Id) handoff.Started.TrySetResult();
    }
    internal static bool TryFinishDispatch(PureToolCall call) =>
        CurrentHandoff.Value is not { } handoff || handoff.Id != call.Id || handoff.TryClaim();

    private readonly ConcurrentDictionary<string, InvocationDeadline> _active = new(StringComparer.Ordinal);
    public SchedulingRules Rules { get => Volatile.Read(ref _rules); set => Volatile.Write(ref _rules, value); }
    private SchedulingRules _rules = new();
    public bool ResetTimeout(string id, TimeSpan remaining) => _active.TryGetValue(id, out var timer) && timer.Reset(remaining);

    public async Task<PureToolResult[]> RunAsync(IReadOnlyList<PureToolCall> calls, Func<PureToolCall, CapabilityDescriptor> describe,
        string workspace, Func<PureToolCall, CancellationToken, Task<PureToolResult>> execute, LoopOptions options, CancellationToken ct)
    {
        var results = new PureToolResult?[calls.Count];
        var pending = Enumerable.Range(0, calls.Count).ToList();
        var running = new Dictionary<int, Task<(PureToolResult Result, bool Steered)>>();
        bool failed = false;
        bool Conflicts(int a, int b) => describe(calls[a]).Claims(calls[a], workspace).Any(x => describe(calls[b]).Claims(calls[b], workspace).Any(y => options.Scheduler.Conflicts(x, y)));
        try
        {
            while (pending.Count != 0 || running.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                foreach (int i in pending.ToArray())
                {
                    var rules = Rules; var descriptor = describe(calls[i]);
                    if (running.Keys.Any(j => Conflicts(j, i)) || pending.TakeWhile(j => j != i).Any(j => Conflicts(j, i))) continue;
                    if (rules.SkipWritesAfterFailure && descriptor.ChangesWorkspace &&
                        (pending.Any(j => j < i && describe(calls[j]).ChangesWorkspace) || running.Keys.Any(j => j < i && describe(calls[j]).ChangesWorkspace))) continue;
                    pending.Remove(i);
                    if (rules.SkipWritesAfterFailure && failed && descriptor.ChangesWorkspace)
                    {
                        var skipped = Error(calls[i], "之前的变更失败，依当前调度规则跳过。");
                        results[i] = skipped;
                        options.OnToolSettled?.Invoke(calls[i], skipped);
                    }
                    else running[i] = Launch(i, descriptor, rules);
                }
                if (running.Count == 0) continue;
                await Task.WhenAny(running.Values).ConfigureAwait(false);
                foreach (var (i, task) in running.Where(p => p.Value.IsCompleted).ToArray())
                {
                    var (result, steered) = await task.ConfigureAwait(false); running.Remove(i); results[i] = result;
                    options.OnToolSettled?.Invoke(calls[i], result);
                    if (!result.Success && describe(calls[i]).ChangesWorkspace) failed = true;
                    if (steered)
                    {
                        foreach (var n in pending)
                        {
                            var deferred = Error(calls[n], "deferred due to user steer");
                            results[n] = deferred;
                            options.OnToolSettled?.Invoke(calls[n], deferred);
                        }
                        pending.Clear();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var (i, task) in running)
            {
                try { results[i] = (await task.ConfigureAwait(false)).Result; }
                catch (ToolCanceledWithReceiptException withReceipt)
                {
                    results[i] = new PureToolResult(calls[i].Id, false, withReceipt.Receipt) { Cancelled = true };
                }
                catch (OperationCanceledException) { results[i] = null; }
            }
        }
        return calls.Select((c, i) => results[i] ?? (Error(c, "canceled before completion") with { Cancelled = true })).ToArray();

        async Task<(PureToolResult Result, bool Steered)> Launch(int i, CapabilityDescriptor descriptor, SchedulingRules rules)
        {
            var call = calls[i];
            var background = descriptor.SuspendOnSteer;
            var handoff = background is { Blocking: false } && !string.IsNullOrWhiteSpace(background.WaitingFor) &&
                options is { WaitForSteering: not null, ResumeBackground: not null, RecordEvent: not null, BatchId: not null }
                ? new Handoff(call.Id) : null;
            var lifetimeToken = handoff is null ? ct : options.ToolCancellationProvider?.Invoke(call) ?? CancellationToken.None;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            // 只有真正交接到后台才解除回合的取消订阅。任务自身继续持有容量池和计时器直到退出。
            using var link = handoff is null ? default : ct.Register(Cancel);
            // 等容量或等人工审批时不交接，否则审批挂起会被当作后台结果，或命中自己的未决 ID。
            var task = Invoke();
            if (handoff is not null && !handoff.Started.Task.IsCompleted)
                await Task.WhenAny(task, handoff.Started.Task).ConfigureAwait(false);
            if (handoff is not null && !task.IsCompleted)
            {
                using var steer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var signal = options.WaitForSteering!(steer.Token);
                if (await Task.WhenAny(task, signal).ConfigureAwait(false) == signal && signal.IsCompletedSuccessfully &&
                    !ct.IsCancellationRequested && !task.IsCompleted && handoff.TryClaim())
                {
                    try
                    {
                        // 先持久化等待，再注册完成通知。即使任务此时已返回也不会先有 resumed。
                        var placeholder = Suspend(background! with { Background = true, HasBackgroundOwner = true });
                        options.ResumeBackground!(options.BatchId!, call, task, descriptor.MaxResultChars);
                        return (placeholder, true);
                    }
                    catch
                    {
                        Cancel();
                        await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        throw;
                    }
                }
                await steer.CancelAsync().ConfigureAwait(false);
            }
            var result = await task.ConfigureAwait(false);
            if (result.Suspension is not { } wait) return (result, false);
            // 审批等待由调度器前置的安全门发起，不要求普通读写工具自身声明可挂起。
            var allowed = wait.BeforeApproval ? options.Guarded && wait.Blocking : descriptor.Suspendable;
            if (!allowed || options.RecordEvent is null || options.BatchId is null || string.IsNullOrWhiteSpace(wait.WaitingFor))
                return (Error(call, "工具不支持挂起、未指定等待目标或没有事件日志。"), false);
            return (Suspend(wait), false);

            void Cancel()
            {
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { /* 调用已结束。 */ }
            }

            PureToolResult Suspend(ToolSuspension suspension)
            {
                var placeholder = new PureToolResult(call.Id, true, suspension.Placeholder) { Suspension = suspension };
                options.RecordEvent!(new("suspended", Call: call, Result: placeholder, ExternalEffects: descriptor.ExternalEffects)
                    { BatchId = options.BatchId });
                return placeholder;
            }

            async Task<PureToolResult> Invoke()
            {
                using var lifetime = cancellation;
                var initialTimeout = rules.DefaultTimeout ?? descriptor.DefaultTimeout?.Invoke(call);
                using var timer = new InvocationDeadline(initialTimeout, cancellation.Token);
                if (!_active.TryAdd(call.Id, timer)) return Error(call, "当前会话有同 ID 的在途调用。");
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, timer.Token);
                List<IDisposable> leases = [];
                var previous = InvocationDeadline.Current.Value;
                var parentHandoff = CurrentHandoff.Value;
                try
                {
                    InvocationDeadline.Current.Value = timer;
                    CurrentHandoff.Value = handoff;
                    foreach (var claim in descriptor.Pools.OrderBy(p => p.Name, StringComparer.Ordinal))
                        leases.Add(await ProcessCapacity.EnterAsync(claim, linked.Token).ConfigureAwait(false));
                    linked.Token.ThrowIfCancellationRequested();
                    options.OnToolStarting?.Invoke(call);
                    return await execute(call, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timer.Token.IsCancellationRequested && !cancellation.IsCancellationRequested) { return Error(call, "执行超时"); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { return Error(call, e.Message); }
                finally
                {
                    CurrentHandoff.Value = parentHandoff;
                    InvocationDeadline.Current.Value = previous;
                    _active.TryRemove(call.Id, out _);
                    foreach (var lease in leases.AsEnumerable().Reverse()) lease.Dispose();
                }
            }
        }
    }
    private static PureToolResult Error(PureToolCall c, string message) => new(c.Id, false, $"<tool_use_error>{message}</tool_use_error>");
}
