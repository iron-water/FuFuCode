using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FuFuCode.Core.Hosting;

/// <summary>
/// 一个窗口共用一条团队连接。命令可并发，断线不重发；重连时只恢复可见对话和完整团队投影。
/// 观察者不占用会话订阅，也不影响团队寿命。只读或单次命令不需要建立挂钩。
/// </summary>
public sealed class RemoteTeamClient(RemoteSessionOptions options) : IAsyncDisposable
{
    private readonly RemoteSessionOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly Guid _windowId = Guid.NewGuid();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Channel<TeamResult>> _watchers = [];
    private FumoHostClient? _client;
    private HostTeamSubscription? _subscription;
    private string? _conversation;
    private Task? _driver;
    private int _disposed;

    public string? LastConnectionError { get; private set; }

    public async Task<TeamResult> TeamAsync(TeamCommand command, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        FumoHostClient client;
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try { client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false); }
        finally { _gate.Release(); }
        // A wait must not block a concurrent reply, stop or window transition.
        return await client.TeamAsync(command, linked.Token).ConfigureAwait(false);
    }

    /// <summary>窗口切换对话时直接传新 ID，切到拓扑等非对话页时传 null；无需关闭旧的会话代理。</summary>
    public async Task SetConversationHookAsync(string? sessionId, CancellationToken ct = default)
    {
        if (sessionId != null) ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            // A window can switch members while the host is restarting. Preserve the latest intent
            // across transport errors, but not an explicit rejection of an invalid target.
            var previous = _conversation;
            _conversation = sessionId;
            if (sessionId == null && _client is not { Completion.IsCompleted: false }) return;
            try
            {
                var client = await ConnectLockedAsync(linked.Token, restoreHook: false).ConfigureAwait(false);
                await SetHookAsync(client, sessionId, linked.Token).ConfigureAwait(false);
            }
            catch (HostRequestException)
            {
                _conversation = previous;
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private Task SetHookAsync(FumoHostClient client, string? id, CancellationToken token) =>
        client.RequestAsync(HostProtocol.Ops.TeamHook, new HostTeamHookArgs(_windowId, id), token);

    /// <summary>每个观察者立即收到最新完整投影；慢读者只保留最新一份。最后一个观察者离开后退订。</summary>
    public async IAsyncEnumerable<TeamResult> WatchAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateBounded<TeamResult>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest,
        });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
            try { _subscription ??= await SubscribeAsync(client, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                // The subscribe request may already have reached the host when its caller stopped watching.
                await UnsubscribeLockedAsync().ConfigureAwait(false);
                throw;
            }
            _watchers.Add(channel);
            channel.Writer.TryWrite(_subscription.Snapshot);
        }
        finally { _gate.Release(); }
        try
        {
            await foreach (var update in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return update;
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_watchers.Remove(channel) && _watchers.Count == 0)
                    await UnsubscribeLockedAsync().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }

    private async Task UnsubscribeLockedAsync()
    {
        _subscription = null;
        if (_client is not { Completion.IsCompleted: false } client) return;
        try { await client.RequestAsync(HostProtocol.Ops.TeamUnsubscribe, null, _lifetime.Token).ConfigureAwait(false); }
        catch (HostUnavailableException) { /* The connection has already abandoned its subscription. */ }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private static Task<HostTeamSubscription> SubscribeAsync(FumoHostClient client, CancellationToken token) =>
        client.RequestAsync<HostTeamSubscription>(HostProtocol.Ops.TeamSubscribe, null, token);

    private async Task<FumoHostClient> ConnectLockedAsync(CancellationToken token, bool restoreHook = true)
    {
        token.ThrowIfCancellationRequested();
        if (_client is { Completion.IsCompleted: false } live) return live;
        await DisconnectLockedAsync().ConfigureAwait(false);
        var client = await RemoteSession.ConnectAsync(_options, token).ConfigureAwait(false);
        try
        {
            if (restoreHook && _conversation != null)
                await SetHookAsync(client, _conversation, token).ConfigureAwait(false);
            if (_watchers.Count != 0)
                PublishLocked(await SubscribeAsync(client, token).ConfigureAwait(false));
            _client = client;
            LastConnectionError = null;
            _driver ??= Task.Run(DriveAsync);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void PublishLocked(HostTeamSubscription current)
    {
        _subscription = current;
        foreach (var watcher in _watchers) watcher.Writer.TryWrite(current.Snapshot);
    }

    private async Task DriveAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            FumoHostClient? client = null;
            try
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_client == null && _watchers.Count == 0 && _conversation == null)
                    {
                        _driver = null;
                        return;
                    }
                    client = await ConnectLockedAsync(token).ConfigureAwait(false);
                }
                finally { _gate.Release(); }
                await foreach (var frame in client.Frames.ReadAllAsync(token).ConfigureAwait(false))
                {
                    if (frame.Type != HostProtocol.Frames.Team) continue;
                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (_client != client) break;
                        if (_subscription is not { } current || frame.Epoch != current.Epoch || frame.Seq <= current.Seq) continue;
                        // Every frame is a complete replacement; a gap does not require replaying earlier commands.
                        PublishLocked(new(frame.Epoch, frame.Seq, HostProtocol.Read<TeamResult>(frame.Payload)));
                    }
                    finally { _gate.Release(); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { LastConnectionError = error.Message; }

            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_client != client) continue;
                await DisconnectLockedAsync().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
            await Task.Delay(_options.ReconnectDelay, token).ConfigureAwait(false);
        }
    }

    private async Task DisconnectLockedAsync()
    {
        var client = _client;
        _client = null;
        _subscription = null;
        if (client != null) await client.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var watcher in _watchers) watcher.Writer.TryComplete();
            _watchers.Clear();
            await DisconnectLockedAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        if (_driver != null)
        {
            try { await _driver.ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        }
        _lifetime.Dispose();
    }
}
