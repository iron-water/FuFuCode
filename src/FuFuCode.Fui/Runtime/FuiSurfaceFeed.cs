using System.Threading.Channels;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Fui;

/// <summary>FUI 元侧栏实时订阅泵：只保留最新完整 <see cref="HostSurfaceStateSnapshot"/>，不在网络线程触碰控制器状态。</summary>
internal sealed class FuiSurfaceFeed : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Channel<(string? SessionId, string? ProjectRoot)> _scopes = Channel.CreateBounded<(string?, string?)>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _pump;
    private readonly Action? _wake;
    private (string? SessionId, string? ProjectRoot) _scope;
    private HostSurfaceStateSnapshot? _pending;
    private string? _error;

    internal RemoteSurfaceClient Client { get; }

    internal FuiSurfaceFeed(RemoteSurfaceClient client, Action? wake, CancellationToken ct)
    {
        Client = client;
        _wake = wake;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pump = Task.Run(() => Task.WhenAll(WatchAsync(_lifetime.Token), ScopesAsync(_lifetime.Token)));
    }

    internal HostSurfaceStateSnapshot? TakeSnapshot() => Interlocked.Exchange(ref _pending, null);
    internal string? TakeError() => Interlocked.Exchange(ref _error, null);

    internal void SetScope(string? sessionId, string? projectRoot)
    {
        var next = (sessionId, projectRoot);
        if (_scope == next) return;
        _scope = next;
        _scopes.Writer.TryWrite(next);
    }

    private void Report(Exception ex)
    {
        Interlocked.Exchange(ref _error, ex.GetBaseException().Message);
        _wake?.Invoke();
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        var reported = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await foreach (var snap in Client.WatchAsync(ct).ConfigureAwait(false))
                    {
                        Interlocked.Exchange(ref _pending, snap);
                        _wake?.Invoke();
                    }
                    return;
                }
                catch (HostUnavailableException ex) when (!ct.IsCancellationRequested)
                {
                    if (!reported) Report(ex);
                    reported = true;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Report(ex); }
    }

    private async Task ScopesAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (sid, proj) in _scopes.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try { await Client.SetScopeAsync(sid, proj, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Report(ex); }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Report(ex); }
    }

    public async ValueTask DisposeAsync()
    {
        _scopes.Writer.TryComplete();
        _lifetime.Cancel();
        try { await _pump.ConfigureAwait(false); }
        finally { _lifetime.Dispose(); }
    }
}
