namespace FuFuCode.Core.Backend;

/// <summary>从实际派发和进程事件投影，不把“模型提出调用”或“取消等待”当作已执行或已退出。</summary>
public sealed record TerminalFacts(bool Dispatched, IReadOnlyList<string> Completed, IReadOnlyList<string> External,
    IReadOnlyList<string> Unknown, IReadOnlyList<int> ProcessesWithoutObservedExit)
{
    /// <summary>未落盘回执、显式未知效应/中断，或重启后无人持有的后台外部调用（不含已正常写回失败结果的调用）。</summary>
    public IReadOnlyList<string> UnownedUnknown { get; init; } = Unknown;

    public static TerminalFacts From(IEnumerable<KernelEvent> events)
    {
        HashSet<string> started = [], done = [], external = [], hardUnknown = [], failed = [];
        HashSet<string> inFlight = [];
        var pending = new SuspensionIndex();
        HashSet<int> processes = [];
        foreach (var e in events)
        {
            if (e.Kind == "turn-started")
            {
                started.Clear(); done.Clear(); external.Clear();
                hardUnknown.Clear(); failed.Clear(); inFlight.Clear();
            }
            // 模型已读到前一批已完成工具的失败回执并继续发起新请求后，旧的已完成失败不再算当前前沿未知效应。
            if (e.Kind == "model-request") failed.Clear();
            if (e.Call is not { } call) continue;
            if (e.Kind == "suspended")
            {
                pending.Add(e);
                if (e.Result?.Suspension?.BeforeApproval == true) continue;
                inFlight.Remove(call.Id);
                done.Remove(call.Id);
            }
            if (e.Kind == "dispatched")
            {
                started.Add(call.Id);
                done.Remove(call.Id);
                // External 是本回合累计事实，不能让后续复用同一 ID 的只读调用继承未知效应。
                if (e.ExternalEffects) { external.Add(call.Id); inFlight.Add(call.Id); }
            }
            if (e.Kind is "resumed" or "executed")
            {
                // 审批答复不是执行回执，也不能用错批次或歧义答复掩盖真正未决的外部调用。
                if (e.Kind == "resumed")
                {
                    var wait = pending.Resume(e);
                    if (wait is null || wait.Result?.Suspension?.BeforeApproval == true) continue;
                }
                else inFlight.Remove(call.Id);
                done.Add(call.Id);
                if (e.ExternalEffects && e.Result?.Success != true) failed.Add(call.Id);
            }
            if (e.Kind is "effects-unknown" or "interrupted" && e.ExternalEffects) hardUnknown.Add(call.Id);
            if (e.ProcessId is { } pid && e.Kind == "process-started") processes.Add(pid);
            if (e.ProcessId is { } ended && e.Kind == "process-exited") processes.Remove(ended);
        }
        HashSet<string> unowned = [.. hardUnknown, .. inFlight];
        // 后台等待跨回合；重开无任务所有者时标未知。旧 run_command 日志没有独立的后台标记。
        foreach (var entry in pending.Entries)
            if (entry.ExternalEffects && entry.Result?.Suspension is { Blocking: false, BeforeApproval: false, HasBackgroundOwner: false } wait &&
                (wait.Background || entry.Call!.Name == "run_command")) unowned.Add(entry.Call!.Id);
        HashSet<string> unknown = [.. unowned, .. failed];
        return new(started.Count > 0, [.. done], [.. external], [.. unknown], [.. processes])
        {
            UnownedUnknown = [.. unowned]
        };
    }
}
