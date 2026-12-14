namespace FuFuCode.Core.Hosting;

/// <summary>Only interactive windows opt in. A replay cursor, focus or a read-only subscription is not a hook.</summary>
public sealed partial record RemoteSessionOptions
{
    public bool ConversationHook { get; init; }
}

public sealed partial record HostSubscribeArgs
{
    public bool ConversationHook { get; init; }
}
