using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

public sealed record HistoryEntry(string Id, string? ParentId, string Type, PiMessage? Message,
    string? Summary, bool OnCurrentBranch, bool BeforeCompaction, JsonElement Raw);

/// <summary>Derived view of Pi's append-only entry tree, including old and abandoned history.</summary>
public sealed class SessionHistory
{
    private sealed record StoredEntry(
        string Id,
        string? ParentId,
        string Type,
        PiMessage? Message,
        string? Summary,
        string? FirstKeptEntryId);

    private readonly List<StoredEntry> _storedEntries = [];
    // 按 id 索引已解析条目：追加/去重/父链回溯都是 O(1)，且不再常驻数千份 Raw JsonDocument 克隆。
    private readonly Dictionary<string, StoredEntry> _storedById = new(StringComparer.Ordinal);
    public IReadOnlyList<HistoryEntry> Entries { get; private set; } = [];
    public string? Cursor => _storedEntries.Count == 0 ? null : _storedEntries[^1].Id;
    public string? LeafId { get; private set; }
    /// <summary>All recorded branches, each assistant entry counted once.</summary>
    public SessionUsageReport GetUsage() => SessionUsageQuery.QueryHistory(this);
    public IReadOnlyList<PiMessage> CurrentBranchMessages => Entries
        .Where(e => e.OnCurrentBranch && e.Message?.Role is "user" or "assistant" or "toolResult" or "custom")
        .Select(e => e.Message!).ToArray();

    /// <summary>
    /// 直接从原生 <see cref="PureAgentMessage"/> 列表构建历史视图，跳过 JSON 往返序列化与
    /// <see cref="JsonDocument"/> 分配，字符串引用与原生消息共享，零重复大字符串。
    /// </summary>
    public void LoadNativeMessages(IReadOnlyList<PureAgentMessage> messages, bool stableIds = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var built = new List<StoredEntry>(messages.Count);
        var result = new List<HistoryEntry>(messages.Count);
        var byId = new Dictionary<string, StoredEntry>(messages.Count, StringComparer.Ordinal);
        string? parent = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            var id = stableIds ? "native_" + msg.EntryId : $"entry_{i}";
            if (byId.ContainsKey(id))
                throw new RpcException($"get_entries repeated entry {id}.");

            var piMessage = MapNativeMessage(msg);
            var stored = new StoredEntry(id, parent, "message", piMessage, null, null);
            built.Add(stored);
            byId[id] = stored;
            result.Add(new HistoryEntry(id, parent, "message", piMessage, null, true, false, default));
            parent = id;
        }

        _storedEntries.Clear();
        _storedEntries.AddRange(built);
        _storedById.Clear();
        foreach (var entry in built) _storedById[entry.Id] = entry;
        LeafId = parent;
        Entries = result;
    }

    private static PiMessage? MapNativeMessage(PureAgentMessage message)
    {
        var role = message.Role switch
        {
            PureAgentRole.User when message.Images is not { Count: > 0 } &&
                                    NativeCSharpChatSession.IsContextDeltaNote(message.Content) => "system",
            PureAgentRole.User => "user",
            PureAgentRole.Assistant => "assistant",
            PureAgentRole.Tool => "toolResult",
            _ => "system",
        };
        if (role is not ("user" or "assistant" or "toolResult" or "custom"))
            return null;

        var content = new List<PiContentBlock>(
            (message.Role == PureAgentRole.Assistant && !string.IsNullOrEmpty(message.ReasoningContent) ? 1 : 0) +
            (message.Role == PureAgentRole.Assistant ? message.WebSearches?.Count ?? 0 : 0) +
            (!string.IsNullOrEmpty(message.Content) ? 1 : 0) +
            (message.ToolCalls?.Count ?? 0));

        if (message.Role == PureAgentRole.Assistant && !string.IsNullOrEmpty(message.ReasoningContent))
            content.Add(new PiThinkingBlock(message.ReasoningContent, default));
        if (message.Role == PureAgentRole.Assistant && message.WebSearches is { Count: > 0 } searches)
        {
            foreach (var search in searches)
                content.Add(new PiToolCallBlock(search.Id, "web_search", null, default)
                {
                    ArgumentsJson = PureWebSearchFormat.FormatArgumentsJson(search.Query)
                });
        }
        if (!string.IsNullOrEmpty(message.Content))
            content.Add(new PiTextBlock(message.Content, default));
        if (message.ToolCalls is { Count: > 0 } calls)
        {
            foreach (var call in calls)
                content.Add(new PiToolCallBlock(call.Id, call.Name, null, default)
                {
                    ArgumentsJson = NormalizeNativeArguments(call.ArgumentsJson)
                });
        }

        var usage = message.Usage is { } known
            ? new PiUsage(NativeEntries.UncachedInput(known), known.OutputTokens,
                known.CacheReadTokens, known.CacheWriteTokens, known.TotalTokens, default)
            : null;

        return new PiMessage(role, content, null, null, usage, default)
        {
            ToolCallId = message.Role == PureAgentRole.Tool && !string.IsNullOrEmpty(message.ToolCallId)
                ? message.ToolCallId
                : null,
            IsError = message.Role == PureAgentRole.Tool ? message.ToolIsError : null,
        };
    }

    private static string NormalizeNativeArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return "";
        if (argumentsJson.AsSpan().Trim().SequenceEqual("null")) return "";
        return argumentsJson;
    }

    public void ApplyEntriesResponse(JsonElement data, bool replace = false)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array ||
            !data.TryGetProperty("leafId", out var leaf) || leaf.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new RpcException("get_entries lacks entries or leafId.");
        ApplyEntries(RawEntries(entries), leaf, replace);
    }

    private static IEnumerable<JsonElement> RawEntries(JsonElement entries)
    {
        if (entries.ValueKind != JsonValueKind.Array)
            throw new RpcException("get_entries lacks entries or leafId.");
        foreach (var entry in entries.EnumerateArray()) yield return entry;
    }

    /// <summary>
    /// 批量追加（或替换）条目并只重建一次派生视图。恢复路径在循环外一次性传入全部条目，
    /// 避免每条条目各触发一次全量重建。
    /// </summary>
    public void ApplyEntries(IEnumerable<JsonElement> entries, JsonElement leaf, bool replace = false)
    {
        if (leaf.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new RpcException("get_entries lacks entries or leafId.");
        var newLeaf = leaf.ValueKind == JsonValueKind.String ? leaf.GetString() : null;

        if (replace)
        {
            var previousStored = _storedEntries.ToArray();
            var previousEntries = Entries;
            var previousLeaf = LeafId;
            _storedEntries.Clear();
            _storedById.Clear();
            try
            {
                Append(Validate(entries));
                LeafId = newLeaf;
                Rebuild();
            }
            catch
            {
                _storedEntries.Clear();
                _storedEntries.AddRange(previousStored);
                _storedById.Clear();
                foreach (var item in previousStored) _storedById[item.Id] = item;
                LeafId = previousLeaf;
                Entries = previousEntries;
                throw;
            }
            return;
        }

        // 追加路径只在校验通过后改动状态，回滚时删除新加条目即可，不复制整张索引。
        var added = Validate(entries);
        var previousCount = _storedEntries.Count;
        var previousLeafAppend = LeafId;
        var previousEntriesAppend = Entries;
        try
        {
            Append(added);
            LeafId = newLeaf;
            Rebuild();
        }
        catch
        {
            if (_storedEntries.Count > previousCount)
                _storedEntries.RemoveRange(previousCount, _storedEntries.Count - previousCount);
            foreach (var item in added) _storedById.Remove(item.Id);
            LeafId = previousLeafAppend;
            Entries = previousEntriesAppend;
            throw;
        }
    }

    private List<StoredEntry> Validate(IEnumerable<JsonElement> entries)
    {
        var added = new List<StoredEntry>();
        var batchIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object || String(entry, "id") is not { Length: > 0 } id ||
                String(entry, "type") is not { } type)
                throw new RpcException("get_entries contains an invalid entry.");
            if (_storedById.ContainsKey(id) || !batchIds.Add(id))
                throw new RpcException($"get_entries repeated entry {id}.");

            PiMessage? message = null;
            if (type == "message" && entry.TryGetProperty("message", out var value) && value.ValueKind == JsonValueKind.Object &&
                String(value, "role") is "user" or "assistant" or "toolResult" or "custom")
                message = PiProtocol.ParseMessage(value);

            added.Add(new StoredEntry(
                id,
                String(entry, "parentId"),
                type,
                message,
                String(entry, "summary"),
                type == "compaction" ? String(entry, "firstKeptEntryId") : null));
        }
        return added;
    }

    private void Append(List<StoredEntry> added)
    {
        foreach (var entry in added)
        {
            _storedEntries.Add(entry);
            _storedById[entry.Id] = entry;
        }
    }

    private void Rebuild()
    {
        var count = _storedEntries.Count;
        var indexById = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
            indexById[_storedEntries[i].Id] = i;

        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        var cursor = LeafId;
        while (cursor is not null)
        {
            if (!indexById.TryGetValue(cursor, out var index))
                throw new RpcException("Session leaf references an unknown entry.");
            if (!activeIds.Add(cursor)) throw new RpcException("Session entry tree contains a cycle.");
            cursor = _storedEntries[index].ParentId;
        }

        var firstKeptIndex = 0;
        for (var i = 0; i < count; i++)
        {
            var stored = _storedEntries[i];
            if (!activeIds.Contains(stored.Id) || stored.Type != "compaction") continue;
            var kept = stored.FirstKeptEntryId;
            if (kept is null) firstKeptIndex = -1;
            else if (kept == stored.Id) firstKeptIndex = i;
            else if (!indexById.TryGetValue(kept, out firstKeptIndex)) firstKeptIndex = -1;
            if (firstKeptIndex < 0) throw new RpcException("Compaction references an unknown retained entry.");
        }

        var result = new List<HistoryEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var stored = _storedEntries[i];
            var active = activeIds.Contains(stored.Id);
            result.Add(new HistoryEntry(stored.Id, stored.ParentId, stored.Type, stored.Message,
                stored.Summary, active, active && i < firstKeptIndex, default));
        }
        Entries = result;
    }

    private static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
}
