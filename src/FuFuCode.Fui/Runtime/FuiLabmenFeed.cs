using System.Threading.Channels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>每个窗口只有一个读者。推送只保留最新完整快照，挂钩按序切换；不在网络线程操作终端。</summary>
internal sealed class FuiLabmenFeed : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Channel<string?> _hooks = Channel.CreateBounded<string?>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task _pump;
    private readonly Action? _wake;
    private string? _conversation;
    private TeamResult? _pending;
    private string? _error;

    internal RemoteTeamClient Client { get; }

    internal FuiLabmenFeed(RemoteTeamClient client, Action? wake, CancellationToken ct)
    {
        Client = client;
        _wake = wake;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pump = Task.Run(() => Task.WhenAll(WatchAsync(_lifetime.Token), HooksAsync(_lifetime.Token)));
    }

    internal TeamResult? TakeSnapshot() => Interlocked.Exchange(ref _pending, null);
    internal string? TakeError() => Interlocked.Exchange(ref _error, null);

    internal void SetConversation(string? id)
    {
        if (_conversation == id) return;
        _conversation = id;
        _hooks.Writer.TryWrite(id);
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
                    await foreach (var result in Client.WatchAsync(ct).ConfigureAwait(false))
                    {
                        Interlocked.Exchange(ref _pending, result);
                        _wake?.Invoke();
                    }
                    return;
                }
                catch (HostUnavailableException ex) when (!ct.IsCancellationRequested)
                {
                    // 首次订阅未建立时还没有自动重连的观察者。只重试订阅，不重放任何操作。
                    if (!reported) Report(ex);
                    reported = true;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Report(ex); }
    }

    private async Task HooksAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var id in _hooks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try { await Client.SetConversationHookAsync(id, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Report(ex); }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Report(ex); }
    }

    public async ValueTask DisposeAsync()
    {
        _hooks.Writer.TryComplete();
        _lifetime.Cancel();
        try { await _pump.ConfigureAwait(false); }
        finally { _lifetime.Dispose(); } // 最后一个标签释放运行时，由共享客户端关闭连接并撤钩。
    }
}
