namespace FuFuCode.Core.Extensions;

/// <summary>当前项目会话注意力条目的纯数据视图（App 与 FUI 共用）。</summary>
public sealed record SessionListEntry(
    string Id,
    string Title,
    string ProjectPath,
    DateTimeOffset LastOpened,
    bool IsCurrent,
    bool IsResumable,
    int MessageCount = 0,
    string? Preview = null,
    string? ParentSessionId = null,
    bool IsRunning = false);

/// <summary>当前项目活跃与可恢复会话快照（按 <see cref="SessionAttention"/> 与 <see cref="SessionAttentionCatalog.OrderForAttention"/> 口径）。</summary>
public sealed record SessionHostSnapshot(
    string? ProjectPath,
    string? CurrentSessionId,
    IReadOnlyList<SessionListEntry> Sessions)
{
    public static SessionHostSnapshot Empty { get; } = new(null, null, []);
}

/// <summary>
/// 通用会话目录与生命周期宿主契约（App / FUI 各自实现并注入扩展运行时）：
/// 支持查询当前项目可恢复会话列表、新建、切换、重命名、分叉与删除，与具体扩展 ID 完全解耦。
/// </summary>
public interface ISessionHostService
{
    event Action? Changed;

    SessionHostSnapshot ReadSnapshot();

    Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default);

    Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default);

    Task ForkCurrentAsync(CancellationToken cancellationToken = default);

    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}
