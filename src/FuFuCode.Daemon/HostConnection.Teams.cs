using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HostConnection
{
    private enum ConnectionRole { Unbound, Control, External }
    // Allocate before hello or any asynchronous session load; completion order is not connection order.
    private readonly long _hookOrder = TeamHooks.NextConnectionOrder();
    private ConnectionRole _role;
    private string? _window;
    private bool _explicitHook;
    private CancellationTokenSource? _teamWatch;
    private Task _teamPump = Task.CompletedTask;

    // The read loop binds the connection before dispatching concurrent calls. The MCP adapter may
    // create its origin session, but never gets the local control stream or its human-only commands.
    // Hello.Client is a display/routing label only, not an authorization credential.
    private bool BindChannel(string op)
    {
        if (op == HostProtocol.Ops.Create) return true;
        var requested = op == HostProtocol.Ops.TeamExternal ? ConnectionRole.External : ConnectionRole.Control;
        if (_role == ConnectionRole.Unbound) _role = requested;
        return _role == requested;
    }

    private string BindWindow(Guid? id)
    {
        if (id == Guid.Empty) throw new ArgumentException("缺少窗口标识。");
        var key = id?.ToString("N") ?? _window ?? Guid.NewGuid().ToString("N");
        if (_window != null && _window != key) throw new InvalidOperationException("一条连接仅能管理一个对话窗口。");
        if (_window == null) runtime.Hub.Teams.Hooks.BindConnection(_hookOwner, key, _hookOrder);
        return _window = key;
    }

    private async Task<object> TeamSubscriptionAsync(HostRequest request, CancellationToken token)
    {
        await _subscriptionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closed) return Responded;
            var hub = runtime.Hub;
            if (request.Op == HostProtocol.Ops.TeamHook)
            {
                var args = Args<HostTeamHookArgs>(request);
                if (args.SessionId is { } id && (string.IsNullOrWhiteSpace(id) ||
                    hub.FindLive(id) == null && hub.Manager.Metadata.TryGetSession(id) == null))
                    throw new ArgumentException("找不到要挂钩的对话。");
                var window = BindWindow(args.WindowId);
                _explicitHook = true;
                await hub.Teams.Hooks.MoveAsync(_hookOwner, window, args.SessionId).ConfigureAwait(false);
                return args;
            }

            var subscribed = _teamWatch != null;
            await StopTeamWatchAsync().ConfigureAwait(false);
            if (request.Op == HostProtocol.Ops.TeamUnsubscribe) return subscribed;
            var (snapshot, changed) = hub.Teams.CaptureTeamWatch();
            var epoch = Guid.NewGuid().ToString("N");
            Reply(request.Id, new HostTeamSubscription(epoch, 0, snapshot));
            _teamWatch = CancellationTokenSource.CreateLinkedTokenSource(token);
            _teamPump = PumpTeamsAsync(epoch, changed, _teamWatch.Token);
            return Responded;
        }
        finally { _subscriptionGate.Release(); }
    }

    private async Task PumpTeamsAsync(string epoch, Task changed, CancellationToken token)
    {
        long seq = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await changed.WaitAsync(token).ConfigureAwait(false);
                var next = runtime.Hub.Teams.CaptureTeamWatch();
                changed = next.Changed;
                var chunks = HostProtocol.SerializeTeamFrameChunks(epoch, ++seq, next.Snapshot);
                // Only one full projection in flight. Changes during the send coalesce into the next one.
                var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!TryDeliverChunks(chunks, flushed)) { Lagged(); return; }
                await flushed.Task.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            runtime.Log.Write("team stream failed: " + error.Message);
            await _aborted.CancelAsync().ConfigureAwait(false);
        }
    }

    // Serialized with subscription changes and connection cleanup. The pump never takes this gate.
    private async Task StopTeamWatchAsync()
    {
        if (_teamWatch is not { } watch) return;
        _teamWatch = null;
        await watch.CancelAsync().ConfigureAwait(false);
        await _teamPump.ConfigureAwait(false);
        watch.Dispose();
    }
}
