using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static TeamPolicy Issued(TeamMember m)
    {
        var p = m.Identity?.Permissions ?? throw new UnauthorizedAccessException("缺少成员授权。");
        var d = p.Dispatch;
        return new(p.Approval, d.AllowedEffects, p.Grants, p.Edges, d.AllowedWorkspaces, d.Enabled,
            d.AllowAttach, d.AllowFork, p.RequirePublishCheck, d.MaxDepth, d.MaxConcurrency, d.MaxBatchSize,
            m.Tools == null ? null : Array.AsReadOnly(m.Tools.ToArray()), d.AllowMcp, d.AllowSkills, d.AllowScripts, d.AllowExtensions);
    }

    // A patch is not an AgentIdentity. Neither identity, transferability, locks nor the original
    // ceiling can be supplied by a caller. Null in a patch is distinct from a zero mask or an empty list.
    private static TeamMember ApplyPolicy(TeamMember m, TeamPolicy patch, bool human, TeamMember? parent = null)
    {
        var current = Issued(m);
        var original = m.PolicyCeiling ?? current;
        var p = m.Identity!.Permissions;
        if (!human && (patch.Reset || patch.Approval != null && !p.Dispatch.AllowApprovalOverride ||
            patch.MaxDepth != null && !p.Dispatch.AllowMaxDepthOverride))
            throw new UnauthorizedAccessException("不允许模型恢复或覆盖该项授权。");
        var basis = patch.Reset ? original : current;
        var d = p.Dispatch with
        {
            Enabled = (patch.Enabled ?? basis.Enabled)!.Value,
            AllowedEffects = (patch.Effects ?? basis.Effects)!.Value,
            AllowedWorkspaces = (patch.Workspaces ?? basis.Workspaces)!.Value,
            AllowAttach = (patch.AllowAttach ?? basis.AllowAttach)!.Value,
            AllowFork = (patch.AllowFork ?? basis.AllowFork)!.Value,
            AllowMcp = (patch.AllowMcp ?? basis.AllowMcp)!.Value,
            AllowSkills = (patch.AllowSkills ?? basis.AllowSkills)!.Value,
            AllowScripts = (patch.AllowScripts ?? basis.AllowScripts)!.Value,
            AllowExtensions = (patch.AllowExtensions ?? basis.AllowExtensions)!.Value,
            MaxDepth = patch.MaxDepth ?? basis.MaxDepth,
            MaxBatchSize = patch.MaxBatchSize ?? basis.MaxBatchSize,
            MaxConcurrency = patch.MaxConcurrency ?? basis.MaxConcurrency,
        };
        d.Validate();
        var approval = (patch.Approval ?? basis.Approval)!.Value;
        var grants = (patch.Grants ?? basis.Grants)!.Value;
        var edges = (patch.Edges ?? basis.Edges)!.Value;
        var check = (patch.RequirePublishCheck ?? basis.RequirePublishCheck)!.Value;
        var tools = patch.Tools ?? basis.Tools;
        if (!Enum.IsDefined(approval) || tools?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("无效的审批级别或工具名。");
        var limit = human ? original : current;
        static bool Exceeds(int? n, int? max) => max != null && (n == null || n > max);
        if (approval < limit.Approval || (grants & ~limit.Grants) != 0 || (edges & ~limit.Edges) != 0 ||
            (d.AllowedEffects & ~limit.Effects) != 0 || (d.AllowedWorkspaces & ~limit.Workspaces) != 0 ||
            d.Enabled && limit.Enabled != true || d.AllowAttach && limit.AllowAttach != true ||
            d.AllowFork && limit.AllowFork != true || d.AllowMcp && limit.AllowMcp != true ||
            d.AllowSkills && limit.AllowSkills != true || d.AllowScripts && limit.AllowScripts != true ||
            d.AllowExtensions && limit.AllowExtensions != true || !check && limit.RequirePublishCheck == true ||
            Exceeds(d.MaxDepth, limit.MaxDepth) || Exceeds(d.MaxConcurrency, limit.MaxConcurrency) ||
            Exceeds(d.MaxBatchSize, limit.MaxBatchSize) || limit.Tools != null && (tools == null || tools.Except(limit.Tools).Any()))
            throw new UnauthorizedAccessException("超出原授权，或模型试图放宽权限。");

        // An existing child cannot retain a grant its operator just lost. Restoring a child's old
        // ceiling also intersects the operator's *current* authorization, not just its creation-time one.
        if (parent != null)
        {
            var upper = parent.Identity!.Permissions;
            var dispatch = upper.Dispatch;
            d = d.Intersect(dispatch with { MaxDepth = dispatch.MaxDepth is int depth ? Math.Max(0, depth - 1) : null });
            grants &= upper.Grants & upper.Transferable;
            edges &= upper.Edges;
            if (approval < upper.Approval) approval = upper.Approval;
            check |= upper.RequirePublishCheck;
            if (parent.Tools != null) tools = tools == null ? parent.Tools : tools.Intersect(parent.Tools).ToArray();
        }
        if (((p.Grants ^ grants) & p.Locked) != 0) throw new UnauthorizedAccessException("不能更改锁定授权。");
        var permissions = p with { Dispatch = d, Approval = approval, Grants = grants, Edges = edges, RequirePublishCheck = check };
        return m with { Identity = m.Identity with { Permissions = permissions }, Tools = tools?.Distinct().ToArray(), PolicyCeiling = original };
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
            if (target.OperatorId == null || target.Identity == null || actor != null && !target.Identity.OperatorChain.Contains(actor))
                throw new UnauthorizedAccessException("只能调整下属成员的权限。");
            // The creation gate fixes the subtree until the journal and every idle binding have switched together.
            var ids = team.Members.Where(m => m.Id == id || m.Identity?.OperatorChain.Contains(id) == true)
                .OrderBy(m => m.Identity!.OperatorChain.Count).Select(m => m.Id).ToArray();
            var global = new SecurityPolicyStore(_services.Manager.Layout.Root).Current.Subagents;
            return await _hub.RebindIdleAsync(ids, false, live =>
            {
                lock (_gate)
                {
                    team = Get(team.Id);
                    if (actor != null && Member(team, actor).State is "ended" or "canceled")
                        throw new UnauthorizedAccessException("操作者已结束。");
                    foreach (var key in ids)
                    {
                        var m = Member(team, key);
                        if (key == id && m.State != "idle" || Unsettled(m) || m.WaitCall != null || m.WaitingFor != null)
                            throw new InvalidOperationException("只有成员及其下属均空闲时才能调整权限。");
                        if (live.TryGetValue(key, out var session))
                        {
                            var host = CollaborationHost(session);
                            if (host.Permissions.Level > m.Identity!.Permissions.Approval)
                                m = m with
                                {
                                    PolicyCeiling = m.PolicyCeiling ?? Issued(m),
                                    Identity = m.Identity with { Permissions = m.Identity.Permissions with { Approval = host.Permissions.Level } }
                                };
                        }
                        var parent = Member(team, m.OperatorId);
                        if (key == id)
                        {
                            // A human restore is still bounded by today's host settings and operator approval.
                            var upper = parent.Identity!.Permissions;
                            var level = (_hub.FindLive(parent.Id)?.Session.Chat as NativeCSharpChatSession)?.Host?.Permissions.Level;
                            upper = upper with { Dispatch = upper.Dispatch.Intersect(global),
                                Approval = level is { } value && value > upper.Approval ? value : upper.Approval };
                            parent = parent with { Identity = parent.Identity with { Permissions = upper } };
                        }
                        var next = ApplyPolicy(m, key == id ? patch : new(), actor == null, parent);
                        team = Replace(team, next);
                    }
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
        return host;
    }

    // MemberId is the existing ordinary session; OtherId optionally selects its operator (default: root).
    internal async Task<TeamResult> AttachAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        if (actor != null) throw new UnauthorizedAccessException("接入已有会话需要人工操作。");
        var id = Require(command.MemberId);
        await _creation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var team = Resolve(command.TeamId, null);
            if (List().Any(t => t.Members.Any(m => m.Id == id))) throw new UnauthorizedAccessException("该会话已在团队内。");
            var owner = Member(team, command.OtherId ?? team.Members.Single(m => m.OperatorId == null).Id);
            var (parent, pin) = await _hub.AcquireAsync(owner.Id, token).ConfigureAwait(false);
            using var lease = pin;
            var host = CollaborationHost(parent);
            var policy = new SecurityPolicyStore(_services.Manager.Layout.Root).Current.Subagents.Intersect(host.Subagents);
            if (!policy.Enabled || !policy.AllowAttach || owner.ForkKey != null || owner.Identity?.Permissions.Dispatch.AllowAttach != true)
                throw new UnauthorizedAccessException("当前操作者不允许接入。");
            return await _hub.RebindIdleAsync([id], true, live =>
            {
                var session = live[id];
                var incoming = CollaborationHost(session);
                if (session.Info.ProjectId != parent.Info.ProjectId || incoming.ManagedWorkspace || incoming.Agent!.TeamId != null ||
                    incoming.Agent.MemberId != id || incoming.Subagents?.AllowAttach != true || _services.Launches.Of(id)?.Execution != null)
                    throw new UnauthorizedAccessException("只能接入同项目且允许接入的普通会话。");
                var mode = command.Workspace ?? owner.Workspace;
                var workspace = SubagentWorkspaceExtensions.TryParse(mode) ?? throw new ArgumentException("无效的接入工作区。");
                var readOnly = parent.State.ExecutionMode == "plan" || session.State.ExecutionMode == "plan";
                var dispatch = policy.Intersect(incoming.Subagents);
                if (!dispatch.Enabled || workspace == SubagentWorkspace.Worktree || !dispatch.AllowedWorkspaces.Allows(workspace) ||
                    readOnly && workspace == SubagentWorkspace.SharedRw || !dispatch.IsModelAllowed(session.State.Model ?? "") ||
                    !dispatch.AllowModelOverride && session.State.Model != parent.State.Model)
                    throw new UnauthorizedAccessException("接入工作区或模型未获授权。");
                var issuer = host.Agent! with { Permissions = host.Agent!.Permissions with { Dispatch = policy, Approval = host.Permissions.Level } };
                var identity = issuer.Delegate(id, team.Id, "default", incoming.Agent.Permissions with { Approval = incoming.Permissions.Level });
                var d = identity.Permissions.Dispatch;
                d = workspace switch
                {
                    SubagentWorkspace.None => d with { AllowedEffects = d.AllowedEffects & ToolEffect.Session,
                        AllowedWorkspaces = d.AllowedWorkspaces & SubagentWorkspaceFlags.None },
                    SubagentWorkspace.SharedRo => d with { AllowedEffects = d.AllowedEffects & (ToolEffect.Read | ToolEffect.Session),
                        AllowedWorkspaces = d.AllowedWorkspaces & (SubagentWorkspaceFlags.None | SubagentWorkspaceFlags.SharedRo) },
                    _ => d
                };
                identity = identity with { Permissions = identity.Permissions with { Dispatch = d } };
                var attached = new TeamMember(id, session.Info.Name ?? "member", command.Goal ?? team.Goal, "idle", owner.Id,
                    workspace.ToWireName(), Identity: identity, Project: session.Info.ProjectPath, Tools: owner.Tools, Excluded: owner.Excluded);
                attached = ApplyPolicy(attached, command.Policy ?? new(), true, owner);
                lock (_gate)
                {
                    team = Get(team.Id);
                    if (Member(team, owner.Id).State is "ended" or "canceled") throw new UnauthorizedAccessException("操作者已结束。");
                    token.ThrowIfCancellationRequested();
                    team = Save(team with { Members = [.. team.Members, attached], Edges = [.. team.Edges, new(owner.Id, id, "operator")] }, "attach");
                    return new([View(team, null)], Policy: Issued(attached));
                }
            }, token).ConfigureAwait(false);
        }
        finally { _creation.Release(); }
    }
}
