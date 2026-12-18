using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主进程里全部活会话的唯一持有者。会话按需从磁盘装载；没有订阅者、没在跑、没被命令钉住，
/// 且闲置超过宽限期才卸载。装载、订阅、替换（移动 / 分叉交接）与卸载都过同一把门，订阅不会落到正在卸载的会话上。
/// </summary>
internal sealed class SessionHub : IAsyncDisposable, IBrowserSessionHost
{
    private readonly HostServices services;
    private readonly TimeSpan idleGrace;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, HubSession> _live = new(StringComparer.Ordinal);
    private readonly AdaptiveIdleReclaimer _reclaimer;
    private volatile string? _focusedSessionId;
    private bool _disposed;

    public SessionHub(HostServices services, TimeSpan idleGrace)
    {
        this.services = services;
        this.idleGrace = idleGrace;
        Teams = new TeamRuntime(this, services);
        _reclaimer = new AdaptiveIdleReclaimer(() => AnyBusy, LiveSessionCount);
    }

    internal void NoteLargePayloadBytes(long bytes) => _reclaimer.NoteBurstBytes(bytes);

    internal TeamRuntime Teams { get; }
    public PersistentSessionManager Manager => services.Manager;
    public string? FocusedSessionId => _focusedSessionId;

    /// <summary>记录最近聚焦的会话并同步无头扩展的当前项目上下文（H5 computer-use / H7 浏览器发送目标）。</summary>
    public void SetFocused(string sessionId, string? projectPath = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _focusedSessionId = sessionId;
        var resolved = projectPath;
        if (string.IsNullOrWhiteSpace(resolved))
        {
            if (FindLive(sessionId) is { } live)
            {
                resolved = live.Info.ProjectPath;
            }
            else if (services.Manager.Metadata.TryGetSession(sessionId) is { } record)
            {
                try { resolved = services.Manager.Metadata.GetProject(record.ProjectId).Path; }
                catch (KeyNotFoundException) { }
            }
        }
        if (!string.IsNullOrWhiteSpace(resolved))
            _ = services.Extensions.SetProjectAsync(resolved);
        services.Surfaces?.NotifyChanged();
    }

    public bool TryNotifyFocused(string kind, string text)
    {
        HubSession? target = null;
        var focused = _focusedSessionId;
        lock (_live)
        {
            if (focused is not null && _live.TryGetValue(focused, out var candidate) && candidate.SubscriberCount > 0)
                target = candidate;
            else
                target = _live.Values.FirstOrDefault(s => s.SubscriberCount > 0);
        }
        if (target is null) return false;
        target.EmitNotice(kind, text);
        return true;
    }

    public bool TryNotifySession(string sessionId, string kind, string text)
    {
        if (FindLive(sessionId) is not { SubscriberCount: > 0 } live) return false;
        live.EmitNotice(kind, text);
        return true;
    }

    public async Task<HubSession> SubscribeAsync(HostSubscribeArgs args, IFrameSink sink, Func<HostSubscribeResult, bool> respond,
        CancellationToken cancellationToken)
    {
        services.Manager.Settings.ReloadIfChanged();
        var configuredSettings = services.Manager.Settings.Current;
        var configuredEndpoint = configuredSettings.Endpoint;
        HubSession? existing;
        lock (_live) _live.TryGetValue(args.SessionId, out existing);
        if (existing is not null && configuredEndpoint is { BaseUrl.Length: > 0 } &&
            !string.IsNullOrWhiteSpace(configuredEndpoint.ResolveModelId(configuredSettings.SelectedModel)) &&
            existing.NeedsEndpointSync(configuredEndpoint))
            await existing.SyncEndpointIfIdleAsync(configuredEndpoint, cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await GetOrLoadLockedAsync(args.SessionId, SessionLaunch.Of(args.Environment, args.CheckpointsMode),
                cancellationToken).ConfigureAwait(false);
            await session.SubscribeAsync(sink, args.Epoch, args.Since, respond, cancellationToken).ConfigureAwait(false);
            SetFocused(session.Info.Id, session.Info.ProjectPath);
            return session;
        }
        finally { _gate.Release(); }
    }

    /// <summary>取得活会话并钉住；调用方用完释放返回的钉。</summary>
    async Task<(IBrowserSessionCommands Session, IDisposable Pin)> IBrowserSessionHost.AcquireAsync(
        string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return (session, pin);
    }

    public async Task<(HubSession Session, IDisposable Pin)> AcquireAsync(string sessionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await GetOrLoadLockedAsync(sessionId, null, cancellationToken).ConfigureAwait(false);
            return (session, session.Pin());
        }
        finally { _gate.Release(); }
    }

    /// <summary>新建会话；模式 / 模型 / 思考级别在交给任何客户端之前设好并落盘，任一步失败就不留下这条会话的活实例。</summary>
    public async Task<HostSessionInfo> CreateAsync(HostCreateArgs args, CancellationToken cancellationToken, bool focus = true)
    {
        var manager = services.Manager;
        manager.Settings.ReloadIfChanged();
        var path = AppDataLayout.NormalizeProjectPath(args.ProjectPath);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"项目目录不存在：{path}");
        if (manager.GetProjectTrustStatus(path).RequiresDecision)
        {
            if (!args.Trust) throw new InvalidOperationException("project-trust-required");
            manager.SetProjectTrustDecision(path, ProjectTrustDecision.Trust);
        }
        if (!string.IsNullOrWhiteSpace(args.Backend)) BackendCapabilities.Parse(args.Backend);
        HubSession session;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PersistentSession created;
            using (services.Launches.Use(SessionLaunch.Of(args.Environment, args.CheckpointsMode, args.MaxIterations, args.Execution)))
                created = await manager.CreateAsync(path, args.Name, cancellationToken).ConfigureAwait(false);
            session = Track(created);
        }
        finally { _gate.Release(); }

        try
        {
            using (session.Pin())
                await session.ConfigureAsync(args.Model, args.ThinkingLevel, args.ExecutionMode, cancellationToken,
                        args.MaxIterations, args.Execution?.Workspace?.RestoreCheckpointId)
                    .ConfigureAwait(false);
        }
        catch
        {
            await RemoveAsync(session, () => true).ConfigureAwait(false);
            throw;
        }
        ScheduleIdleCheck(session, allowImmediateReclaim: false);
        if (focus) SetFocused(session.Info.Id, session.Info.ProjectPath);
        return session.Info;
    }

    public async Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        using (pin) return await session.ForkPointsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 分叉出新会话并由宿主持有，工具环境沿用父会话。原生会话分叉后父会话照常可用；Pi 系后端把运行中的进程交给子会话，
    /// 父会话的活实例随之作废，这里把它卸载，订阅者收到 closed 帧后重新订阅即重新装载。
    /// </summary>
    public async Task<HostForkResult> ForkAsync(HostForkArgs args, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(args.EntryId);
        var (parent, pin) = await AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        SessionForkResult? fork = null;
        try
        {
            fork = await parent.ForkAsync(args.EntryId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pin.Dispose();
            if (fork is not null && parent.Session.Session.Backend != BackendId.NativeCSharp) await RetireAsync(parent).ConfigureAwait(false);
        }

        var child = await AdoptAsync(fork.Session).ConfigureAwait(false);
        return new(child.Info, fork.ParentSessionId, fork.ForkEntryId);
    }

    public IReadOnlyList<HostSessionInfo> List(string? projectPath)
    {
        var metadata = services.Manager.Metadata;
        var filter = string.IsNullOrWhiteSpace(projectPath) ? null : AppDataLayout.NormalizeProjectPath(projectPath);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return metadata.ListProjects()
            .Where(project => filter is null || comparer.Equals(project.Path, filter))
            .SelectMany(project => metadata.ListSessions(project.Id).Select(session => new HostSessionInfo(session.Id,
                project.Id, project.Path, SessionTitles.Display(session), BackendCapabilities.StorageId(session.Backend),
                session.ParentSessionId)))
            .ToArray();
    }

    public IReadOnlyList<HostLiveSession> Live()
    {
        HubSession[] sessions;
        lock (_live) sessions = [.. _live.Values];
        return sessions.Select(s => new HostLiveSession(s.Info.Id, s.State.Activity, s.SubscriberCount, s.Busy)).ToArray();
    }

    public HostPendingApprovalsSnapshot ListPendingApprovals(string? sessionId = null)
    {
        HubSession[] sessions;
        lock (_live)
        {
            sessions = string.IsNullOrWhiteSpace(sessionId)
                ? [.. _live.Values]
                : _live.TryGetValue(sessionId, out var matched) ? [matched] : [];
        }
        var approvals = new List<HostPendingApprovalEntry>();
        var dialogs = new List<HostPendingDialogEntry>();
        foreach (var session in sessions)
        {
            var (pendingApprovals, pendingDialogs) = session.PendingInteractionSnapshot();
            foreach (var a in pendingApprovals)
                approvals.Add(new(session.Info.Id, session.Info.ProjectPath, session.Info.Name, a));
            foreach (var d in pendingDialogs)
                dialogs.Add(new(session.Info.Id, session.Info.ProjectPath, session.Info.Name, d));
        }
        return new(approvals, dialogs);
    }

    internal HubSession? FindLive(string sessionId)
    {
        lock (_live) return _live.GetValueOrDefault(sessionId);
    }

    internal HubSession? FindActiveLive()
    {
        lock (_live)
        {
            HubSession? singleRunning = null;
            var runningCount = 0;
            foreach (var session in _live.Values)
            {
                if (session.State.Activity == FuFuCode.App.Abstractions.SessionActivity.Running)
                {
                    singleRunning = session;
                    runningCount++;
                }
            }
            if (runningCount == 1 && singleRunning is not null)
                return singleRunning;
            if (!string.IsNullOrWhiteSpace(_focusedSessionId) &&
                _live.TryGetValue(_focusedSessionId, out var focused))
                return focused;
            return singleRunning ?? _live.Values.FirstOrDefault();
        }
    }

    internal Task UnloadIfIdleAsync(string sessionId) =>
        FindLive(sessionId) is { } live ? UnloadIfIdleAsync(live) : Task.CompletedTask;

    // Commit the new bindings while no Acquire/Subscribe can observe a stale generation. Failure before
    // commit leaves the old sessions intact; once committed, cancellation must not interrupt retirement.
    internal async Task<TeamResult> RebindIdleAsync(string[] ids, bool loadTarget,
        Func<IReadOnlyDictionary<string, HubSession>, TeamResult> commit, CancellationToken token, Action? afterUnload = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (loadTarget) await GetOrLoadLockedAsync(ids[0], null, token).ConfigureAwait(false);
            var live = new Dictionary<string, HubSession>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (FindLive(id) is not { } session) continue;
                if (session.Busy || session.Session.Chat.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle ||
                    session.State.BackgroundCommands.Count != 0 ||
                    session.Session.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog { IsBlocked: true } })
                    throw new InvalidOperationException("busy");
                live.Add(id, session);
            }
            token.ThrowIfCancellationRequested();
            var result = commit(live);
            lock (_live)
                foreach (var id in live.Keys) _live.Remove(id);
            foreach (var session in live.Values)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { services.Log.Write("retire " + session.Info.Id + " failed: " + e.Message); }
            }
            afterUnload?.Invoke();
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>刷新设置并安全卸载空闲会话；所有订阅者随后收到 closed 帧并按新配置重装。</summary>
    public async Task RestartAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        services.Manager.Settings.ReloadIfChanged();
        var live = FindLive(sessionId);
        if (live is null) return;
        if (live.Busy) throw new InvalidOperationException("busy");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            lock (_live)
            {
                if (!_live.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, live))
                    return;
                if (live.Busy) throw new InvalidOperationException("busy");
                _live.Remove(sessionId);
            }
            await live.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public bool AnyBusy
    {
        get
        {
            lock (_live) return _live.Values.Any(s => s.Busy);
        }
    }

    /// <summary>
    /// 移动 / 分叉产生的会话已经打开，直接交给宿主持有。<paramref name="replacing"/> 是同一会话 ID 的旧活实例，
    /// 在同一把门内卸载，期间到来的订阅只会看到新实例。
    /// </summary>
    private async Task<HubSession> AdoptAsync(PersistentSession opened, HubSession? replacing = null)
    {
        HubSession session;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(SessionHub));
            }
            if (replacing is not null)
            {
                lock (_live)
                    if (_live.TryGetValue(replacing.Info.Id, out var current) && ReferenceEquals(current, replacing))
                        _live.Remove(replacing.Info.Id);
                try { await replacing.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { services.Log.Write("retire " + replacing.Info.Id + " failed: " + e.Message); }
            }
            session = Track(opened);
        }
        finally { _gate.Release(); }
        ScheduleIdleCheck(session, allowImmediateReclaim: false);
        return session;
    }

    private async Task<HubSession> GetOrLoadLockedAsync(string sessionId, SessionLaunch? launch, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_live)
            if (_live.TryGetValue(sessionId, out var live)) return live;
        // 续接的前半段是同步的 JSON / SQLite / 历史解析，放到线程池上；装载选项在装载期间挂在当前异步流上。
        PersistentSession resumed;
        using (services.Launches.Use(launch))
            resumed = await Task.Run(() => services.Manager.ResumeAsync(sessionId, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        var session = Track(resumed);
        if (resumed.Session.FilePath is { Length: > 0 } filePath && File.Exists(filePath))
        {
            try
            {
                var length = new FileInfo(filePath).Length;
                if (length >= 512 * 1024) _reclaimer.NoteBurstBytes(length);
            }
            catch (IOException) { }
        }
        // 新装会话马上还要序列化发送初始快照，此处不抢先触发立即回收以免提前消耗冷却窗口；
        // 由上面的 NoteBurstBytes 与快照发送合并进同一防抖空闲窗后统一归还。
        ScheduleIdleCheck(session, allowImmediateReclaim: false);
        return session;
    }

    private int LiveSessionCount()
    {
        lock (_live) return Math.Max(1, _live.Count);
    }

    private HubSession Track(PersistentSession session)
    {
        var tracked = new HubSession(session, services, s => ScheduleIdleCheck(s, allowImmediateReclaim: true), LiveSessionCount);
        lock (_live) _live[tracked.Info.Id] = tracked;
        return tracked;
    }

    private void ScheduleIdleCheck(HubSession session, bool allowImmediateReclaim)
    {
        if (_disposed) return;
        _ = Task.Delay(idleGrace).ContinueWith(_ => UnloadIfIdleAsync(session), TaskScheduler.Default).Unwrap();
        if (allowImmediateReclaim) MaybeCompactLohWhenIdle();
    }

    private Task UnloadIfIdleAsync(HubSession session) =>
        RemoveAsync(session, () => session.SubscriberCount == 0 && !session.HasBrowserSubscribers && !session.Busy);

    async Task IBrowserSessionHost.DeleteAsync(string sessionId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var metadata = Manager.Metadata;
            var project = metadata.GetProject(metadata.GetSession(sessionId).ProjectId);
            if (FindLive(sessionId) is { } live)
            {
                if (live.Busy || live.SubscriberCount > 0)
                    throw new InvalidOperationException("会话正在运行或仍有其他客户端打开，请先关闭后再删除。");
                lock (_live) _live.Remove(sessionId);
                await live.DisposeAsync().ConfigureAwait(false);
            }
            services.Launches.Forget(sessionId);
            SessionDeletion.Delete(Manager.Layout, metadata, project.Path, sessionId);
        }
        finally { _gate.Release(); }
    }

    private Task RetireAsync(HubSession session) => RemoveAsync(session, () => true);

    internal Task RetireSessionAsync(string sessionId) =>
        FindLive(sessionId) is { } live ? RetireAsync(live) : Task.CompletedTask;

    private async Task RemoveAsync(HubSession session, Func<bool> when)
    {
        var removed = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !when()) return;
            lock (_live)
            {
                if (!_live.TryGetValue(session.Info.Id, out var current) || !ReferenceEquals(current, session)) return;
                _live.Remove(session.Info.Id);
                removed = true;
            }
            services.Launches.Forget(session.Info.Id);
            // 在门内释放：同一会话的下一次装载必须等旧持有者完全放手。
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) { services.Log.Write("unload " + session.Info.Id + " failed: " + e.Message); }
        finally { _gate.Release(); }

        if (removed) MaybeCompactLohWhenIdle();
    }

    /// <summary>
    /// 在非忙期（零活跃回合）按宿主机静态硬件档位、实时内存压力与活会话数自适应触发空闲 LOH/Gen2 归还：
    /// 活跃回合绝不触发以保证零交互卡顿；高配低载抬高门槛与冷却，高压或大快照/卸载后更积极归还内存给系统。
    /// </summary>
    private void MaybeCompactLohWhenIdle() => _reclaimer.TryReclaimIfIdle();

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _reclaimer.Dispose();
            Teams.Dispose();
            HubSession[] sessions;
            lock (_live)
            {
                sessions = [.. _live.Values];
                _live.Clear();
            }
            foreach (var session in sessions)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { services.Log.Write("dispose " + session.Info.Id + " failed: " + e.Message); }
            }
        }
        finally { _gate.Release(); }
    }
}
