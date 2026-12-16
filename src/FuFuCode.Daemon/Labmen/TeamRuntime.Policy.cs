using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static AgentIdentity MemberIdentity(TeamMember member)
    {
        var identity = AgentIdentity.Require(member.Identity, member.Id);
        if (string.IsNullOrWhiteSpace(identity.TeamId) || identity.OperatorChain.FirstOrDefault() != member.OperatorId ||
            member.OperatorId == null && identity.OperatorChain.Count != 0)
            throw new UnauthorizedAccessException("成员与签发的操作者不匹配。");
        return identity;
    }

    internal static TeamPolicy Issued(TeamMember m)
    {
        var p = MemberIdentity(m).Permissions;
        var d = p.Dispatch;
        return new(p.Approval, d.AllowedEffects, p.Grants, p.Edges, d.AllowedWorkspaces, d.Enabled,
            d.AllowAttach, d.AllowFork, p.RequirePublishCheck, d.MaxDepth, d.MaxConcurrency, d.MaxBatchSize,
            m.Tools == null ? null : Array.AsReadOnly(m.Tools.ToArray()), d.AllowMcp, d.AllowSkills, d.AllowScripts, d.AllowExtensions,
            ModelGrants: p.ModelGrants, AllowModelOverride: d.AllowModelOverride, Locks: p.EffectiveLocks,
            DefaultModel: d.DefaultModel, DefaultEffort: d.DefaultEffort, AllowedModels: Array.AsReadOnly(d.AllowedModels.ToArray()),
            MaxTurnsCeiling: d.MaxTurnsCeiling, Transferable: p.Transferable, NonTransferable: p.NonTransferable);
    }

    private static string[]? LimitTools(IReadOnlyList<string>? requested, IReadOnlyList<string>? allowed) =>
        requested == null ? allowed?.ToArray() : allowed == null ? requested.Distinct().ToArray() : requested.Intersect(allowed).ToArray();

    private static ModelGrant ProjectGrants(SecuritySettings settings, TeamMember m) =>
        !string.IsNullOrWhiteSpace(m.Project) && Path.IsPathFullyQualified(m.Project) ? settings.GrantsFor(m.Project) : ModelGrant.None;

    private static AgentPermissions IssuerOf(AgentIdentity identity, TeamMember parent)
    {
        var issuer = MemberIdentity(parent);
        if (issuer.TeamId != identity.TeamId || identity.OperatorChain.FirstOrDefault() != parent.Id ||
            !identity.OperatorChain.Skip(1).SequenceEqual(issuer.OperatorChain))
            throw new UnauthorizedAccessException("操作者链不匹配。");
        var permissions = issuer.Permissions.Validate();
        if (parent.PolicyCeiling is not { } limit) return permissions;
        return permissions with
        {
            Transferable = permissions.Transferable & (limit.Transferable ?? AgentGrants.All),
            NonTransferable = permissions.NonTransferable.Union(limit.NonTransferable ?? default),
        };
    }

    // Host-created roots have no issuer. Only their built-in grant/edge defaults are suggestions;
    // never widen an explicit ceiling, a nonstandard host mask, or a legacy subordinate snapshot.
    private static AgentPermissions RootAuthority(AgentPermissions issued) => issued with
    {
        Grants = issued.Grants == AgentGrants.Default ? AgentGrants.All : issued.Grants,
        Edges = issued.Edges == (AgentEdges.All & ~AgentEdges.Peer) ? AgentEdges.All : issued.Edges,
    };

    private static TeamPolicy CeilingOf(TeamMember member)
    {
        if (member.PolicyCeiling != null) return member.PolicyCeiling;
        if (member.OperatorId != null) return Issued(member);
        var identity = MemberIdentity(member);
        return Issued(member with { Identity = identity with { Permissions = RootAuthority(identity.Permissions) } });
    }

    private static DispatchPolicy InWorkspace(DispatchPolicy dispatch, string workspace) => workspace switch
    {
        "none" => dispatch with { AllowedEffects = dispatch.AllowedEffects & ToolEffect.Session,
            AllowedWorkspaces = dispatch.AllowedWorkspaces & MemberWorkspaceFlags.None },
        "shared_ro" => dispatch with { AllowedEffects = dispatch.AllowedEffects & (ToolEffect.Read | ToolEffect.Session),
            AllowedWorkspaces = dispatch.AllowedWorkspaces & (MemberWorkspaceFlags.None | MemberWorkspaceFlags.SharedRo) },
        "shared_rw" or "fork" or "worktree" => dispatch,
        _ => throw new UnauthorizedAccessException("未知的成员工作区。"),
    };

    // Capture the hard bounds before applying defaults. A restricted workspace can never be widened by a policy patch.
    internal static TeamMember InitializeMember(TeamMember member, TeamMember owner, AgentPermissions ceiling,
        SecuritySettings settings, bool lockTools = false, AgentPermissions? incoming = null)
    {
        var identity = MemberIdentity(member);
        var issuer = IssuerOf(identity, owner);
        var issuedByParent = issuer.Delegate();
        // Current permission is always intersected below. Keep a separate *potential* upper bound so
        // a later human opt-in at the root can be followed by explicit opt-ins at each lower level.
        var ownerLimit = CeilingOf(owner);
        var inherited = issuer.NonTransferable;
        var grantLimit = (ownerLimit.Grants ?? issuer.Grants) & issuer.Transferable & ~inherited.Grants;
        var edgeLimit = (ownerLimit.Edges ?? issuer.Edges) & ~inherited.Edges;
        if (incoming != null)
        {
            var incomingLimit = RootAuthority(incoming);
            grantLimit &= incomingLimit.Grants;
            edgeLimit &= incomingLimit.Edges;
        }
        // An additional restriction on this issuance is not an inherited default.
        if (ceiling.Grants != (issuedByParent.Grants & (incoming?.Grants ?? AgentGrants.All))) grantLimit &= ceiling.Grants;
        if (ceiling.Edges != (issuedByParent.Edges & (incoming?.Edges ?? AgentEdges.All))) edgeLimit &= ceiling.Edges;
        ceiling = ceiling.Intersect(issuedByParent) with { Locks = ceiling.EffectiveLocks.Union(issuedByParent.Locks) };
        var dispatch = InWorkspace(ceiling.Dispatch.Intersect(settings.Dispatch), member.Workspace);
        var hard = issuer.FilterTransferredDefaults(ceiling with
        {
            Dispatch = dispatch, Grants = ceiling.Grants & grantLimit, Edges = ceiling.Edges & edgeLimit,
            Transferable = ceiling.Transferable & (incoming?.Transferable ?? AgentGrants.All),
            NonTransferable = ceiling.NonTransferable.Union(incoming?.NonTransferable ?? default),
            ModelGrants = ceiling.ModelGrants & ProjectGrants(settings, member),
        }).Validate();
        ceiling.EffectiveLocks.DemandUnchanged(ceiling, hard);
        string[]? issuedTools = inherited.Has(AgentPolicyField.Tools) ? [] : owner.Tools;
        var issued = member with { Identity = identity with { Permissions = hard }, Tools = issuedTools };
        var defaults = issuer.FilterTransferredDefaults(hard.WithTemplate(settings.MemberDefaults));
        var defaultTools = LimitTools(settings.MemberTools, issuedTools);
        hard.Locks.DemandUnchanged(hard, defaults, issuedTools, defaultTools);
        var permissions = issuer.FilterTransferredDefaults(defaults.WithTemplate(identity.Permissions));
        var tools = LimitTools(member.Tools, defaultTools);
        defaults.Locks.DemandUnchanged(defaults, permissions, defaultTools, tools);
        if (lockTools)
            permissions = permissions with { Locks = permissions.Locks.Union(new(AgentPolicyField.Tools, Workspaces: MemberWorkspaceFlags.All)) };
        var initial = member with { Identity = identity with { Permissions = permissions }, Tools = tools,
            PolicyCeiling = Issued(issued) with { Grants = grantLimit, Edges = edgeLimit } };
        return initial with { PolicyPrefill = Issued(initial) };
    }

    // In a snapshot null means unbounded. In a patch it means unchanged. Restore returns nullable fields to their host bounds.
    private static AgentPermissions ReadValues(AgentPermissions seed, TeamPolicy values, bool snapshot = false)
    {
        var d = seed.Dispatch;
        return (seed with
        {
            Approval = values.Approval ?? seed.Approval,
            Grants = values.Grants ?? seed.Grants,
            // Legacy snapshots omitted these masks. Preserve signed restrictions, never infer new rights.
            Transferable = values.Transferable ?? seed.Transferable,
            NonTransferable = values.NonTransferable ?? seed.NonTransferable,
            Edges = values.Edges ?? seed.Edges,
            ModelGrants = values.ModelGrants ?? seed.ModelGrants,
            RequirePublishCheck = values.RequirePublishCheck ?? seed.RequirePublishCheck,
            Dispatch = d with
            {
                Enabled = values.Enabled ?? d.Enabled,
                AllowedEffects = values.Effects ?? d.AllowedEffects,
                AllowedWorkspaces = values.Workspaces ?? d.AllowedWorkspaces,
                AllowAttach = values.AllowAttach ?? d.AllowAttach,
                AllowFork = values.AllowFork ?? d.AllowFork,
                AllowMcp = values.AllowMcp ?? d.AllowMcp,
                AllowSkills = values.AllowSkills ?? d.AllowSkills,
                AllowScripts = values.AllowScripts ?? d.AllowScripts,
                AllowExtensions = values.AllowExtensions ?? d.AllowExtensions,
                AllowModelOverride = values.AllowModelOverride ?? d.AllowModelOverride,
                MaxDepth = snapshot ? values.MaxDepth : values.MaxDepth ?? d.MaxDepth,
                MaxBatchSize = snapshot ? values.MaxBatchSize : values.MaxBatchSize ?? d.MaxBatchSize,
                MaxConcurrency = snapshot ? values.MaxConcurrency : values.MaxConcurrency ?? d.MaxConcurrency,
                MaxTurnsCeiling = snapshot ? values.MaxTurnsCeiling : values.MaxTurnsCeiling ?? d.MaxTurnsCeiling,
                AllowedModels = values.AllowedModels ?? d.AllowedModels,
                DefaultModel = snapshot ? values.DefaultModel : values.DefaultModel ?? d.DefaultModel,
                DefaultEffort = snapshot ? values.DefaultEffort : values.DefaultEffort ?? d.DefaultEffort,
            },
        }).Validate();
    }

    private static void DemandWithin(AgentPermissions requested, AgentPermissions limit,
        IReadOnlyList<string>? tools, IReadOnlyList<string>? allowedTools)
    {
        var d = requested.Dispatch;
        var max = limit.Dispatch;
        static bool Exceeds(int? n, int? bound) => bound != null && (n == null || n > bound);
        if (requested.Approval < limit.Approval || (requested.Grants & ~limit.Grants) != 0 ||
            (requested.Transferable & ~limit.Transferable) != 0 ||
            requested.NonTransferable.Union(limit.NonTransferable) != requested.NonTransferable ||
            (requested.ModelGrants & ~limit.ModelGrants) != 0 || (requested.Edges & ~limit.Edges) != 0 ||
            (d.AllowedEffects & ~max.AllowedEffects) != 0 || (d.AllowedWorkspaces & ~max.AllowedWorkspaces) != 0 ||
            d.Enabled && !max.Enabled || d.AllowAttach && !max.AllowAttach || d.AllowFork && !max.AllowFork ||
            d.AllowMcp && !max.AllowMcp || d.AllowSkills && !max.AllowSkills || d.AllowScripts && !max.AllowScripts ||
            d.AllowExtensions && !max.AllowExtensions || d.AllowModelOverride && !max.AllowModelOverride ||
            !requested.RequirePublishCheck && limit.RequirePublishCheck || Exceeds(d.MaxDepth, max.MaxDepth) ||
            Exceeds(d.MaxConcurrency, max.MaxConcurrency) || Exceeds(d.MaxBatchSize, max.MaxBatchSize) ||
            Exceeds(d.MaxTurnsCeiling, max.MaxTurnsCeiling) || allowedTools != null && (tools == null || tools.Except(allowedTools).Any()) ||
            max.AllowedModels.Count != 0 && (d.AllowedModels.Count == 0 || d.AllowedModels.Any(m => m.Contains('*')
                ? !max.AllowedModels.Contains(m, StringComparer.OrdinalIgnoreCase) : !max.IsModelAllowed(m))) ||
            d.DefaultModel is { } model && !d.IsModelAllowed(model))
            throw new UnauthorizedAccessException("超出宿主或当前操作者授权。");
    }

    // Launch restrictions and physical workspace boundaries must survive the idle rebind, even
    // after the original launch has gone away. The live parent and project policy remain dynamic.
    private static TeamPolicy ExecutionCeiling(TeamMember m, SessionLaunch? launch)
    {
        var original = CeilingOf(m);
        var identity = MemberIdentity(m);
        var hard = ReadValues(identity.Permissions, original, snapshot: true);
        var dispatch = InWorkspace(hard.Dispatch, m.Workspace);
        var tools = original.Tools;
        if (m.IsScribe) tools = LimitTools([CapabilityNames.Board], tools);
        if (launch?.Execution is { } exec)
        {
            if (exec.BlockAllTools) tools = [];
            else if (exec.AllowedToolNames is { Count: > 0 }) tools = LimitTools(tools, exec.AllowedToolNames);
            if (exec.PlanSafeOnly) dispatch = InWorkspace(dispatch, "shared_ro");
            dispatch = dispatch with { AllowedEffects = dispatch.AllowedEffects & (exec.AllowedEffects ?? ToolEffect.All) };
            hard = hard with { ModelGrants = hard.ModelGrants & (exec.GrantCeiling ?? ModelGrant.All) };
        }
        if (launch?.MaxIterations is > 0 and var turns && (dispatch.MaxTurnsCeiling == null || turns < dispatch.MaxTurnsCeiling))
            dispatch = dispatch with { MaxTurnsCeiling = turns };
        return Issued(m with { Identity = identity with { Permissions = hard with { Dispatch = dispatch } }, Tools = tools?.ToArray() });
    }

    internal static TeamMember ApplyPolicy(TeamMember m, TeamPolicy patch, bool human, TeamMember? parent,
        SecuritySettings? settings = null, SessionLaunch? launch = null, bool plan = false)
    {
        var identity = MemberIdentity(m);
        var p = identity.Permissions.Validate();
        if (m.OperatorId == null ? !human || parent != null : parent == null)
            throw new UnauthorizedAccessException("只有人类可调整根身份，下属必须由有效上级授权。");
        var original = ExecutionCeiling(m, launch);
        var prefill = m.PolicyPrefill ?? (parent == null ? Issued(m) : m.PolicyCeiling ?? Issued(m));
        if (m.PolicyPrefill?.Transferable == null) prefill = prefill with { Transferable = p.Transferable };
        if (m.PolicyPrefill?.NonTransferable == null) prefill = prefill with { NonTransferable = p.NonTransferable };
        var limit = ReadValues(p, original, snapshot: true);
        // Only the issuer's mask constrains this member. Its own mask is for the next generation.
        var upper = parent == null ? null : IssuerOf(identity, parent);
        var inherited = upper?.NonTransferable ?? default;
        if (upper != null) limit = upper.FilterTransferredDefaults(limit.Intersect(upper.DescendantCeiling()));
        if (settings != null)
            limit = limit with { Dispatch = limit.Dispatch.Intersect(settings.Dispatch),
                ModelGrants = limit.ModelGrants & ProjectGrants(settings, m) };
        if (plan) limit = limit with { Dispatch = InWorkspace(limit.Dispatch, "shared_ro") };
        if (upper != null && settings != null) limit = upper.FilterTransferredDefaults(limit);
        var basis = (patch.Reset ? ReadValues(p, prefill, snapshot: true) : p).Intersect(limit);
        string[]? allowedTools = inherited.Has(AgentPolicyField.Tools) ? [] : LimitTools(original.Tools, parent?.Tools);
        IReadOnlyList<string>? tools = LimitTools(patch.Reset ? prefill.Tools : m.Tools, allowedTools);
        const AgentPolicyField restorable = AgentPolicyField.Tools | AgentPolicyField.MaxDepth | AgentPolicyField.MaxBatchSize |
            AgentPolicyField.MaxConcurrency | AgentPolicyField.MaxTurnsCeiling | AgentPolicyField.DefaultModel | AgentPolicyField.DefaultEffort;
        if ((patch.Restore & ~restorable) != 0) throw new ArgumentException("restore 含不可恢复的字段。");
        bool Restore(AgentPolicyField field) => (patch.Restore & field) != 0;
        if (!human && (patch.Reset || patch.Locks != null || patch.Transferable != null || patch.NonTransferable != null))
            throw new UnauthorizedAccessException("仅人类可重置预填值、修改锁、传递掩码或覆盖受限项。");
        if (patch.Restore != AgentPolicyField.None)
        {
            var d = basis.Dispatch;
            var max = limit.Dispatch;
            basis = basis with { Dispatch = d with
            {
                MaxDepth = Restore(AgentPolicyField.MaxDepth) ? max.MaxDepth : d.MaxDepth,
                MaxBatchSize = Restore(AgentPolicyField.MaxBatchSize) ? max.MaxBatchSize : d.MaxBatchSize,
                MaxConcurrency = Restore(AgentPolicyField.MaxConcurrency) ? max.MaxConcurrency : d.MaxConcurrency,
                MaxTurnsCeiling = Restore(AgentPolicyField.MaxTurnsCeiling) ? max.MaxTurnsCeiling : d.MaxTurnsCeiling,
                DefaultModel = Restore(AgentPolicyField.DefaultModel) ? max.DefaultModel : d.DefaultModel,
                DefaultEffort = Restore(AgentPolicyField.DefaultEffort) ? max.DefaultEffort : d.DefaultEffort,
            } };
            if (Restore(AgentPolicyField.Tools)) tools = allowedTools;
        }
        var next = ReadValues(upper?.FilterTransferredDefaults(basis) ?? basis, patch);
        if (inherited.Has(AgentPolicyField.DefaultModel) && next.Dispatch.DefaultModel != null ||
            inherited.Has(AgentPolicyField.DefaultEffort) && next.Dispatch.DefaultEffort != null)
            throw new UnauthorizedAccessException("操作者未传递模型或推理档位的默认值。");
        tools = patch.Tools ?? tools;
        if (tools?.Any(string.IsNullOrWhiteSpace) == true) throw new ArgumentException("工具名不能为空。");
        if (!human && !next.Dispatch.AllowModelOverride && (p.Dispatch.DefaultModel != next.Dispatch.DefaultModel ||
            p.Dispatch.DefaultEffort != next.Dispatch.DefaultEffort)) throw new UnauthorizedAccessException("宿主未允许模型覆写。");
        DemandWithin(next, limit, tools, allowedTools);
        if (!human) p.Locks.DemandUnchanged(p, next, m.Tools, tools);
        if (patch.Locks is { } locks)
        {
            locks.Validate();
            next = next with { Locks = locks };
        }
        return m with { Identity = identity with { Permissions = next }, Tools = tools?.Distinct().ToArray(),
            PolicyCeiling = original, PolicyPrefill = prefill };
    }

    private TeamMember EffectivePolicy(TeamMember m, TeamMember? parent, HubSession? session, TeamPolicy values,
        bool human, SecuritySettings settings)
    {
        var identity = MemberIdentity(m);
        if (session != null)
        {
            var host = CollaborationHost(session);
            if (host.Agent!.TeamId != identity.TeamId) throw new UnauthorizedAccessException("会话与团队身份不符。");
            if (host.Permissions.Level > identity.Permissions.Approval)
                m = m with
                {
                    PolicyCeiling = CeilingOf(m), PolicyPrefill = m.PolicyPrefill ?? Issued(m),
                    Identity = identity with { Permissions = identity.Permissions with { Approval = host.Permissions.Level } }
                };
        }
        return ApplyPolicy(m, values, human, parent, settings, _services.Launches.Of(m.Id), session?.State.ExecutionMode == "plan");
    }

    // Project without editing the issuers. A dormant intermediate issuer cannot hide a stricter grandparent.
    private TeamMember? EffectiveIssuer(TeamSnapshot team, IEnumerable<string> chain, SecuritySettings settings)
    {
        TeamMember? upper = null;
        foreach (var key in chain.Reverse())
            upper = EffectivePolicy(Member(team, key), upper, _hub.FindLive(key), new(), true, settings);
        return upper;
    }

    internal async Task<TeamResult> PolicyAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        if (command.Policy is not { } patch || patch == new TeamPolicy()) throw new ArgumentException("缺少 policy 字段。");
        var id = Require(command.MemberId);
        await _creation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var team = Resolve(command.TeamId, actor);
            var target = Member(team, id);
            if (actor != null && (target.OperatorId == null || !MemberIdentity(target).OperatorChain.Contains(actor)))
                throw new UnauthorizedAccessException("模型只能调整下属成员的权限。");
            var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
            if (team.Members.Count(m => m.OperatorId == null) != 1)
                throw new UnauthorizedAccessException("无法确定唯一的团队根身份。");
            foreach (var m in team.Members)
            {
                var identity = MemberIdentity(m);
                if (identity.TeamId != team.Id) throw new UnauthorizedAccessException("成员身份与团队不匹配。");
                if (m.OperatorId == null) continue;
                if (!members.TryGetValue(m.OperatorId, out var issuer)) throw new UnauthorizedAccessException("成员缺失上级身份。");
                IssuerOf(identity, issuer);
            }
            // The creation gate fixes the subtree until the journal and every idle binding have switched together.
            var ids = team.Members.Where(m => m.Id == id || m.Identity!.OperatorChain.Contains(id))
                .OrderBy(m => m.Identity!.OperatorChain.Count).Select(m => m.Id).ToArray();
            return await _hub.RebindIdleAsync(ids, false, live =>
            {
                var settings = new SecurityPolicyStore(_services.Manager.Layout.Root).Current;
                lock (_gate)
                {
                    team = Get(team.Id);
                    if (actor != null && IsTerminated(Member(team, actor)))
                        throw new UnauthorizedAccessException("操作者已结束。");
                    var upper = EffectiveIssuer(team, MemberIdentity(target).OperatorChain, settings);
                    var updated = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
                    foreach (var key in ids)
                    {
                        var m = updated[key];
                        if (key == id && m.State != "idle" || Unsettled(m) || m.WaitCall != null || m.WaitingFor != null)
                            throw new InvalidOperationException("只有成员及其下属均空闲时才能调整权限。");
                        var parent = key == id ? upper : updated[m.OperatorId!];
                        updated[key] = EffectivePolicy(m, parent, live.GetValueOrDefault(key), key == id ? patch : new(), actor == null, settings);
                    }
                    team = team with { Members = team.Members.Select(m => updated[m.Id]).ToArray() };
                    token.ThrowIfCancellationRequested();
                    team = Save(team, "policy");
                    return new([View(team, actor)], Policy: Issued(Member(team, id)));
                }
            }, token).ConfigureAwait(false);
        }
        finally { _creation.Release(); }
    }

    private static KernelHost CollaborationHost(HubSession session)
    {
        if (session.Session.Chat is not NativeCSharpChatSession { Host: { Agent: not null, LabmenCapabilities: not null } host })
            throw new UnauthorizedAccessException("该会话没有协作授权。");
        var agent = AgentIdentity.Require(host.ResolveAgent == null ? host.Agent : host.ResolveAgent(), session.Info.Id);
        return host with { Agent = agent };
    }

    // MemberId is the existing ordinary session; OtherId optionally selects its operator (default: caller or root).
    internal async Task<TeamResult> AttachAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        var id = Require(command.MemberId);
        await _creation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var team = Resolve(command.TeamId, actor);
            if (_store.ForMember(id) != null) throw new UnauthorizedAccessException("该会话已在团队内。");
            var ownerId = command.OtherId ?? actor ?? team.Members.Single(m => m.OperatorId == null).Id;
            if (actor != null && ownerId != actor)
                throw new UnauthorizedAccessException("模型只能将已有会话接入自己名下。");
            var owner = Member(team, ownerId);
            if (actor != null && CannotAct(owner))
                throw new UnauthorizedAccessException("操作者已结束，不能接入新成员。");
            var (parent, pin) = await _hub.AcquireAsync(owner.Id, token).ConfigureAwait(false);
            using var lease = pin;
            var host = CollaborationHost(parent);
            var settings = new SecurityPolicyStore(_services.Manager.Layout.Root).Current;
            owner = EffectiveIssuer(team, [owner.Id, .. MemberIdentity(owner).OperatorChain], settings)!;
            var ownerIdentity = MemberIdentity(owner);
            var policy = settings.Dispatch.Intersect(host.Dispatch).Intersect(ownerIdentity.Permissions.Dispatch);
            if (!policy.Enabled || !policy.AllowAttach || owner.ForkKey != null || ownerIdentity.TeamId != team.Id)
                throw new UnauthorizedAccessException("当前操作者不允许接入。");
            return await _hub.RebindIdleAsync([id], true, live =>
            {
                var session = live[id];
                var incoming = CollaborationHost(session);
                if (session.Info.ProjectId != parent.Info.ProjectId || incoming.ManagedWorkspace || incoming.Agent!.TeamId != null ||
                    incoming.Agent.MemberId != id || incoming.Dispatch?.AllowAttach != true || _services.Launches.Of(id)?.Execution != null)
                    throw new UnauthorizedAccessException("只能接入同项目且允许接入的普通会话。");
                var mode = command.Workspace ?? owner.Workspace;
                var workspace = MemberWorkspaceExtensions.TryParse(mode) ?? throw new ArgumentException("无效的接入工作区。");
                var readOnly = parent.State.ExecutionMode == "plan" || session.State.ExecutionMode == "plan";
                var dispatch = policy.Intersect(incoming.Dispatch);
                if (!dispatch.Enabled || workspace == MemberWorkspace.Worktree || !dispatch.AllowedWorkspaces.Allows(workspace) ||
                    readOnly && workspace == MemberWorkspace.SharedRw)
                    throw new UnauthorizedAccessException("接入工作区未获授权。");
                var issuer = ownerIdentity with { Permissions = ownerIdentity.Permissions.Intersect(host.Agent!.Permissions) with
                    { Dispatch = policy, ModelGrants = ownerIdentity.Permissions.ModelGrants & host.GrantCeiling } };
                var identity = issuer.Delegate(id, team.Id, "default", incoming.Agent.Permissions with
                    { Approval = incoming.Permissions.Level, Dispatch = dispatch, ModelGrants = incoming.Agent.Permissions.ModelGrants & incoming.GrantCeiling });
                var delegated = identity.Permissions.Dispatch;
                if (!delegated.IsModelAllowed(session.State.Model ?? "") || !delegated.AllowModelOverride && session.State.Model != parent.State.Model)
                    throw new UnauthorizedAccessException("接入模型未获授权。");
                var attached = new TeamMember(id, session.Info.Name ?? "member", command.Goal ?? team.Goal, "idle", owner.Id,
                    workspace.ToWireName(), Identity: identity, Project: session.Info.ProjectPath, Tools: owner.Tools, Excluded: owner.Excluded)
                {
                    UsageThrough = ((KernelEventLog)((NativeCSharpChatSession)session.Session.Chat).KernelEvents).Count,
                };
                attached = InitializeMember(attached, owner, identity.Permissions, settings, incoming: incoming.Agent.Permissions);
                attached = ApplyPolicy(attached, command.Policy ?? new(), actor == null, owner, settings, _services.Launches.Of(id), readOnly);
                lock (_gate)
                {
                    team = Get(team.Id);
                    if (IsTerminated(Member(team, owner.Id))) throw new UnauthorizedAccessException("操作者已结束。");
                    token.ThrowIfCancellationRequested();
                    team = Save(team with { Members = [.. team.Members, attached], Edges = [.. team.Edges, new(owner.Id, id, "operator")] }, "attach");
                    return new([View(team, actor)], Policy: Issued(attached));
                }
            }, token).ConfigureAwait(false);
        }
        finally { _creation.Release(); }
    }
}
