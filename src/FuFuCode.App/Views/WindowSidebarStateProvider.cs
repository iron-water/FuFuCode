using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Views;

/// <summary>窗口绑定只在 UI 线程操作。面板可在工作线程读取同一份惰性、不可变快照。</summary>
internal sealed class WindowSidebarStateProvider(IMainWindowShell shell) : ISidebarSessionStateProvider, IDisposable
{
    private volatile Lazy<SidebarSessionSnapshot> _snapshot = new(() => SidebarSessionSnapshot.Empty);
    private readonly TokenSpeedTracker _tokenSpeed = new();
    private RemoteAppSession? _session;
    private InputViewModel? _input;
    private HostInspection? _inspection;
    private CancellationTokenSource? _lifetime;
    private Task<string>? _sampling;
    private long? _lastOutputTokens;
    private long _lastDeltaUiTicks;
    private int _queued;
    private bool _disposed;
    public event Action? Changed;
    public SidebarSessionSnapshot ReadSnapshot() => _snapshot.Value;

    public void RaiseChanged(bool settled = false)
    {
        if (_disposed) return;
        var host = shell.Host is { HasLiveSession: true } current ? current : null;
        var session = host?.Current;
        var vm = shell.ViewModel;
        var switched = !ReferenceEquals(_session, session) || !ReferenceEquals(vm?.Input, _input);
        if (switched)
        {
            Unbind();
            _tokenSpeed.Reset();
            _lastOutputTokens = null;
            _lastDeltaUiTicks = 0;
            _session = session;
            _input = vm?.Input;
            if (_input is not null) _input.Attachments.CollectionChanged += OnAttachmentsChanged;
            if (session is not null)
            {
                _lifetime = CancellationTokenSource.CreateLinkedTokenSource(shell.BootstrapCts.Token);
                session.Chat.StateChanged += OnStateChanged;
                session.Chat.Event += OnSessionEvent;
            }
        }
        Publish(host);
        if ((switched || settled) && session is not null) _ = SampleAsync();
    }

    private static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void OnAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs args) => QueueRefresh();
    private void OnStateChanged(HostSessionState state) => QueueRefresh();

    private void OnSessionEvent(object? sender, SessionEvent e)
    {
        if (_disposed) return;
        switch (e)
        {
            case SessionEvent.MessageStarted started when started.Role == MessageRole.Assistant:
                _tokenSpeed.BeginTurn(NowSeconds(), _lastOutputTokens);
                QueueRefresh();
                break;
            case SessionEvent.TextAppended text:
                _tokenSpeed.RecordDelta(text.Delta, NowSeconds());
                QueueThrottledRefresh();
                break;
            case SessionEvent.ThinkingAppended thinking:
                _tokenSpeed.RecordDelta(thinking.Delta, NowSeconds());
                QueueThrottledRefresh();
                break;
            case SessionEvent.MessageFinished finished when finished.FinalMessage.Role == MessageRole.Assistant:
                if (finished.CumulativeUsage?.OutputTokens is { } outTok)
                    _lastOutputTokens = outTok;
                QueueRefresh();
                break;
            case SessionEvent.TurnSettled:
                _tokenSpeed.CompleteTurn(NowSeconds(), _lastOutputTokens);
                QueueRefresh();
                break;
            case SessionEvent.SessionError:
            case SessionEvent.ActivityChanged:
                QueueRefresh();
                break;
        }
    }

    private void QueueThrottledRefresh()
    {
        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastDeltaUiTicks);
        if (now - prev < 150) return;
        if (Interlocked.CompareExchange(ref _lastDeltaUiTicks, now, prev) != prev) return;
        QueueRefresh();
    }
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (!_disposed && !shell.IsClosed) RaiseChanged();
        }, DispatcherPriority.Background);
    }

    private void Publish(RealSessionHost? host)
    {
        var vm = shell.ViewModel;
        var session = _session;
        var state = session?.Remote.State;
        var inspection = _inspection;
        var extensions = shell.ExtensionHostState?.ListExtensions() ?? [];
        var outcomeText = vm?.StatusBar.OutcomeText;
        var branchLabel = shell.Commands.BranchLabel;
        var branchName = string.IsNullOrWhiteSpace(branchLabel) ? null : branchLabel.Replace("Git：", "");
        var view = new SidebarSessionSnapshot
        {
            SessionId = session?.Session.Id ?? string.Empty,
            SessionTitle = vm?.Conversation.Title ?? session?.Session.Name,
            ProjectPath = host?.ProjectPath ?? shell.Options.ProjectPath ?? Environment.CurrentDirectory,
            Model = host?.Chat.CurrentModel ?? vm?.Settings.SelectedModel?.Value,
            ExecutionMode = vm?.Input.ExecutionMode ?? "未知",
            IsBusy = vm?.Input.IsTurnActive == true,
            StatusText = vm?.StatusBar.ActivityText ?? "空闲",
            OutcomeText = outcomeText,
            Failed = outcomeText?.Contains("失败", StringComparison.Ordinal) == true,
            WaitingForApproval = vm?.StatusBar.IsApprovalVisible == true &&
                                 (vm.StatusBar.ActivityText.Contains("等待", StringComparison.Ordinal) ||
                                  vm.StatusBar.ActivityText.Contains("审批", StringComparison.Ordinal)),
            BranchName = branchName,
            BackendId = vm?.CurrentBackendId,
            BackendName = vm?.CurrentBackendName,
            Usage = vm?.StatusBar is { HasUsage: true } status ? new(null, null, null, null, null, status.UsageText) : null,
            LiveTokensPerSecond = _tokenSpeed.LiveTokensPerSecond,
            PeakTokensPerSecond = _tokenSpeed.PeakTokensPerSecond,
            LastTurnTokensPerSecond = _tokenSpeed.LastTurnTokensPerSecond,
            ContextSampling = _sampling is { IsCompleted: false },
            Attachments = _input?.Attachments.Select(a => new SidebarAttachmentItem(a.Path, a.Image?.MimeType, a.ByteCount)).ToArray() ?? [],
            ActiveExtensionCount = extensions.Count(e => e.IsActive),
            TotalExtensionCount = extensions.Count,
            FailedExtensionCount = extensions.Count(e => !string.IsNullOrWhiteSpace(e.Error)),
            BuildLabel = vm?.Settings.CurrentBuildText,
            LatestBuildLabel = vm?.Settings.UpdateManifest?.Version,
            UpdateAvailable = vm?.Settings.HasUpdateAvailable == true,
            ShellLabel = vm?.Settings.Advanced.EffectiveShellText,
            SettingsLoadIssue = host?.Manager.Settings.LastLoadError,
        };
        _snapshot = new(() => session is null || state is null || host is null ? view :
            SidebarProjection.Project(view, state, inspection, LiveSessionPool.Snapshot(host.Manager, session).Messages));
        Changed?.Invoke();
    }

    private Task<string> SampleAsync()
    {
        if (_session is null || _lifetime is null) return Task.FromResult("当前没有可采样的对话。");
        if (_sampling is { IsCompleted: false }) return _sampling;
        _sampling = InspectAsync(_session, _lifetime.Token);
        QueueRefresh();
        return _sampling;
    }

    private async Task<string> InspectAsync(RemoteAppSession session, CancellationToken token)
    {
        try
        {
            var result = await session.Remote.InspectAsync(token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(session, _session)) return "对话已切换。";
            _inspection = result;
            return "已刷新上下文采样。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return "采样已取消。"; }
        catch (Exception error) { return "上下文采样失败：" + error.GetBaseException().Message; }
        finally { if (!token.IsCancellationRequested) QueueRefresh(); }
    }

    public async ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(actionId)) return "缺少侧栏操作。";
        return await Dispatcher.UIThread.InvokeAsync(() => ExecuteOnUiAsync(actionId.Trim(), cancellationToken));
    }

    private async Task<string> ExecuteOnUiAsync(string actionId, CancellationToken token)
    {
        if (_disposed || shell.IsClosed) return "窗口已关闭。";
        token.ThrowIfCancellationRequested();
        if (actionId.StartsWith("diff:", StringComparison.OrdinalIgnoreCase))
        {
            if (shell.ExtensionHostState?.ChangesViewerService is not { } changes) return "变更查看扩展未启用。";
            await changes.ShowTurnChangesAsync(actionId[5..]);
            return "已定位变更：" + actionId[5..];
        }
        var id = actionId.ToLowerInvariant();
        switch (id)
        {
            case "context-refresh": return await SampleAsync().WaitAsync(token);
            case "compact":
                if (_session is not { } current || _lifetime is null) return "需要打开真实对话才能压缩上下文。";
                if (current.Remote.State.Busy) return "当前回合进行中，请在结束后压缩。";
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token))
                {
                    var result = await current.Remote.CompactAsync(false, linked.Token);
                    if (ReferenceEquals(current, _session)) _ = SampleAsync();
                    return result;
                }
            case "update-check":
                if (shell.ViewModel is not { } vm) return "设置尚未就绪。";
                if (!vm.Settings.IsReleaseBuild) return "本地开发构建不检查发布更新。";
                await vm.Settings.CheckForUpdatesAsync();
                QueueRefresh();
                return vm.Settings.UpdateStatusText;
            case "plan": case "jobs": case "context": case "stats": case "queue": case "usage":
                var (title, detail) = Describe(id, ReadSnapshot());
                await shell.ShowTextAsync(title, detail);
                return string.Empty;
            case "mode": case "model": case "attach": case "detach": case "rename": case "transcript":
                await shell.NavigateWorkspaceAsync(AppPage.Chat);
                if (shell.ViewModel?.IsChatPage != true) return "请先返回对话。";
                if (id is not ("rename" or "transcript")) return shell.ChatPage.OpenComposerControl(id);
                break;
        }
        var target = id switch
        {
            "doctor" => "help.troubleshoot", "resume" => "commands", "transcript" => "session.search",
            "rename" => "session.rename",
            "open-context" => "commands",
            "open-topology" => "topology",
            _ => actionId,
        };
        if (id == "open-context" && shell.CanOpenDockPage("context"))
        {
            shell.OpenDockPage("context", DockZone.Right);
            return string.Empty;
        }
        var execution = await shell.Actions.ExecuteAsync(target);
        return execution.Executed ? string.Empty : execution.Reason ?? "该操作当前不可用。";
    }

    internal static (string Title, string Text) Describe(string id, SidebarSessionSnapshot data) => id switch
    {
        "jobs" => ("后台命令", data.BackgroundCommands.Count == 0 ? "无运行中的后台命令。" :
            string.Join("\n", data.BackgroundCommands.Select(c => c.Command))),
        "plan" => ("执行计划", data.PlanItems.Count == 0 ? "当前没有执行计划。" :
            string.Join("\n", data.PlanItems.Select(p => $"{p.Number}. {p.Title} · {p.State}")) +
                (string.IsNullOrWhiteSpace(data.PlanNotes) ? "" : "\n备注：" + data.PlanNotes)),
        "queue" => ("待发送队列", string.Join("\n", data.QueuedItems.Select(q => (q.Steering ? "插入：" : "排队：") + q.Text)) +
            $"\n可恢复：{data.RecoverableQueueCount}"),
        "stats" => ("对话统计", $"用户：{data.UserMessages} · 助手：{data.AssistantMessages} · 工具：{data.ToolCalls} · 错误：{data.Errors}"),
        "usage" => ("会话用量", $"输入：{data.Usage?.Input} · 输出：{data.Usage?.Output} · 总计：{data.Usage?.Total}\n{data.Usage?.Summary}"),
        _ => ("上下文", $"已用：{data.ContextTokens?.ToString() ?? "未知"} / {data.ContextWindow?.ToString() ?? "未知"}\n" +
            (data.ContextWindowSource ?? data.ContextWindowUnknownReason) + "\n" +
            string.Join("\n", data.Round?.Request?.Parts.Select(part => $"{part.Name}：{part.Tokens}") ?? [])),
    };

    private void Unbind()
    {
        if (_input is not null) _input.Attachments.CollectionChanged -= OnAttachmentsChanged;
        if (_session is not null)
        {
            _session.Chat.StateChanged -= OnStateChanged;
            _session.Chat.Event -= OnSessionEvent;
        }
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _session = null;
        _input = null;
        _inspection = null;
        _sampling = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Unbind();
    }
}
