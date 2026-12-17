using System.Text.Json;

namespace FuFuCode.Core;

public sealed record SessionSummaryEntry(
    long Length,
    long LastWriteTicksUtc,
    bool Readable,
    int Count,
    string? Preview,
    bool HasHumanMessage = false,
    bool HasNonHumanInbound = false);

/// <summary>
/// 历史检索的日志摘要缓存。读取方按文件长度和最后写入时间校验，失效时重新扫描事件日志。
/// </summary>
public static class SessionSummaryCache
{
    private const string Key = "session:summaries:v2";

    public static Dictionary<string, SessionSummaryEntry> Load(DesktopMetadataStore store)
    {
        var json = store.GetPreference(Key);
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, SessionSummaryEntry>>(json) is { } map
                ? new(map, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    public static void Save(DesktopMetadataStore store, IReadOnlyDictionary<string, SessionSummaryEntry> entries)
    {
        try
        {
            store.SetPreference(Key, JsonSerializer.Serialize(entries));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            // 缓存写入属纯加速优化；遇并发锁表或只读数据库时静默降级，不影响历史检索。
        }
    }
}
