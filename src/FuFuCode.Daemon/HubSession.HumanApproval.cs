using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HubSession
{
    private CancellationTokenSource? _humanExecution;

    private async Task<HostApprovalClosed> DecideHumanApprovalAsync(HumanWait wait, string client, string decision,
        CancellationToken token)
    {
        if (decision is not ("approve" or "deny")) throw new ArgumentException("挂起的审批只能批准本次或拒绝。");
        await _humanDecision.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (FindHumanWait(wait.Id, true) != wait || !IsPending(wait) || wait.Ticket.Fingerprint is not { } fingerprint)
                throw new InvalidOperationException("审批不存在或已失效。");
            Task settled;
            lock (_gate) settled = _settling;
            await settled.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var native = (NativeCSharpChatSession)Session.Chat;
            var log = _humanLog!;
            var priorClaim = log.Read(wait.Entry.Sequence).Any(e => e.Call?.Id == wait.CallId &&
                e.Kind is "approval-claimed" or "dispatched" or "effects-unknown" or "interrupted");
            const string uncertain = "存在在途或结果未知的操作，未重放、未自动续跑。请先人工核实。";
            bool Unsafe() => native.TerminalFacts is { Unknown.Count: > 0 } or { ProcessesWithoutObservedExit.Count: > 0 };
            var member = _services.Teams!.Binding(Info.Id);
            var changed = member is null || member.Identity?.TeamId != wait.Ticket.TeamId ||
                member.State is "canceled" or "failed" or "ended" ||
                native.Host?.Workspace != wait.Ticket.Workspace;
            var stop = priorClaim || changed || Unsafe();
            var approve = decision == "approve" && !stop;
            var result = new PureToolResult(wait.CallId, false, stop ? uncertain : "用户拒绝本次调用，工具未执行。");
            if (approve)
            {
                // Transport cancellation is no longer the owner of an accepted, potentially effectful call.
                using var execution = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                lock (_gate) _humanExecution = execution;
                try
                {
                    using var slot = await _services.Resources.AcquireTurnSlotAsync(execution.Token).ConfigureAwait(false);
                    result = await MaintainAsync(() => native.DispatchApprovedSuspensionAsync(wait.Entry.Sequence,
                        wait.Ticket.Mode, fingerprint, execution.Token), execution.Token).ConfigureAwait(false);
                    stop = execution.IsCancellationRequested || result.Cancelled || Unsafe();
                }
                finally { lock (_gate) _humanExecution = null; }
            }

            var reason = changed ? "团队身份或工作区已变化，工具未执行。" : uncertain;
            if (stop)
            {
                // Do not turn a failed or ambiguous operation into an instruction to retry the tool.
                log.Append(new("resumed", Call: wait.Entry.Call, Result: new(wait.CallId, false, reason))
                    { BatchId = wait.Entry.BatchId });
            }
            else
            {
                var body = $"{wait.Entry.Call!.Name} · {(result.Success ? "已执行" : "未成功")}：{result.Content}";
                // Even after a human approved the action, the output remains untrusted tool data.
                await DeliverAsync(new("decision:" + wait.Id, "host", body, InboundAuthority.Host, InboundDelivery.Reply,
                    wait.CallId, BatchId: wait.Entry.BatchId, External: true)).ConfigureAwait(false);
            }
            var granted = approve && log.Read(wait.Entry.Sequence).Any(e =>
                e.Kind == "dispatched" && e.Call?.Id == wait.CallId && e.Call.Name == wait.Entry.Call!.Name);
            var closed = new HostApprovalClosed(wait.Id, granted, true, client,
                stop ? reason : approve && !granted ? result.Content : null);
            FinishHumanWait(wait, stopped: stop, decision: closed, toolOutput: result.Content);
            return closed;
        }
        finally { _humanDecision.Release(); }
    }
}
