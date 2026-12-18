using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private sealed class TuiSidebarStateProvider(TuiController controller) : ISidebarSessionStateProvider
    {
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public SidebarSessionSnapshot ReadSnapshot() => controller.BuildSidebarSessionSnapshot();

        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSidebarCommand(actionId)) return ValueTask.FromResult("此操作不属于可用的侧栏命令。");
            controller._pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Sidebar(controller._active, actionId));
            controller._wake?.Invoke();
            return ValueTask.FromResult(string.Empty);
        }
    }

    private sealed class TuiSessionHostService(TuiController controller) : ISessionHostService
    {
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public SessionHostSnapshot ReadSnapshot() =>
            (controller._active as IFuiExtensionSession)?.ReadOwnProjectSessions() ?? SessionHostSnapshot.Empty;

        public Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            controller._pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.SessionHostCommand(controller._active, "new", ""));
            controller._wake?.Invoke();
            return Task.FromResult<string?>(null);
        }

        public Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            controller._pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.SessionHostCommand(controller._active, "resume", sessionId));
            controller._wake?.Invoke();
            return Task.CompletedTask;
        }

        public Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            var trimmed = newTitle?.Trim() ?? string.Empty;
            if (trimmed.Length == 0) throw new ArgumentException("会话名称不能为空。", nameof(newTitle));
            if (string.Equals(controller._active.Id, sessionId, StringComparison.Ordinal))
            {
                controller._pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.SessionHostCommand(controller._active, "rename", trimmed));
                controller._wake?.Invoke();
            }
            else if ((controller._active as IFuiExtensionSession)?.HostClient is { } host)
            {
                return host.RenameSessionAsync(sessionId, trimmed, userSet: true, cancellationToken);
            }
            else
            {
                throw new InvalidOperationException("当前会话不支持重命名其他历史会话。");
            }
            return Task.CompletedTask;
        }

        public Task ForkCurrentAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            controller._pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.SessionHostCommand(controller._active, "fork", ""));
            controller._wake?.Invoke();
            return Task.CompletedTask;
        }

        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            if (controller._active is not IFuiExtensionSession extSession)
                throw new InvalidOperationException("当前会话不支持删除历史会话。");
            extSession.DeleteOwnProjectSession(sessionId);
            controller.Dirty = true;
            controller._wake?.Invoke();
            return Task.CompletedTask;
        }
    }

    private IReadOnlyList<FuiSidePanelTab> BuildSidePanelTabs(string? activeId = null)
    {
        var visible = FuiSidePanelCatalog.ResolveVisible(SidebarRegistry, _settings.HiddenSidePanelTabs, activeId);
        var tabs = new FuiSidePanelTab[visible.Count];
        for (var i = 0; i < visible.Count; i++)
        {
            var d = visible[i];
            var badge = ResolveSidePanelBadge(d);
            tabs[i] = new(d.Id, d.Icon, d.Title, d.EffectiveShortTitle, badge);
        }
        return tabs;
    }

    private string? ResolveSidePanelBadge(SidebarPanelDescriptor descriptor)
    {
        if (string.Equals(descriptor.Id, InboxSidebarPanelId, StringComparison.OrdinalIgnoreCase))
            return ResolveInboxSidebarBadge();
        if (descriptor.Source == SidebarPanelSource.LocalExtension &&
            TryFindLocalExtensionPanel(descriptor.Id) is { } local)
        {
            try { return local.Panel.BuildSnapshot().Badge; }
            catch { return null; }
        }
        if (descriptor.Source == SidebarPanelSource.HostExtension &&
            descriptor.ExtensionId?.StartsWith("surface:", StringComparison.OrdinalIgnoreCase) == true)
            return ResolveDynamicSurfaceBadge(descriptor.ExtensionId);
        if (descriptor.Source == SidebarPanelSource.HostExtension &&
            _hostPanelSnapshots.TryGetValue(HostPanelCacheKey(descriptor.ExtensionId, descriptor.Id), out var cached))
            return cached.Badge;
        return null;
    }

    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions, IReadOnlyList<MouseZone[]?>? Zones)
        BuildSidePanelLines(string id, int innerWidth = 28)
    {
        if (string.Equals(id, InboxSidebarPanelId, StringComparison.OrdinalIgnoreCase))
        {
            var (inboxLines, inboxActions, inboxZones) = BuildInboxSidebarLines();
            return (inboxLines, inboxActions, inboxZones);
        }
        var desc = SidebarRegistry.Find(id);
        if (desc is null)
            return ([new("该侧栏面板当前未启用。", Ink.Quiet), new("可在 /extensions 中启用对应侧栏扩展。", Ink.Quiet)],
                [null, "extensions"], null);

        if (string.Equals(desc.Id, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) &&
            _active is IFuiExtensionSession)
        {
            return BuildSessionsSidebarLines(innerWidth);
        }

        var (lines, actions) = BuildExtensionSidePanelLines(desc);
        return (lines, actions, null);
    }

    private (string ExtensionId, ExtensionPanel Panel)? TryFindLocalExtensionPanel(string panelId)
    {
        if (_active is not IFuiExtensionSession extSession) return null;
        foreach (var (extId, panel) in extSession.Extensions.Panels.Entries)
        {
            if (string.Equals(panel.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                return (extId, panel);
        }
        return null;
    }

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildExtensionSidePanelLines(SidebarPanelDescriptor desc)
    {
        if (desc.Source == SidebarPanelSource.LocalExtension &&
            TryFindLocalExtensionPanel(desc.Id) is { } local)
        {
            if (string.Equals(desc.Id, "context", StringComparison.OrdinalIgnoreCase) &&
                (_sidebarContextInfo is null || _sidebarContextDirty ||
                 !string.Equals(_sidebarContextSessionId, _active.Id, StringComparison.Ordinal)))
            {
                RefreshSidebarContext(force: false);
            }
            try
            {
                var snap = local.Panel.BuildSnapshot();
                return RenderDeclarativeSnapshot(local.ExtensionId, local.Panel.PanelId, snap.Metrics, snap.Rows,
                    snap.Lines, snap.Actions.Select(a => (a.Id, a.Label)).ToArray());
            }
            catch (Exception ex)
            {
                return ([new("面板渲染失败：" + ex.GetBaseException().Message, Ink.Error)], [null]);
            }
        }

        if (desc.Source == SidebarPanelSource.HostExtension &&
            desc.ExtensionId?.StartsWith("surface:", StringComparison.OrdinalIgnoreCase) == true)
            return BuildDynamicSurfaceLines(desc);

        if (desc.Source == SidebarPanelSource.HostExtension && !string.IsNullOrWhiteSpace(desc.ExtensionId))
        {
            var key = HostPanelCacheKey(desc.ExtensionId, desc.Id);
            if (_hostPanelSnapshots.TryGetValue(key, out var snap))
            {
                return RenderDeclarativeSnapshot(desc.ExtensionId, desc.Id, snap.Metrics, snap.Rows,
                    snap.Lines, snap.Actions.Select(a => (a.Id, a.Label)).ToArray());
            }
            EnsureHostSidebarSnapshot(desc, force: false);
            return ([new($"正在加载 {desc.Title}…", Ink.Quiet)], [null]);
        }

        return ([new($"面板 {desc.Title} 暂无可用数据源。", Ink.Quiet)], [null]);
    }

    private static (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) RenderDeclarativeSnapshot(
        string extensionId,
        string panelId,
        IReadOnlyList<ExtensionPanelMetric> metrics,
        IReadOnlyList<string> rows,
        IReadOnlyList<SidebarPanelLine>? richLines,
        IReadOnlyList<(string Id, string Label)> panelActions)
    {
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }

        if (richLines is { Count: > 0 })
        {
            foreach (var line in richLines)
            {
                var action = line.ActionId;
                if (!string.IsNullOrEmpty(action) &&
                    panelActions.Any(a => string.Equals(a.Id, action, StringComparison.OrdinalIgnoreCase)))
                {
                    action = $"{ExtensionPanelActionPrefix}{extensionId}|{panelId}|{action}";
                }
                Add(new(line.Text, MapTone(line.Tone)), action);
            }
            return (lines, actions);
        }

        if (metrics.Count > 0)
        {
            Add(new("状态", Ink.Header));
            foreach (var metric in metrics)
                Add(new($"{metric.Label}：{metric.Value}", Ink.Plain));
        }

        if (rows.Count > 0)
        {
            if (lines.Count > 0) Add(new(""));
            Add(new($"记录 ({rows.Count})", Ink.Header));
            foreach (var row in rows.Take(40))
                Add(new(TerminalText.SingleLine(row), Ink.Plain));
        }

        if (panelActions.Count > 0)
        {
            if (lines.Count > 0) Add(new(""));
            Add(new("操作", Ink.Header));
            foreach (var (actionId, label) in panelActions)
                Add(new($"▸ {label}", Ink.Info), $"{ExtensionPanelActionPrefix}{extensionId}|{panelId}|{actionId}");
        }

        if (lines.Count == 0)
            Add(new("暂无数据", Ink.Quiet));

        Add(new(""));
        Add(new("↻ 刷新 (按 r)", Ink.Quiet), "refresh");
        return (lines, actions);
    }

    private static Ink MapTone(SidebarPanelTone tone) => tone switch
    {
        SidebarPanelTone.Quiet => Ink.Quiet,
        SidebarPanelTone.Header => Ink.Header,
        SidebarPanelTone.Info => Ink.Info,
        SidebarPanelTone.Success => Ink.ToolSuccess,
        SidebarPanelTone.Warning => Ink.ToolWarn,
        SidebarPanelTone.Error => Ink.Error,
        SidebarPanelTone.Accent => Ink.Assistant,
        _ => Ink.Plain,
    };

    private static string HostPanelCacheKey(string? extensionId, string panelId) =>
        (extensionId ?? "") + "|" + panelId;

    private void EnsureHostSidebarSnapshot(SidebarPanelDescriptor desc, bool force)
    {
        if (_active is not IFuiExtensionSession { HostClient: { } host } || string.IsNullOrWhiteSpace(desc.ExtensionId))
            return;
        var extId = desc.ExtensionId;
        var key = HostPanelCacheKey(extId, desc.Id);
        if (!force && _hostPanelSnapshots.ContainsKey(key)) return;
        if (_hostPanelFetches.TryGetValue(key, out var existing) && !existing.IsCompleted) return;

        var task = Task.Run(async () =>
        {
            try
            {
                var client = new RemoteHostClient(host.Options with { StartHost = false });
                var snapshots = await client.ExtensionPanelsAsync(extId, token).ConfigureAwait(false);
                foreach (var snap in snapshots)
                    _hostPanelSnapshots[HostPanelCacheKey(extId, snap.PanelId)] = snap;
                Dirty = true;
                _wake?.Invoke();
            }
            catch
            {
                // 保持离线韧性
            }
        }, token);
        _hostPanelFetches[key] = task;
    }

    internal static bool IsSidebarCommand(string actionId) =>
        actionId is "doctor" or "update-check" or "context-refresh" or "compact" or "plan" or "jobs";

    private void RunExtensionSidebarAction(string extensionId, string panelId, string actionId)
    {
        if (_active is not IFuiExtensionSession extSession) return;
        // 这些动作需要操作当前窗口，不能在扩展或无窗口宿主的后台线程执行。
        if (IsSidebarCommand(actionId) && SidebarRegistry.Find(panelId)?.ExtensionId == extensionId)
        {
            ActivateSidebarBodyAction(actionId);
            return;
        }
        if (TryFindLocalExtensionPanel(panelId) is { } local &&
            string.Equals(local.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase))
        {
            var action = local.Panel.BuildSnapshot().Actions
                .FirstOrDefault(a => string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
            if (action is null) return;
            _status = $"正在执行 {action.Label}…";
            Dirty = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    var output = await action.ExecuteAsync(token).ConfigureAwait(false);
                    _status = string.IsNullOrWhiteSpace(output) ? $"{action.Label} · 已完成" : TerminalText.SingleLine(output);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _status = $"{action.Label} 失败：{ex.GetBaseException().Message}";
                }
                Dirty = true;
                _wake?.Invoke();
            }, token);
            return;
        }

        if (extSession.HostClient is { } host)
        {
            _status = "正在执行扩展操作…";
            Dirty = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    var client = new RemoteHostClient(host.Options with { StartHost = false });
                    var output = await client.RunExtensionPanelActionAsync(extensionId, panelId, actionId, token).ConfigureAwait(false);
                    var refreshed = await client.ExtensionPanelsAsync(extensionId, token).ConfigureAwait(false);
                    foreach (var snap in refreshed)
                        _hostPanelSnapshots[HostPanelCacheKey(extensionId, snap.PanelId)] = snap;
                    _status = string.IsNullOrWhiteSpace(output) ? "已完成" : TerminalText.SingleLine(output);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _status = "操作失败：" + ex.GetBaseException().Message;
                }
                Dirty = true;
                _wake?.Invoke();
            }, token);
        }
    }

    private SidebarSessionSnapshot BuildSidebarSessionSnapshot()
    {
        var status = _active as IFuiStatusProvider;
        var mode = status?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode ?? "未知";
        var info = _sidebarContextInfo is not null &&
            string.Equals(_sidebarContextInfo.Id, _active.Id, StringComparison.Ordinal)
            ? _sidebarContextInfo
            : null;
        var stats = FuiStats.From(_lines, _attachments, CurrentExecutionMode);

        var realUserTurns = 0;
        var historyImageCount = 0;
        Dictionary<string, int>? toolCounts = null;
        foreach (var line in _lines)
        {
            if (TerminalLayout.IsTimelineUserPrompt(line.Kind, line.Text, line.Images is { Count: > 0 }))
                realUserTurns++;
            if (line.Images is { Count: > 0 } imgs)
                historyImageCount += imgs.Count;
            if (line.Kind == "tool" && line.Tool is { Name.Length: > 0 } toolSnap)
            {
                toolCounts ??= new(StringComparer.OrdinalIgnoreCase);
                toolCounts[toolSnap.Name] = toolCounts.GetValueOrDefault(toolSnap.Name) + 1;
            }
        }
        var topTools = toolCounts is { Count: > 0 }
            ? toolCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .Select(kv => new SidebarToolCount(kv.Key, kv.Value))
                .ToArray()
            : [];

        var usageSource = info?.Usage ?? status?.LiveUsage;
        SidebarUsageSnapshot? usage = usageSource is not null
            ? new(usageSource.Input, usageSource.Output, usageSource.Total, usageSource.CacheRead, usageSource.CacheWrite, status?.UsageSummary)
            : (!string.IsNullOrWhiteSpace(status?.UsageSummary) ? new(null, null, null, null, null, status.UsageSummary) : null);

        var plan = CurrentPlan;
        var planItems = plan.HasItems
            ? plan.Items.Select(item => new SidebarPlanItem(
                item.Number,
                item.Title,
                item.State switch
                {
                    FuiPlanItemState.Completed => SidebarPlanItemState.Completed,
                    FuiPlanItemState.InProgress => SidebarPlanItemState.InProgress,
                    _ => SidebarPlanItemState.Pending,
                })).ToArray()
            : [];

        var bgCmds = _backgroundCommands.Select(b => new SidebarBackgroundCommand(b.Command)).ToArray();
        var workspace = CurrentWorkspaceStatus();
        int activeExt = 0, totalExt = 0, failedExt = 0;
        if (_active is IFuiExtensionSession extSession)
        {
            var extList = FuiExtensionsWorkbench.Statuses(extSession).ToList();
            totalExt = extList.Count;
            activeExt = extList.Count(e => e.Phase == ExtensionPhase.Active);
            failedExt = extList.Count(e => e.Phase == ExtensionPhase.Failed) + extSession.Extensions.Catalog.Errors.Count;
        }

        return new SidebarSessionSnapshot
        {
            SessionId = _active.Id,
            SessionTitle = CurrentSessionTitle,
            ProjectPath = _active.Project,
            Model = _active.Model,
            ThinkingLevel = string.IsNullOrWhiteSpace(status?.ThinkingLevel) ? null : FuiThinkingLevels.ChineseLabel(status.ThinkingLevel),
            ExecutionMode = FuiPermissionModes.Label(mode),
            IsBusy = _busy,
            StatusText = _status,
            ContextTokens = CurrentContextTokens(),
            ContextWindow = CurrentContextWindow(),
            ContextWindowSource = info?.ContextWindowSource,
            ContextWindowUnknownReason = info?.ContextWindowUnknownReason,
            CompactionThreshold = CurrentCompactionThreshold(),
            ContextSampling = _sidebarContextTask is { IsCompleted: false },
            Round = info?.Round,
            Usage = usage,
            LiveTokensPerSecond = _tokenSpeed.LiveTokensPerSecond,
            PeakTokensPerSecond = _tokenSpeed.PeakTokensPerSecond,
            LastTurnTokensPerSecond = _tokenSpeed.LastTurnTokensPerSecond,
            UserTurns = realUserTurns,
            UserMessages = stats.User,
            AssistantMessages = stats.Assistant,
            ThinkingBlocks = stats.Thinking,
            ToolCalls = stats.Tools,
            Errors = stats.Errors,
            TopTools = topTools,
            ImageCount = Math.Max(historyImageCount, info?.Attachments ?? 0),
            HistoryPartial = info?.HistoryPartial == true,
            QueuedItems = _queuedEntries.Select(q => new SidebarQueuedItem(q.Text, q.Steering)).ToArray(),
            ExternalQueuedCount = status?.QueuedCount ?? 0,
            RecoverableQueueCount = info?.RecoverableQueue?.Count ?? 0,
            Attachments = _attachments.Select(a => new SidebarAttachmentItem(a.Path, a.MimeType, a.ByteCount)).ToArray(),
            PlanItems = planItems,
            PlanNotes = plan.Notes,
            BackgroundCommands = bgCmds,
            BuildLabel = CurrentBuildLabel(),
            LatestBuildLabel = LatestBuildLabel(),
            UpdateAvailable = _versionSnapshot?.UpdateAvailable == true || _versionSnapshot?.PendingLocalVersion is not null,
            TerminalLabel = FuiDoctor.ShortTerminalLabel(_terminal, TerminalState()),
            ShellLabel = CurrentShellLabel(),
            WorkspaceLabel = workspace.SidebarLabel,
            WorkspaceIsReFS = workspace.IsReFS,
            ActiveExtensionCount = activeExt,
            TotalExtensionCount = totalExt,
            FailedExtensionCount = failedExt,
            SettingsLoadIssue = _settingsStore.LoadIssue,
            CanInspectContext = _active is IFuiSessionInspector,
            WaitingForApproval = _approvals.Count > 0,
            Failed = _status.Contains("失败", StringComparison.Ordinal),
        };
    }

    private static string FormatCompactTokens(long value) => FuiToolStatusCatalog.FormatTokens(value);
}
