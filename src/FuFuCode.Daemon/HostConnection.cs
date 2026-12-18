using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 一条客户端连接。所有出站消息（应答与帧）走同一条有界队列，顺序即发送顺序；
/// 队列满说明对端跟不上，直接断开，由客户端带 epoch / seq 重订阅补齐。
/// hello 在读循环里同步处理，之后的请求并发执行，应答按请求 id 对应。
/// </summary>
internal sealed partial class HostConnection(HostRuntime runtime, WebSocket socket) : IFrameSink
{
    // 与 HubSession.RingCapacity 对齐（4096 × 16 B = 64 KiB，严格低于 LOH，避免每条连接常驻 512 KiB LOH 数组）。
    private const int OutboundCapacity = 4096;
    private const int MaxRequestBytes = 64 * 1024 * 1024;

    private static readonly object Responded = new();

    // Payload 只在两个入队口构造，分别是 byte[] 与 ReadOnlyMemory<byte>[]；仍然是两个引用。
    private readonly record struct OutboundMessage(object Payload, TaskCompletionSource? Flushed = null);

    private static readonly HashSet<string> SessionOps =
    [
        HostProtocol.Ops.Send, HostProtocol.Ops.Stop, HostProtocol.Ops.Approve, HostProtocol.Ops.RespondDialog,
        HostProtocol.Ops.DequeueLast, HostProtocol.Ops.ContextNote, HostProtocol.Ops.RetryLast, HostProtocol.Ops.History,
        HostProtocol.Ops.Models, HostProtocol.Ops.ThinkingLevels, HostProtocol.Ops.SetModel, HostProtocol.Ops.SetThinking,
        HostProtocol.Ops.SetMode, HostProtocol.Ops.Reconnect, HostProtocol.Ops.Rename, HostProtocol.Ops.Compact,
        HostProtocol.Ops.Kernel, HostProtocol.Ops.Inspect, HostProtocol.Ops.GenerateTitle,
        HostProtocol.Ops.Runtime, HostProtocol.Ops.ManageDynamic,
        HostProtocol.Ops.SetProjectTrust, HostProtocol.Ops.SetMaxIterations,
        HostProtocol.Ops.ToolResult, HostProtocol.Ops.RunSummary, HostProtocol.Ops.KernelTimeline,
        HostProtocol.Ops.RestoreCheckpoint,
    ];

    private readonly Channel<OutboundMessage> _outbound = Channel.CreateBounded<OutboundMessage>(
        new BoundedChannelOptions(OutboundCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _aborted = new();
    private readonly ConcurrentDictionary<string, HubSession> _subscriptions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _subscriptionGate = new(1, 1);
    private readonly object _hookOwner = new();
    private readonly HashSet<string> _externalTeams = new(StringComparer.Ordinal);
    private readonly HashSet<string> _externalOrigins = new(StringComparer.Ordinal);
    private Task _writer = Task.CompletedTask;
    private volatile string? _client;
    private volatile bool _closed;
    private volatile bool _serverClosing;

    public string Client => _client ?? "unknown";

    public bool TryDeliver(byte[] message) => _outbound.Writer.TryWrite(new(message));

    private bool TryDeliverChunks(ReadOnlyMemory<byte>[] chunks, TaskCompletionSource? flushed = null) =>
        _outbound.Writer.TryWrite(new(chunks, flushed));

    /// <summary>可能在会话锁内被调用：只发出取消，实际收尾放到线程池。</summary>
    public void Lagged()
    {
        if (_closed) return;
        runtime.Log.Write($"client {Client} fell behind; disconnecting");
        _ = Task.Run(_aborted.Cancel);
    }

    public async Task RunAsync(CancellationToken serverStopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverStopping, _aborted.Token);
        _writer = WriteLoopAsync(linked.Token);
        try { await ReadLoopAsync(linked.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or InvalidDataException) { }
        finally
        {
            _closed = true;
            await _subscriptionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var session in _subscriptions.Values) session.Unsubscribe(this);
                _subscriptions.Clear();
                await StopTeamWatchAsync().ConfigureAwait(false);
                await StopSurfaceWatchAsync().ConfigureAwait(false);
                if (_window is { } window)
                    await runtime.Hub.Teams.Hooks.DisconnectAsync(_hookOwner, window, _serverClosing || serverStopping.IsCancellationRequested)
                        .ConfigureAwait(false);
            }
            catch (Exception e) { runtime.Log.Write("hook disconnect failed: " + e.Message); }
            finally { _subscriptionGate.Release(); }
            _outbound.Writer.TryComplete();
            try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            await _aborted.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>宿主退出时调用：不再接收新消息，把已排队的发完再关。</summary>
    public async Task CloseAsync()
    {
        // HostServer 先关输出再取消 serverStopping；先标记，防止对端提前回握手被误判为用户关窗。
        _serverClosing = true;
        _outbound.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _outbound.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (message.Payload is ReadOnlyMemory<byte>[] chunks)
                    await HostProtocol.SendChunkedAsync(socket, chunks, cancellationToken).ConfigureAwait(false);
                else
                    await HostProtocol.SendChunkedAsync(socket, (byte[])message.Payload, cancellationToken).ConfigureAwait(false);
                message.Flushed?.TrySetResult();
            }
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
        finally { _ = Task.Run(_aborted.Cancel); }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var receiveBuffer = new byte[HostProtocol.MaxWebSocketFrameBytes];
        while (true)
        {
            var (closed, payload) = await HostProtocol.ReceiveMessageAsync(
                socket, receiveBuffer, MaxRequestBytes, cancellationToken).ConfigureAwait(false);
            if (closed) return;

            HostRequest? request;
            try
            {
                var reader = new Utf8JsonReader(payload);
                request = JsonSerializer.Deserialize<HostRequest>(ref reader, HostProtocol.Json);
            }
            catch (JsonException) { request = null; }
            if (request is null)
            {
                Fail(0, "无法解析请求。");
                continue;
            }
            if (request.Op == HostProtocol.Ops.Hello)
            {
                if (_client is not null) { Fail(request.Id, "重复握手。"); return; }
                if (!Hello(request)) return;
                continue;
            }
            if (_client is null)
            {
                Fail(request.Id, "先发 hello。");
                return;
            }
            if (!BindChannel(request.Op))
            {
                Fail(request.Id, "外部操作者与本机控制通道不能混用。");
                continue;
            }
            _ = HandleAsync(request, cancellationToken);
        }
    }

    private bool Hello(HostRequest request)
    {
        HostHello hello;
        try { hello = HostProtocol.Read<HostHello>(request.Args); }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            Fail(request.Id, "hello 参数无效。");
            return false;
        }
        if (hello.Protocol != HostProtocol.Version)
        {
            Fail(request.Id, $"协议版本不一致：宿主 {HostProtocol.Version}，客户端 {hello.Protocol}。");
            return false;
        }
        _client = string.IsNullOrWhiteSpace(hello.Client) ? "unknown" : hello.Client.Trim();
        Reply(request.Id, runtime.Welcome);
        return true;
    }

    private async Task HandleAsync(HostRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(result, Responded)) Reply(request.Id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            Fail(request.Id, e.Message);
        }
    }

    private async Task<object?> DispatchAsync(HostRequest request, CancellationToken token)
    {
        var hub = runtime.Hub;
        switch (request.Op)
        {
            case HostProtocol.Ops.Status: return runtime.Status();
            case HostProtocol.Ops.ProjectTrust:
            {
                var trust = Args<HostProjectTrustArgs>(request);
                token.ThrowIfCancellationRequested();
                return hub.Manager.SetProjectTrustDecision(trust.ProjectPath, trust.Decision);
            }
            case HostProtocol.Ops.Team:
                return hub.Teams.WithActivity(await hub.Teams.ExecuteAsync(Args<TeamCommand>(request), null, token).ConfigureAwait(false));
            case HostProtocol.Ops.TeamExternal:
            {
                var command = Args<TeamCommand>(request);
                if (command.Policy != null || command.Action is not ("list" or "status" or "observe" or "bill" or "summon"
                    or "wait" or "read_result" or "send" or "steer" or "stop" or "attach" or "board_list" or "read"))
                    throw new UnauthorizedAccessException("该操作不向外部操作者开放。");
                return await hub.Teams.ExecuteExternalAsync(command, _externalTeams, _externalOrigins, token).ConfigureAwait(false);
            }
            case HostProtocol.Ops.TeamSubscribe:
            case HostProtocol.Ops.TeamUnsubscribe:
            case HostProtocol.Ops.TeamHook:
                return await TeamSubscriptionAsync(request, token).ConfigureAwait(false);
            case HostProtocol.Ops.SurfaceSubscribe:
            case HostProtocol.Ops.SurfaceUnsubscribe:
                return await SurfaceSubscriptionAsync(request, token).ConfigureAwait(false);
            case HostProtocol.Ops.SurfaceInspect:
            {
                var args = request.Args is { ValueKind: System.Text.Json.JsonValueKind.Object }
                    ? Args<HostSurfaceSubscribeArgs>(request)
                    : new HostSurfaceSubscribeArgs();
                return runtime.Surfaces.InspectSnapshot(args.ProjectRoot, args.SessionId);
            }
            case HostProtocol.Ops.SurfaceMutate:
            {
                var args = Args<HostSurfaceCommandArgs>(request);
                return await runtime.Surfaces.ExecuteHumanCommandAsync(args, token).ConfigureAwait(false);
            }
            case HostProtocol.Ops.SurfaceRunAction:
            {
                var args = Args<HostSurfaceActionArgs>(request);
                return await runtime.Surfaces.RunHumanActionAsync(args, token).ConfigureAwait(false);
            }
            case HostProtocol.Ops.Shutdown:
                return runtime.RequestShutdown(Args<HostShutdownArgs>(request).Force)
                    ? new { accepted = true }
                    : throw new InvalidOperationException("busy");
            case HostProtocol.Ops.List: return hub.List(Args<HostListArgs>(request).ProjectPath);
            case HostProtocol.Ops.Create:
            {
                var create = Args<HostCreateArgs>(request);
                // MCP summon can bootstrap an ordinary origin, but cannot trust a project or override execution policy.
                if (create != new HostCreateArgs(create.ProjectPath, CheckpointsMode: create.CheckpointsMode, MaxIterations: create.MaxIterations))
                {
                    if (_role == ConnectionRole.External) throw new UnauthorizedAccessException("外部操作者不能覆盖会话创建选项。");
                    _role = ConnectionRole.Control;
                }
                var created = await hub.CreateAsync(create, token).ConfigureAwait(false);
                if (_role != ConnectionRole.Control)
                    lock (_externalOrigins) _externalOrigins.Add(created.Id);
                return created;
            }
            case HostProtocol.Ops.Subscribe: return await SubscribeAsync(request, token).ConfigureAwait(false);
            case HostProtocol.Ops.Unsubscribe:
                return await UnsubscribeAsync(Args<HostSessionArgs>(request).SessionId, token).ConfigureAwait(false);
            case HostProtocol.Ops.ForkPoints:
                return await hub.ForkPointsAsync(Args<HostSessionArgs>(request).SessionId, token).ConfigureAwait(false);
            case HostProtocol.Ops.Fork: return await hub.ForkAsync(Args<HostForkArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.Restart:
                await hub.RestartAsync(Args<HostSessionArgs>(request).SessionId, token).ConfigureAwait(false);
                return new { restarted = true };
            case HostProtocol.Ops.Focus:
            {
                var id = Args<HostSessionArgs>(request).SessionId;
                hub.SetFocused(id);
                return new { focused = hub.FocusedSessionId, activeProject = runtime.Extensions.Project.Path };
            }
            case HostProtocol.Ops.ExtensionsList:
                return runtime.ExtensionService.Snapshot();
            case HostProtocol.Ops.ExtensionsSetEnabled:
            {
                var enable = Args<HostExtensionEnableArgs>(request);
                return await runtime.ExtensionService.SetEnabledAsync(enable.Id, enable.Enabled, token).ConfigureAwait(false);
            }
            case HostProtocol.Ops.ExtensionsSetLocked:
            {
                var lockArgs = Args<HostExtensionLockArgs>(request);
                return await runtime.ExtensionService.SetLockedAsync(lockArgs.Id, lockArgs.Locked, token).ConfigureAwait(false);
            }
            case HostProtocol.Ops.ExtensionsReset:
                return await runtime.ExtensionService.ResetAsync(Args<HostExtensionIdArgs>(request).Id, token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsRetry:
                return await runtime.ExtensionService.RetryAsync(Args<HostExtensionIdArgs>(request).Id, token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsRescan:
                return await runtime.ExtensionService.RescanAsync(token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsSetProject:
                return await runtime.ExtensionService.SetProjectAsync(Args<HostProjectArgs>(request).ProjectPath).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsSettings:
                return runtime.ExtensionService.ReadSettings(Args<HostExtensionIdArgs>(request).Id);
            case HostProtocol.Ops.ExtensionsWriteSetting:
                return await runtime.ExtensionService.WriteSettingAsync(Args<HostExtensionSettingWriteArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsPanels:
                return runtime.ExtensionService.ReadPanels(Args<HostExtensionIdArgs>(request).Id);
            case HostProtocol.Ops.ExtensionsSidebarPanels:
                return runtime.ExtensionService.ReadSidebarPanels();
            case HostProtocol.Ops.ExtensionsRunPanelAction:
                return await runtime.ExtensionService.RunPanelActionAsync(Args<HostExtensionPanelActionArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.ExtensionsDiagrams:
                return runtime.ExtensionService.Diagrams();
            case HostProtocol.Ops.ExtensionsRenderDiagram:
                return runtime.ExtensionService.RenderDiagram(Args<HostDiagramRenderArgs>(request));
            case HostProtocol.Ops.Resources:
                return runtime.Resources.Snapshot();
            case HostProtocol.Ops.WorkspaceAcquire:
                return await runtime.Resources.AcquireWorkspaceAsync(Args<HostWorkspaceAcquireArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.WorkspaceRelease:
                await runtime.Resources.ReleaseWorkspaceAsync(Args<HostWorkspaceReleaseArgs>(request)).ConfigureAwait(false);
                return new { released = true };
            case HostProtocol.Ops.BrowserRelayStatus:
                return runtime.BrowserRelayStatus();
            case HostProtocol.Ops.BrowserRelayPair:
                return (runtime.BrowserRelay ?? throw new InvalidOperationException("浏览器网关未启用。")).GeneratePairingCode();
            case HostProtocol.Ops.BrowserRelayDevices:
                return runtime.BrowserRelay?.ListDevices() ?? new FuFuCode.Core.BrowserRelay.BrowserRelayDeviceStore(runtime.Options.Layout).ListDevices();
            case HostProtocol.Ops.BrowserRelayRevoke:
            {
                var devId = Args<HostBrowserRelayDeviceIdArgs>(request).DeviceId;
                return runtime.BrowserRelay is { } relay
                    ? relay.RevokeDevice(devId)
                    : new HostBrowserRelayRevokeResult(new FuFuCode.Core.BrowserRelay.BrowserRelayDeviceStore(runtime.Options.Layout).RevokeDevice(devId), devId);
            }
            case HostProtocol.Ops.BrowserRelayClaim:
            {
                var claim = Args<HostBrowserRelayClaimArgs>(request);
                return (runtime.BrowserRelay ?? throw new InvalidOperationException("浏览器网关未启用。")).ClaimBrowser(claim.AgentId, claim.BrowserId);
            }
            case HostProtocol.Ops.BrowserRelayRelease:
            {
                var rel = Args<HostBrowserRelayReleaseArgs>(request);
                return runtime.BrowserRelay?.ReleaseBrowser(rel.AgentId) ?? new HostBrowserRelayReleaseResult(false);
            }
            case HostProtocol.Ops.SchedulesList:
                return runtime.ExtensionService.ReadSchedules();
            case HostProtocol.Ops.SchedulesSave:
                return runtime.ExtensionService.SaveSchedules(Args<HostSchedulesSaveArgs>(request).Tasks);
            case HostProtocol.Ops.SchedulesClaim:
            {
                var claim = Args<HostScheduleClaimArgs>(request);
                return runtime.ExtensionService.ClaimSchedule(claim.Id, claim.State);
            }
            case HostProtocol.Ops.SpeechStatus:
                return runtime.ExtensionService.ReadSpeechStatus();
            case HostProtocol.Ops.SpeechSpeak:
                return await runtime.ExtensionService.SpeakAsync(Args<HostSpeechSpeakArgs>(request), token).ConfigureAwait(false);
            case HostProtocol.Ops.SpeechPause:
                return await runtime.ExtensionService.PauseSpeechAsync().ConfigureAwait(false);
            case HostProtocol.Ops.SpeechResume:
                return await runtime.ExtensionService.ResumeSpeechAsync().ConfigureAwait(false);
            case HostProtocol.Ops.SpeechStop:
                return runtime.ExtensionService.StopSpeech();
            case HostProtocol.Ops.SpeechConfigure:
                return runtime.ExtensionService.ConfigureSpeech(Args<HostSpeechConfigureArgs>(request));
            case HostProtocol.Ops.ApprovalsList:
                return hub.ListPendingApprovals(Args<HostApprovalsListArgs>(request).SessionId);
        }

        // 其余操作都落在一个活会话上：钉住它，执行期间不被闲置卸载。
        if (!SessionOps.Contains(request.Op)) throw new NotSupportedException($"未知操作：{request.Op}");
        var sessionId = HostProtocol.Read<HostSessionArgs>(request.Args).SessionId;
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("缺少 sessionId。");
        var (session, pin) = await hub.AcquireAsync(sessionId, token).ConfigureAwait(false);
        using (pin)
        {
            switch (request.Op)
            {
                case HostProtocol.Ops.Send:
                    await session.SendAsync(Client, Args<HostSendArgs>(request)).ConfigureAwait(false);
                    return new { accepted = true };
                case HostProtocol.Ops.Stop:
                    await session.StopAsync().ConfigureAwait(false);
                    return new { stopped = true };
                case HostProtocol.Ops.Approve:
                    var approve = Args<HostApproveArgs>(request);
                    return await session.ApproveAsync(Client, approve.ApprovalId, approve.Decision, token).ConfigureAwait(false);
                case HostProtocol.Ops.RespondDialog:
                    await session.RespondDialogAsync(Args<HostDialogArgs>(request), token).ConfigureAwait(false);
                    return new { accepted = true };
                case HostProtocol.Ops.DequeueLast: return session.DequeueLast();
                case HostProtocol.Ops.ContextNote:
                    session.AddContextNote(Args<HostTextArgs>(request).Text);
                    return new { accepted = true };
                case HostProtocol.Ops.RetryLast: return new HostTextResult(await session.RetryLastAsync(Client).ConfigureAwait(false));
                case HostProtocol.Ops.History: return await session.HistoryAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.Models: return await session.ModelsAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.ThinkingLevels: return await session.ThinkingLevelsAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.SetModel:
                    var model = Args<HostSetModelArgs>(request);
                    await session.SetModelAsync(model.Model, model.ThinkingLevel, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.SetThinking:
                    await session.SetThinkingAsync(Args<HostTextArgs>(request).Text, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.SetMode:
                    await session.SetModeAsync(Args<HostTextArgs>(request).Text, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.Reconnect:
                    await session.ReconnectAsync(Args<HostReconnectArgs>(request).Endpoint, token).ConfigureAwait(false);
                    return session.State;
                case HostProtocol.Ops.Rename:
                    var rename = Args<HostRenameArgs>(request);
                    await session.RenameAsync(rename.Name, rename.UserSet, token, rename.ClearUserSet).ConfigureAwait(false);
                    return session.Info;
                case HostProtocol.Ops.Compact:
                    return new HostTextResult(await session.CompactAsync(Args<HostCompactArgs>(request).Aggressive, token)
                        .ConfigureAwait(false));
                case HostProtocol.Ops.Kernel:
                    await session.KernelAsync(Args<HostKernelArgs>(request).Command, token).ConfigureAwait(false);
                    return new { accepted = true };
                case HostProtocol.Ops.Inspect: return await session.InspectAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.GenerateTitle:
                    var title = await session.GenerateTitleAsync(Args<HostTitleArgs>(request), token).ConfigureAwait(false);
                    return title is null ? null : new HostTextResult(title);
                case HostProtocol.Ops.Runtime: return await session.RuntimeFactsAsync(token).ConfigureAwait(false);
                case HostProtocol.Ops.ManageDynamic:
                    return new HostTextResult(await session.ManageDynamicAsync(Args<HostManageDynamicArgs>(request), token)
                        .ConfigureAwait(false));
                case HostProtocol.Ops.SetProjectTrust:
                    return await session.SetProjectTrustAsync(Args<HostSetProjectTrustArgs>(request).Decision, token)
                        .ConfigureAwait(false);
                case HostProtocol.Ops.SetMaxIterations:
                    session.SetMaxIterations(Args<HostMaxIterationsArgs>(request).MaxIterations);
                    return new { accepted = true };
                case HostProtocol.Ops.ToolResult:
                    return new { accepted = session.CompleteDelegatedTool(Args<HostToolCallResultArgs>(request)) };
                case HostProtocol.Ops.RunSummary:
                    return session.RunSummary();
                case HostProtocol.Ops.KernelTimeline:
                    return session.KernelTimeline();
                case HostProtocol.Ops.RestoreCheckpoint:
                    return await session.RestoreCheckpointAsync(Args<HostRestoreCheckpointArgs>(request).CheckpointId, token)
                        .ConfigureAwait(false);
                default: throw new NotSupportedException($"未知操作：{request.Op}");
            }
        }
    }

    private async Task<object> SubscribeAsync(HostRequest request, CancellationToken cancellationToken)
    {
        var args = Args<HostSubscribeArgs>(request);
        await _subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_closed) return Responded;
            if (args.ConversationHook) BindWindow(args.ConversationWindow);
            var session = await runtime.Hub.SubscribeAsync(args, this, result =>
            {
                var chunks = HostProtocol.SerializeResponseChunks(request.Id, ok: true, result, null, out var totalBytes);
                if (totalBytes >= 512 * 1024) runtime.Hub.NoteLargePayloadBytes(totalBytes);
                return TryDeliverChunks(chunks);
            }, cancellationToken).ConfigureAwait(false);
            _subscriptions[args.SessionId] = session;
            // The snapshot has already been sent. A lifetime error cannot be a second response.
            try
            {
                if (_window is { } window && !_explicitHook)
                    await runtime.Hub.Teams.Hooks.SubscribeAsync(_hookOwner, window, args.SessionId, args.ConversationHook)
                        .ConfigureAwait(false);
            }
            catch (Exception e) { runtime.Log.Write("hook subscribe failed: " + e.Message); }
            return Responded;
        }
        finally { _subscriptionGate.Release(); }
    }

    private async Task<object> UnsubscribeAsync(string sessionId, CancellationToken token)
    {
        await _subscriptionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_subscriptions.TryRemove(sessionId, out var session))
            {
                session.Unsubscribe(this);
                if (_window is { } window && !_explicitHook)
                    await runtime.Hub.Teams.Hooks.SubscribeAsync(_hookOwner, window, sessionId, false).ConfigureAwait(false);
            }
            return new { unsubscribed = session is not null };
        }
        finally { _subscriptionGate.Release(); }
    }

    private static T Args<T>(HostRequest request) => HostProtocol.Read<T>(request.Args);

    private void Reply(long id, object? result)
    {
        var chunks = HostProtocol.SerializeResponseChunks(id, ok: true, result, null, out var totalBytes);
        if (totalBytes >= 512 * 1024) runtime.Hub.NoteLargePayloadBytes(totalBytes);
        if (!TryDeliverChunks(chunks)) Lagged();
    }

    private void Fail(long id, string error)
    {
        var chunks = HostProtocol.SerializeResponseChunks(id, ok: false, null, error, out _);
        if (!TryDeliverChunks(chunks)) Lagged();
    }
}
