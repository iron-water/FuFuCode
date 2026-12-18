using System.Buffers;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Streaming;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Core.Hosting;

/// <summary>
/// FumoHost 线协议：本机 WebSocket 文本消息，一条消息一个 JSON 对象。
/// 客户端发 <see cref="HostRequest"/>；宿主回 <c>t = "res"</c> 的应答或 <c>t = "frame"</c> 的会话帧。
/// 帧序号按会话、按会话装载（<see cref="HostFrame.Epoch"/>）单调递增；序号对不上就整份快照重同步，不做兼容分支。
/// </summary>
public static class HostProtocol
{
    /// <summary>双方必须一致；不一致直接拒绝连接。</summary>
    public const int Version = 3;

    /// <summary>WebSocket 升级路径。</summary>
    public const string Path = "/fumohost/v1";

    public const string ExecutableName = "FumoHost";

    public static class Ops
    {
        public const string Hello = "hello";
        public const string Status = "host.status";
        public const string Shutdown = "host.shutdown";
        public const string ProjectTrust = "host.project.trust";
        public const string List = "sessions.list";
        public const string Team = "team.command";
        public const string TeamExternal = "team.external";
        public const string TeamSubscribe = "team.subscribe";
        public const string TeamUnsubscribe = "team.unsubscribe";
        public const string TeamHook = "team.hook";
        public const string Create = "session.create";
        public const string Subscribe = "session.subscribe";
        public const string Unsubscribe = "session.unsubscribe";
        public const string Send = "session.send";
        public const string Stop = "session.stop";
        public const string ForkPoints = "session.forkPoints";
        public const string Fork = "session.fork";
        public const string Approve = "session.approve";
        public const string RespondDialog = "session.respondDialog";
        public const string DequeueLast = "session.dequeueLast";
        public const string ContextNote = "session.contextNote";
        public const string RetryLast = "session.retryLast";
        public const string History = "session.history";
        public const string Models = "session.models";
        public const string ThinkingLevels = "session.thinkingLevels";
        public const string SetModel = "session.setModel";
        public const string SetThinking = "session.setThinking";
        public const string SetMode = "session.setMode";
        public const string Reconnect = "session.reconnect";
        public const string Restart = "session.restart";
        public const string Rename = "session.rename";
        public const string Compact = "session.compact";
        public const string Kernel = "session.kernel";
        public const string Inspect = "session.inspect";
        public const string GenerateTitle = "session.generateTitle";
        public const string Runtime = "session.runtime";
        public const string ManageDynamic = "session.dynamic.manage";
        public const string SetProjectTrust = "session.project.trust";
        public const string Focus = "session.focus";
        public const string ExtensionsList = "extensions.list";
        public const string ExtensionsSetEnabled = "extensions.setEnabled";
        public const string ExtensionsSetLocked = "extensions.setLocked";
        public const string ExtensionsReset = "extensions.reset";
        public const string ExtensionsRetry = "extensions.retry";
        public const string ExtensionsRescan = "extensions.rescan";
        public const string ExtensionsSetProject = "extensions.setProject";
        public const string ExtensionsSettings = "extensions.settings";
        public const string ExtensionsWriteSetting = "extensions.writeSetting";
        public const string ExtensionsPanels = "extensions.panels";
        public const string ExtensionsSidebarPanels = "extensions.sidebarPanels";
        public const string ExtensionsRunPanelAction = "extensions.runPanelAction";
        public const string ExtensionsDiagrams = "extensions.diagrams";
        public const string ExtensionsRenderDiagram = "extensions.renderDiagram";
        public const string Resources = "host.resources";
        public const string WorkspaceAcquire = "host.workspace.acquire";
        public const string WorkspaceRelease = "host.workspace.release";
        public const string BrowserRelayStatus = "host.browserRelay.status";
        public const string BrowserRelayPair = "host.browserRelay.pair";
        public const string BrowserRelayDevices = "host.browserRelay.devices";
        public const string BrowserRelayRevoke = "host.browserRelay.revoke";
        public const string BrowserRelayClaim = "host.browserRelay.claim";
        public const string BrowserRelayRelease = "host.browserRelay.release";
        public const string SchedulesList = "host.schedules.list";
        public const string SchedulesSave = "host.schedules.save";
        public const string SchedulesClaim = "host.schedules.claim";
        public const string SpeechStatus = "host.speech.status";
        public const string SpeechSpeak = "host.speech.speak";
        public const string SpeechPause = "host.speech.pause";
        public const string SpeechResume = "host.speech.resume";
        public const string SpeechStop = "host.speech.stop";
        public const string SpeechConfigure = "host.speech.configure";
        public const string ApprovalsList = "host.approvals.list";
        public const string SetMaxIterations = "session.setMaxIterations";
        public const string ToolResult = "session.toolResult";
        public const string RunSummary = "session.runSummary";
        public const string KernelTimeline = "session.kernelTimeline";
        public const string RestoreCheckpoint = "session.restoreCheckpoint";
        public const string SurfaceSubscribe = "surface.subscribe";
        public const string SurfaceUnsubscribe = "surface.unsubscribe";
        public const string SurfaceInspect = "surface.inspect";
        public const string SurfaceMutate = "surface.mutate";
        public const string SurfaceRunAction = "surface.runAction";
    }

    public static class Frames
    {
        /// <summary>完整的可见 <see cref="TeamResult"/>。不占会话帧序号，也不挂钩对话。</summary>
        public const string Team = "team";
        /// <summary>完整的可见 <see cref="HostSurfaceStateSnapshot"/>（元侧栏/灵动岛跨端同步）。</summary>
        public const string Surface = "surface";
        /// <summary>载荷是 <see cref="SessionEvent"/>。</summary>
        public const string Event = "event";
        /// <summary>载荷是 <see cref="HostSessionState"/>，任一状态项变化后整份发出。</summary>
        public const string State = "state";
        /// <summary>载荷是 <see cref="HostSent"/>：哪个客户端发了什么。</summary>
        public const string Sent = "sent";
        /// <summary>载荷是 <see cref="HostApproval"/>。</summary>
        public const string Approval = "approval";
        /// <summary>载荷是 <see cref="HostApprovalClosed"/>。</summary>
        public const string ApprovalClosed = "approvalClosed";
        /// <summary>载荷是 <see cref="HostDialog"/>。</summary>
        public const string Dialog = "dialog";
        /// <summary>载荷是 <see cref="HostDialogClosed"/>。</summary>
        public const string DialogClosed = "dialogClosed";
        /// <summary>载荷是 <see cref="HostNotice"/>：不改变会话状态的一次性提示。</summary>
        public const string Notice = "notice";
        /// <summary>载荷是 <see cref="HostToolCallRequest"/>：由客户端承载的受管会话工具反向调用。</summary>
        public const string ToolCall = "toolCall";
        /// <summary>载荷是 <see cref="HostCheckpointNotice"/>：每轮检查点回执。</summary>
        public const string Checkpoint = "checkpoint";
        /// <summary>宿主卸载了会话；订阅随之结束。</summary>
        public const string Closed = "closed";
    }

    public static JsonSerializerOptions Json { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(SessionEvent))
                info.PolymorphismOptions = Polymorphism(typeof(SessionEvent).GetNestedTypes(BindingFlags.Public)
                    .Where(t => t.IsSubclassOf(typeof(SessionEvent))));
            else if (info.Type == typeof(MessageBlock))
                info.PolymorphismOptions = Polymorphism(typeof(MessageBlock).Assembly.GetTypes()
                    .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(MessageBlock))));
        });
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            IgnoreReadOnlyProperties = true,
            AllowOutOfOrderMetadataProperties = true,
            TypeInfoResolver = resolver,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }

    private static JsonPolymorphismOptions Polymorphism(IEnumerable<Type> derived)
    {
        var options = new JsonPolymorphismOptions
        {
            TypeDiscriminatorPropertyName = "$kind",
            UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
        };
        foreach (var type in derived.OrderBy(t => t.Name, StringComparer.Ordinal))
            options.DerivedTypes.Add(new JsonDerivedType(type, type.Name));
        return options;
    }

    /// <summary>单帧 WebSocket 发送上限（64 KiB，严格低于 85 KB LOH 阈值），避免 ManagedWebSocket 向 ArrayPool 永久驻留 16–32 MiB 巨型数组。</summary>
    public const int MaxWebSocketFrameBytes = 64 * 1024;

    /// <summary>
    /// 经由 <see cref="MemoryStream"/> 分块刷写序列化为 UTF-8 字节数组：
    /// <see cref="Utf8JsonWriter"/> 仅使用固定小缓冲刷入流，避免大快照触发 <c>ArrayPool&lt;byte&gt;.Shared</c>
    /// 在 LOH 长期缓存数十 MB 巨型数组。
    /// </summary>
    public static byte[] Serialize<T>(T value)
    {
        using var stream = new MemoryStream(capacity: 4096);
        JsonSerializer.Serialize(stream, value, Json);
        return stream.ToArray();
    }

    // 与 HostMessage / HostFrame 同形；直接序列化 TeamResult，不经过 JsonElement。
    private sealed record TeamFrameMessage(string T, TeamFrame Frame);
    private sealed record TeamFrame(string Session, string Epoch, long Seq, string Type, TeamResult Payload);

    /// <summary>团队投影可能包含多个团队的历史结果，直接写入帧信封，避免中间 JsonDocument 和巨型连续缓冲。</summary>
    public static ReadOnlyMemory<byte>[] SerializeTeamFrameChunks(string epoch, long seq, TeamResult payload)
    {
        using var stream = new ChunkedWriteStream(initialCapacity: 4096);
        var message = new TeamFrameMessage(HostMessage.FrameKind, new(string.Empty, epoch, seq, Frames.Team, payload));
        JsonSerializer.Serialize(stream, message, Json);
        return stream.ToChunks();
    }

    private sealed record SurfaceFrameMessage(string T, SurfaceFrame Frame);
    private sealed record SurfaceFrame(string Session, string Epoch, long Seq, string Type, HostSurfaceStateSnapshot Payload);

    public static ReadOnlyMemory<byte>[] SerializeSurfaceFrameChunks(string epoch, long seq, HostSurfaceStateSnapshot payload)
    {
        using var stream = new ChunkedWriteStream(initialCapacity: 4096);
        var message = new SurfaceFrameMessage(HostMessage.FrameKind, new(string.Empty, epoch, seq, Frames.Surface, payload));
        JsonSerializer.Serialize(stream, message, Json);
        return stream.ToChunks();
    }

    /// <summary>单遍直接序列化响应信封为 64 KiB SOH 分块，消除大快照的中间 JsonDocument、MemoryStream 倍增与 LOH 分配。</summary>
    public static ReadOnlyMemory<byte>[] SerializeResponseChunks(long id, bool ok, object? result, string? error, out int totalBytes)
    {
        using var stream = new ChunkedWriteStream(initialCapacity: 4096);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("t", HostMessage.Response);
            writer.WriteNumber("id", id);
            writer.WriteBoolean("ok", ok);
            if (result is not null)
            {
                writer.WritePropertyName("result");
                JsonSerializer.Serialize(writer, result, result.GetType(), Json);
            }
            if (error is not null) writer.WriteString("error", error);
            writer.WriteEndObject();
        }
        totalBytes = stream.TotalBytes;
        return stream.ToChunks();
    }

    /// <summary>单遍直接序列化响应信封为连续字节数组（保留供测试/兼容调用）。</summary>
    public static byte[] SerializeResponse(long id, bool ok, object? result, string? error = null)
    {
        using var stream = new MemoryStream(capacity: 4096);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("t", HostMessage.Response);
            writer.WriteNumber("id", id);
            writer.WriteBoolean("ok", ok);
            if (result is not null)
            {
                writer.WritePropertyName("result");
                JsonSerializer.Serialize(writer, result, result.GetType(), Json);
            }
            if (error is not null) writer.WriteString("error", error);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    /// <summary>单遍直接序列化请求信封为 64 KiB SOH 分块，避免大附件请求触碰 LOH。</summary>
    public static ReadOnlyMemory<byte>[] SerializeRequestChunks(long id, string op, object? args)
    {
        using var stream = new ChunkedWriteStream(initialCapacity: 1024);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("op", op);
            writer.WritePropertyName("args");
            var payload = args ?? new { };
            JsonSerializer.Serialize(writer, payload, payload.GetType(), Json);
            writer.WriteEndObject();
        }
        return stream.ToChunks();
    }

    /// <summary>单遍直接序列化请求信封。</summary>
    public static byte[] SerializeRequest(long id, string op, object? args)
    {
        using var stream = new MemoryStream(capacity: 1024);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("op", op);
            writer.WritePropertyName("args");
            var payload = args ?? new { };
            JsonSerializer.Serialize(writer, payload, payload.GetType(), Json);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    /// <summary>按 64 KiB 标准 RFC 6455 分帧发送单段字节负载，防止 WebSocket 底层为大消息向 ArrayPool 租借 16–32 MiB LOH 缓冲。</summary>
    public static async ValueTask SendChunkedAsync(WebSocket socket, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length <= MaxWebSocketFrameBytes)
        {
            await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            return;
        }
        var offset = 0;
        while (offset < payload.Length)
        {
            var count = Math.Min(MaxWebSocketFrameBytes, payload.Length - offset);
            var end = offset + count >= payload.Length;
            await socket.SendAsync(payload.Slice(offset, count), WebSocketMessageType.Text, endOfMessage: end, cancellationToken).ConfigureAwait(false);
            offset += count;
        }
    }

    /// <summary>按 64 KiB 标准 RFC 6455 分帧发送多段 SOH 负载，整条大消息发送路径零 LOH 分配。</summary>
    public static async ValueTask SendChunkedAsync(WebSocket socket, IReadOnlyList<ReadOnlyMemory<byte>> chunks, CancellationToken cancellationToken)
    {
        if (chunks.Count == 0)
        {
            await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            return;
        }
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var isLastChunk = i == chunks.Count - 1;
            if (chunk.Length <= MaxWebSocketFrameBytes)
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: isLastChunk, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var offset = 0;
            while (offset < chunk.Length)
            {
                var count = Math.Min(MaxWebSocketFrameBytes, chunk.Length - offset);
                var end = isLastChunk && offset + count >= chunk.Length;
                await socket.SendAsync(chunk.Slice(offset, count), WebSocketMessageType.Text, endOfMessage: end, cancellationToken).ConfigureAwait(false);
                offset += count;
            }
        }
    }

    /// <summary>
    /// 零 LOH 接收一条完整 WebSocket 文本消息：
    /// 64 KiB 以内的常规帧零分配复用 <paramref name="reusableBuffer"/>；超过 64 KiB 的大快照自动链成
    /// 64 KiB SOH 分段 <see cref="ReadOnlySequence{T}"/> 直接交给 <see cref="Utf8JsonReader"/>，绝不扩充 LOH 数组。
    /// </summary>
    public static async ValueTask<(bool Closed, ReadOnlySequence<byte> Payload)> ReceiveMessageAsync(
        WebSocket socket,
        byte[] reusableBuffer,
        int maxMessageBytes,
        CancellationToken cancellationToken)
    {
        var singleWritten = 0;
        ChunkSegment? first = null;
        ChunkSegment? last = null;
        byte[]? activeChunk = null;
        var activeWritten = 0;
        var total = 0;

        while (true)
        {
            Memory<byte> target;
            if (first is null)
            {
                var remaining = reusableBuffer.Length - singleWritten;
                if (remaining == 0)
                {
                    // 超出单块快路径：把前缀拷到独立 SOH 块，后续全部按 64 KiB SOH 块续接。
                    var prefix = new byte[singleWritten];
                    Buffer.BlockCopy(reusableBuffer, 0, prefix, 0, singleWritten);
                    first = last = new ChunkSegment(prefix);
                    activeChunk = new byte[MaxWebSocketFrameBytes];
                    activeWritten = 0;
                    target = activeChunk;
                }
                else
                {
                    target = reusableBuffer.AsMemory(singleWritten, remaining);
                }
            }
            else
            {
                if (activeChunk is null || activeWritten == activeChunk.Length)
                {
                    if (activeChunk is not null && activeWritten > 0)
                        last = last!.Append(activeChunk.AsMemory(0, activeWritten));
                    activeChunk = new byte[MaxWebSocketFrameBytes];
                    activeWritten = 0;
                }
                target = activeChunk.AsMemory(activeWritten);
            }

            var result = await socket.ReceiveAsync(target, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return (true, default);

            total += result.Count;
            if (total > maxMessageBytes)
                throw new InvalidDataException("消息超过上限。");

            if (first is null)
                singleWritten += result.Count;
            else
                activeWritten += result.Count;

            if (!result.EndOfMessage) continue;

            if (first is null)
                return (false, new ReadOnlySequence<byte>(reusableBuffer, 0, singleWritten));

            if (activeChunk is not null && activeWritten > 0)
                last = last!.Append(activeChunk.AsMemory(0, activeWritten));
            return (false, new ReadOnlySequence<byte>(first, 0, last!, last!.Memory.Length));
        }
    }

    private sealed class ChunkSegment : ReadOnlySequenceSegment<byte>
    {
        public ChunkSegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public ChunkSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new ChunkSegment(memory)
            {
                RunningIndex = RunningIndex + Memory.Length
            };
            Next = next;
            return next;
        }
    }

    /// <summary>
    /// 按严格不超过 64 KiB 的 SOH 分块承接 <see cref="Utf8JsonWriter"/> 的流式刷写：
    /// 即便单个超长字符串（>85 KB）也由 <see cref="Utf8JsonWriter"/> 以 16 KiB 小块刷入，
    /// 保证整条序列化链路 100% 零 LOH 分配、零 ArrayPool 巨型数组驻留。
    /// </summary>
    private sealed class ChunkedWriteStream(int initialCapacity) : Stream
    {
        private readonly List<ReadOnlyMemory<byte>> _completed = [];
        private byte[] _current = new byte[Math.Clamp(initialCapacity, 256, MaxWebSocketFrameBytes)];
        private int _written;

        public int TotalBytes { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => TotalBytes;
        public override long Position { get => TotalBytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                var space = _current.Length - _written;
                if (space == 0)
                {
                    _completed.Add(_current);
                    _current = new byte[MaxWebSocketFrameBytes];
                    _written = 0;
                    space = _current.Length;
                }
                var copy = Math.Min(space, buffer.Length);
                buffer[..copy].CopyTo(_current.AsSpan(_written));
                _written += copy;
                TotalBytes += copy;
                buffer = buffer[copy..];
            }
        }

        public ReadOnlyMemory<byte>[] ToChunks()
        {
            if (_completed.Count == 0)
                return _written == 0 ? [] : [_current.AsMemory(0, _written)];
            if (_written > 0)
                _completed.Add(_current.AsMemory(0, _written));
            return _completed.ToArray();
        }
    }

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    public static T Read<T>(JsonElement element) =>
        element.Deserialize<T>(Json) ?? throw new InvalidDataException($"缺少 {typeof(T).Name}。");
}

/// <summary>客户端请求。<see cref="Id"/> 由客户端分配，应答原样带回。</summary>
public sealed record HostRequest(long Id, string Op, JsonElement Args);

/// <summary>宿主发往客户端的一条消息：应答（<c>res</c>）或会话帧（<c>frame</c>）。</summary>
public sealed record HostMessage(string T)
{
    public long? Id { get; init; }
    public bool? Ok { get; init; }
    public JsonElement? Result { get; init; }
    public string? Error { get; init; }
    public HostFrame? Frame { get; init; }

    public const string Response = "res";
    public const string FrameKind = "frame";
}

/// <summary>会话帧按装载编号；团队帧的 Session 为空，按订阅编号。每个 Epoch 内 Seq 从 1 起递增。</summary>
public sealed record HostFrame(string Session, string Epoch, long Seq, string Type, JsonElement Payload);

public sealed record HostHello(int Protocol, string Client);

public sealed record HostWelcome(int Protocol, string HostEpoch, int Pid, string DataRoot, bool IsElevated = false);

public sealed record HostSessionInfo(string Id, string ProjectId, string ProjectPath, string? Name, string Backend,
    string? ParentSessionId = null);

public sealed record HostSent(string Client, string Text, HostDelivery Delivery, int Images);

/// <summary>
/// 订阅时的整份状态，与 <see cref="Seq"/> 严格一致：时间线含正在流式输出的消息，<see cref="History"/> 是同一时刻的持久历史。
/// <see cref="Seq"/> 之后的帧接着这份快照。
/// </summary>
public sealed record HostSnapshot(
    HostSessionInfo Session,
    string Epoch,
    long Seq,
    HostSessionState State,
    IReadOnlyList<TimelineEntry> Timeline,
    HostHistory History,
    IReadOnlyList<HostApproval> Approvals,
    IReadOnlyList<HostDialog> Dialogs);

/// <summary>
/// 订阅结果，应答先于任何帧到达。<see cref="Snapshot"/> 为 null：紧随应答补发
/// <see cref="Replayed"/> 帧（序号 Since + 1 … <see cref="Seq"/>），之后是实时帧；
/// 否则客户端丢弃本地状态以快照为准，之后的帧从 <see cref="Seq"/> + 1 起。
/// </summary>
public sealed record HostSubscribeResult(string Epoch, long Seq, HostSnapshot? Snapshot, int Replayed);

public sealed record HostLiveSession(string Id, SessionActivity Activity, int Subscribers, bool Busy);

public sealed record HostStatus(string Epoch, int Pid, DateTimeOffset StartedAtUtc, IReadOnlyList<HostLiveSession> Sessions,
    bool IsElevated = false);

/// <summary>
/// <see cref="ExecutionMode"/> / <see cref="Model"/> / <see cref="ThinkingLevel"/> 为 null 时用会话默认；
/// <see cref="Environment"/> 是工具进程在该会话里使用的环境变量（§8 第 6 条），null 沿用宿主环境；
/// <see cref="CheckpointsMode"/> 是客户端启动参数给的工作区检查点模式（auto / on / off），null 按项目与全局设置。
/// </summary>
public sealed record HostCreateArgs(string ProjectPath, string? Name = null, string? Backend = null, bool Trust = false,
    string? ExecutionMode = null, string? Model = null, string? ThinkingLevel = null,
    IReadOnlyDictionary<string, string>? Environment = null, string? CheckpointsMode = null,
    int? MaxIterations = null, HostExecutionSpec? Execution = null);

/// <summary>
/// <see cref="Environment"/> 与 <see cref="CheckpointsMode"/> 只在这次订阅让宿主装载会话时生效
/// （§8 第 6 条：打开该会话的客户端的设定，会话卸载前固定）。
/// </summary>
public sealed partial record HostSubscribeArgs(string SessionId, string? Epoch = null, long Since = 0,
    IReadOnlyDictionary<string, string>? Environment = null, string? CheckpointsMode = null);

public sealed record HostSessionArgs(string SessionId);

/// <summary><see cref="ImageHashes"/> 与 <see cref="Images"/> 一一对应：结构化输入里图片的内容哈希，作附件标识保留。</summary>
public sealed record HostSendArgs(string SessionId, string Text, HostDelivery Delivery = HostDelivery.Immediate,
    IReadOnlyList<ChatImage>? Images = null, IReadOnlyList<string?>? ImageHashes = null);

/// <summary><see cref="Decision"/>：approve / approve-session / deny。</summary>
public sealed record HostApproveArgs(string SessionId, string ApprovalId, string Decision);

public sealed record HostShutdownArgs(bool Force = false);

public sealed record HostTextArgs(string SessionId, string Text);

public sealed record HostTextResult(string Text);

/// <summary><see cref="Kind"/>：background（后台命令提示）/ error / info。</summary>
public sealed record HostNotice(string Kind, string Text);

/// <summary><see cref="UserSet"/> 为 true 表示用户亲自命名，自动标题不再覆盖；<see cref="ClearUserSet"/> 为 true 表示用户显式交回 AI 命名并解除手动锁定。</summary>
public sealed record HostRenameArgs(string SessionId, string Name, bool UserSet, bool ClearUserSet = false);

/// <summary><see cref="Command"/>：reload / rollback。</summary>
public sealed record HostKernelArgs(string SessionId, string Command);

public sealed record HostRestoreCheckpointArgs(string SessionId, string CheckpointId);
public sealed record HostManageDynamicArgs(string SessionId, DynamicCapabilityKind Kind, DynamicCapabilityAction Action,
    string Name, string Scope);
/// <summary>尚未打开会话时按项目路径保存显式信任决定。缺失 Decision 不能默认为枚举零值 Trust。</summary>
public sealed record HostProjectTrustArgs([property: JsonRequired] string ProjectPath,
    [property: JsonRequired] ProjectTrustDecision Decision);
public sealed record HostSetProjectTrustArgs(string SessionId, ProjectTrustDecision Decision);

/// <summary><see cref="Kind"/> 与 <see cref="PiExtensionUiResponse"/> 一一对应。</summary>
public sealed record HostDialogArgs(string SessionId, string DialogId, PiExtensionUiResponseKind Kind, string? Value = null,
    bool? Confirmed = null)
{
    public PiExtensionUiResponse ToResponse() => Kind switch
    {
        PiExtensionUiResponseKind.Value => PiExtensionUiResponse.WithValue(Value ?? ""),
        PiExtensionUiResponseKind.Confirmation => PiExtensionUiResponse.Confirm(Confirmed == true),
        _ => PiExtensionUiResponse.Cancel(),
    };
}

/// <summary><see cref="ThinkingLevel"/> 为 null 时只换模型。</summary>
public sealed record HostSetModelArgs(string SessionId, string Model, string? ThinkingLevel = null);

public sealed record HostApprovalsListArgs(string? SessionId = null);

public sealed record HostMaxIterationsArgs(string SessionId, int? MaxIterations);

public sealed record HostReconnectArgs(string SessionId, CompatibleEndpoint Endpoint);

public sealed record HostCompactArgs(string SessionId, bool Aggressive);

public sealed record HostTitleArgs(string SessionId, string UserPrompt, string AssistantReply, string? PreferredModel = null);

/// <summary>团队订阅先返回完整投影；同一 Epoch 的后续帧可合并变更，始终整份替换。重连新订阅，不重放命令。</summary>
public sealed record HostTeamSubscription(string Epoch, long Seq, TeamResult Snapshot);

/// <summary><see cref="EntryId"/> 取自 <see cref="HostProtocol.Ops.ForkPoints"/> 的结果。</summary>
public sealed record HostForkArgs(string SessionId, string EntryId);

public sealed record HostForkResult(HostSessionInfo Session, string ParentSessionId, string ForkEntryId);

public sealed record HostListArgs(string? ProjectPath = null);

public sealed record HostSurfaceSubscribeArgs(string? SessionId = null, string? ProjectRoot = null);

public sealed record HostSurfaceSubscription(string Epoch, long Seq, HostSurfaceStateSnapshot Snapshot);

public sealed record HostSurfaceCommandArgs(SurfaceCommand Command, string? SessionId = null, string? ProjectRoot = null);

public sealed record HostSurfaceActionArgs(
    string SurfaceId,
    string ActionId,
    string? Value = null,
    string[]? Values = null,
    JsonElement? Payload = null,
    string? SessionId = null,
    string? ProjectRoot = null);
