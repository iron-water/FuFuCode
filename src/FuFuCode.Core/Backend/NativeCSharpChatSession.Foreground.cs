using FuFuCode.Core.Security;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    private int _foregroundDispatch;

    /// <summary>
    /// 宿主专用前台派发：在模型回合之外，用本会话自己的调度器、安全门与阻塞审批派发一次工具调用。
    /// 只有持有本会话对象的宿主代码能调用；模型参数、脚本与工具输出都不携带到达这里的授权。
    /// 审批仍按原等级与安全策略执行，挂起（审批移交、后台命令）不落事件日志，由调度器按无事件日志拒绝。
    /// </summary>
    public async Task<PureToolResult> DispatchForegroundAsync(PureToolCall call, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(call);
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _foregroundDispatch, 1) != 0)
            return new PureToolResult(call.Id, false, "该会话已有前台派发在执行。");
        try
        {
            if (_engine is not PureCSharpAgentEngine { ToolDispatcher: SecurityToolDispatcher guard, Host: { } host } engine)
                throw new InvalidOperationException("当前会话没有受安全策略保护的调度入口。");
            if (engine.ApprovalGate is not { } approvalGate)
                throw new InvalidOperationException("当前会话没有审批入口，不能前台派发。");
            var described = guard.DescribeTool(call.Name);
            if (described is null || described.Trust != TrustTier.Kernel || described.Effects.HasFlag(ToolEffect.Unknown))
                return new PureToolResult(call.Id, false, "工具不可用或不能由宿主前台派发。");
            var tool = described;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_activeCts != null) return new PureToolResult(call.Id, false, "会话正在运行，不能同时前台派发。");
            }
            if (TerminalFacts is { Unknown.Count: > 0 } or { ProcessesWithoutObservedExit.Count: > 0 })
                return new PureToolResult(call.Id, false, "存在结果未知的操作，先人工核实再派发。");
            var mode = ExecutionMode;
            var generation = engine.Events.CurrentGeneration;
            PureToolResult? Recheck() =>
                ExecutionMode != mode || engine.Events.CurrentGeneration != generation ||
                engine.Mode == PermissionMode.Plan && !tool.PlanSafeFor(call) || !host.Allows(tool) ||
                guard.DescribeTool(call.Name) is not { } current || current.Effects != tool.Effects ||
                current.Trust != tool.Trust || current.Source != tool.Source || current.Origin != tool.Origin
                    ? new(call.Id, false, "会话模式、工具或权限已变更，调用未执行。") : null;
            var results = await engine.Scheduler.RunAsync([call], _ => tool, host.Workspace,
                (original, ct) => guard.ExecuteCheckedAsync(original, approvalGate, ordinaryApproval: true, Recheck, ct),
                new LoopOptions(), token).ConfigureAwait(false);
            return results[0];
        }
        finally { Interlocked.Exchange(ref _foregroundDispatch, 0); }
    }
}
