using FuFuCode.Core.Security;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    // Called only after a human explicitly approving the pending ticket. This is the *first* dispatch,
    // not a rerun of the turn. A durable claim precedes the effect; a crash can never cause a retry.
    public async Task<PureToolResult> DispatchApprovedSuspensionAsync(long sequence, string mode, string fingerprint,
        CancellationToken token)
    {
        if (_engine is not PureCSharpAgentEngine { ToolDispatcher: SecurityToolDispatcher guard, Host: { } host } engine ||
            engine.Events.PendingSuspensions.SingleOrDefault(e => e.Sequence == sequence) is not
                { Call: { } call, BatchId: { } batch, Result.Suspension.BeforeApproval: true } entry)
            throw new InvalidOperationException("审批不存在或已失效。");
        var log = engine.Events;
        var descriptor = guard.DescribeTool(call.Name);
        if (descriptor is null || descriptor.Trust != TrustTier.Kernel || descriptor.Effects.HasFlag(ToolEffect.Unknown) ||
            descriptor.Suspendable)
            return new(call.Id, false, "原调用未执行。工具已撤销、效应未知或还需要交互，请在窗口中重新发起。");

        PureToolResult? Recheck() => ExecutionMode != mode || log.CurrentGeneration != entry.Generation ||
            engine.Mode == PermissionMode.Plan && !descriptor.PlanSafeFor(call) || !host.Allows(descriptor) ||
            guard.DescribeTool(call.Name) is not { } current || current.Effects != descriptor.Effects ||
            current.Trust != descriptor.Trust || current.Source != descriptor.Source || current.Origin != descriptor.Origin ||
            !log.PendingSuspensions.Any(e => e.Sequence == sequence)
                ? new(call.Id, false, "审批期间模式、工具或权限发生变更，原调用未执行。") : null;

        if (Recheck() is { } denied) return denied;
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeCts != null || TerminalFacts is { Unknown.Count: > 0 } or { ProcessesWithoutObservedExit.Count: > 0 } ||
                log.Read(sequence).Any(e => e.Call?.Id == call.Id && e.Kind is "approval-claimed" or "dispatched"))
                throw new InvalidOperationException("有在途调用或结果未知的操作，不会重复执行。");
            log.Append(new("approval-claimed", Call: call with { ArgumentsJson = "" }) { BatchId = batch });
        }
        var results = await engine.Scheduler.RunAsync([call], _ => descriptor, host.Workspace,
            (original, ct) => guard.ExecuteCheckedAsync(original,
                (candidate, _) => Task.FromResult(candidate == call && SecurityToolDispatcher.ApprovalFingerprint == fingerprint),
                ordinaryApproval: true, Recheck, ct), new LoopOptions(), token).ConfigureAwait(false);
        if (engine.Workspace is { } timeline) await timeline.EndRound(CancellationToken.None).ConfigureAwait(false);
        return results[0];
    }
}
