using FuFuCode.App.Abstractions;

namespace FuFuCode.Daemon;

internal sealed partial class HubSession
{
    private readonly HashSet<(string Message, string Call)> _teamTools = [];
    private string? _teamPhase;
    private bool _activityObserved;

    internal string? TeamActivity(bool observe)
    {
        lock (_gate)
        {
            if (_closed) return null;
            _activityObserved |= observe;
            return _teamPhase;
        }
    }

    // The UI gets phase names only, never arguments, status text, assistant text or reasoning.
    // No stream deltas, filesystem I/O, model calls or team journal lock on this path.
    private void TrackActivityLocked(SessionEvent e)
    {
        string? next;
        switch (e)
        {
            case SessionEvent.ActivityChanged changed:
                if (changed.Activity == SessionActivity.Idle) _teamTools.Clear();
                next = changed.Activity switch
                {
                    SessionActivity.Running => _teamTools.Count > 0 ? "执行工具" : "请求模型",
                    SessionActivity.Retrying => "重试请求",
                    SessionActivity.Compacting => "压缩上下文",
                    SessionActivity.Cancelling => "正在停止",
                    _ => null
                };
                break;
            case SessionEvent.ToolCallStatusChanged tool:
                var key = (tool.MessageId, tool.ToolCallId);
                if (tool.Status == ToolCallStatus.Running) _teamTools.Add(key);
                else if (!_teamTools.Remove(key)) return;
                next = _teamTools.Count > 0 ? "执行工具" : "处理工具结果";
                break;
            case SessionEvent.BlockStarted block when _teamTools.Count == 0:
                next = block.Kind switch
                {
                    MessageBlockKind.Thinking => "模型推理",
                    MessageBlockKind.ToolCall => "准备工具调用",
                    _ => "生成回复"
                };
                break;
            case SessionEvent.TurnSettled:
                _teamTools.Clear();
                next = null;
                break;
            default: return;
        }
        if (next == _teamPhase) return;
        _teamPhase = next;
        if (_activityObserved) _services.Teams?.NotifyTeamWatch();
    }
}
