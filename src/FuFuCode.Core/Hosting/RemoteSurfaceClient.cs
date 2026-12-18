using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Core.Hosting;

/// <summary>
/// 元侧边栏与灵动岛实时同步客户端（App / FUI 共用）：
/// 订阅 <c>surface.subscribe</c> + <c>surface</c> 帧流，慢消费者只保留最新完整快照，
/// 支持切换当前作用域（session/project）、人工触发表单/按钮动作及修改语义布局。
/// </summary>
public sealed class RemoteSurfaceClient(RemoteSessionOptions options) : IAsyncDisposable
{
    private readonly RemoteSessionOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Channel<HostSurfaceStateSnapshot>> _watchers = [];
    private FumoHostClient? _client;
    private HostSurfaceSubscription? _subscription;
    private (string? SessionId, string? ProjectRoot) _scope;
    private (string? SessionId, string? ProjectRoot)? _appliedScope;
    private Task? _driver;
    private int _disposed;

    public string? LastConnectionError { get; private set; }

    public HostSurfaceStateSnapshot? CurrentSnapshot => _subscription?.Snapshot;

    public async Task SetScopeAsync(string? sessionId, string? projectRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = (
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(),
            string.IsNullOrWhiteSpace(projectRoot) ? null : projectRoot.Trim());
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_scope == normalized) return;
            _scope = normalized;
            if (_watchers.Count > 0 && _client is { Completion.IsCompleted: false } client)
            {
                var sub = await SubscribeLockedAsync(client, ct).ConfigureAwait(false);
                PublishLocked(sub);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<HostSurfaceStateSnapshot> InspectAsync(string? sessionId = null, string? projectRoot = null, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        FumoHostClient client;
        (string? SessionId, string? ProjectRoot) targetScope;
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
            targetScope = (sessionId ?? _scope.SessionId, projectRoot ?? _scope.ProjectRoot);
        }
        finally { _gate.Release(); }
        return await client.RequestAsync<HostSurfaceStateSnapshot>(
            HostProtocol.Ops.SurfaceInspect,
            new HostSurfaceSubscribeArgs(targetScope.SessionId, targetScope.ProjectRoot),
            linked.Token).ConfigureAwait(false);
    }

    public async Task<SurfaceMutationResult> ExecuteAsync(SurfaceCommand command, string? sessionId = null, string? projectRoot = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        FumoHostClient client;
        (string? SessionId, string? ProjectRoot) targetScope;
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
            targetScope = (sessionId ?? _scope.SessionId, projectRoot ?? _scope.ProjectRoot);
        }
        finally { _gate.Release(); }
        return await client.RequestAsync<SurfaceMutationResult>(
            HostProtocol.Ops.SurfaceMutate,
            new HostSurfaceCommandArgs(command, targetScope.SessionId, targetScope.ProjectRoot),
            linked.Token).ConfigureAwait(false);
    }

    public async Task<SurfaceMutationResult> RunActionAsync(HostSurfaceActionArgs args, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        FumoHostClient client;
        HostSurfaceActionArgs resolved;
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
            resolved = args with
            {
                SessionId = args.SessionId ?? _scope.SessionId,
                ProjectRoot = args.ProjectRoot ?? _scope.ProjectRoot,
            };
        }
        finally { _gate.Release(); }
        return await client.RequestAsync<SurfaceMutationResult>(
            HostProtocol.Ops.SurfaceRunAction,
            resolved,
            linked.Token).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<HostSurfaceStateSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateBounded<HostSurfaceStateSnapshot>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_subscription is null || _appliedScope != _scope)
                    _subscription = await SubscribeLockedAsync(client, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await UnsubscribeLockedAsync().ConfigureAwait(false);
                throw;
            }
            _watchers.Add(channel);
            channel.Writer.TryWrite(_subscription.Snapshot);
        }
        finally { _gate.Release(); }

        try
        {
            await foreach (var update in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return update;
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

    private async Task<HostSurfaceSubscription> SubscribeLockedAsync(FumoHostClient client, CancellationToken token)
    {
        var scope = _scope;
        var sub = await client.RequestAsync<HostSurfaceSubscription>(
            HostProtocol.Ops.SurfaceSubscribe,
            new HostSurfaceSubscribeArgs(scope.SessionId, scope.ProjectRoot),
            token).ConfigureAwait(false);
        _appliedScope = scope;
        return sub;
    }

    private async Task UnsubscribeLockedAsync()
    {
        _subscription = null;
        _appliedScope = null;
        if (_client is not { Completion.IsCompleted: false } client) return;
        try { await client.RequestAsync(HostProtocol.Ops.SurfaceUnsubscribe, null, _lifetime.Token).ConfigureAwait(false); }
        catch (HostUnavailableException) { }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task<FumoHostClient> ConnectLockedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_client is { Completion.IsCompleted: false } live)
        {
            if (_watchers.Count > 0 && (_subscription is null || _appliedScope != _scope))
                PublishLocked(await SubscribeLockedAsync(live, token).ConfigureAwait(false));
            return live;
        }
        await DisconnectLockedAsync().ConfigureAwait(false);
        var client = await RemoteSession.ConnectAsync(_options, token).ConfigureAwait(false);
        try
        {
            LastConnectionError = null;
            if (_watchers.Count > 0)
                PublishLocked(await SubscribeLockedAsync(client, _lifetime.Token).ConfigureAwait(false));
            _client = client;
            _driver ??= Task.Run(DriveAsync);
            return client;
        }
        catch
        {
            _subscription = null;
            _appliedScope = null;
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void PublishLocked(HostSurfaceSubscription current)
    {
        _subscription = current;
        foreach (var watcher in _watchers)
            watcher.Writer.TryWrite(current.Snapshot);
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
                    if (_client == null && _watchers.Count == 0)
                    {
                        _driver = null;
                        return;
                    }
                    client = await ConnectLockedAsync(token).ConfigureAwait(false);
                }
                finally { _gate.Release(); }

                await foreach (var frame in client.Frames.ReadAllAsync(token).ConfigureAwait(false))
                {
                    if (frame.Type != HostProtocol.Frames.Surface) continue;
                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (_client != client) break;
                        if (_subscription is not { } current || frame.Epoch != current.Epoch || frame.Seq <= current.Seq)
                            continue;
                        PublishLocked(new(frame.Epoch, frame.Seq, HostProtocol.Read<HostSurfaceStateSnapshot>(frame.Payload)));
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
        _appliedScope = null;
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
