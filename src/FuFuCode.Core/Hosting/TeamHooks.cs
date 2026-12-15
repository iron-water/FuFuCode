namespace FuFuCode.Core.Hosting;

/// <summary>只有交互式对话显式挂钩。只读订阅、回放、焦点、团队投影都不是挂钩。</summary>
public sealed partial record RemoteSessionOptions
{
    /// <summary>仅用于一窗一会话。保留多个会话的窗口改在 <see cref="RemoteTeamClient"/> 上迁移唯一挂钩。</summary>
    public bool ConversationHook { get; init; }
    internal Guid ConversationWindow { get; } = Guid.NewGuid();
}

public sealed partial record HostSubscribeArgs
{
    public bool ConversationHook { get; init; }
    public Guid? ConversationWindow { get; init; }
}

/// <summary>同一窗口换会话时原子迁移；SessionId 为空解除。WindowId 只标识生命周期，绝不是人类授权。</summary>
public sealed record HostTeamHookArgs(Guid WindowId, string? SessionId);
