using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// 无 UI 依赖的会话、工作区、审批与 Git 差异桥接层：
/// 把 FuFuCode.Core 的真实能力（PersistentSessionManager / DesktopMetadataStore / SharedApprovalGate /
/// ChangeRangeQuery / DiffQuery）投影为 HTTP JSON 与真增量 seq 事件流，供 App、FUI 与 Chrome 扩展平级复用。
/// </summary>
public sealed class BrowserRelaySessionService : IAsyncDisposable
{
    private const int RingCapacity = 512;

    private readonly AppDataLayout _layout;
    private readonly DesktopMetadataStore _metadata;
    private readonly PersistentSessionManager _manager;
    private readonly Lock _tracking = new();
    private readonly ConcurrentDictionary<string, TrackedSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ChannelWriter<BrowserRelayStreamFrame>> _globalListeners = new();
    private long _globalSeq;
    private bool _disposed;

    public BrowserRelaySessionService(
        AppDataLayout layout,
        PersistentSessionManager? manager = null,
        Func<string?>? activeSessionIdAccessor = null,
        Func<string, PersistentSession?>? hostSessionResolver = null,
        Func<string?>? activeProjectPathAccessor = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        // Daemon 注入 SessionHub 的管理器；独立网关测试可显式构造本服务。Native Messaging 不持有此服务。
        _manager = manager ?? new PersistentSessionManager(layout);
        if (!string.Equals(_manager.Layout.DatabasePath, layout.DatabasePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("会话管理器和浏览器网关的数据根不同。", nameof(manager));
        _metadata = _manager.Metadata;
        ActiveSessionIdAccessor = activeSessionIdAccessor;
        HostSessionResolver = hostSessionResolver;
        ActiveProjectPathAccessor = activeProjectPathAccessor;
    }

    public AppDataLayout Layout => _layout;
    public DesktopMetadataStore Metadata => _metadata;
    public PersistentSessionManager Manager => _manager;
    public IBrowserSessionHost? Host { get; init; }
    public Func<string?>? ActiveSessionIdAccessor { get; set; }
    public Func<string, PersistentSession?>? HostSessionResolver { get; set; }
    public Func<string?>? ActiveProjectPathAccessor { get; set; }
    public Action<string, bool>? PromptSentObserver { get; set; }
    public Action<string, int>? SubscriberCountChangedObserver { get; set; }
    public Func<string, bool>? ShouldDeliverUiToExtension { get; set; }

    private static string ProjectName(ProjectRecord project) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(project.Path)) is { Length: > 0 } name ? name : project.Path;

    public string WorkspaceTreeJson()
    {
        var activeSessionId = ActiveSessionIdAccessor?.Invoke();
        var projects = _metadata.ListProjects();
        var projectList = new List<object>(projects.Count);
        foreach (var project in projects)
        {
            var sessions = _metadata.ListSessions(project.Id);
            var sessionList = new List<object>(sessions.Count);
            foreach (var s in sessions)
            {
                // 列目录不装载会话，也不为每条记录挂一套事件监听。
                var live = HostSessionResolver?.Invoke(s.Id) ?? _sessions.GetValueOrDefault(s.Id)?.Session;
                var activity = live?.Chat.Activity.ToString() ?? (s.WasActive ? "Running" : "Idle");
                var pendingCount = live?.Chat is IExtensionUiSession ui ? SharedApprovalRegistry.For(ui).Pending.Count : 0;
                sessionList.Add(new
                {
                    id = s.Id,
                    projectId = s.ProjectId,
                    name = SessionTitles.Display(s),
                    backend = BackendCapabilities.StorageId(s.Backend),
                    backendName = BackendCapabilities.For(s.Backend).Name,
                    lastOpenedUtc = s.LastOpened,
                    // v1 扩展仍要求这三个字段；所有索引记录均可见，不再读取展示偏好。
                    archived = false,
                    pinned = false,
                    established = true,
                    activity,
                    isActiveHostSession = string.Equals(s.Id, activeSessionId, StringComparison.Ordinal),
                    pendingApprovals = pendingCount,
                    parentSessionId = s.ParentSessionId,
                    forkEntryId = s.ForkEntryId
                });
            }
            projectList.Add(new
            {
                id = project.Id,
                path = project.Path,
                name = ProjectName(project),
                sessions = sessionList
            });
        }
        return JsonSerializer.Serialize(new
        {
            activeSessionId,
            activeProjectPath = ActiveProjectPathAccessor?.Invoke(),
            sections = Array.Empty<object>(),
            projects = projectList
        });
    }

    public string PastSessionsJson(IReadOnlyList<string>? cwds)
    {
        var projects = _metadata.ListProjects();
        HashSet<string>? filter = cwds is { Count: > 0 }
            ? cwds.Where(p => !string.IsNullOrWhiteSpace(p))
                  .Select(AppDataLayout.NormalizeProjectPath)
                  .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
        var items = projects
            .Where(project => filter is null || filter.Contains(project.Path))
            .SelectMany(project => _metadata.ListSessions(project.Id).Select(session => new
            {
                id = session.Id,
                projectId = project.Id,
                cwd = project.Path,
                projectName = ProjectName(project),
                title = string.IsNullOrWhiteSpace(session.Name) ? null : session.Name,
                backend = BackendCapabilities.StorageId(session.Backend),
                modified = session.LastOpened.ToUnixTimeMilliseconds()
            }))
            .OrderByDescending(item => item.modified)
            .Take(40);
        return JsonSerializer.Serialize(items);
    }

    public string RegisterProjectJson(string projectPath)
    {
        var normalized = AppDataLayout.NormalizeProjectPath(projectPath);
        if (!Directory.Exists(normalized))
            throw new DirectoryNotFoundException($"项目目录不存在：{normalized}");
        var project = _metadata.GetOrCreateProject(normalized);
        return JsonSerializer.Serialize(new
        {
            id = project.Id,
            path = project.Path,
            name = ProjectName(project)
        });
    }

    public async Task<string> CreateSessionJsonAsync(string projectIdOrPath, string? backendId, string? name,
        CancellationToken cancellationToken)
    {
        var project = ResolveProject(projectIdOrPath);
        if (!string.IsNullOrWhiteSpace(backendId)) BackendCapabilities.Parse(backendId);
        var trust = _manager.GetProjectTrustStatus(project.Path);
        if (trust.RequiresDecision)
            throw new ProjectTrustDecisionRequiredException(trust);
        if (Host is { } host)
        {
            var info = await host.CreateAsync(new HostCreateArgs(project.Path, name, backendId), cancellationToken, focus: false).ConfigureAwait(false);
            return await GetSnapshotJsonAsync(info.Id, cancellationToken).ConfigureAwait(false);
        }
        var created = await _manager.CreateAsync(project.Path, name, cancellationToken).ConfigureAwait(false);
        var tracked = TrackOwned(created);
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> PatchSessionJsonAsync(string sessionId, string? name, bool? archived, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (archived is not null)
            throw new ArgumentException("浏览器会话只支持重命名，不再支持归档。", nameof(archived));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
            await commands.RenameAsync(name, true, cancellationToken).ConfigureAwait(false);
        else
        {
            await tracked.Session.RenameAsync(name.Trim(), cancellationToken).ConfigureAwait(false);
            SessionNamingState.Save(_metadata, sessionId, new(NameUserSet: true, NameAutoAttempted: true));
        }
        tracked.PublishSnapshotEvent();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> ForkSessionJsonAsync(string sessionId, string? entryId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        var targetEntryId = entryId;
        if (string.IsNullOrWhiteSpace(targetEntryId))
        {
            // 展示用的消息 ID 不是工作区检查点。沿用桌面端的分叉点规则，最新用户消息在前。
            var points = lease.Commands is { } commands
                ? await commands.ForkPointsAsync(cancellationToken).ConfigureAwait(false)
                : await SessionForks.PointsAsync(tracked.Session, cancellationToken).ConfigureAwait(false);
            targetEntryId = points.FirstOrDefault()?.EntryId;
        }
        if (string.IsNullOrWhiteSpace(targetEntryId))
            throw new InvalidOperationException("当前会话没有可分叉的历史节点。");
        if (Host is { } host)
        {
            var fork = await host.ForkAsync(new HostForkArgs(sessionId, targetEntryId), cancellationToken).ConfigureAwait(false);
            return await GetSnapshotJsonAsync(fork.Session.Id, cancellationToken).ConfigureAwait(false);
        }
        var forked = await _manager.ForkAsync(tracked.Session, targetEntryId, cancellationToken).ConfigureAwait(false);
        var childTracked = TrackOwned(forked.Session);
        return BuildSnapshotJson(childTracked);
    }

    public async Task DeleteSessionAsync(string sessionId)
    {
        if (Host is { } host)
        {
            await host.DeleteAsync(sessionId).ConfigureAwait(false);
            return;
        }
        var record = _metadata.GetSession(sessionId);
        var project = _metadata.GetProject(record.ProjectId);
        if (_sessions.TryRemove(sessionId, out var tracked))
            await tracked.DisposeAsync().ConfigureAwait(false);
        SessionDeletion.Delete(_layout, _metadata, project.Path, sessionId);
    }

    public async Task<string> GetEntriesJsonAsync(string sessionId, string? beforeId, int limit, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        return BuildEntriesPageJson(tracked, beforeId, Math.Clamp(limit, 1, 200));
    }

    public async Task<string> GetSnapshotJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        return BuildSnapshotJson(tracked);
    }

    public async Task SendPromptAsync(string sessionId, string text, IReadOnlyList<ChatImage>? images,
        bool steer, bool followUp, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text) && (images is null || images.Count == 0))
            throw new ArgumentException("消息不能为空。");
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
        {
            var delivery = steer ? HostDelivery.Steer : followUp ? HostDelivery.FollowUp : HostDelivery.Immediate;
            await commands.SendBrowserAsync(new HostSendArgs(sessionId, text, delivery, images)).ConfigureAwait(false);
            return;
        }
        PromptSentObserver?.Invoke(sessionId, steer);
        var chat = tracked.Session.Chat;
        if (images is { Count: > 0 })
        {
            if (chat is not IChatAttachments attach || !attach.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (steer && chat is NativeCSharpChatSession nativeSteer)
            {
                await nativeSteer.SteerWithImagesAsync(text, images, cancellationToken).ConfigureAwait(false);
                return;
            }
            await attach.SendWithImagesAsync(text, images, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (steer && chat is NativeCSharpChatSession native)
        {
            await native.SteerAsync(text, cancellationToken).ConfigureAwait(false);
            return;
        }
        await chat.SendAsync(text, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (lease.Commands is { } commands) await commands.StopAsync().ConfigureAwait(false);
        else await lease.Tracked.Session.Chat.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> DequeueLastJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        HostDequeued? item = null;
        if (lease.Commands is { } commands) item = commands.DequeueLast();
        else if (lease.Tracked.Session.Chat is NativeCSharpChatSession native &&
                 native.TryDequeueLast(out var text, out var wasSteering, out _))
            item = new HostDequeued(text, wasSteering, null);
        return item is null
            ? JsonSerializer.Serialize(new { ok = false, message = "当前没有可撤回的待发消息。" })
            : JsonSerializer.Serialize(new { ok = true, text = item.Text, wasSteering = item.WasSteering });
    }

    public async Task<string> GetModelsJsonAsync(string? sessionId, CancellationToken cancellationToken)
    {
        var settings = _manager.Settings.Current;
        var models = new List<object>();
        if (settings.Endpoint is { } ep)
        {
            foreach (var m in ep.AvailableModels)
                models.Add(new { provider = ep.ProviderName, id = m, label = m, current = string.Equals(m, ep.ModelId, StringComparison.Ordinal) });
        }
        using var lease = string.IsNullOrWhiteSpace(sessionId) ? null : await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease?.Tracked;
        var thinkingLevels = tracked is not null
            ? (await tracked.Session.Coordinator.QueryThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).Levels.ToArray()
            : ThinkingLevels.KnownOrder.ToArray();
        return JsonSerializer.Serialize(new
        {
            currentModel = tracked?.Session.Chat.CurrentModel ?? settings.ResolveEffectiveModelId(),
            currentThinking = (tracked?.Session.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? settings.ThinkingLevel ?? "off",
            thinkingLevels,
            models
        });
    }

    public async Task<string> SetModelJsonAsync(string sessionId, string provider, string modelId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
        {
            var model = tracked.Session.Session.Backend == BackendId.NativeCSharp || string.IsNullOrWhiteSpace(provider)
                ? modelId : $"{provider}/{modelId}";
            await commands.SetModelAsync(model, null, cancellationToken).ConfigureAwait(false);
            return BuildSnapshotJson(tracked);
        }
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            native.SetModel(modelId);
            _manager.Settings.Update(s => s with
            {
                SelectedModel = $"{provider}/{modelId}",
                Endpoint = s.Endpoint is { } ep ? ep with { ModelId = modelId } : null
            });
            tracked.PublishStatus();
            return BuildSnapshotJson(tracked);
        }
        var spec = string.IsNullOrWhiteSpace(provider) ? modelId : $"{provider}/{modelId}";
        await SessionModelPreference.ApplyAsync(tracked.Session, _manager.Settings, spec, cancellationToken).ConfigureAwait(false);
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> SetThinkingLevelJsonAsync(string sessionId, string level, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        var normalized = ThinkingLevels.Normalize(level);
        if (lease.Commands is { } commands)
        {
            await commands.SetThinkingAsync(normalized, cancellationToken).ConfigureAwait(false);
            return BuildSnapshotJson(tracked);
        }
        if (tracked.Session.Chat is NativeCSharpChatSession)
        {
            var rpc = await tracked.Session.Coordinator.SetThinkingLevelAsync(normalized, cancellationToken).ConfigureAwait(false);
            if (!rpc.Success)
                throw new ArgumentException(rpc.Error ?? $"不支持的思考等级：{level}");
            _manager.Settings.Update(s => s with { ThinkingLevel = normalized });
        }
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> SetExecutionModeJsonAsync(string sessionId, string mode, CancellationToken cancellationToken)
    {
        if (mode is not ("plan" or "manual" or "auto" or "full"))
            throw new ArgumentException("执行模式必须是 plan / manual / auto / full。");
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
            await commands.SetModeAsync(mode, cancellationToken).ConfigureAwait(false);
        else if (tracked.Session.Chat is IExecutionModeSession exec)
        {
            await exec.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
            tracked.PublishStatus();
        }
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> CompactAsync(string sessionId, bool aggressive, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            var summary = lease.Commands is { } commands
                ? await commands.CompactAsync(aggressive, cancellationToken).ConfigureAwait(false)
                : await native.CompactContextAsync(aggressive, cancellationToken).ConfigureAwait(false);
            tracked.PublishSnapshotEvent();
            return JsonSerializer.Serialize(new { ok = true, summary });
        }
        throw new InvalidOperationException("当前会话后端不支持远程压缩。");
    }

    public async Task<string> RespondUiJsonAsync(string sessionId, string requestId, string? decision,
        string? value, bool cancelled, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (ShouldDeliverUiToExtension?.Invoke(sessionId) == false)
            return JsonSerializer.Serialize(new { ok = false, accepted = false, message = "该交互由其他在线客户端处理。" });
        if (tracked.Session.Chat is not IExtensionUiSession ui)
            throw new InvalidOperationException("当前会话不支持扩展交互审批。");

        // Try SharedApprovalGate first (cross-surface first-wins synchronization!)
        var gatePending = tracked.Approvals.Pending.FirstOrDefault(p =>
            string.Equals(p.ApprovalId, requestId, StringComparison.Ordinal) ||
            string.Equals(p.ToolCallId, requestId, StringComparison.Ordinal));
        if (gatePending is not null && decision is "approve" or "approve-session" or "deny")
        {
            var resolution = decision == "approve-session"
                ? await tracked.Approvals.DecideForSessionAsync(gatePending.ApprovalId, "browser-extension", cancellationToken).ConfigureAwait(false)
                : await tracked.Approvals.DecideAsync(gatePending.ApprovalId, decision == "approve", "browser-extension", cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = resolution.Accepted,
                accepted = resolution.Accepted,
                approved = resolution.Approved,
                message = resolution.Message
            });
        }

        var match = ui.PendingExtensionUiRequests.FirstOrDefault(r =>
            string.Equals(r.Id, requestId, StringComparison.Ordinal) ||
            string.Equals($"{r.Generation:N}:{r.Id}", requestId, StringComparison.Ordinal));
        if (match is null)
            return JsonSerializer.Serialize(new { ok = false, accepted = false, message = "交互请求已关闭或不存在。" });

        PiExtensionUiResponse response = cancelled || decision == "deny"
            ? (match.Method == "confirm" ? PiExtensionUiResponse.Confirm(false) : PiExtensionUiResponse.Cancel())
            : decision == "approve"
                ? PiExtensionUiResponse.Confirm(true)
                : value is not null
                    ? PiExtensionUiResponse.WithValue(value)
                    : PiExtensionUiResponse.Cancel();

        await ui.RespondToExtensionUiAsync(match, response, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { ok = true, accepted = true });
    }

    public async Task<string> GetGitChangesJsonAsync(string projectIdOrPath, CancellationToken cancellationToken)
    {
        var project = ResolveProject(projectIdOrPath);
        var report = await ChangeRangeQuery.WorkspaceAsync(project.Path, cancellationToken).ConfigureAwait(false);
        var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(_layout.Root), project.Path);
        var visible = report.Files.Where(f => !IsPathSensitive(evaluator, project.Path, f.Path)).ToArray();
        return JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            projectPath = project.Path,
            available = report.Available,
            root = report.Root,
            error = report.Error,
            files = visible.Select(f => new
            {
                path = f.Path,
                oldPath = f.OldPath,
                kind = f.Kind,
                indexStatus = f.IndexStatus,
                worktreeStatus = f.WorktreeStatus,
                exists = f.Exists,
                isBinary = f.IsBinary,
                addedLines = f.AddedLines,
                removedLines = f.RemovedLines
            }).ToArray()
        });
    }

    public async Task<string> GetGitDiffJsonAsync(string projectIdOrPath, string relativePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("缺少 path 参数。");
        var project = ResolveProject(projectIdOrPath);
        var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(_layout.Root), project.Path);
        if (IsPathSensitive(evaluator, project.Path, relativePath))
            throw new UnauthorizedAccessException("安全策略禁止预览该文件差异。");
        var diff = await DiffQuery.FileAsync(project.Path, relativePath, cancellationToken: cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            path = diff.Path,
            oldPath = diff.OldPath,
            isBinary = diff.IsBinary,
            truncated = diff.Truncated,
            error = diff.Error,
            hunks = diff.Hunks.Select(h => new
            {
                header = h.Header,
                oldStart = h.OldStart,
                oldLines = h.OldLines,
                newStart = h.NewStart,
                newLines = h.NewLines,
                lines = h.Lines.Select(l => new { kind = l.Kind.ToString(), text = l.Text }).ToArray()
            }).ToArray()
        });
    }

    public async Task<(IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot, ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Subscription)>
        SubscribeSessionAsync(string sessionId, long? lastSeq, CancellationToken cancellationToken, string? epoch = null)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        return tracked.Subscribe(epoch is null || epoch == tracked.Epoch ? lastSeq : null);
    }

    public (ChannelReader<BrowserRelayStreamFrame> Reader, IDisposable Subscription) SubscribeGlobal()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<BrowserRelayStreamFrame>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _globalListeners[id] = channel.Writer;
        return (channel.Reader, new GlobalSubscription(this, id, channel.Writer));
    }

    private void BroadcastGlobal(string type, object payload)
    {
        var seq = Interlocked.Increment(ref _globalSeq);
        var frame = new BrowserRelayStreamFrame(seq, type, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow);
        foreach (var writer in _globalListeners.Values)
            writer.TryWrite(frame);
    }

    private ProjectRecord ResolveProject(string projectIdOrPath)
    {
        if (string.IsNullOrWhiteSpace(projectIdOrPath))
        {
            var activePath = ActiveProjectPathAccessor?.Invoke();
            if (!string.IsNullOrWhiteSpace(activePath))
                return _metadata.GetOrCreateProject(activePath);
            throw new KeyNotFoundException("未指定项目且当前无活动项目。");
        }
        return _metadata.ListProjects().FirstOrDefault(p => string.Equals(p.Id, projectIdOrPath, StringComparison.Ordinal))
            ?? _metadata.TryGetProject(AppDataLayout.NormalizeProjectPath(projectIdOrPath))
            ?? throw new KeyNotFoundException($"未找到项目：{projectIdOrPath}");
    }

    private sealed record Lease(TrackedSession Tracked, IDisposable? Pin = null) : IDisposable
    {
        public IBrowserSessionCommands? Commands => Tracked.Commands;
        public void Dispose() => Pin?.Dispose();
    }

    private async Task<Lease> AcquireAsync(string sessionId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Host is { } host)
        {
            // 每次向宿主借用。相同 ID 在重启或闲置卸载后可能已是另一条内存实例。
            var (live, pin) = await host.AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
            try { return new Lease(TrackBorrowed(live.Session, live), pin); }
            catch { pin.Dispose(); throw; }
        }
        if (_sessions.TryGetValue(sessionId, out var tracked)) return new Lease(tracked);
        if (HostSessionResolver?.Invoke(sessionId) is { } borrowed)
            return new Lease(TrackBorrowed(borrowed));
        var resumed = await _manager.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return new Lease(TrackOwned(resumed));
    }

    private TrackedSession TrackBorrowed(PersistentSession session, IBrowserSessionCommands? commands = null)
    {
        var id = session.Session.Id;
        var lifetime = commands?.Lifetime ?? CancellationToken.None;
        lock (_tracking)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lifetime.ThrowIfCancellationRequested();
            if (_sessions.TryGetValue(id, out var existing) && ReferenceEquals(existing.Session, session)) return existing;
            var tracked = new TrackedSession(this, session, ownedByRelay: false, commands);
            _sessions[id] = tracked;
            tracked.WatchLifetime(lifetime);
            return tracked;
        }
    }

    private TrackedSession TrackOwned(PersistentSession session)
    {
        var tracked = new TrackedSession(this, session, ownedByRelay: true);
        if (_sessions.TryAdd(session.Session.Id, tracked))
            return tracked;
        _ = tracked.DisposeAsync();
        return _sessions[session.Session.Id];
    }

    private string BuildSnapshotJson(TrackedSession tracked)
    {
        var s = tracked.Session;
        var (messages, seq, state) = tracked.ReadView();
        var page = messages.Skip(Math.Max(0, messages.Count - 30)).ToArray();
        var pending = BuildPendingUiDtos(tracked);
        var queued = state?.Queue.Select(item => item.Text).ToArray() ?? (s.Chat as IQueuedChatSession)?.PendingQueue.QueuedTexts ?? [];
        var thinking = state?.ThinkingLevel ?? (s.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? _manager.Settings.Current.ThinkingLevel ?? "off";
        var execMode = state?.ExecutionMode ?? (s.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual";
        var canImages = state?.CanSendImages ?? (s.Chat as IChatAttachments)?.CanSendImages ?? false;
        var usage = s.Coordinator.GetUsage().Session;

        return JsonSerializer.Serialize(new
        {
            epoch = tracked.Epoch,
            seq,
            session = new
            {
                id = s.Session.Id,
                projectId = s.Project.Id,
                projectPath = s.Project.Path,
                projectName = ProjectName(s.Project),
                name = state?.Title ?? SessionTitles.Display(s.Session),
                backend = BackendCapabilities.StorageId(s.Session.Backend),
                backendName = BackendCapabilities.For(s.Session.Backend).Name,
                model = state?.Model ?? s.Chat.CurrentModel,
                thinkingLevel = thinking,
                executionMode = execMode,
                canSendImages = canImages,
                connection = (state?.Connection ?? s.Chat.Connection).ToString(),
                activity = (state?.Activity ?? s.Chat.Activity).ToString(),
                canSend = state?.CanSend ?? s.Chat.CanSend,
                canStop = state?.CanStop ?? s.Chat.CanStop,
                queuedCount = state?.QueuedCount ?? s.Chat.QueuedCount,
                queuedTexts = queued,
                planSnippet = (s.Chat as NativeCSharpChatSession)?.CurrentPlanSnippet,
                usage = new { input = usage.Input.Value, output = usage.Output.Value, assistantMessages = usage.AssistantMessageCount }
            },
            hasEarlier = messages.Count > 30,
            totalMessages = messages.Count,
            messages = page.Select(MapChatMessageDto).ToArray(),
            pendingUi = pending
        });
    }

    private static string BuildEntriesPageJson(TrackedSession tracked, string? beforeId, int limit)
    {
        var messages = tracked.ReadView().Messages;
        var end = messages.Count;
        if (!string.IsNullOrWhiteSpace(beforeId))
        {
            for (var i = 0; i < messages.Count; i++)
            {
                if (string.Equals(messages[i].Id, beforeId, StringComparison.Ordinal))
                {
                    end = i;
                    break;
                }
            }
        }
        var start = Math.Max(0, end - limit);
        var slice = messages.Skip(start).Take(end - start).Select(MapChatMessageDto).ToArray();
        return JsonSerializer.Serialize(new
        {
            epoch = tracked.Epoch,
            hasEarlier = start > 0,
            total = messages.Count,
            messages = slice
        });
    }

    private static object MapChatMessageDto(ChatMessage msg) => new
    {
        id = msg.Id,
        role = msg.Role == MessageRole.User ? "user" : "assistant",
        model = msg.Model,
        isComplete = msg.IsComplete,
        blocks = msg.Blocks.Select<MessageBlock, object>(b => b switch
        {
            TextBlock t => new { kind = "text", text = t.Text },
            ThinkingBlock th => new { kind = "thinking", text = th.Text },
            ToolCallBlock tc => new
            {
                kind = "toolCall",
                toolCallId = tc.ToolCallId,
                toolName = tc.ToolName,
                inputJson = tc.InputJson,
                status = tc.Status.ToString(),
                statusText = tc.StatusText,
                output = tc.Output,
                isError = tc.IsErrorOutput,
                durationMs = tc.DurationMs
            },
            _ => new { kind = "unknown" }
        }).ToArray()
    };

    private object[] BuildPendingUiDtos(TrackedSession tracked)
    {
        if (ShouldDeliverUiToExtension?.Invoke(tracked.Session.Session.Id) == false) return [];
        var ui = tracked.Session.Chat as IExtensionUiSession;
        if (ui is null) return [];
        var list = new List<object>();
        foreach (var req in ui.PendingExtensionUiRequests)
        {
            var id = $"{req.Generation:N}:{req.Id}";
            list.Add(new
            {
                id,
                rawId = req.Id,
                method = req.Method,
                allowSession = SharedApprovalGate.AllowsSession(req),
                receivedAtUtc = req.ReceivedAt,
                payload = req.Payload
            });
        }
        return list.ToArray();
    }

    private static bool IsPathSensitive(SecurityPolicyEvaluator evaluator, string projectRoot, string relativePath)
    {
        var clean = relativePath.Replace('\\', '/').TrimStart('/');
        if (clean.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("..", StringComparison.Ordinal))
            return true;
        var full = Path.GetFullPath(Path.Combine(projectRoot, relativePath));
        if (!AppDataLayout.IsUnderDirectory(full, projectRoot)) return true;
        var decision = evaluator.Evaluate(new PureToolCall("read_" + Guid.NewGuid().ToString("N")[..6],
            "read_file", JsonSerializer.Serialize(new { path = relativePath })));
        return decision.Action == SecurityAction.Deny;
    }

    public async ValueTask DisposeAsync()
    {
        TrackedSession[] sessions;
        lock (_tracking)
        {
            if (_disposed) return;
            _disposed = true;
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        foreach (var tracked in sessions) await tracked.DisposeAsync().ConfigureAwait(false);
        foreach (var writer in _globalListeners.Values)
            writer.TryComplete();
        _globalListeners.Clear();
    }

    private sealed class GlobalSubscription(BrowserRelaySessionService owner, Guid id, ChannelWriter<BrowserRelayStreamFrame> writer) : IDisposable
    {
        public void Dispose()
        {
            owner._globalListeners.TryRemove(id, out _);
            writer.TryComplete();
        }
    }

    private sealed class TrackedSession : IAsyncDisposable
    {
        private readonly BrowserRelaySessionService _owner;
        private readonly PersistentSession _session;
        private readonly bool _ownedByRelay;
        private readonly SharedApprovalGate _approvals;
        private readonly IExtensionUiSession? _ui;
        private readonly Lock _gate = new();
        private readonly LinkedList<BrowserRelayStreamFrame> _ring = new();
        private readonly Dictionary<Guid, Sub> _subscribers = new();
        private CancellationTokenRegistration _lifetime;
        private long _seq;
        private bool _disposed;

        public TrackedSession(BrowserRelaySessionService owner, PersistentSession session, bool ownedByRelay,
            IBrowserSessionCommands? commands = null)
        {
            _owner = owner;
            Commands = commands;
            Epoch = commands?.Epoch ?? Guid.NewGuid().ToString("N");
            _session = session;
            _ownedByRelay = ownedByRelay;
            _ui = session.Chat as IExtensionUiSession;
            _approvals = _ui is not null ? SharedApprovalRegistry.For(_ui) : throw new InvalidOperationException("会话缺少 IExtensionUiSession。");
            if (commands is not null)
            {
                commands.TimelineChanged += OnTimelineChanged;
                commands.BrowserStateChanged += OnBrowserStateChanged;
            }
            _session.Chat.Event += OnChatEvent;
            _approvals.Requested += OnApprovalRequested;
            _approvals.Decided += OnApprovalDecided;
            if (_ui is not null)
            {
                _ui.ExtensionUiRequestReceived += OnUiRequestReceived;
                _ui.ExtensionUiRequestClosed += OnUiRequestClosed;
            }
            if (Commands is null && _session.Chat is IExecutionModeSession exec)
                exec.ExecutionModeChanged += OnExecutionModeChanged;
        }

        public PersistentSession Session => _session;
        public IBrowserSessionCommands? Commands { get; }
        public string Epoch { get; }
        public SharedApprovalGate Approvals => _approvals;
        public void WatchLifetime(CancellationToken token)
        {
            _lifetime = token.UnsafeRegister(static state =>
            {
                var tracked = (TrackedSession)state!;
                tracked._owner._sessions.TryRemove(new KeyValuePair<string, TrackedSession>(tracked.Session.Session.Id, tracked));
                tracked.Detach();
            }, this);
        }
        private long ReadSequence() { lock (_gate) return _seq; }

        public BrowserSessionView ReadView() =>
            Commands?.ReadBrowserView(ReadSequence) ??
            new(MessageBlockMapper.MapTranscript(Session.History.CurrentBranchMessages, Session.Chat.CurrentModel), ReadSequence());

        public (IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot, ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Sub)
            Subscribe(long? lastSeq)
        {
            var id = Guid.NewGuid();
            var ch = Channel.CreateUnbounded<BrowserRelayStreamFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            List<BrowserRelayStreamFrame> catchup = [];
            var needSnapshot = false;
            var sub = new Sub(this, id, ch.Writer, Commands?.SubscribeBrowser());
            int count;
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _subscribers[id] = sub;
                    count = _subscribers.Count;
                    var minSeq = _ring.First?.Value.Seq ?? (_seq + 1);
                    if (lastSeq is { } seq && seq > 0 && seq <= _seq && seq >= minSeq - 1)
                        catchup = _ring.Where(f => f.Seq > seq).ToList();
                    else needSnapshot = true;
                }
                _owner.SubscriberCountChangedObserver?.Invoke(_session.Session.Id, count);
                return (catchup, needSnapshot, ch.Reader, sub);
            }
            catch
            {
                // 释放订阅会回到宿主锁，不能持有网关锁。
                sub.Dispose();
                throw;
            }
        }

        // 宿主在锁内推送与桌面一致的状态，包括其他客户端改名、切换模型和结束维护。
        private void OnBrowserStateChanged(HostSessionState state) => Emit("status", new
        {
            sessionId = _session.Session.Id,
            name = state.Title,
            activity = state.Activity.ToString(),
            connection = state.Connection.ToString(),
            model = state.Model,
            thinkingLevel = state.ThinkingLevel,
            executionMode = state.ExecutionMode,
            canSend = state.CanSend,
            canStop = state.CanStop,
            queuedCount = state.QueuedCount,
            queuedTexts = state.Queue.Select(item => item.Text).ToArray()
        });

        public void PublishStatus()
        {
            if (Commands is not null) return; // 仅独立网关需要从聊天对象合成状态。
            Emit("status", new
            {
                sessionId = _session.Session.Id,
                activity = _session.Chat.Activity.ToString(),
                connection = _session.Chat.Connection.ToString(),
                model = _session.Chat.CurrentModel,
                thinkingLevel = (_session.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? "off",
                executionMode = (_session.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual",
                canSend = _session.Chat.CanSend,
                canStop = _session.Chat.CanStop,
                queuedCount = _session.Chat.QueuedCount,
                queuedTexts = (_session.Chat as IQueuedChatSession)?.PendingQueue.QueuedTexts ?? []
            });
        }

        public void PublishSnapshotEvent()
        {
            using var snap = JsonDocument.Parse(_owner.BuildSnapshotJson(this));
            // 序列化期间若已发出更新，通知客户端重读，不能给旧内容盖上新序号。
            lock (_gate)
            {
                if (snap.RootElement.GetProperty("seq").GetInt64() == _seq) Emit("snapshot", snap.RootElement);
                else Emit("history_sync", new { });
            }
        }

        private void OnExecutionModeChanged(string _) => PublishStatus();

        private void OnApprovalRequested(SharedApprovalRequest req)
        {
            if (_owner.ShouldDeliverUiToExtension?.Invoke(_session.Session.Id) == false) return;
            Emit("uiRequest", new
            {
                id = req.ApprovalId,
                rawId = req.ToolCallId,
                method = "confirm",
                toolName = req.ToolName,
                summary = req.Summary,
                allowSession = req.AllowSession,
                payload = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.ArgsJson) ? "{}" : req.ArgsJson).RootElement
            });
            _owner.BroadcastGlobal("uiRequest", new
            {
                sessionId = _session.Session.Id,
                projectId = _session.Project.Id,
                projectName = ProjectName(_session.Project),
                approvalId = req.ApprovalId,
                summary = req.Summary ?? req.ToolName,
                allowSession = req.AllowSession
            });
        }

        private void OnApprovalDecided(SharedApprovalResolution res)
        {
            Emit("uiRequestClosed", new { id = res.ApprovalId, accepted = res.Accepted, approved = res.Approved, source = res.Source, message = res.Message });
            _owner.BroadcastGlobal("uiRequestClosed", new { sessionId = _session.Session.Id, approvalId = res.ApprovalId });
        }

        private void OnUiRequestReceived(ExtensionUiRequest req)
        {
            if (req.Method == "confirm") return; // Handled by SharedApprovalGate
            if (_owner.ShouldDeliverUiToExtension?.Invoke(_session.Session.Id) == false) return;
            Emit("uiRequest", new
            {
                id = $"{req.Generation:N}:{req.Id}",
                rawId = req.Id,
                method = req.Method,
                allowSession = SharedApprovalGate.AllowsSession(req),
                payload = req.Payload
            });
        }

        private void OnUiRequestClosed(ExtensionUiRequest req)
        {
            if (req.Method == "confirm") return;
            Emit("uiRequestClosed", new { id = $"{req.Generation:N}:{req.Id}" });
        }

        // 此回调和 ReadView 中的游标读取都在宿主时间线锁内，只映射事件本身。
        private void OnTimelineChanged(SessionEvent e)
        {
            switch (e)
            {
                case SessionEvent.MessageStarted ms:
                    Emit("messageStarted", new { messageId = ms.MessageId, role = ms.Role == MessageRole.User ? "user" : "assistant", model = ms.Model });
                    break;
                case SessionEvent.BlockStarted bs:
                    Emit("blockStarted", new { messageId = bs.MessageId, contentIndex = bs.ContentIndex, kind = bs.Kind.ToString(), toolCallId = bs.ToolCallId, toolName = bs.ToolName });
                    break;
                case SessionEvent.TextAppended ta:
                    Emit("textDelta", new { messageId = ta.MessageId, contentIndex = ta.ContentIndex, delta = ta.Delta });
                    break;
                case SessionEvent.ThinkingAppended th:
                    Emit("thinkingDelta", new { messageId = th.MessageId, contentIndex = th.ContentIndex, delta = th.Delta });
                    break;
                case SessionEvent.ToolCallAppended tc:
                    Emit("toolDelta", new { messageId = tc.MessageId, contentIndex = tc.ContentIndex, toolCallId = tc.ToolCallId, jsonFragment = tc.JsonFragment });
                    break;
                case SessionEvent.ToolCallStatusChanged st:
                    Emit("toolStatus", new { messageId = st.MessageId, contentIndex = st.ContentIndex, toolCallId = st.ToolCallId, status = st.Status.ToString(), statusText = st.StatusText, durationMs = st.DurationMs });
                    break;
                case SessionEvent.BlockFinished bf:
                    Emit("blockFinished", new
                    {
                        messageId = bf.MessageId,
                        contentIndex = bf.ContentIndex,
                        block = bf.FinalBlock switch
                        {
                            TextBlock t => (object)new { kind = "text", text = t.Text },
                            ThinkingBlock th => new { kind = "thinking", text = th.Text },
                            ToolCallBlock tcb => new { kind = "toolCall", toolCallId = tcb.ToolCallId, toolName = tcb.ToolName, inputJson = tcb.InputJson, status = tcb.Status.ToString(), statusText = tcb.StatusText, output = tcb.Output, isError = tcb.IsErrorOutput, durationMs = tcb.DurationMs },
                            _ => new { kind = "unknown" }
                        }
                    });
                    break;
                case SessionEvent.MessageFinished mf:
                    Emit("messageFinished", new { message = MapChatMessageDto(mf.FinalMessage), usage = mf.CumulativeUsage });
                    break;
            }
        }

        private void OnChatEvent(object? sender, SessionEvent e)
        {
            if (Commands is null) OnTimelineChanged(e);
            switch (e)
            {
                case SessionEvent.ActivityChanged ac:
                    PublishStatus();
                    _owner.BroadcastGlobal("sessionActivity", new { sessionId = _session.Session.Id, projectId = _session.Project.Id, activity = ac.Activity.ToString() });
                    break;
                case SessionEvent.ConnectionChanged:
                    PublishStatus();
                    break;
                case SessionEvent.QueueChanged qc:
                    Emit("queueChanged", new { queuedCount = qc.QueuedCount, queuedTexts = qc.QueuedTexts, steering = qc.Steering });
                    break;
                case SessionEvent.QueueCleared qcl:
                    Emit("queueCleared", new { clearedTexts = qcl.ClearedTexts });
                    break;
                case SessionEvent.TurnSettled ts:
                    Emit("turnSettled", new { outcome = ts.Outcome.ToString(), summary = ts.Summary });
                    _owner.BroadcastGlobal("turnSettled", new { sessionId = _session.Session.Id, projectId = _session.Project.Id, outcome = ts.Outcome.ToString(), summary = ts.Summary });
                    break;
                case SessionEvent.SessionError se:
                    Emit("sessionError", new { kind = se.Kind.ToString(), message = se.Message });
                    break;
            }
        }

        private void Emit(string type, object payload)
        {
            lock (_gate)
            {
                if (_disposed) return;
                var frame = new BrowserRelayStreamFrame(++_seq, type, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow);
                _ring.AddLast(frame);
                while (_ring.Count > RingCapacity) _ring.RemoveFirst();
                foreach (var sub in _subscribers.Values) sub.Writer.TryWrite(frame);
            }
        }

        private bool Detach()
        {
            Sub[] subscriptions;
            lock (_gate)
            {
                if (_disposed) return false;
                _disposed = true;
                subscriptions = _subscribers.Values.ToArray();
                _ring.Clear();
            }
            if (Commands is not null)
            {
                Commands.TimelineChanged -= OnTimelineChanged;
                Commands.BrowserStateChanged -= OnBrowserStateChanged;
            }
            _session.Chat.Event -= OnChatEvent;
            _approvals.Requested -= OnApprovalRequested;
            _approvals.Decided -= OnApprovalDecided;
            if (_ui is not null)
            {
                _ui.ExtensionUiRequestReceived -= OnUiRequestReceived;
                _ui.ExtensionUiRequestClosed -= OnUiRequestClosed;
            }
            if (Commands is null && _session.Chat is IExecutionModeSession exec)
                exec.ExecutionModeChanged -= OnExecutionModeChanged;
            foreach (var sub in subscriptions) sub.Dispose();
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Unregister();
            if (Detach() && _ownedByRelay) await _session.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class Sub(TrackedSession owner, Guid id, ChannelWriter<BrowserRelayStreamFrame> writer, IDisposable? browser) : IDisposable
        {
            public ChannelWriter<BrowserRelayStreamFrame> Writer { get; } = writer;
            private int _done;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) != 0) return;
                int count;
                lock (owner._gate)
                {
                    owner._subscribers.Remove(id);
                    count = owner._subscribers.Count;
                }
                Writer.TryComplete();
                browser?.Dispose();
                owner._owner.SubscriberCountChangedObserver?.Invoke(owner._session.Session.Id, count);
            }
        }
    }
}
