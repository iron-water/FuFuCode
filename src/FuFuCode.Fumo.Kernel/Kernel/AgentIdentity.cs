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
    /// <summary>只限制向下签发，不改变本人的权限。拒绝位沿操作者链取并集，并优先于 Transferable。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AgentPolicyLocks NonTransferable { get; init; }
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
        NonTransferable.Validate();
        return this with { Dispatch = Dispatch.Validate(), Locks = EffectiveLocks, Locked = AgentGrants.None };
    }

    public AgentPermissions Delegate(AgentPermissions? template = null)
    {
        var issuer = Validate();
        if (!issuer.Dispatch.Enabled || issuer.Dispatch.MaxDepth == 0)
            throw new UnauthorizedAccessException("当前身份禁止继续调集。");
        var child = issuer.DescendantCeiling();
        return template is null ? child : issuer.FilterTransferredDefaults(child.WithTemplate(template));
    }

    /// <summary>投影直接下属的权限上限。收回已有授权时同样适用；新建下属仍须由 Delegate 检查派发资格。</summary>
    public AgentPermissions DescendantCeiling()
    {
        var mask = NonTransferable;
        var d = Dispatch;
        var workspaces = d.AllowedWorkspaces & ~mask.Workspaces;
        // Empty model lists and null numeric bounds mean unlimited. Keep the allowlist, close
        // dispatch where there is no representable zero, and use one for positive-only bounds.
        return FilterTransferredDefaults(this with
        {
            Approval = mask.Has(AgentPolicyField.Approval) ? ApprovalLevel.Human : Approval,
            RequirePublishCheck = RequirePublishCheck || mask.Has(AgentPolicyField.RequirePublishCheck),
            Grants = Grants & Transferable & ~mask.Grants,
            Transferable = mask.Has(AgentPolicyField.Transferable) ? AgentGrants.None : Transferable,
            Edges = Edges & ~mask.Edges,
            ModelGrants = ModelGrants & ~mask.ModelGrants,
            Dispatch = d with
            {
                Enabled = d.Enabled && workspaces != MemberWorkspaceFlags.Empty && !mask.Has(AgentPolicyField.Enabled |
                    AgentPolicyField.MaxConcurrency | AgentPolicyField.MaxBatchSize | AgentPolicyField.AllowedModels),
                AllowedWorkspaces = workspaces,
                AllowedEffects = d.AllowedEffects & ~mask.Effects,
                AllowAttach = d.AllowAttach && !mask.Has(AgentPolicyField.AllowAttach),
                AllowFork = d.AllowFork && !mask.Has(AgentPolicyField.AllowFork),
                AllowMcp = d.AllowMcp && !mask.Has(AgentPolicyField.AllowMcp),
                AllowSkills = d.AllowSkills && !mask.Has(AgentPolicyField.AllowSkills),
                AllowScripts = d.AllowScripts && !mask.Has(AgentPolicyField.AllowScripts),
                AllowExtensions = d.AllowExtensions && !mask.Has(AgentPolicyField.AllowExtensions),
                AllowModelOverride = d.AllowModelOverride && !mask.Has(AgentPolicyField.AllowModelOverride | AgentPolicyField.AllowedModels),
                AllowMaxDepthOverride = d.AllowMaxDepthOverride && !mask.Has(AgentPolicyField.AllowMaxDepthOverride),
                AllowApprovalOverride = d.AllowApprovalOverride && !mask.Has(AgentPolicyField.AllowApprovalOverride),
                MaxDepth = mask.Has(AgentPolicyField.MaxDepth) ? 0 : d.MaxDepth is int depth ? Math.Max(0, depth - 1) : null,
                MaxConcurrency = mask.Has(AgentPolicyField.MaxConcurrency) ? 1 : d.MaxConcurrency,
                MaxBatchSize = mask.Has(AgentPolicyField.MaxBatchSize) ? 1 : d.MaxBatchSize,
                MaxTurnsCeiling = mask.Has(AgentPolicyField.MaxTurnsCeiling) ? 1 : d.MaxTurnsCeiling,
            },
        });
    }

    /// <summary>白名单的空集合表示不限，模型与档位的 null 会由 Intersect 补齐。签发者在合并模板或预填后再次约束这些值。</summary>
    public AgentPermissions FilterTransferredDefaults(AgentPermissions child)
    {
        var d = child.Dispatch;
        if (NonTransferable.Has(AgentPolicyField.AllowedModels) && Dispatch.AllowedModels.Count != 0 && d.AllowedModels.Count == 0)
            throw new UnauthorizedAccessException("不能将受限的模型白名单合并为空。");
        if (!NonTransferable.Has(AgentPolicyField.DefaultModel | AgentPolicyField.DefaultEffort)) return child;
        return child with { Dispatch = d with
        {
            DefaultModel = NonTransferable.Has(AgentPolicyField.DefaultModel) ? null : d.DefaultModel,
            DefaultEffort = NonTransferable.Has(AgentPolicyField.DefaultEffort) ? null : d.DefaultEffort,
        } };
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
        NonTransferable = NonTransferable.Union(ceiling.NonTransferable),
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
