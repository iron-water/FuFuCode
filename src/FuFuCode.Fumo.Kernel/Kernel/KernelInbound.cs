namespace FuFuCode.Core.Backend;

/// <summary>宿主根据已验证的关系填入来源，不解析正文里的身份声明。</summary>
public enum InboundAuthority { Agent, Operator, Human, Host }
public enum InboundDelivery { Steer, Followup, Wake, Reply, Passive }
public sealed record KernelInbound(string Id, string From, string Body, InboundAuthority Authority = InboundAuthority.Agent,
    InboundDelivery Delivery = InboundDelivery.Steer, string? InReplyTo = null, IReadOnlyList<string>? Refs = null,
    string? BatchId = null, bool External = false)
{
    // A question uses ordinary steering delivery. Its receipt, not a provider call ID in the body,
    // is the return address. This carries no authority and is absent in older logs.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplyRequested { get; init; }
    public IReadOnlyList<PureImageAttachment>? Images { get; init; }
    /// <summary>允许在活跃回合的工具批安全点直接消费，不拆散工具组也不触发运行中工具的 Steer 后台移交。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SafePoint { get; init; }
    internal bool IsInstruction => !External && Authority is InboundAuthority.Human or InboundAuthority.Operator;
}

public sealed record ToolSuspension(string WaitingFor, bool Blocking = true)
{
    /// <summary>宿主审批门在实际派发前挂起。批准后由宿主再次核对授权并首次派发，非工具主动挂起。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool BeforeApproval { get; init; }
    // 移交事实可重放，任务所有权只存在于实际接管的内核，不能从日志反序列化出来。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Background { get; init; }
    internal bool HasBackgroundOwner { get; init; }
    internal string Placeholder => BeforeApproval
        ? $"[已挂起，等待 {WaitingFor} 审批。工具尚未执行。]"
        : $"[已挂起，等待 {WaitingFor}。答复将另行追加。]";
}

/// <summary>内核和终态投影共用同一配对规则。旧日志可能同时有多批同 ID 的等待，不能用末条覆盖前条。</summary>
internal sealed class SuspensionIndex
{
    private readonly Dictionary<string, List<KernelEvent>> _byId = new(StringComparer.Ordinal);
    internal IEnumerable<KernelEvent> Entries => _byId.Values.SelectMany(group => group);
    internal bool Contains(string id) => _byId.ContainsKey(id);

    internal void Add(KernelEvent entry)
    {
        var id = entry.Call!.Id;
        if (!_byId.TryGetValue(id, out var group)) _byId.Add(id, group = []);
        group.Add(entry);
    }

    internal KernelEvent? Find(string id, string? batch)
    {
        if (!_byId.TryGetValue(id, out var group)) return null;
        KernelEvent? match = null;
        foreach (var pending in group)
        {
            if (batch is not null && batch != pending.BatchId) continue;
            if (match is not null) return null; // 缺批次或同批重复，均不得猜测。
            match = pending;
        }
        return match;
    }

    internal KernelEvent? Resume(KernelEvent entry)
    {
        var id = entry.Call!.Id;
        var input = entry.Inbound;
        if (input?.InReplyTo is { } reply && reply != id ||
            input?.BatchId is { } batch && entry.BatchId is not null && batch != entry.BatchId ||
            Find(id, entry.BatchId ?? input?.BatchId) is not { } matched) return null;
        var group = _byId[id];
        group.Remove(matched);
        if (group.Count == 0) _byId.Remove(id);
        return matched;
    }
}

public sealed partial class KernelEventLog
{
    // 全部索引随日志追加和重载同步投影。接收与消费分开，保证在工具批次中途到达的消息不会拆散协议组。
    private readonly SuspensionIndex _suspensions = new();
    private readonly Dictionary<string, KernelEvent> _received = new(StringComparer.Ordinal);
    private readonly List<KernelInbound> _queuedInbound = [];
    private readonly HashSet<string> _nonHumanInbound = new(StringComparer.Ordinal);
    public bool IsNonHumanInbound(string entryId) { lock (_gate) return _nonHumanInbound.Contains(entryId); }
    private readonly Dictionary<string, bool> _inboundInstructions = new(StringComparer.Ordinal);

    // null 表示普通历史消息。旧日志也按接收/消费事件关联，不猜正文的前缀。
    internal bool? InboundInstruction(string entryId)
    {
        lock (_gate) return _inboundInstructions.TryGetValue(entryId, out var instruction) ? instruction : null;
    }

    public IReadOnlyList<KernelEvent> PendingSuspensions { get { lock (_gate) return [.. _suspensions.Entries]; } }
    public bool IsBlocked { get { lock (_gate) return _suspensions.Entries.Any(e => e.Result?.Suspension?.Blocking == true); } }
    public bool IsPending(string id) { lock (_gate) return _suspensions.Contains(id); }

    // 消费只是写入视图。请求失败、超窗重试和进程退出都不能替代真实助手回执。
    private readonly HashSet<string> _unseenReplies = new(StringComparer.Ordinal);
    private string? _responseId;
    internal HashSet<string> ProtectedEntries()
    {
        lock (_gate) return _suspensions.Entries.Select(e => e.BatchId).Concat(_queuedInbound.Select(m => m.BatchId))
            .OfType<string>().Concat(_unseenReplies).ToHashSet(StringComparer.Ordinal);
    }

    private void ProjectInbound(KernelEvent e)
    {
        if (e.Kind == "model-request") _responseId = e.Request?.ResponseId;
        if (e.Kind == "request-failed") _responseId = null;
        if (_responseId is not null && e.Kind == "message" &&
            e.Message is { Role: PureAgentRole.Assistant } response && response.EntryId == _responseId)
        {
            _unseenReplies.Clear();
            _responseId = null;
        }
        if (e.Kind == "suspended" && e.Call is not null) _suspensions.Add(e);
        // 旧日志中无法唯一配对的 resumed 仅保留原始事实，不能解除等待或作为新答复投递。
        if (e.Kind == "resumed" && (e.Call is null || _suspensions.Resume(e) is null)) return;
        if (e.Inbound is { } input && _received.TryAdd(input.Id, e)) _queuedInbound.Add(input);
        if (e.ConsumedInboundId is { } consumed)
        {
            _queuedInbound.RemoveAll(m => m.Id == consumed);
            if (e.Message is { } message)
            {
                var source = _received.GetValueOrDefault(consumed)?.Inbound;
                if (source is { Delivery: InboundDelivery.Reply })
                {
                    if (source.BatchId is { } batch) _unseenReplies.Add(batch);
                    _unseenReplies.Add(message.EntryId);
                }
                _inboundInstructions[message.EntryId] = source?.IsInstruction == true;
                if (source is not { Authority: InboundAuthority.Human, External: false }) _nonHumanInbound.Add(message.EntryId);
            }
        }
    }

    /// <summary>返回已落盘的接收事件。重复 ID 幂等，错误关联的答复拒绝入队。唤醒和开启新回合由宿主负责。</summary>
    public KernelEvent DeliverInbound(KernelInbound input) => DeliverInbound(input, null);

    internal void ResumeBackground(string batch, PureToolCall call, PureToolResult result, KernelParameters parameters, int? maxChars)
    {
        lock (_gate)
        {
            // 原文、失败/取消/退出码和入站答复同一行落盘，只有投递给模型的正文做裁剪。
            var output = NativeAgentLoop.PruneToolResult(result.Content, parameters, _events.Count + 1L, maxChars);
            var state = result.Cancelled ? "已取消" : result.Success ? "完成" : "失败";
            DeliverInbound(new($"background:{batch}:{call.Id}", "kernel", $"[后台 {call.Name} {state}]\n{output}",
                InboundAuthority.Host, InboundDelivery.Reply, call.Id, BatchId: batch, External: true)
                { Images = result.Images }, result);
        }
    }

    private KernelEvent DeliverInbound(KernelInbound input, PureToolResult? outcome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.From);
        ArgumentNullException.ThrowIfNull(input.Body);
        lock (_gate)
        {
            if (_received.TryGetValue(input.Id, out var prior)) return prior;
            input = input with
            {
                Refs = input.Refs is null ? null : Array.AsReadOnly(input.Refs.ToArray()),
                Images = input.Images is null ? null : Array.AsReadOnly(input.Images.ToArray()),
            };
            if (input.Delivery != InboundDelivery.Reply)
            {
                if (input.InReplyTo is not null) throw new ArgumentException("仅 Reply 可以关联挂起调用。", nameof(input));
                return Append(new("inbound") { Inbound = input });
            }
            if (input.InReplyTo is not { } id || _suspensions.Find(id, input.BatchId) is not { } waiting)
                throw new InvalidOperationException("找不到唯一的挂起调用，请核对批次和调用 ID。");
            if (waiting.Result?.Suspension?.Background == true && outcome is null)
                throw new InvalidOperationException("后台调用只能由原任务交付结果。");
            // 同一行同时确认答复与解除阻塞，崩溃时不会出现已解除但没有答复的中间态。
            return Append(new("resumed", Call: waiting.Call, Result: outcome ?? new(id, true, input.Body),
                ExternalEffects: waiting.ExternalEffects)
                { Inbound = input with { BatchId = waiting.BatchId }, BatchId = waiting.BatchId });
        }
    }

    internal PureAgentMessage? ConsumeInbound(bool turnStart, RenderPolicySlot rendering)
    {
        // 回合闸门保证单一消费方。外部渲染代码不在日志锁内执行，投递可继续追加。
        KernelInbound? next;
        lock (_gate) next = _queuedInbound.Find(m => turnStart || m.SafePoint || m.Delivery is InboundDelivery.Steer or InboundDelivery.Reply);
        if (next is null) return null;
        var message = rendering.RenderInbound(this, next);
        lock (_gate)
        {
            if (!_queuedInbound.Contains(next)) return null;
            Append(new("message", Message: message) { ConsumedInboundId = next.Id });
            return message;
        }
    }
}
