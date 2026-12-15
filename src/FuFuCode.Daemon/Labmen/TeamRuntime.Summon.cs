using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static readonly string[] CollaborationTools =
    [
        CapabilityNames.Team,
        CapabilityNames.Msg,
        CapabilityNames.Board,
        CapabilityNames.Kernel,
        CapabilityNames.Recall,
    ];

    internal TeamMember? Binding(string id)
    {
        if (_creating.Value is { } pending)
            return pending with { Id = id, Identity = pending.Identity! with { MemberId = id } };
        return List().SelectMany(t => t.Members).FirstOrDefault(m => m.Id == id);
    }

    internal static bool Permitted(TeamMember member, CapabilityDescriptor descriptor)
    {
        var dispatch = member.Identity!.Permissions.Dispatch;
        if (!dispatch.AllowMcp && descriptor.Name == "mcp" || !dispatch.AllowSkills && descriptor.Name == "skill" ||
            !dispatch.AllowScripts && (descriptor.Name == "script" || descriptor.Source == ToolSource.Script) ||
            !dispatch.AllowExtensions && descriptor.Source == ToolSource.Extension) return false;
        if (descriptor.Name is "workspace" or "kernel_rollback" && member.ForkKey == null && !Allowed(member, AgentGrants.SharedRollback)) return false;
        if (member.Tools != null && !member.Tools.Contains(descriptor.Name)) return false;
        return member.Excluded?.Contains(descriptor.Name) != true;
    }

    private async Task<TeamResult> SummonAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        var origin = actor ?? Require(command.MemberId);
        var (parent, lease) = await _hub.AcquireAsync(origin, token);
        using var pin = lease;
        if (parent.Session.Chat is not NativeCSharpChatSession { Host: { } host } || host.LabmenCapabilities == null)
            throw new InvalidOperationException("该会话没有协作权限。");
        var policy = new FuFuCode.Core.Security.SecurityPolicyStore(_services.Manager.Layout.Root)
            .Current.Subagents.Intersect(host.Subagents);
        if (parent.State.ExecutionMode == "plan")
            policy = policy with { AllowedEffects = policy.AllowedEffects & (ToolEffect.Read | ToolEffect.Session),
                AllowedWorkspaces = policy.AllowedWorkspaces & (SubagentWorkspaceFlags.SharedRo | SubagentWorkspaceFlags.None) };
        var tasks = command.Tasks ?? [new TeamTask(Require(command.Goal))];
        if (!policy.Enabled || tasks.Length == 0 || tasks.Length > policy.MaxBatchSize || policy.MaxDepth == 0)
            throw new UnauthorizedAccessException("调集超出授权范围。");
        var registry = AgentRegistry.Discover(parent.Info.ProjectPath);
        var identity = (host.Agent ?? new(origin)) with { Permissions = (host.Agent?.Permissions ?? new()) with
            { Dispatch = policy, Approval = host.Permissions.Level } };
        var created = new List<(TeamMember Member, TeamNotice Initial, bool Forked)>();
        await _creation.WaitAsync(token);
        TeamSnapshot team;
        try
        {
            var current = List().FirstOrDefault(t => t.Members.Any(m => m.Id == origin));
            var id = current?.Id ?? Key();
            if (command.TeamId != null && command.TeamId != id) throw new UnauthorizedAccessException("不能跨团队调集。");
            var teamIdentity = identity with { TeamId = id };
            var headless = actor == null || !Hooks.HasInteractiveSubscriber(origin);
            var root = new TeamMember(origin, parent.Info.Name ?? "operator", command.Goal ?? tasks[0].Prompt, "idle", null, "shared_rw", Identity: teamIdentity);
            team = current ?? new(id, root.Goal, DateTimeOffset.UtcNow, [root], [], [], [], new(0,0,0,0,0,0,0,0,0), command.DoneWhen, headless);
            var owner = Member(team, origin);
            if (owner.State is "ended" or "canceled" || team.Members.Count(m => m.OperatorId == origin && Unsettled(m)) + tasks.Length > policy.MaxConcurrency)
                throw new UnauthorizedAccessException("操作者已结束或超出并发授权。");

            // 先完成整批参数与权限校验并构建规格，避免中途失败遗留孤儿会话和隔离目录。
            var specs = new List<(TeamMember Member, string Prompt, string? Model, string? Thinking, string ExecutionMode, int? MaxTurns, bool Forked)>(tasks.Length);
            foreach (var task in tasks)
            {
                Require(task.Prompt);
                if (!registry.TryGet(task.Template ?? "default", out var role)) throw new ArgumentException("未知角色模板。");
                var mode = task.Workspace ?? command.Workspace ?? (task.Template == null && owner.Workspace is "none" or "shared_ro" ? owner.Workspace : role.Workspace.ToWireName());
                var workspace = mode == "fork" ? SubagentWorkspace.Worktree : SubagentWorkspaceExtensions.TryParse(mode) ?? throw new ArgumentException("未知工作区。");
                if (!policy.AllowedWorkspaces.Allows(workspace) || role.Locked && workspace != role.Workspace ||
                    workspace == SubagentWorkspace.Worktree && !policy.AllowFork) throw new UnauthorizedAccessException("工作区未获授权。");
                var effects = workspace switch
                {
                    SubagentWorkspace.None => ToolEffect.Session,
                    SubagentWorkspace.SharedRo => ToolEffect.Read | ToolEffect.Session,
                    _ => ToolEffect.All
                };
                var key = Key();
                var agent = teamIdentity.Delegate(key, id, role.Name, role.Permissions);
                var dispatch = agent.Permissions.Dispatch;
                dispatch = dispatch with { AllowedEffects = dispatch.AllowedEffects & effects, AllowedWorkspaces = dispatch.AllowedWorkspaces & (workspace switch
                {
                    SubagentWorkspace.None => SubagentWorkspaceFlags.None,
                    SubagentWorkspace.SharedRo => SubagentWorkspaceFlags.None | SubagentWorkspaceFlags.SharedRo,
                    _ => SubagentWorkspaceFlags.All
                }) };
                agent = agent with { Permissions = agent.Permissions with { Dispatch = dispatch } };
                var excluded = new HashSet<string>([.. owner.Excluded ?? [], .. role.ExcludeTools], StringComparer.Ordinal);
                string[]? tools;
                if (role.UnrestrictedTools) tools = owner.Tools;
                else
                {
                    var roleTools = role.Tools.Count == 0
                        ? role.Tools
                        : role.Tools.Concat(CollaborationTools.Where(t => !excluded.Contains(t)));
                    tools = owner.Tools == null ? roleTools.Distinct(StringComparer.Ordinal).ToArray() : owner.Tools.Intersect(roleTools).ToArray();
                }
                var forkBranch = workspace == SubagentWorkspace.Worktree
                    ? (owner.ForkKey == null ? null : string.IsNullOrEmpty(owner.ForkBranch) ? key : owner.ForkBranch + "/" + key)
                    : owner.ForkBranch;
                var member = new TeamMember(key, task.Name ?? role.Name, task.Prompt, "running", origin,
                    workspace == SubagentWorkspace.Worktree ? "fork" : workspace.ToWireName(), Identity: agent,
                    ForkKey: workspace == SubagentWorkspace.Worktree ? key : owner.ForkKey, Project: parent.Info.ProjectPath,
                    Tools: tools, Excluded: excluded.Count == 0 ? null : excluded.ToArray(), ForkBranch: forkBranch);
                var childModel = !string.IsNullOrWhiteSpace(role.ModelId) && policy.AllowModelOverride && policy.IsModelAllowed(role.ModelId)
                    ? role.ModelId
                    : parent.State.Model;
                var childMode = NativeCSharpChatSession.ClampExecutionMode(parent.State.ExecutionMode ?? "manual", agent.Permissions.Approval);
                var prompt = string.IsNullOrWhiteSpace(role.SystemPrompt) ? task.Prompt : role.SystemPrompt + "\n\n" + task.Prompt;
                specs.Add((member, prompt, childModel, role.Effort ?? parent.State.ThinkingLevel, childMode, role.MaxTurns, workspace == SubagentWorkspace.Worktree));
            }

            try
            {
                foreach (var spec in specs)
                {
                    var member = spec.Member;
                    if (spec.Forked) PrepareFork(team, member, owner, token);
                    _creating.Value = member;
                    try
                    {
                        var session = await _hub.CreateAsync(new(parent.Info.ProjectPath, member.Name,
                            ExecutionMode: spec.ExecutionMode, Model: spec.Model, ThinkingLevel: spec.Thinking,
                            MaxIterations: spec.MaxTurns, CheckpointsMode: member.ForkKey != null ? "off" : null), token, focus: false);
                        member = Binding(session.Id)!;
                    }
                    finally { _creating.Value = null; }
                    created.Add((member, new(Key(), origin, member.Id, spec.Prompt, "wake", DateTimeOffset.UtcNow), spec.Forked));
                }
                lock (_gate)
                {
                    team = _store.Get(id) ?? Save(team, "created");
                    team = Save(team with { Members = [.. team.Members, .. created.Select(c => c.Member)],
                        Edges = [.. team.Edges, .. created.Select(c => new TeamEdge(origin, c.Member.Id, "operator"))] }, "summon");
                    foreach (var child in created) Save(team, "intent", child.Initial);
                }
            }
            catch
            {
                foreach (var item in created)
                {
                    try { await _hub.RetireSessionAsync(item.Member.Id).ConfigureAwait(false); } catch { }
                    if (item.Forked) TryDestroyFork(item.Member);
                }
                throw;
            }
        }
        finally { _creation.Release(); }
        foreach (var child in created) Dispatch(team.Id, child.Initial);
        return new([View(Get(team.Id), actor)]);
    }
}
