namespace FuFuCode.Core;

/// <summary>会话协调器返回的模型可用思考档位与当前选择。</summary>
public sealed record ThinkingLevelAvailability(IReadOnlyList<string> Levels, string? CurrentLevel, string? Model)
{
    /// <summary>档位名称按大小写不敏感匹配。</summary>
    public bool Supports(string level)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(level);
        return Levels.Contains(level, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsEmpty => Levels.Count == 0;
}
