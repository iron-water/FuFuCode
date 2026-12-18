using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Daemon;

internal sealed partial class HubSession
{
    private sealed record HumanTicket(string TeamId, ExtensionUiRequest Request, string Mode, string Workspace,
        string? Fingerprint);
    private sealed record HumanWait(KernelEvent Entry, HumanTicket Ticket)
    {
        internal string Id => DialogId(Ticket.Request);
        internal string CallId => Entry.Call!.Id;
        internal bool Approval => Ticket.Request.Method == "confirm";
    }

    private readonly Dictionary<string, HumanWait> _humanWaits = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _humanDecision = new(1, 1);
    private KernelEventLog? _humanLog;
    private IAsyncDisposable? _replyListener;

    private void AttachHumanWaits()
    {
        if (_services.Teams is null || Session.Chat is not NativeCSharpChatSession
            { Host: not null, KernelEvents: KernelEventLog log } native) return;
        _humanLog = log;
        native.SuspendHumanInteraction = SuspendHumanAsync;
        lock (_gate) RestoreHumanWaitsLocked();
    }

    private void DetachHumanWaits()
    {
        if (Session.Chat is NativeCSharpChatSession native) native.SuspendHumanInteraction = null;
        if (_replyListener is { } listener) _ = listener.DisposeAsync().AsTask();
    }

    private bool TryTransferLocked(string id, bool question = false)
    {
        if (Session.Chat is not NativeCSharpChatSession native) return false;
        // A window must not bypass a changed operator binding or a revoked escalation grant.
        if (_subscribers.Count != 0 || _externalSubscribers != 0)
        {
            if (!question || native.Host is not { } host) return false;
            var agent = host.ResolveAgent is null ? host.Agent : host.ResolveAgent();
            if (agent is not null && agent.Permissions.Edges.HasFlag(AgentEdges.Host) &&
                (agent.OperatorChain.Count == 0 || agent.Permissions.Grants.HasFlag(AgentGrants.Escalate))) return false;
        }
        return native.TrySuspendHumanInteraction(id);
    }

    private async Task<ToolSuspension> SuspendHumanAsync(string callId, ExtensionUiRequest request, CancellationToken token)
    {
        var native = (NativeCSharpChatSession)Session.Chat;
        var log = _humanLog!;
        var batch = log.Read().LastOrDefault(e => e.Message is { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 })?.Message;
        if (batch?.ToolCalls?.Any(c => c.Id == callId) != true)
            throw new InvalidOperationException("无法将等待绑定到当前工具批次。");
        var teams = _services.Teams!;
        var teamId = await teams.HumanTeamAsync(Info, native.Host!, log.Count, token).ConfigureAwait(false);
        var approval = request.Method == "confirm";
        var fingerprint = approval ? SecurityToolDispatcher.ApprovalFingerprint : null;
        if (approval && fingerprint is null) throw new InvalidOperationException("审批已不在工具派发前阶段。");
        if (approval && request.Payload.TryGetProperty("allowSession", out _))
        {
            var payload = request.Payload.Deserialize<Dictionary<string, JsonElement>>()!;
            payload["allowSession"] = JsonSerializer.SerializeToElement(false);
            request = request with { Payload = JsonSerializer.SerializeToElement(payload) };
        }
        // A stale window may still hold the old reply token. Give the durable projection a new generation.
        var ticket = new HumanTicket(teamId, request with { Generation = Guid.NewGuid() }, native.ExecutionMode,
            native.Host!.Workspace, fingerprint);
        log.Append(new("human-request", Call: new(callId, request.Method, ""), Detail: JsonSerializer.Serialize(ticket))
            { BatchId = batch.EntryId });
        if (approval) return new("human");
        return await teams.AskHumanAsync(teamId, Info.Id, callId, QuestionBody(request.Payload), token).ConfigureAwait(false);
    }

    private static string QuestionBody(JsonElement payload)
    {
        var lines = new List<string>();
        if (payload.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String &&
            titleProp.GetString() is { Length: > 0 } title) lines.Add(title);
        if (payload.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in qArr.EnumerateArray())
            {
                var multiple = q.TryGetProperty("multiSelect", out var ms) && ms.ValueKind == JsonValueKind.True ? "（可多选）" : "";
                lines.Add($"{q.GetProperty("id").GetString()}{multiple}：{q.GetProperty("question").GetString()}");
                if (q.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var option in opts.EnumerateArray())
                    {
                        var note = option.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                        var suffix = option.TryGetProperty("recommended", out var r) && r.ValueKind == JsonValueKind.True ? "（推荐）" : "";
                        lines.Add($"- {option.GetProperty("label").GetString()}{suffix}{(note is null ? "" : "：" + note)}");
                    }
                }
            }
        }
        if (payload.TryGetProperty("elevations", out var eArr) && eArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in eArr.EnumerateArray())
            {
                var key = e.TryGetProperty("key", out var kP) && kP.ValueKind == JsonValueKind.String ? kP.GetString() : "";
                var eTitle = e.TryGetProperty("title", out var etP) && etP.ValueKind == JsonValueKind.String ? etP.GetString() : key;
                var reason = e.TryGetProperty("reason", out var reP) && reP.ValueKind == JsonValueKind.String ? reP.GetString() : null;
                var reqVal = e.TryGetProperty("requestedValue", out var rvP) && rvP.ValueKind == JsonValueKind.String ? rvP.GetString() : null;
                var reqBound = e.TryGetProperty("requestedBound", out var rbP) && rbP.ValueKind == JsonValueKind.String ? rbP.GetString() : null;
                lines.Add($"[提权请求] {eTitle} ({key}){(reqVal is null ? "" : $" → {reqVal}")}{(reqBound is null ? "" : $" [{reqBound}]")}{(reason is null ? "" : $"：{reason}")}");
            }
        }
        return string.Join('\n', lines);
    }

    // Reproject only committed K1 suspensions, never a request intent alone. No tool calls on load.
    private void RestoreHumanWaitsLocked()
    {
        if (_humanLog is not { } log) return;
        var pending = log.PendingSuspensions.Where(e => e.BatchId != null && e.Call != null &&
            (e.Result?.Suspension?.BeforeApproval == true || e.Call.Name == ProductionToolDispatcher.AskUserToolName)).ToArray();
        if (pending.Length == 0) return;
        _replyListener ??= log.Notifications.On<KernelEvent>(OnHumanReplyAsync);
        var history = log.Read();
        foreach (var entry in pending)
        {
            var marker = history.LastOrDefault(e => e.Kind == "human-request" && e.BatchId == entry.BatchId &&
                e.Call?.Id == entry.Call!.Id && e.Sequence < entry.Sequence);
            if (marker?.Detail is null || JsonSerializer.Deserialize<HumanTicket>(marker.Detail) is not { } ticket) continue;
            var wait = new HumanWait(entry, ticket);
            if (wait.Approval != entry.Result!.Suspension!.BeforeApproval || !IsPending(wait) ||
                !_humanWaits.TryAdd(wait.Id, wait)) continue;
            var request = ticket.Request;
            if (wait.Approval)
            {
                var payload = request.Payload;
                // No ambient session grants survive a suspension. Each ticket authorizes this call only.
                var approval = new HostApproval(wait.Id, wait.CallId, entry.Call!.Name, payload.GetRawText(),
                    payload.GetProperty("title").GetString(), AllowSession: false, Target: null);
                _approvals[wait.Id] = approval;
                Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(approval));
                _ = PublishHumanApprovalAsync(wait);
            }
            else if (entry.Result.Suspension.WaitingFor == "human")
            {
                var dialog = Map(request, null);
                _dialogs[wait.Id] = new(request, dialog);
                Emit(HostProtocol.Frames.Dialog, HostProtocol.ToElement(dialog));
            }
        }
    }

    private async Task PublishHumanApprovalAsync(HumanWait wait)
    {
        // TeamRuntime may read session.State under its journal lock. Do not invert that lock order here.
        await Task.Yield();
        await _humanDecision.WaitAsync().ConfigureAwait(false);
        try
        {
            if (FindHumanWait(wait.Id, true) != wait) return;
            var request = wait.Ticket.Request;
            _services.Teams!.ShowHumanApproval(wait.Ticket.TeamId, Info.Id, wait.Id,
                request.Payload.GetProperty("message").GetString() ?? wait.Entry.Call!.Name, request.ReceivedAt);
        }
        catch (Exception e) { _services.Log.Write($"human approval {Info.Id}: {e.Message}"); }
        finally { _humanDecision.Release(); }
    }

    private HumanWait? FindHumanWait(string id, bool approval)
    {
        lock (_gate) return !_closed && _humanWaits.TryGetValue(id, out var wait) && wait.Approval == approval ? wait : null;
    }

    private bool IsPending(HumanWait wait) => _humanLog!.PendingSuspensions.Any(e =>
        e.Sequence == wait.Entry.Sequence && e.BatchId == wait.Entry.BatchId && e.Call == wait.Entry.Call);

    private async ValueTask OnHumanReplyAsync(KernelEvent entry, CancellationToken token)
    {
        if (entry.Kind != "resumed" || entry.Call is null) return;
        await _humanDecision.WaitAsync(token).ConfigureAwait(false);
        try
        {
            HumanWait? wait;
            lock (_gate) wait = _humanWaits.Values.FirstOrDefault(w => w.CallId == entry.Call.Id && w.Entry.Sequence < entry.Sequence);
            if (wait != null && !IsPending(wait)) FinishHumanWait(wait, stopped: entry.Inbound == null);
        }
        finally { _humanDecision.Release(); }
    }

    private void FinishHumanWait(HumanWait wait, bool stopped = false, HostApprovalClosed? decision = null,
        bool cancelled = false, string? toolOutput = null)
    {
        lock (_gate)
        {
            if (!_humanWaits.Remove(wait.Id)) return;
            if (_humanWaits.Count == 0 && _replyListener is { } listener)
            {
                _replyListener = null;
                _ = listener.DisposeAsync().AsTask();
            }
            if (_approvals.Remove(wait.Id) && !_closed)
                Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(decision ??
                    new HostApprovalClosed(wait.Id, false, false, "session", "审批已取消。")));
            if (_dialogs.Remove(wait.Id) && !_closed)
                Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(wait.Id,
                    Answered: !stopped, Cancelled: cancelled || stopped)));
            if (!_closed)
            {
                var finalStatus = stopped || cancelled
                    ? FuFuCode.App.Abstractions.ToolCallStatus.Cancelled
                    : decision?.Approved == true
                        ? FuFuCode.App.Abstractions.ToolCallStatus.Completed
                        : FuFuCode.App.Abstractions.ToolCallStatus.Failed;
                FinalizeSuspendedTimelineLocked(wait.CallId, finalStatus, toolOutput ?? decision?.Message);
            }
        }
        _services.Teams!.CloseHumanWait(wait.Ticket.TeamId, Info.Id, wait.Approval ? wait.Id : wait.CallId, wait.Approval, stopped);
        _maybeIdle(this);
    }

    private void FinalizeSuspendedTimelineLocked(string callId, FuFuCode.App.Abstractions.ToolCallStatus status, string? output)
    {
        foreach (var entry in _timeline.Timeline)
        {
            if (entry.Message is not { IsComplete: false, Role: FuFuCode.App.Abstractions.MessageRole.Assistant } msg)
                continue;
            var blocks = msg.Blocks.ToArray();
            var idx = -1;
            FuFuCode.App.Abstractions.ToolCallBlock? target = null;
            for (var i = 0; i < blocks.Length; i++)
            {
                if (blocks[i] is FuFuCode.App.Abstractions.ToolCallBlock tc &&
                    string.Equals(tc.ToolCallId, callId, StringComparison.Ordinal))
                {
                    idx = i;
                    target = tc;
                    break;
                }
            }
            if (idx < 0 || target is null) continue;
            var finalOutput = output ?? target.Output;
            var statusEv = new FuFuCode.App.Abstractions.SessionEvent.ToolCallStatusChanged(
                msg.Id, idx, callId, status, finalOutput, target.DurationMs);
            ApplyTimelineLocked(statusEv);
            Emit(HostProtocol.Frames.Event, HostProtocol.ToElement<FuFuCode.App.Abstractions.SessionEvent>(statusEv));
            blocks[idx] = target with
            {
                Status = status,
                Output = finalOutput,
                IsErrorOutput = status == FuFuCode.App.Abstractions.ToolCallStatus.Failed,
            };
            var finishedEv = new FuFuCode.App.Abstractions.SessionEvent.MessageFinished(
                msg.Id, msg with { Blocks = blocks, IsComplete = true }, msg.CumulativeUsage);
            ApplyTimelineLocked(finishedEv);
            Emit(HostProtocol.Frames.Event, HostProtocol.ToElement<FuFuCode.App.Abstractions.SessionEvent>(finishedEv));
            _timeline.Flush();
            break;
        }
    }

    private async Task RespondHumanDialogAsync(HumanWait wait, HostDialogArgs args, CancellationToken token)
    {
        await _humanDecision.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (FindHumanWait(wait.Id, false) != wait || !IsPending(wait) || wait.Entry.Result!.Suspension!.WaitingFor != "human")
                throw new InvalidOperationException("交互请求不存在或已失效。");
            var cancelled = args.Kind == PiExtensionUiResponseKind.Cancelled;
            var body = cancelled ? "{\"status\":\"cancelled\"}" : args.ToResponse().Value;
            if (string.IsNullOrWhiteSpace(body)) throw new ArgumentException("需要明确答复或取消。");
            // Apply any human-approved elevation decisions right before resuming the suspended wait.
            if (!cancelled && Session.Chat is NativeCSharpChatSession native &&
                native.ApplySuspendedElevationDecisions(wait.Ticket.Request.Payload, body) is { Count: > 0 } elevResults)
            {
                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(body)?.AsObject() ?? new System.Text.Json.Nodes.JsonObject();
                    node["elevationResults"] = JsonSerializer.SerializeToNode(elevResults.Select(r => new
                    {
                        id = r.Id,
                        key = r.Key,
                        decision = r.Decision.ToString().ToLowerInvariant(),
                        applied = r.Applied,
                        message = r.Message
                    }));
                    body = node.ToJsonString();
                }
                catch (JsonException) { }
            }
            // Inbox and modal share the same first-answer-wins journal transition and durable delivery.
            await _services.Teams!.ExecuteAsync(new("reply", wait.Ticket.TeamId, Info.Id, Body: body,
                InReplyTo: wait.CallId), null, token).ConfigureAwait(false);
            FinishHumanWait(wait, cancelled: cancelled);
        }
        finally { _humanDecision.Release(); }
    }

    internal async Task CancelSuspendedInteractionsAsync()
    {
        if (_humanLog is not { } log) return;
        Task? stopping;
        lock (_gate) stopping = _humanExecution?.CancelAsync();
        if (stopping != null) await stopping.ConfigureAwait(false);
        await _humanDecision.WaitAsync().ConfigureAwait(false);
        try
        {
            HumanWait[] pending;
            lock (_gate) pending = [.. _humanWaits.Values];
            foreach (var wait in pending)
            {
                if (IsPending(wait))
                    log.Append(new("resumed", Call: wait.Entry.Call, Result: new(wait.CallId, false, "人工等待已停止。"))
                        { BatchId = wait.Entry.BatchId });
                FinishHumanWait(wait, stopped: true);
            }
        }
        finally { _humanDecision.Release(); }
    }
}
