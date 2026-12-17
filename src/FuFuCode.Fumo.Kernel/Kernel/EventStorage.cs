using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

public sealed record KernelLogSummary(
    long EventCount,
    int MessageCount,
    string? FirstUserText,
    bool HasHumanMessage = false,
    bool HasNonHumanInbound = false);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KernelEvent))]
internal sealed partial class KernelEventJsonContext : JsonSerializerContext;

public sealed partial class KernelEventLog
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private string? _file;
    private long _length;
    private int _latestGenerationIndex = -1;
    private bool _hasPrunedEntries;
    public Func<string>? RulesStamp { get; set; }
    public bool HasPrunedEntries { get { lock (_gate) return _hasPrunedEntries; } }
    internal bool HasGeneration { get { lock (_gate) return _latestGenerationIndex >= 0; } }
    public long CurrentGeneration { get { lock (_gate) return _events.LastOrDefault()?.Generation ?? 1; } }
    public string? CurrentCheckpoint { get { lock (_gate) return _events.LastOrDefault()?.Checkpoint; } }
    public GenerationFrame? Frame { get { lock (_gate) return _events.FindLast(e => e.Kind is "frame" or "generation")?.Frame; } }
    public SessionSelection? LastSelection { get { lock (_gate) return _events.FindLast(e => e.Selection is not null)?.Selection; } }
    public int Count { get { lock (_gate) return _events.Count; } }
    private string ToolVersion(KernelEvent entry) => entry.Frame is { } f
        ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(f.Tools, Json)))[..16]
        : _events.LastOrDefault()?.ToolsVersion ?? "1";

    public void Bind(string? path)
    {
        if (path is null) return;
        lock (_gate)
        {
            if (_file == Path.GetFullPath(path)) return;
            if (_file is not null || _events.Count != 0) throw new InvalidOperationException("非空日志不能重绑到其他文件。");
            _file = Path.GetFullPath(path);
            Refresh();
        }
    }
    public bool Refresh()
    {
        lock (_gate)
        {
            if (_file is null || !File.Exists(_file)) return false;
            using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length == _length) return false;
            if (stream.Length < _length) throw new InvalidDataException("只追加事件日志被缩短。");
            stream.Position = stream.Length - 1;
            if (stream.ReadByte() != '\n') throw new InvalidDataException("日志末行不完整；保留原件，不追加到残行。");
            stream.Position = _length;
            var additions = Parse(stream, _events.Count);
            foreach (var entry in additions)
            {
                AddToMemoryLocked(entry);
                foreach (var listener in _listeners) listener.TryWrite(entry);
            }
            _length = stream.Position;
            return true;
        }
    }

    /// <summary>
    /// 文件持久化日志落盘后保留最新一代 View 与完整 message 在内存热路径；
    /// 已被取代的旧代 View、以及与 tool message 重复的大块 result/标记事件参数与输出仅留磁盘，
    /// 按需经 <see cref="ReadFull"/> 还原。纯内存日志（未绑定文件）始终完整保留。
    /// </summary>
    private void AddToMemoryLocked(KernelEvent entry)
    {
        ProjectInbound(entry);
        if (_file is null)
        {
            if (entry.Kind == "generation") _latestGenerationIndex = _events.Count;
            _events.Add(entry);
            return;
        }

        if (entry.Kind == "generation")
        {
            if (_latestGenerationIndex >= 0 && _latestGenerationIndex < _events.Count &&
                _events[_latestGenerationIndex] is { Kind: "generation", View: not null } prior)
            {
                _events[_latestGenerationIndex] = prior with { View = null };
                _hasPrunedEntries = true;
            }
            _latestGenerationIndex = _events.Count;
            _events.Add(entry);
            return;
        }

        _events.Add(SlimMarkerForMemoryLocked(entry));
    }

    private KernelEvent SlimMarkerForMemoryLocked(KernelEvent entry)
    {
        if (entry.Kind is not ("result" or "dispatched" or "executed" or "interrupted" or "before" or "checkpoint"))
            return entry;

        var call = entry.Call;
        var slimCall = call is { ArgumentsJson.Length: > 0 }
            ? new PureToolCall(call.Id, call.Name, "")
            : call;

        var result = entry.Result;
        var slimResult = entry.Kind is "executed" or "result" && result is not null &&
            (result.Content.Length > 0 || result.Images is { Count: > 0 })
            ? new PureToolResult(result.Id, result.Success, "")
            {
                Suspension = result.Suspension,
                Cancelled = result.Cancelled,
                ExitCode = result.ExitCode
            }
            : result;

        if (ReferenceEquals(slimCall, call) && ReferenceEquals(slimResult, result))
            return entry;

        _hasPrunedEntries = true;
        return entry with { Call = slimCall, Result = slimResult };
    }
    public static List<KernelEvent> Parse(Stream stream, long after = 0)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        List<KernelEvent> result = [];
        while (reader.ReadLine() is { } line)
        {
            var e = JsonSerializer.Deserialize(line, KernelEventJsonContext.Default.KernelEvent);
            if (e is null || string.IsNullOrEmpty(e.Kind) || e.Sequence != ++after || e.Generation < 1)
                throw new InvalidDataException("事件日志格式或序号无效；原文件未改动。");
            result.Add(stream is FileStream file ? MapImages(e, image =>
            {
                if (image.FilePath is not { } leaf) return image;
                if (leaf != Path.GetFileName(leaf) || leaf is "." or ".." || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("会话图片引用必须是资产目录内的文件名。");
                return image with { FilePath = Path.Combine(file.Name + ".assets", leaf) };
            }) : e);
        }
        return result;
    }

    /// <summary>
    /// 轻量扫描事件日志：严格校验每行 JSON、Kind 与连续序号/代，但跳过无关嵌套对象分配，
    /// 仅统计事件/消息数并按需提取第一条候选用户消息文本（用于 /resume 列表与存在性校验）。
    /// </summary>
    public static KernelLogSummary InspectSummary(Stream stream, Func<string, bool>? isPreviewCandidate = null, long after = 0)
    {
        ArgumentNullException.ThrowIfNull(stream);
        const int initialCapacity = 64 * 1024;
        var readBuffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        var lineBuffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        try
        {
            long count = 0;
            var messages = 0;
            string? preview = null;
            HashSet<string>? humanInboundIds = null;
            var hasHumanMessage = false;
            var hasNonHumanInbound = false;
            var lineLength = 0;

            while (true)
            {
                var bytesRead = stream.Read(readBuffer, 0, readBuffer.Length);
                if (bytesRead == 0) break;

                var chunk = readBuffer.AsSpan(0, bytesRead);
                while (!chunk.IsEmpty)
                {
                    var nl = chunk.IndexOf((byte)'\n');
                    if (nl < 0)
                    {
                        AppendLineBytes(ref lineBuffer, ref lineLength, chunk);
                        break;
                    }

                    ReadOnlySpan<byte> lineSpan;
                    if (lineLength == 0)
                    {
                        lineSpan = chunk[..nl];
                    }
                    else
                    {
                        AppendLineBytes(ref lineBuffer, ref lineLength, chunk[..nl]);
                        lineSpan = lineBuffer.AsSpan(0, lineLength);
                        lineLength = 0;
                    }

                    if (lineSpan.Length > 0 && lineSpan[^1] == (byte)'\r')
                        lineSpan = lineSpan[..^1];
                    if (count == 0 && lineSpan.Length >= 3 && lineSpan[0] == 0xEF && lineSpan[1] == 0xBB && lineSpan[2] == 0xBF)
                        lineSpan = lineSpan[3..];
                    InspectSummaryLine(lineSpan, ref after, ref count, ref messages, ref preview,
                        ref humanInboundIds, ref hasHumanMessage, ref hasNonHumanInbound, isPreviewCandidate);
                    chunk = chunk[(nl + 1)..];
                }
            }

            if (lineLength > 0)
            {
                var span = lineBuffer.AsSpan(0, lineLength);
                if (count == 0 && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                    span = span[3..];
                InspectSummaryLine(span, ref after, ref count, ref messages, ref preview,
                    ref humanInboundIds, ref hasHumanMessage, ref hasNonHumanInbound, isPreviewCandidate);
            }

            return new(count, messages, preview, hasHumanMessage, hasNonHumanInbound);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
            ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    private static void AppendLineBytes(ref byte[] lineBuffer, ref int lineLength, ReadOnlySpan<byte> slice)
    {
        if (slice.IsEmpty) return;
        var required = lineLength + slice.Length;
        if (required > lineBuffer.Length)
        {
            var newSize = lineBuffer.Length;
            while (newSize < required) newSize *= 2;
            var grown = ArrayPool<byte>.Shared.Rent(newSize);
            if (lineLength > 0) Buffer.BlockCopy(lineBuffer, 0, grown, 0, lineLength);
            ArrayPool<byte>.Shared.Return(lineBuffer);
            lineBuffer = grown;
        }
        slice.CopyTo(lineBuffer.AsSpan(lineLength));
        lineLength = required;
    }

    private static void InspectSummaryLine(ReadOnlySpan<byte> utf8Line, ref long after, ref long count,
        ref int messages, ref string? preview, ref HashSet<string>? humanInboundIds,
        ref bool hasHumanMessage, ref bool hasNonHumanInbound, Func<string, bool>? isPreviewCandidate)
    {
        if (utf8Line.IsEmpty) throw new JsonException("事件日志包含空行。");
        var reader = new Utf8JsonReader(utf8Line, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("事件日志行必须是 JSON 对象。");

        var kindNonEmpty = false;
        var isMessage = false;
        long sequence = 0;
        long generation = 0;
        var userRole = false;
        var hasImages = false;
        string? candidateContent = null;
        string? candidateOrigin = null;
        string? consumedInboundId = null;
        var hasInbound = false;
        string? inboundId = null;
        var inboundHumanDirect = false;
        var inspectMessage = !hasHumanMessage || (preview is null && isPreviewCandidate is not null);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("事件日志对象格式无效。");

            if (reader.ValueTextEquals("Kind"u8))
            {
                if (!reader.Read()) throw new JsonException("Kind 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                {
                    isMessage = reader.ValueTextEquals("message"u8);
                    kindNonEmpty = isMessage || !reader.ValueTextEquals(ReadOnlySpan<byte>.Empty);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("Sequence"u8))
            {
                if (!reader.Read()) throw new JsonException("Sequence 值不完整。");
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var seq))
                    sequence = seq;
                else
                    reader.Skip();
            }
            else if (reader.ValueTextEquals("Generation"u8))
            {
                if (!reader.Read()) throw new JsonException("Generation 值不完整。");
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var gen))
                    generation = gen;
                else
                    reader.Skip();
            }
            else if (reader.ValueTextEquals("Inbound"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound 值不完整。");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    hasInbound = true;
                    ReadInboundMetaFields(ref reader, out inboundId, out inboundHumanDirect);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("ConsumedInboundId"u8))
            {
                if (!reader.Read()) throw new JsonException("ConsumedInboundId 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                    consumedInboundId = reader.GetString();
                else
                    reader.Skip();
            }
            else if (inspectMessage && reader.ValueTextEquals("Message"u8))
            {
                if (!reader.Read()) throw new JsonException("Message 值不完整。");
                if (reader.TokenType == JsonTokenType.StartObject)
                    ReadUserPreviewFields(ref reader, out userRole, out candidateContent, out candidateOrigin, out hasImages);
                else
                    reader.Skip();
            }
            else
            {
                if (!reader.Read()) throw new JsonException("事件字段值不完整。");
                reader.Skip();
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new JsonException("事件日志行存在未结束或多余的 JSON 记号。");
        if (!kindNonEmpty || sequence != ++after || generation < 1)
            throw new InvalidDataException("事件日志格式或序号无效；原文件未改动。");

        count++;
        if (hasInbound)
        {
            if (inboundHumanDirect)
            {
                hasHumanMessage = true;
                if (!string.IsNullOrEmpty(inboundId))
                    (humanInboundIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(inboundId);
            }
            else
            {
                hasNonHumanInbound = true;
            }
        }

        if (isMessage)
        {
            messages++;
            if (userRole)
            {
                if (consumedInboundId is not null)
                {
                    if (humanInboundIds?.Contains(consumedInboundId) == true)
                    {
                        hasHumanMessage = true;
                        if (preview is null && candidateContent is not null &&
                            (isPreviewCandidate is null || isPreviewCandidate(candidateContent)))
                        {
                            preview = candidateContent;
                        }
                    }
                    else
                    {
                        hasNonHumanInbound = true;
                    }
                }
                else
                {
                    var isInternalOrigin = candidateOrigin is PureAgentMessage.OriginKernelNote or PureAgentMessage.OriginBackgroundNotification;
                    if (hasImages && !isInternalOrigin)
                        hasHumanMessage = true;
                    if (!isInternalOrigin && candidateContent is not null &&
                        (candidateOrigin is not null || !IsInternalUserNote(candidateContent)) &&
                        (isPreviewCandidate is null || isPreviewCandidate(candidateContent)))
                    {
                        hasHumanMessage = true;
                        preview ??= candidateContent;
                    }
                }
            }
        }
    }

    private static void ReadInboundMetaFields(ref Utf8JsonReader reader, out string? id, out bool humanDirect)
    {
        id = null;
        var isHumanAuthority = false;
        var external = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                humanDirect = isHumanAuthority && !external;
                return;
            }
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Inbound 对象格式无效。");

            if (reader.ValueTextEquals("Id"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound.Id 值不完整。");
                if (reader.TokenType == JsonTokenType.String) id = reader.GetString();
                else reader.Skip();
            }
            else if (reader.ValueTextEquals("Authority"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound.Authority 值不完整。");
                isHumanAuthority = reader.TokenType == JsonTokenType.Number
                    ? reader.TryGetInt32(out var auth) && auth == (int)InboundAuthority.Human
                    : reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("Human"u8);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            else if (reader.ValueTextEquals("External"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound.External 值不完整。");
                if (reader.TokenType == JsonTokenType.True) external = true;
                else if (reader.TokenType == JsonTokenType.False) external = false;
                else reader.Skip();
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Inbound 字段值不完整。");
                reader.Skip();
            }
        }
        throw new JsonException("Inbound 对象未闭合。");
    }

    private static void ReadUserPreviewFields(ref Utf8JsonReader reader, out bool userRole, out string? content,
        out string? origin, out bool hasImages)
    {
        userRole = false;
        content = null;
        origin = null;
        hasImages = false;
        var seenRole = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Message 对象格式无效。");

            if (reader.ValueTextEquals("Role"u8))
            {
                if (!reader.Read()) throw new JsonException("Role 值不完整。");
                seenRole = true;
                userRole = reader.TokenType == JsonTokenType.Number
                    ? reader.TryGetInt32(out var role) && role == (int)PureAgentRole.User
                    : reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("User"u8);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            else if ((!seenRole || userRole) && reader.ValueTextEquals("Content"u8))
            {
                if (!reader.Read()) throw new JsonException("Content 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                    content = reader.GetString();
                else
                    reader.Skip();
            }
            else if ((!seenRole || userRole) && reader.ValueTextEquals("Origin"u8))
            {
                if (!reader.Read()) throw new JsonException("Origin 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                    origin = reader.GetString();
                else
                    reader.Skip();
            }
            else if ((!seenRole || userRole) && reader.ValueTextEquals("Images"u8))
            {
                if (!reader.Read()) throw new JsonException("Images 值不完整。");
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    if (!reader.Read()) throw new JsonException("Images 数组不完整。");
                    if (reader.TokenType != JsonTokenType.EndArray)
                    {
                        hasImages = true;
                        var depth = 1;
                        while (depth > 0)
                        {
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                reader.Skip();
                            if (!reader.Read()) throw new JsonException("Images 数组未闭合。");
                            if (reader.TokenType == JsonTokenType.EndArray) depth--;
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Message 字段值不完整。");
                reader.Skip();
            }
        }
        throw new JsonException("Message 对象未闭合。");
    }

    private static bool IsInternalUserNote(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return true;
        if (content.StartsWith("【工作区】\n", StringComparison.Ordinal) ||
            content.StartsWith("【工作区】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【计划已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【计划已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【技能目录已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【技能目录已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【MCP 服务已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【MCP 服务已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【扩展提示已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【扩展提示已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【系统提示约束已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【系统提示约束已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【团队角色模板已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【团队角色模板已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("【权限与模式已更新】\n", StringComparison.Ordinal) ||
            content.StartsWith("【权限与模式已更新】\r\n", StringComparison.Ordinal) ||
            content.StartsWith("[预算提示]", StringComparison.Ordinal) ||
            content.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
            content.StartsWith("[压缩时保留的状态台账]", StringComparison.Ordinal) ||
            content.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal))
        {
            return true;
        }
        var trimmed = content.AsSpan().TrimStart();
        return trimmed.StartsWith("<background_command_completed", StringComparison.Ordinal);
    }
    private void Persist(KernelEvent entry)
    {
        if (_file is null) return;
        using var span = Diagnostics.PerfTracer.Step("persist.event", "kind", entry.Kind);
        span.Tag("sequence", entry.Sequence);
        PlatformFs.EnsurePrivateDirectory(Path.GetDirectoryName(_file)!);
        // POSIX 语义差异：Linux .NET 中 FileShare.Read 仅映射为 flock(LOCK_SH)，多写者会并发覆写同一偏移。
        // 非 Windows 必须用 FileShare.None（flock(LOCK_EX)）保证与 Windows “单写者互斥”等价，并以 0600 落盘保护会话隐私。
        var openOptions = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            openOptions.UnixCreateMode = PlatformFs.PrivateFileMode;
        using var stream = new FileStream(_file, openOptions);
        if (stream.Length != _length) throw new IOException("另一客户端已追加事件，请重新读取后再试。");
        stream.Position = _length;
        // 写入前先序列化；磁盘写入失败直接报错，不能假装内存里的事件已经持久化。
        var stored = MapImages(entry, image =>
        {
            if (image.FilePath is not { Length: > 0 } path)
            {
                if (string.IsNullOrEmpty(image.Base64Data)) return image;
                var saved = SessionImageStore.Save(_file, image.Base64Data, image.MimeType);
                if (string.IsNullOrEmpty(saved)) return image;
                return image with { Base64Data = "", FilePath = Path.GetFileName(saved) };
            }
            var folder = _file + ".assets"; var leaf = Path.GetFileName(path);
            var target = Path.Combine(folder, leaf);
            if (!File.Exists(target))
            {
                PlatformFs.EnsurePrivateDirectory(folder);
                File.Copy(path, target);
                PlatformFs.EnsurePrivateFileMode(target);
            }
            return image with { Base64Data = "", FilePath = leaf };
        });
        // 先流式序列化到独立 MemoryStream，避免大 generation 事件走 SerializeToUtf8Bytes 时向 ArrayPool<byte>.Shared 永久驻留 LOH 数组；
        // 且序列化异常时不会产生半行落盘。
        using var payload = new MemoryStream(1024);
        JsonSerializer.Serialize(payload, stored, KernelEventJsonContext.Default.KernelEvent);
        payload.WriteByte((byte)'\n');
        var segment = payload.TryGetBuffer(out var buffer) ? buffer : new ArraySegment<byte>(payload.ToArray());
        stream.Write(segment);
        stream.Flush(flushToDisk: true);
        span.Tag("bytes", segment.Count);
        _length = stream.Position;
    }

    private static KernelEvent MapImages(KernelEvent e, Func<PureImageAttachment, PureImageAttachment> map)
    {
        PureAgentMessage Message(PureAgentMessage m) => m.Images is { Count: > 0 } images ? m with { Images = images.Select(map).ToArray() } : m;
        PureToolResult Result(PureToolResult r) => r.Images is { Count: > 0 } images ? r with { Images = images.Select(map).ToArray() } : r;
        return e with
        {
            Message = e.Message is { } message ? Message(message) : null,
            Inbound = e.Inbound is { Images.Count: > 0 } input
                ? input with { Images = Array.AsReadOnly(input.Images.Select(map).ToArray()) } : e.Inbound,
            View = e.View?.Select(Message).ToArray(),
            Result = e.Result is { } result ? Result(result) : null
        };
    }
}

/// <summary>换代记录只决定视图；原始消息、工具原文和已退休的视图仍可按事件序号读取。</summary>
public sealed class ContextRenderer : IContextRenderer
{
    public IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events) => Project(events, applyViews: true);
    public static List<PureAgentMessage> Transcript(IEnumerable<KernelEvent> events) => Project(events, applyViews: false);

    private static List<PureAgentMessage> Project(IEnumerable<KernelEvent> events, bool applyViews)
    {
        List<PureAgentMessage> messages = [];
        var outcomes = new Dictionary<(string? Batch, string Call), PureToolResult>();
        string? batch = null;
        foreach (var entry in events)
        {
            if (entry.Kind == "result" && entry.Result is { } res)
            {
                // 旧 result 缺 BatchId 时仅关联当前协议组，不把状态和退出码带到复用同一 ID 的下一批。
                var id = !string.IsNullOrEmpty(entry.Call?.Id) ? entry.Call.Id : res.Id;
                if (!string.IsNullOrEmpty(id)) outcomes[(entry.BatchId ?? batch, id)] = res;
            }
            if (applyViews && entry.Kind == "generation" && entry.View is { } replacement)
            {
                messages.Clear();
                batch = null;
                foreach (var item in replacement) Append(item);
            }
            if (entry.Kind == "message" && entry.Message is { } message) Append(message);
        }
        return messages;

        void Append(PureAgentMessage message)
        {
            if (message.Role != PureAgentRole.Tool)
                batch = message is { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 } ? message.EntryId : null;
            else if (message.ToolIsError is null && message.ToolCallId is { } id && outcomes.TryGetValue((batch, id), out var result))
                message = message with
                {
                    ToolIsError = !result.Success,
                    ToolCancelled = result.Cancelled ? true : message.ToolCancelled,
                    ToolExitCode = result.ExitCode ?? message.ToolExitCode,
                };
            messages.Add(message);
        }
    }
}
