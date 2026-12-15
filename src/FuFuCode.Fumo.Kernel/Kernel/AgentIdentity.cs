namespace FuFuCode.Core.Backend;

[Flags]
public enum AgentEdges { None = 0, Operator = 1, Peer = 2, Introduction = 4, Host = 8, All = 15 }

[Flags]
public enum AgentGrants
{
    None = 0, Publish = 1, PushWithoutConfirmation = 2, Introduce = 4, Escalate = 8,
    StopDescendants = 16, SharedRollback = 32, DynamicTools = 64, EditTemplates = 128, ShareTools = 256,
    Default = Publish | Introduce | StopDescendants | DynamicTools | EditTemplates,
    All = 511
}

/// <summary>由宿主授予的能力。模板仅能取交集，锁定项和不可传递项由宿主设置。</summary>
public sealed record AgentPermissions
{
    public static AgentPermissions UnrestrictedTemplate { get; } = new() { Grants = AgentGrants.All, Edges = AgentEdges.All };
    public DispatchPolicy Dispatch { get; init; } = DispatchPolicy.Default;
    public ApprovalLevel Approval { get; init; }
    public AgentEdges Edges { get; init; } = AgentEdges.All & ~AgentEdges.Peer;
    public AgentGrants Grants { get; init; } = AgentGrants.Default;
    public AgentGrants Transferable { get; init; } = AgentGrants.All;
    /// <summary>成员可使用的模型权限仍须与项目授权和宿主硬上限取交集。</summary>
    public ModelGrant ModelGrants { get; init; } = ModelGrant.All;
    public AgentPolicyLocks Locks { get; init; }
    // 兼容已有授权快照中的逐位锁。新签发统一写入 Locks。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AgentGrants Locked { get; init; }
    public bool RequirePublishCheck { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public AgentPolicyLocks EffectiveLocks => Locks with { Grants = Locks.Grants | Locked };

    public AgentPermissions Validate()
    {
        if (Dispatch is null || !Enum.IsDefined(Approval) || (Edges & ~AgentEdges.All) != 0 ||
            ((Grants | Transferable) & ~AgentGrants.All) != 0 || (ModelGrants & ~ModelGrant.All) != 0)
            throw new ArgumentException("成员权限无效。");
        EffectiveLocks.Validate();
        return this with { Dispatch = Dispatch.Validate(), Locks = EffectiveLocks, Locked = AgentGrants.None };
    }

    public AgentPermissions Delegate(AgentPermissions? template = null)
    {
        var issuer = Validate();
        if (!issuer.Dispatch.Enabled || issuer.Dispatch.MaxDepth == 0)
            throw new UnauthorizedAccessException("当前身份禁止继续调集。");
        // 先应用宿主不可传递项与深度扣减，再对本次可签发的值检查模板。
        var child = issuer with
        {
            Dispatch = issuer.Dispatch with { MaxDepth = issuer.Dispatch.MaxDepth - 1 },
            Grants = issuer.Grants & issuer.Transferable,
        };
        return template is null ? child : child.WithTemplate(template);
    }

    public AgentPermissions WithTemplate(AgentPermissions template)
    {
        var requested = template.Validate();
        var candidate = Intersect(requested) with { Locks = EffectiveLocks.Union(requested.Locks), Locked = AgentGrants.None };
        EffectiveLocks.DemandUnchanged(this, candidate);
        return candidate;
    }

    /// <summary>宿主边界始终生效。对于模型发起的修改，调用方还须检查最终值是否改变了锁定项。</summary>
    public AgentPermissions Intersect(AgentPermissions ceiling) => this with
    {
        Dispatch = Dispatch.Intersect(ceiling.Dispatch),
        Approval = (ApprovalLevel)Math.Max((int)Approval, (int)ceiling.Approval),
        Edges = Edges & ceiling.Edges,
        Grants = Grants & ceiling.Grants,
        Transferable = Transferable & ceiling.Transferable,
        ModelGrants = ModelGrants & ceiling.ModelGrants,
        RequirePublishCheck = RequirePublishCheck || ceiling.RequirePublishCheck,
    };
}

/// <summary>宿主签发，日志中的快照只用于回放与审计，不从模型消息或旧日志恢复授权。</summary>
public sealed record AgentIdentity(string MemberId, string? TeamId = null)
{
    public IReadOnlyList<string> OperatorChain { get; init; } = [];
    public AgentPermissions Permissions { get; init; } = new();
    public IReadOnlyList<string> Scope { get; init; } = [];
    public string Template { get; init; } = "default";

    internal static bool IsValid([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] AgentIdentity? identity) =>
        identity is { Permissions.Dispatch: not null, OperatorChain: not null } &&
        !string.IsNullOrWhiteSpace(identity.MemberId) && !identity.OperatorChain.Contains(identity.MemberId) &&
        (identity.OperatorChain.Count == 0 || !string.IsNullOrWhiteSpace(identity.TeamId));

    public static AgentIdentity Require(AgentIdentity? identity, string memberId) =>
        IsValid(identity) && identity.MemberId == memberId ? identity :
            throw new UnauthorizedAccessException("缺少与会话匹配的成员授权。");

    public AgentIdentity Delegate(string memberId, string teamId, string template, AgentPermissions? requested = null)
    {
        Require(this, MemberId);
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
