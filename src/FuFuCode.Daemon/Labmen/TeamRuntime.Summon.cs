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
        return _store.Binding(id);
    }

    internal static bool Permitted(TeamMember member, CapabilityDescriptor descriptor)
    {
        if (member.Identity?.MemberId != member.Id) return false;
        var dispatch = member.Identity.Permissions.Dispatch;
        if (!dispatch.AllowMcp && descriptor.Name == "mcp" || !dispatch.AllowSkills && descriptor.Name == "skill" ||
            !dispatch.AllowScripts && (descriptor.Name == "script" || descriptor.Source == ToolSource.Script) ||
            !dispatch.AllowExtensions && descriptor.Source == ToolSource.Extension) return false;
        if (member.OperatorId != null && descriptor.Name is "workspace" or "kernel_rollback" && member.ForkKey == null && !Allowed(member, AgentGrants.SharedRollback)) return false;
        if (member.Tools != null && !member.Tools.Contains(descriptor.Name)) return false;
        return member.Excluded?.Contains(descriptor.Name) != true;
    }

    // Resolve before creating any session in the batch. Never silently run an explicitly requested
    // task on another (potentially much more expensive) model. A template can pin either choice.
    internal static (string? Model, string? Effort) SelectMemberModel(AgentPermissions permissions, TeamTask task,
        string? templateModel, string? templateEffort, string? parentModel, string? parentEffort)
    {
        var policy = permissions.Dispatch;
        if (task.Model is { } id && (string.IsNullOrWhiteSpace(id) || id.Length > 200 || id.Any(char.IsControl)) ||
            task.Effort != null && string.IsNullOrWhiteSpace(task.Effort))
            throw new ArgumentException("成员模型或推理强度无效。");
        var model = task.Model?.Trim() ?? templateModel ?? (policy.AllowModelOverride ? policy.DefaultModel : null) ?? parentModel;
        var level = task.Effort ?? templateEffort ?? (policy.AllowModelOverride ? policy.DefaultEffort : null) ?? parentEffort;
        var effort = level == null ? null : ThinkingLevels.Normalize(level);
        if (effort != null && !ThinkingLevels.IsValidToken(effort)) throw new ArgumentException("成员推理强度无效。");
        if (!policy.AllowModelOverride && (model != parentModel || ThinkingLevels.Normalize(effort) != ThinkingLevels.Normalize(parentEffort)) ||
            templateModel != null && model != templateModel || templateEffort != null && effort != ThinkingLevels.Normalize(templateEffort) ||
            permissions.EffectiveLocks.Has(AgentPolicyField.DefaultModel) && model != (policy.DefaultModel ?? parentModel) ||
            permissions.EffectiveLocks.Has(AgentPolicyField.DefaultEffort) && ThinkingLevels.Normalize(effort) != ThinkingLevels.Normalize(policy.DefaultEffort ?? parentEffort) ||
            !policy.IsModelAllowed(model ?? ""))
            throw new UnauthorizedAccessException("成员模型或推理强度不符合模板、锁或宿主授权。");
        return (model, effort);
    }

    // A schedule may request a fresh batch, never attach to a team or act as a human operator.
    // Resolve authority from the saved origin under the same gate as attach and hook changes.
    internal Task<TeamResult> SummonScheduledAsync(string origin, string goal, TeamTask[] tasks, string? doneWhen,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(origin);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        if (tasks is not { Length: > 0 }) throw new ArgumentException("定时调集必须指定团队任务。");
        void CheckOrigin(TeamSnapshot? existing)
        {
            if (existing != null || Hooks.HasInteractiveSubscriber(origin) || _hub.FindLive(origin)?.State.Busy == true)
                throw new InvalidOperationException("定时调集需要未入队、未挂钩的空闲起源会话。");
            var manager = _services.Manager;
            var record = manager.Metadata.GetSession(origin);
            var project = manager.Metadata.GetProject(record.ProjectId);
            if (manager.GetProjectTrustStatus(project.Path).Decision != FuFuCode.Core.ProjectTrustDecision.Trust)
                throw new UnauthorizedAccessException("定时调集需要明确受信任的项目。");
        }
        return SummonAsync(new("summon", Goal: goal, Tasks: [.. tasks], DoneWhen: doneWhen),
            origin, token, authorizeOrigin: CheckOrigin);
    }

    private async Task<TeamResult> SummonAsync(TeamCommand command, string? actor, CancellationToken token, string? scribeModel = null,
        Action<TeamSnapshot?>? authorizeOrigin = null)
    {
        var origin = actor ?? Require(command.MemberId);
        var created = new List<(TeamMember Member, TeamNotice Initial, bool Forked)>();
        await _creation.WaitAsync(token);
        TeamSnapshot team;
        TeamSchedule schedule;
        try
        {
            var current = _store.ForMember(origin);
            authorizeOrigin?.Invoke(current);
            // A child would inherit this view or need a checkpoint of it. Neither is available
            // while a foreground batch owns the fork, including the time spent awaiting approval.
            if (current != null && Member(current, origin).ForkKey is { } forkKey)
            {
                lock (_gate)
                    if (_batchViews.Contains((current.Id, forkKey)))
                        throw new InvalidOperationException("该工作区正在执行前台批次，暂时不能调集成员。");
            }
            var (parent, lease) = await _hub.AcquireAsync(origin, token);
            using var pin = lease;
            var host = CollaborationHost(parent);
            var signed = AgentIdentity.Require(host.Agent, origin);
            if (signed.TeamId != current?.Id) throw new UnauthorizedAccessException("当前会话与团队身份不符。");
            var settings = new FuFuCode.Core.Security.SecurityPolicyStore(_services.Manager.Layout.Root).Current;
            var policy = signed.Permissions.Dispatch.Intersect(settings.Dispatch).Intersect(host.Dispatch);
            policy = policy with { AllowedEffects = policy.AllowedEffects & host.Allowed };
            if (parent.State.ExecutionMode == "plan")
                policy = policy with { AllowedEffects = policy.AllowedEffects & (ToolEffect.Read | ToolEffect.Session),
                    AllowedWorkspaces = policy.AllowedWorkspaces & (MemberWorkspaceFlags.SharedRo | MemberWorkspaceFlags.None) };
            var tasks = command.Tasks ?? [new TeamTask(Require(command.Goal))];
            if (!policy.Enabled || tasks.Length == 0 || tasks.Length > policy.MaxBatchSize || policy.MaxDepth == 0)
                throw new UnauthorizedAccessException("调集超出授权范围。");
            if (tasks.Any(t => t == null)) throw new ArgumentException("无效的团队任务。");
            var registry = AgentRegistry.Discover(parent.Info.ProjectPath);
            var identity = signed with { Permissions = signed.Permissions with
                { Dispatch = policy, Approval = (ApprovalLevel)Math.Max((int)host.Permissions.Level, (int)signed.Permissions.Approval),
                    ModelGrants = signed.Permissions.ModelGrants & host.GrantCeiling } };
            var id = current?.Id ?? Key();
            if (command.TeamId != null && command.TeamId != id) throw new UnauthorizedAccessException("不能跨团队调集。");
            var teamIdentity = identity with { TeamId = id };
            var headless = !Hooks.HasInteractiveSubscriber(origin);
            var execution = _services.Launches.Of(origin)?.Execution;
            if (execution is { BlockAllTools: true } || execution is { AllowedToolNames.Count: > 0 } && !execution.AllowedToolNames.Contains(CapabilityNames.Team))
                throw new UnauthorizedAccessException("起源会话未获准调集。");
            var root = new TeamMember(origin, parent.Info.Name ?? "operator", command.Goal ?? tasks[0].Prompt, parent.State.Busy ? "running" : "idle", null, "shared_rw", Identity: teamIdentity, Project: parent.Info.ProjectPath,
                Tools: execution?.AllowedToolNames is { Count: > 0 } allowed ? allowed.ToArray() : null)
            {
                UsageThrough = ((KernelEventLog)((NativeCSharpChatSession)parent.Session.Chat).KernelEvents).Count
            };
            team = current ?? new(id, root.Goal, DateTimeOffset.UtcNow, [root], [], [], [], new(0,0,0,0,0,0,0,0,0), command.DoneWhen, headless);
            var owner = Member(team, origin);
            var running = team.Members.Count(m => m.OperatorId == origin && OccupiesSlot(m));
            if (CannotAct(owner) || running + tasks.Length > policy.MaxConcurrency)
                throw new UnauthorizedAccessException("操作者已结束或超出并发授权。");
            schedule = await TeamSchedule.PlanAsync(_services.Manager.Settings.Current.TeamSchedule, tasks, running, token).ConfigureAwait(false);
            if (running + tasks.Length > schedule.MaxRunning) throw new UnauthorizedAccessException("调集超出本机调度策略的并发上限。");

            // 先完成整批参数与权限校验并构建规格，避免中途失败遗留孤儿会话和隔离目录。
            var specs = new List<(TeamMember Member, string Prompt, string? Model, string? Thinking, bool RequireEffort,
                string ExecutionMode, int? MaxTurns, bool Forked)>(tasks.Length);
            foreach (var task in tasks)
            {
                Require(task.Prompt);
                if (!registry.TryGet(task.Template ?? "default", out var role)) throw new ArgumentException("未知角色模板。");
                var mode = task.Workspace ?? command.Workspace ?? (task.Template == null && owner.Workspace is "none" or "shared_ro" ? owner.Workspace : role.Workspace.ToWireName());
                var workspace = mode == "fork" ? MemberWorkspace.Worktree : MemberWorkspaceExtensions.TryParse(mode) ?? throw new ArgumentException("未知工作区。");
                if (!policy.AllowedWorkspaces.Allows(workspace) || role.Locked && workspace != role.Workspace ||
                    workspace == MemberWorkspace.Worktree && !policy.AllowFork) throw new UnauthorizedAccessException("工作区未获授权。");
                var effects = workspace switch
                {
                    MemberWorkspace.None => ToolEffect.Session,
                    MemberWorkspace.SharedRo => ToolEffect.Read | ToolEffect.Session,
                    _ => ToolEffect.All
                };
                var key = Key();
                var agent = teamIdentity.Delegate(key, id, role.Name, role.Permissions);
                var dispatch = agent.Permissions.Dispatch;
                dispatch = dispatch with { AllowedEffects = dispatch.AllowedEffects & effects, AllowedWorkspaces = dispatch.AllowedWorkspaces & (workspace switch
                {
                    MemberWorkspace.None => MemberWorkspaceFlags.None,
                    MemberWorkspace.SharedRo => MemberWorkspaceFlags.None | MemberWorkspaceFlags.SharedRo,
                    _ => MemberWorkspaceFlags.All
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
                var forkBranch = workspace == MemberWorkspace.Worktree
                    ? (owner.ForkKey == null ? null : string.IsNullOrEmpty(owner.ForkBranch) ? key : owner.ForkBranch + "/" + key)
                    : owner.ForkBranch;
                var schema = role.OutputSchema ?? task.OutputSchema;
                if (task.OutputSchema != null && role.OutputSchema != null && task.OutputSchema != role.OutputSchema)
                    throw new ArgumentException("调用不能覆盖角色模板的输出约束。");
                var schemaMode = role.OutputSchema != null ? role.SchemaMode : task.SchemaMode ?? role.SchemaMode;
                if (!Enum.IsDefined(schemaMode)) throw new ArgumentException("无效的结构化输出模式。");
                TeamOutput.ValidateSchema(schema);
                var member = new TeamMember(key, task.Name ?? role.Name, task.Prompt, "running", origin,
                    workspace == MemberWorkspace.Worktree ? "fork" : workspace.ToWireName(), Identity: agent,
                    ForkKey: workspace == MemberWorkspace.Worktree ? key : owner.ForkKey, Project: parent.Info.ProjectPath,
                    Tools: tools, Excluded: excluded.Count == 0 ? null : excluded.ToArray(), ForkBranch: forkBranch,
                    OutputSchema: schema, SchemaMode: schemaMode)
                {
                    BatchDoneWhen = command.DoneWhen == team.DoneWhen || string.IsNullOrWhiteSpace(command.DoneWhen)
                        ? null : command.DoneWhen,
                };
                member = ApplySubscription(member, role);
                member = InitializeMember(member, owner, teamIdentity.Permissions.Delegate(), settings, role.Locked);
                if (scribeModel != null)
                {
                    if (member.Tools != null && !member.Tools.Contains(CapabilityNames.Board) || excluded.Contains(CapabilityNames.Board))
                        throw new UnauthorizedAccessException("书记没有读取事实板的权限。");
                    member = member with { Tools = [CapabilityNames.Board], IsScribe = true };
                }
                agent = MemberIdentity(member);
                var childPolicy = agent.Permissions.Dispatch;
                if (scribeModel != null && !childPolicy.AllowModelOverride)
                    throw new UnauthorizedAccessException("当前策略不允许使用指定书记模型。");
                var (childModel, effort) = SelectMemberModel(agent.Permissions, task, scribeModel ?? role.ModelId,
                    role.Effort, parent.State.Model, parent.State.ThinkingLevel);
                var childMode = NativeCSharpChatSession.ClampExecutionMode(parent.State.ExecutionMode ?? "manual", agent.Permissions.Approval);
                var prompt = string.IsNullOrWhiteSpace(role.SystemPrompt) ? task.Prompt : role.SystemPrompt + "\n\n" + task.Prompt;
                var requireEffort = effort != null && (task.Effort != null || role.Effort != null ||
                    agent.Permissions.EffectiveLocks.Has(AgentPolicyField.DefaultEffort) || !childPolicy.AllowModelOverride);
                specs.Add((member, TeamOutput.Prompt(prompt, schema), childModel, effort, requireEffort, childMode,
                    role.MaxTurns is { } turns && childPolicy.MaxTurnsCeiling is { } limit ? Math.Min(turns, limit) : role.MaxTurns ?? childPolicy.MaxTurnsCeiling, workspace == MemberWorkspace.Worktree));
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
                            ExecutionMode: spec.ExecutionMode, Model: spec.Model, ThinkingLevel: spec.RequireEffort ? null : spec.Thinking,
                            MaxIterations: spec.MaxTurns, CheckpointsMode: member.ForkKey != null ? "off" : null), token, focus: false);
                        member = Binding(session.Id)!;
                    }
                    catch
                    {
                        if (spec.Forked) TryDestroyFork(member);
                        throw;
                    }
                    finally { _creating.Value = null; }
                    created.Add((member, new(Key(), origin, member.Id, spec.Prompt, "wake", DateTimeOffset.UtcNow), spec.Forked));
                    if (spec.Forked || spec.RequireEffort)
                    {
                        var (child, childLease) = await _hub.AcquireAsync(member.Id, token).ConfigureAwait(false);
                        using var childPin = childLease;
                        if (spec.RequireEffort)
                            await child.SetMemberEffortAsync(spec.Thinking!, token).ConfigureAwait(false);
                        if (spec.Forked)
                            InheritBackground((KernelEventLog)((NativeCSharpChatSession)parent.Session.Chat).KernelEvents,
                                (KernelEventLog)((NativeCSharpChatSession)child.Session.Chat).KernelEvents, origin);
                    }
                }
                // Session preparation can include filesystem work. Recheck the origin before
                // committing any intent; a revoked or now-busy scheduled origin rolls back as a batch.
                authorizeOrigin?.Invoke(_store.ForMember(origin));
                lock (_gate)
                {
                    team = _store.Get(id) ?? team;
                    if (_pausedWaitTeams.Contains(id))
                        throw new InvalidOperationException("团队已随窗口挂起，请先重开对话或切换为继续运行。");
                    var latestOwner = Member(team, origin);
                    if (CannotAct(latestOwner))
                        throw new InvalidOperationException("操作者已结束。");
                    if (IsRoot(latestOwner) && latestOwner.State is "canceled" or "failed")
                        team = Replace(team, latestOwner with { State = parent.State.Busy ? "running" : "idle",
                            WaitingFor = null, WaitCall = null, WaitDeadline = null });
                    team = Save(team with { Members = [.. team.Members, .. created.Select(c => c.Member)],
                        Edges = [.. team.Edges, .. created.Select(c => new TeamEdge(origin, c.Member.Id, "operator"))] },
                        "summon", intents: created.Select(c => c.Initial).ToArray());
                }
            }
            catch
            {
                foreach (var item in created)
                {
                    try
                    {
                        // No intent was committed: this ID belongs only to the rejected batch.
                        await _hub.RetireSessionAsync(item.Member.Id).ConfigureAwait(false);
                        var manager = _services.Manager;
                        if (manager.Metadata.TryGetSession(item.Member.Id) != null)
                            FuFuCode.Core.SessionDeletion.Delete(manager.Layout, manager.Metadata, parent.Info.ProjectPath, item.Member.Id);
                    }
                    catch (Exception e) { _services.Log.Write($"Retire {item.Member.Id}: {e.Message}"); }
                    if (item.Forked) TryDestroyFork(item.Member);
                }
                throw;
            }
        }
        finally { _creation.Release(); }
        if (created.Any(c => c.Forked)) await SyncConflictWatchAsync(team.Id).ConfigureAwait(false);
        if (schedule.Order is { } order)
        {
            // Admission order only. The shared host pool still decides when a turn can run.
            foreach (var index in order) await DeliverAsync(team.Id, created[index].Initial, _shutdown.Token).ConfigureAwait(false);
        }
        else foreach (var child in created) Dispatch(team.Id, child.Initial);
        return new([View(Get(team.Id), actor)], scribeModel != null ? created.Single().Member.Id : null,
            CreatedMemberIds: created.Select(c => c.Member.Id).ToArray());
    }
}
