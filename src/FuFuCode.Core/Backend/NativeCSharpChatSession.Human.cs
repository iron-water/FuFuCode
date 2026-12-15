using System.Collections.Concurrent;
using System.Text.Json;
using FuFuCode.Core.Security;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    // Only the host may transfer a live tool request to K1. A null completion means transfer,
    // not an answer. The same TCS arbitrates between the last window closing and its reply.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PiExtensionUiResponse?>> _transferable = new();
    public Func<string, ExtensionUiRequest, CancellationToken, Task<ToolSuspension>>? SuspendHumanInteraction { get; set; }

    public bool TrySuspendHumanInteraction(string requestId) =>
        _transferable.TryGetValue(requestId, out var waiter) && waiter.TrySetResult(null);

    public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var pending = request.Method == "confirm" ? _pendingApprovals : _pendingInteractiveUi;
            if (!_pendingUi.Contains(request) || !pending.TryGetValue(request.Id, out var waiter) ||
                !waiter.TrySetResult(response))
                throw new InvalidOperationException("交互请求不存在、已失效或已答复。");
        }
        return Task.CompletedTask;
    }

    private async Task<(bool Approved, bool ForSession)> DispatchConfirmAsync(
        JsonElement payload, PureToolCall? call, CancellationToken token)
    {
        try
        {
            // External confirmations without a model tool batch cannot be resumed by redispatching a tool.
            var id = SecurityToolDispatcher.CanSuspendApproval(call) ? call!.Id : null;
            var (response, suspension) = await DispatchHumanUiAsync("confirm", payload, id, token).ConfigureAwait(false);
            if (suspension is not null)
            {
                SecurityToolDispatcher.SuspendApproval(call!, suspension);
                return (false, false);
            }
            var forSession = response is { Kind: PiExtensionUiResponseKind.Value, Value: CommandDirectoryApproval.SessionResponse }
                && payload.TryGetProperty("allowSession", out var allowed) && allowed.ValueKind == JsonValueKind.True;
            return (forSession || response is { Kind: PiExtensionUiResponseKind.Confirmation, Confirmed: true }, forSession);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return (false, false); }
    }

    private async Task<(PiExtensionUiResponse? Response, ToolSuspension? Suspension)> DispatchHumanUiAsync(
        string method, JsonElement payload, string? callId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var waiter = new TaskCompletionSource<PiExtensionUiResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new ExtensionUiRequest(Guid.NewGuid(), Guid.NewGuid().ToString("N"), method,
            payload, DateTimeOffset.UtcNow, Timeout.InfiniteTimeSpan);
        var pending = method == "confirm" ? _pendingApprovals : _pendingInteractiveUi;
        var transfer = callId is null ? null : SuspendHumanInteraction;
        Action<ExtensionUiRequest>? notify;
        CancellationTokenRegistration stopped = default;
        var transferred = false;
        lock (_gate)
        {
            notify = ExtensionUiRequestReceived;
            if (notify is null || _disposed) return (null, null);
            pending.Add(request.Id, waiter);
            _pendingUi.Add(request);
            if (transfer is not null) _transferable[request.Id] = waiter;
            // External dialogs need a lifetime even when the caller supplied no turn token.
            if (callId is null)
                stopped = _backgroundToolsCts.Token.Register(() => waiter.TrySetResult(PiExtensionUiResponse.Cancel()));
        }
        try
        {
            notify(request);
            var answer = await waiter.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (answer is not null) return (answer, null);
            var wait = await transfer!(callId!, request, token).ConfigureAwait(false);
            transferred = true;
            return (null, wait);
        }
        finally
        {
            stopped.Dispose();
            _transferable.TryRemove(request.Id, out _);
            TaskCompletionSource<bool>? pendingSteer = null;
            lock (_gate)
            {
                pending.Remove(request.Id);
                _pendingUi.Remove(request);
                if (!transferred && _pendingApprovals.Count == 0 && _pendingInteractiveUi.Count == 0 &&
                    _steerQueue.Count > 0 && !_stopRequested)
                    pendingSteer = _steerSignal;
            }
            pendingSteer?.TrySetResult(true);
            ExtensionUiRequestClosed?.Invoke(request);
        }
    }
}
