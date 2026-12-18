using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HostConnection
{
    private CancellationTokenSource? _surfaceWatch;
    private Task _surfacePump = Task.CompletedTask;

    private async Task<object> SurfaceSubscriptionAsync(HostRequest request, CancellationToken token)
    {
        await _subscriptionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closed) return Responded;
            var coordinator = runtime.Surfaces;
            var subscribed = _surfaceWatch != null;
            await StopSurfaceWatchAsync().ConfigureAwait(false);
            if (request.Op == HostProtocol.Ops.SurfaceUnsubscribe) return subscribed;

            var args = request.Args is { ValueKind: System.Text.Json.JsonValueKind.Object }
                ? Args<HostSurfaceSubscribeArgs>(request)
                : new HostSurfaceSubscribeArgs();
            var (snapshot, changed) = coordinator.CaptureSurfaceWatch(args.ProjectRoot, args.SessionId);
            var epoch = coordinator.Epoch;
            Reply(request.Id, new HostSurfaceSubscription(epoch, 0, snapshot));
            _surfaceWatch = CancellationTokenSource.CreateLinkedTokenSource(token);
            _surfacePump = PumpSurfacesAsync(coordinator, epoch, changed, _surfaceWatch.Token);
            return Responded;
        }
        finally { _subscriptionGate.Release(); }
    }

    private async Task PumpSurfacesAsync(WorkbenchSurfaceCoordinator coordinator, string epoch, Task changed, CancellationToken token)
    {
        long seq = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await changed.WaitAsync(token).ConfigureAwait(false);
                var next = coordinator.CaptureSurfaceWatch();
                changed = next.Changed;
                var chunks = HostProtocol.SerializeSurfaceFrameChunks(epoch, ++seq, next.Snapshot);
                var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!TryDeliverChunks(chunks, flushed)) { Lagged(); return; }
                await flushed.Task.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            runtime.Log.Write("surface stream failed: " + error.Message);
            await _aborted.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task StopSurfaceWatchAsync()
    {
        if (_surfaceWatch is not { } watch) return;
        _surfaceWatch = null;
        await watch.CancelAsync().ConfigureAwait(false);
        await _surfacePump.ConfigureAwait(false);
        watch.Dispose();
    }
}
