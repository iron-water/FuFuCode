using FuFuCode.App.Abstractions;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    // 这里只记唤醒候选。正文、来源、跨重启去重和实际消费均由内核日志持有。
    private readonly Dictionary<string, long> _inboundWakes = new(StringComparer.Ordinal);

    /// <summary>先持久接收，返回是否需要宿主为一次空闲唤醒申请槽位。</summary>
    public bool ReceiveInbound(KernelInbound input)
    {
        ArgumentNullException.ThrowIfNull(input);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_engine is not PureCSharpAgentEngine engine) throw new NotSupportedException("当前引擎不支持 inbound。");
            var log = engine.Events;
            var receipt = log.DeliverInbound(input);
            // 重投以第一次落盘的投递方式为准，不能把 passive 改成 wake。
            if (receipt.Inbound!.Delivery == InboundDelivery.Passive ||
                log.Read(receipt.Sequence).Any(e => e.ConsumedInboundId == input.Id)) return false;
            _inboundWakes[input.Id] = receipt.Sequence;
            if (log.IsBlocked) return false;
            if (_activity == SessionActivity.Idle) return true;
            if (receipt.Inbound.Delivery is InboundDelivery.Steer or InboundDelivery.Reply &&
                _pendingApprovals.Count == 0 && _pendingInteractiveUi.Count == 0 && !_stopRequested)
                _steerSignal.TrySetResult(true);
            return false;
        }
    }

    /// <summary>宿主取得回合槽后调用。排队期间其他回合可能已经消费消息。</summary>
    public bool TryStartInbound()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _activity == SessionActivity.Idle && TryStartInboundLocked();
        }
    }

    private bool TryStartInboundLocked()
    {
        if (_inboundWakes.Count == 0 || _engine is not PureCSharpAgentEngine engine || engine.Events.IsBlocked)
            return false;
        foreach (var entry in engine.Events.Read(_inboundWakes.Values.Min()))
            if (entry.ConsumedInboundId is { } id) _inboundWakes.Remove(id);
        if (_inboundWakes.Count == 0) return false;
        // 一次唤醒会在首轮排空所有待收事件。失败时由原消息 ID 重投，避免无限重试。
        _inboundWakes.Clear();
        StartTurnLocked(null, null, CancellationToken.None);
        return true;
    }
}
