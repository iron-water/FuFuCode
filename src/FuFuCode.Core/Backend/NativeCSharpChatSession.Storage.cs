using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Diagnostics;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    internal void ConfigureSharedTurnLock(string? sessionDirectory, string clientName = "fumo")
    {
        _turnLockDirectory = sessionDirectory;
        if (!string.IsNullOrWhiteSpace(clientName)) _turnLockClientName = clientName;
    }

    internal void SyncDiskWatermark()
    {
        if (string.IsNullOrEmpty(_persistFilePath)) return;
        lock (_persistGate)
        {
            try
            {
                var info = new FileInfo(_persistFilePath);
                if (info.Exists)
                {
                    _lastDiskWriteUtc = info.LastWriteTimeUtc;
                    _lastDiskLength = info.Length;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Shared session live sync: when idle, checks whether another client (App or FUI) has updated
    /// the persisted FUMO session file and hot-reloads messages, model, thinking level, and execution mode.
    /// </summary>
    public bool TrySyncFromDiskIfNewer(out IReadOnlyList<PureAgentMessage>? updatedMessages)
    {
        updatedMessages = null;
        if (string.IsNullOrEmpty(_persistFilePath)) return false;
        lock (_gate)
        {
            if (_disposed) return false;
        }
        lock (_persistGate)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(_persistFilePath);
                if (!info.Exists) return false;
                if (info.LastWriteTimeUtc == _lastDiskWriteUtc && info.Length == _lastDiskLength)
                    return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }

            if (_engine is not PureCSharpAgentEngine kernel) return false;
            kernel.Events.Refresh();
            kernel.RefreshView();
            _stablePrompt = kernel.GetState().History?.FirstOrDefault(m => m.Role == PureAgentRole.System)?.Content;
            // 恢复的历史里已经带着各段落内容，_contextSections 却是空的。
            // 不武装的话，首轮会把技能/MCP/团队成员/工作区全当成“新增”重复注入一遍。
            _contextNotesArmed = false;
            RestoreSelection(kernel.Events.LastSelection);
            _lastDiskWriteUtc = info.LastWriteTimeUtc;
            _lastDiskLength = info.Length;
            updatedMessages = GetHistoryMessages();
            return true;
        }
    }

    /// <summary>
    /// 从持久化历史恢复引擎上下文。桌面时间线由 <see cref="PersistentSessionManager"/> 生成的
    /// SessionHistory 回放，这里不再发出重复事件（恢复发生在 UI 订阅之前）。
    /// </summary>
    public void RestoreHistory(IReadOnlyList<PureAgentMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        _engine.RestoreHistory(messages);
    }

    /// <summary>当前引擎中的完整历史快照（用于会话条目查询与分叉）。</summary>
    public IReadOnlyList<PureAgentMessage> GetHistoryMessages() => _engine is PureCSharpAgentEngine kernel
        ? ContextRenderer.Transcript(kernel.Events.Read()) : _engine.GetState().History ?? [];
    public WorkspaceTimeline? WorkspaceTimeline => (_engine as PureCSharpAgentEngine)?.Workspace as WorkspaceTimeline;
    public async Task<IReadOnlyList<PureAgentMessage>> ReplayAsync(long through, CancellationToken ct)
    {
        if (Activity != SessionActivity.Idle) throw new InvalidOperationException("运行中不能还原工作区。");
        var entries = KernelEvents.ReadFull().TakeWhile(e => e.Sequence <= through).ToArray();
        if (entries.LastOrDefault() is not { Checkpoint: { } id } last || last.Sequence != through || WorkspaceTimeline?.CheckpointHistory is not { } history)
            throw new InvalidOperationException("该事件没有可还原的工作区检查点。");
        await history.RestoreAsync(id, ct).ConfigureAwait(false);
        KernelEvents.Append(new("replayed", Detail: through.ToString()) { Checkpoint = id });
        return new ContextRenderer().Render(entries);
    }

    private void ReplayMessage(MessageRole role, string text)
    {
        var id = Guid.NewGuid().ToString("N");
        Emit(new SessionEvent.MessageStarted(id, role, role == MessageRole.Assistant ? CurrentModel : null, 1));
        Emit(new SessionEvent.BlockStarted(id, 0, MessageBlockKind.Text, null, null));
        Emit(new SessionEvent.TextAppended(id, 0, text));
        Emit(new SessionEvent.BlockFinished(id, 0, new TextBlock(text)));
        Emit(new SessionEvent.MessageFinished(id, new ChatMessage(id, role, null, [new TextBlock(text)], null, true), null));
    }

    // 订阅者异常不应被模型客户端当作运输错误，更不能打断工具或阻止其他订阅者收到终态。
    // 派发前复制订阅者列表，避免在回调期间持有会话锁。
    private void Emit(SessionEvent value)
    {
        EventHandler<SessionEvent>? handlers;
        lock (_gate) handlers = Event;
        if (handlers is null) return;

        foreach (EventHandler<SessionEvent> handler in handlers.GetInvocationList())
        {
            try { handler(this, value); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("Native session subscriber: {0}", error); }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task turn;
        CancellationTokenSource? cts;
        string[] cleared;
        lock (_gate)
        {
            if (_disposed) return;
            turn = _activeTurn;
            _stopRequested = true;
            cleared = _steerQueue.Concat(_queue).Select(entry => entry.Text).ToArray();
            _queue.Clear();
            _steerQueue.Clear();
            cts = _activeCts;
            if (cts is not null && _activity != SessionActivity.Cancelling)
                _activity = SessionActivity.Cancelling;
            var oldBg = _backgroundToolsCts;
            _backgroundToolsCts = new CancellationTokenSource();
            _retiredBackgroundCts.Add(oldBg);
            try { oldBg.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (cleared.Length > 0)
        {
            Emit(new SessionEvent.QueueCleared(cleared));
            Emit(new SessionEvent.QueueChanged(0, []));
        }
        if (cts is not null)
        {
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Cancelling));
            // The owning turn can finish and dispose its CTS after we release _gate.
            // In that case cancellation is already unnecessary; still await the captured task.
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        await DrainDetachedTasksAsync(cancellationToken).ConfigureAwait(false);
        List<CancellationTokenSource>? retiredBg = null;
        lock (_gate)
        {
            if (_detachedTasks.Count == 0 && _retiredBackgroundCts.Count > 0)
            {
                retiredBg = [.. _retiredBackgroundCts];
                _retiredBackgroundCts.Clear();
            }
        }
        if (retiredBg is not null)
        {
            foreach (var bg in retiredBg)
                bg.Dispose();
        }
    }

    private async Task DrainDetachedTasksAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] pending;
            lock (_gate)
            {
                if (_detachedTasks.Count == 0) return;
                pending = [.. _detachedTasks.Values];
            }
            await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal void RegisterDisposeAction(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            if (_disposed)
            {
                action();
                return;
            }
            _onDispose += action;
        }
    }

    public void Dispose()
    {
        Action? onDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            onDispose = _onDispose;
            _onDispose = null;
            _activeCts?.Cancel();
            try { _backgroundToolsCts.Cancel(); } catch (ObjectDisposedException) { }
            foreach (var retiredBg in _retiredBackgroundCts)
            {
                try { retiredBg.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        try { onDispose?.Invoke(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task turn;
        lock (_gate) turn = _activeTurn;
        await turn.ConfigureAwait(false);
        await DrainDetachedTasksAsync(CancellationToken.None).ConfigureAwait(false);
        if (_scripts is not null) await _scripts.DisposeAsync().ConfigureAwait(false);
        if (_mcp is not null)
            await _mcp.DisposeAsync().ConfigureAwait(false);
        // 回合与后台任务均已结束再释放模型客户端与 CTS，避免关闭中途拆掉连接池或仍在链接的令牌。
        var owned = Interlocked.Exchange(ref _ownedResource, null);
        owned?.Dispose();
        List<IDisposable> retired;
        List<CancellationTokenSource> retiredBg;
        CancellationTokenSource activeBg;
        lock (_gate)
        {
            retired = [.. _retiredResources];
            _retiredResources.Clear();
            retiredBg = [.. _retiredBackgroundCts];
            _retiredBackgroundCts.Clear();
            activeBg = _backgroundToolsCts;
        }
        foreach (var resource in retired) resource.Dispose();
        foreach (var bg in retiredBg) bg.Dispose();
        activeBg.Dispose();
    }
}
