using System.Text.Json;
using FuFuCode.App.Abstractions;

namespace FuFuCode.Core;

/// <summary>只记录命名来源和是否尝试过自动取名；标题本身仍以会话索引为准。</summary>
public sealed record SessionNamingState(bool NameUserSet = false, bool NameAutoAttempted = false)
{
    private static string Key(string id) => "session:naming:v1:" + id;

    public static SessionNamingState Load(DesktopMetadataStore store, string id)
    {
        var json = store.GetPreference(Key(id));
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                if (JsonSerializer.Deserialize<SessionNamingState>(json) is { } state) return state;
            }
            catch (JsonException) { }
        }

        // 不解析或回写旧版展示偏好。历史或导入记录已有名称而来源不明时，禁止自动覆盖。
        return string.IsNullOrWhiteSpace(store.TryGetSession(id)?.Name)
            ? new()
            : new(NameUserSet: true, NameAutoAttempted: true);
    }

    public static void Save(DesktopMetadataStore store, string id, SessionNamingState state) =>
        store.SetPreference(Key(id), JsonSerializer.Serialize(state));
}

/// <summary>会话标题的纯文本规则；未命名占位只用于显示。</summary>
public static class SessionTitles
{
    public const string NewSession = "新会话";
    private const int MechanicalLength = 16;

    public static string Display(SessionRecord session) =>
        string.IsNullOrWhiteSpace(session.Name) ? NewSession : session.Name;

    public static string Mechanical(string prompt)
    {
        var text = string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return NewSession;
        return text.Length <= MechanicalLength ? text : text[..MechanicalLength].TrimEnd() + "…";
    }

    public static string? SanitizeGenerated(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;
        var text = reply.Trim().Split('\n')[0].Trim();
        text = text.Trim('"', '“', '”', '\'', '「', '」', '《', '》', '*', '`', '-', ' ');
        if (text.StartsWith("标题", StringComparison.Ordinal))
            text = text["标题".Length..].TrimStart(':', '：', ' ');
        text = text.Trim();
        if (text.Length == 0) return null;
        if (text.All(c => char.IsDigit(c) || c is ' ' or '-' or '_' or '.')) return null;
        return text.Length <= 24 ? text : text[..24].TrimEnd() + "…";
    }

    public static string? FirstUserText(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role != MessageRole.User) continue;
            var text = string.Join(' ', message.Blocks.OfType<TextBlock>().Select(block => block.Text));
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return null;
    }
}
