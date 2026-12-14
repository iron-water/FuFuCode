namespace FuFuCode.Core.Backend;

[Flags]
public enum AgentEdges { None = 0, Operator = 1, Peer = 2, Introduction = 4, Host = 8, All = 15 }

[Flags]
public enum AgentGrants
{
    None = 0, Publish = 1, PushWithoutConfirmation = 2, Introduce = 4, Escalate = 8,
    StopDescendants = 16, SharedRollback = 32, DynamicTools = 64, EditTemplates = 128,
    Default = Publish | Introduce | StopDescendants | DynamicTools | EditTemplates,
    All = 255
}

/// <summary>由宿主授予的能力。模板仅能取交集，锁定项和不可传递项由宿主设置。</summary>
public sealed record AgentPermissions
{
    public static AgentPermissions UnrestrictedTemplate { get; } = new() { Grants = AgentGrants.All, Edges = AgentEdges.All };
    public SubagentPolicy Dispatch { get; init; } = SubagentPolicy.Default;
    public ApprovalLevel Approval { get; init; }
    public AgentEdges Edges { get; init; } = AgentEdges.All & ~AgentEdges.Peer;
    public AgentGrants Grants { get; init; } = AgentGrants.Default;
    public AgentGrants Transferable { get; init; } = AgentGrants.All;
    public AgentGrants Locked { get; init; }
    public bool RequirePublishCheck { get; init; }

    public AgentPermissions Delegate(AgentPermissions? template = null)
    {
        var dispatch = Dispatch.Validate();
        if (!dispatch.Enabled || dispatch.MaxDepth == 0)
            throw new UnauthorizedAccessException("当前身份禁止继续调集。");
        var child = dispatch with { MaxDepth = dispatch.MaxDepth - 1 };
        var grants = Grants & Transferable;
        if (template is null) return this with { Dispatch = child, Grants = grants };
        if (((grants & ~template.Grants) & Locked) != 0)
            throw new UnauthorizedAccessException("模板不能更改已锁定的授权。");
        return this with
        {
            Dispatch = child.Intersect(template.Dispatch.Validate()),
            Approval = (ApprovalLevel)Math.Max((int)Approval, (int)template.Approval),
            Edges = Edges & template.Edges,
            Grants = grants & template.Grants,
            Transferable = Transferable & template.Transferable,
            Locked = Locked | template.Locked,
            RequirePublishCheck = RequirePublishCheck || template.RequirePublishCheck,
        };
    }
}

/// <summary>宿主签发，日志中的快照只用于回放与审计，不从模型消息或旧日志恢复授权。</summary>
public sealed record AgentIdentity(string MemberId, string? TeamId = null)
{
    public IReadOnlyList<string> OperatorChain { get; init; } = [];
    public AgentPermissions Permissions { get; init; } = new();
    public IReadOnlyList<string> Scope { get; init; } = [];
    public string Template { get; init; } = "default";

    public AgentIdentity Delegate(string memberId, string teamId, string template, AgentPermissions? requested = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        if (MemberId == memberId || OperatorChain.Contains(memberId))
            throw new InvalidOperationException("成员不能再次成为自己的上游。");
        return new(memberId, teamId)
        {
            OperatorChain = Array.AsReadOnly<string>([MemberId, .. OperatorChain]),
            Permissions = Permissions.Delegate(requested),
            Template = template,
            Scope = Scope,
        };
    }
}
