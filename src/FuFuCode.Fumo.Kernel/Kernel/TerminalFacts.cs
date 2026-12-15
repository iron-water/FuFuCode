namespace FuFuCode.Core.Backend;

/// <summary>从实际派发和进程事件投影，不把“模型提出调用”或“取消等待”当作已执行或已退出。</summary>
public sealed record TerminalFacts(bool Dispatched, IReadOnlyList<string> Completed, IReadOnlyList<string> External,
    IReadOnlyList<string> Unknown, IReadOnlyList<int> ProcessesWithoutObservedExit)
{
    public static TerminalFacts From(IEnumerable<KernelEvent> events)
    {
        HashSet<string> started = [], done = [], external = [], unknown = [];
        HashSet<string> waiting = [];
        HashSet<(string? Batch, string Call)> approvals = [], orphaned = [];
        HashSet<int> processes = [];
        foreach (var e in events)
        {
            if (e.Kind == "turn-started") { started.Clear(); done.Clear(); external.Clear(); unknown.Clear(); waiting.Clear(); }
            if (e.Call is not { } call) continue;
            // 审批答复不是执行回执：拒绝不算完成，批准后只认真实派发/执行标记，不能遮住中断的副作用。
            if (e.Kind == "suspended" && e.Result?.Suspension?.BeforeApproval == true)
            {
                approvals.Add((e.BatchId, call.Id));
                continue;
            }
            if (e.Kind == "resumed" && approvals.Remove((e.BatchId, call.Id))) continue;
            if (e.Kind == "suspended")
            {
                waiting.Add(call.Id);
                done.Remove(call.Id);
                // 后台可能跨过多个回合；重开后没有任务所有者，不能像人工等待一样排除未知效应。
                // 旧 run_command 日志还没有独立的后台标记。
                if (e.ExternalEffects && e.Result?.Suspension is { Blocking: false, HasBackgroundOwner: false } wait &&
                    (wait.Background || call.Name == "run_command")) orphaned.Add((e.BatchId, call.Id));
            }
            if (e.Kind == "dispatched") { started.Add(call.Id); done.Remove(call.Id); if (e.ExternalEffects) external.Add(call.Id); }
            if (e.Kind is "resumed" or "executed")
            {
                if (e.Kind == "resumed")
                {
                    waiting.Remove(call.Id);
                    orphaned.Remove((e.BatchId, call.Id));
                }
                done.Add(call.Id);
                if (e.ExternalEffects && e.Result?.Success != true) unknown.Add(call.Id);
            }
            if (e.Kind is "effects-unknown" or "interrupted" && e.ExternalEffects) unknown.Add(call.Id);
            if (e.ProcessId is { } pid && e.Kind == "process-started") processes.Add(pid);
            if (e.ProcessId is { } ended && e.Kind == "process-exited") processes.Remove(ended);
        }
        unknown.UnionWith(external.Except(done).Except(waiting));
        unknown.UnionWith(orphaned.Select(key => key.Call));
        return new(started.Count > 0, [.. done], [.. external], [.. unknown], [.. processes]);
    }
}
