using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamPolicyTests
{
    public static void Run()
    {
        var checks = new Checks();
        var directory = Directory.CreateTempSubdirectory("fumo-policy-");
        try
        {
            var project = directory.FullName;
            CheckNonTransferable(checks, project);
            CheckRootPolicyAsync(checks, Path.Combine(project, "root-policy")).GetAwaiter().GetResult();
            var store = new SecurityPolicyStore(project);
            var defaults = new AgentPermissions
            {
                Approval = ApprovalLevel.Rules,
                Grants = AgentGrants.Publish | AgentGrants.DynamicTools,
                Edges = AgentEdges.Operator,
                ModelGrants = ModelGrant.SessionScripts,
                RequirePublishCheck = true,
                Dispatch = new() { AllowAttach = false, MaxDepth = 1, MaxConcurrency = 1, AllowedEffects = ToolEffect.Read },
                Locks = new(AgentPolicyField.AllowAttach | AgentPolicyField.AllowFork | AgentPolicyField.Approval |
                    AgentPolicyField.MaxDepth | AgentPolicyField.RequirePublishCheck | AgentPolicyField.Tools,
                    AgentGrants.Publish | AgentGrants.Introduce, AgentEdges.Operator | AgentEdges.Host,
                    ToolEffect.Read | ToolEffect.Write, MemberWorkspaceFlags.Worktree, ModelGrant.SessionScripts | ModelGrant.Parameters),
            };
            var projectMask = ModelGrant.Defaults | ModelGrant.Parameters;
            store.Update(s => s with { MemberDefaults = defaults, MemberTools = ["read_file"],
                ProjectModelGrants = new Dictionary<string, ModelGrant> { [project + Path.DirectorySeparatorChar] = projectMask } });
            var settings = new SecurityPolicyStore(project).Current;
            checks.Equal(defaults.Locks, settings.MemberDefaults.Locks, "member locks survive security settings round trip");
            checks.Equal(projectMask, settings.GrantsFor(project), "project grant paths normalize when loaded");
            checks.Throws<ArgumentException>(() => store.Update(s => s with { MemberDefaults = defaults with
                { Locks = new(ModelGrants: (ModelGrant)1024) } }), "unknown model lock bits rejected");

            var root = new AgentIdentity("root", "team") { Permissions = new()
            {
                Dispatch = new() { MaxDepth = 4, MaxConcurrency = 6, AllowedModels = ["fast-*"] },
                Transferable = AgentGrants.All & ~AgentGrants.EditTemplates,
            } };
            var parent = new TeamMember("root", "operator", "goal", "idle", null, "shared_rw", Identity: root,
                Tools: ["read_file", "write_file"], Project: project);
            var raw = new TeamMember("child", "member", "goal", "idle", "root", "shared_rw",
                Identity: root.Delegate("child", "team", "role"), Tools: parent.Tools, Project: project);
            TeamMember Issue(TeamMember member) => TeamRuntime.InitializeMember(member, parent, root.Permissions.Delegate(), settings);
            TeamMember Patch(TeamMember member, TeamPolicy patch, bool human = false) => TeamRuntime.ApplyPolicy(member, patch, human, parent);
            var child = Issue(raw);
            checks.Check(child.PolicyCeiling is { Approval: ApprovalLevel.Full, MaxDepth: 3 } &&
                child.PolicyPrefill is { Approval: ApprovalLevel.Rules, MaxDepth: 1, AllowAttach: false, AllowFork: true },
                "dispatch budget deducted once and prefill separated from host ceiling");
            var roundTrip = JsonSerializer.Deserialize<TeamMember>(JsonSerializer.Serialize(child))!;
            checks.Equal(defaults.Locks, TeamRuntime.Issued(roundTrip).Locks, "current lock mask survives a team journal round trip");
            checks.Check(TeamRuntime.Issued(roundTrip).Transferable == root.Permissions.Transferable &&
                roundTrip.PolicyCeiling?.Transferable == root.Permissions.Transferable && roundTrip.PolicyPrefill?.Transferable == root.Permissions.Transferable,
                "transfer mask survives the journal in current, hard and prefill policies");
            foreach (var (name, patch) in new (string Name, TeamPolicy Patch)[]
            {
                ("locked-off attach", new(AllowAttach: true)), ("locked-on fork", new(AllowFork: false)),
                ("approval tighten", new(Approval: ApprovalLevel.Human)), ("approval loosen", new(Approval: ApprovalLevel.Full)),
                ("depth reduction", new(MaxDepth: 0)), ("depth restoration", new(Restore: AgentPolicyField.MaxDepth)),
                ("publish check", new(RequirePublishCheck: false)), ("tools", new(Tools: [])),
                ("grant removal", new(Grants: AgentGrants.DynamicTools)), ("grant addition", new(Grants: defaults.Grants | AgentGrants.Introduce)),
                ("edge removal", new(Edges: AgentEdges.None)), ("edge addition", new(Edges: AgentEdges.Operator | AgentEdges.Host)),
                ("effect removal", new(Effects: ToolEffect.None)), ("effect addition", new(Effects: ToolEffect.Read | ToolEffect.Write)),
                ("workspace removal", new(Workspaces: MemberWorkspaceFlags.SharedRw)),
                ("model grant removal", new(ModelGrants: ModelGrant.None)), ("model grant addition", new(ModelGrants: ModelGrant.SessionScripts | ModelGrant.Parameters)),
                ("AI lock replacement", new(Locks: new())), ("AI reset", new(Reset: true)),
            })
                checks.Throws<UnauthorizedAccessException>(() => Patch(roundTrip, patch), "blocked " + name);
            checks.Check(Patch(child, new(AllowAttach: false, AllowFork: true, Tools: ["read_file"], MaxConcurrency: 5))
                .Identity!.Permissions.Dispatch.MaxConcurrency == 5, "identical locked values do not block unrelated changes");
            var unlocked = Patch(child, new(Locks: new()), human: true);
            var expanded = Patch(unlocked, new(AllowAttach: true, Approval: ApprovalLevel.Full, MaxDepth: 3, RequirePublishCheck: false,
                ModelGrants: projectMask, Effects: ToolEffect.Read | ToolEffect.Write, Tools: ["write_file"], DefaultModel: "fast-v2"));
            checks.Check(expanded.Identity!.Permissions is { Approval: ApprovalLevel.Full, Dispatch.AllowAttach: true } &&
                expanded.Tools!.SequenceEqual(["write_file"]) && expanded.PolicyPrefill!.AllowAttach == false,
                "human unlock permits changing an initially disabled value inside the host ceiling");
            var restored = Patch(Patch(expanded, new(MaxConcurrency: 1, MaxBatchSize: 1, Tools: [])),
                new(Restore: AgentPolicyField.MaxConcurrency | AgentPolicyField.MaxBatchSize | AgentPolicyField.Tools));
            checks.Check(restored.Identity!.Permissions.Dispatch is { MaxConcurrency: 6, MaxBatchSize: null } && restored.Tools!.Length == 2,
                "unlocked limits and tools can return to bounded or unbounded host values");
            var reset = Patch(restored, new(Reset: true), human: true);
            checks.Check(reset.Identity!.Permissions is { Dispatch.AllowAttach: false, Approval: ApprovalLevel.Rules } &&
                reset.Identity.Permissions.Locks == default, "reset restores prefill without silently re-locking");
            checks.Throws<UnauthorizedAccessException>(() => Patch(unlocked, new(MaxDepth: 4)), "hard delegated depth remains binding");
            checks.Throws<UnauthorizedAccessException>(() => Patch(unlocked, new(Grants: AgentGrants.EditTemplates)), "non-transferable grant cannot be restored");
            checks.Throws<UnauthorizedAccessException>(() => Patch(unlocked, new(Tools: ["run_command"])), "tool ceiling remains binding");
            checks.Throws<UnauthorizedAccessException>(() => Patch(unlocked, new(ModelGrants: ModelGrant.All), human: true), "project model ceiling still binds a human patch");
            checks.Throws<UnauthorizedAccessException>(() => Patch(unlocked, new(DefaultModel: "slow-v2")), "model whitelist remains binding");
            checks.Throws<UnauthorizedAccessException>(() => Patch(unlocked, new(AllowedModels: [])), "empty model list cannot remove whitelist");
            var readOnly = Patch(Issue(raw with { Workspace = "shared_ro" }), new(Locks: new()), human: true);
            checks.Throws<UnauthorizedAccessException>(() => Patch(readOnly, new(Effects: ToolEffect.Write)), "read-only workspace cannot gain write effects");
            var deniedParent = parent with { Identity = root with { Permissions = root.Permissions with { Grants = AgentGrants.None } } };
            checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(child, new(), false, deniedParent),
                "AI cannot indirectly strip a locked child grant by modifying its parent");
            checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(expanded, new(Grants: AgentGrants.Publish), false, deniedParent),
                "live operator revocation prevails over original ceiling");
            checks.Throws<UnauthorizedAccessException>(() => Patch(child with { Identity = null }, new(MaxConcurrency: 3)), "missing target identity denied");
            checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(child, new(), false, parent with { Identity = null }), "missing issuer identity denied");
            checks.Throws<UnauthorizedAccessException>(() => AgentIdentity.Require(root, "other"), "mismatched identity denied");
            checks.Throws<UnauthorizedAccessException>(() => Patch(child with
                { Identity = child.Identity! with { OperatorChain = ["root", "unrelated"] } }, new()), "forged operator chain denied");
            checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.InitializeMember(raw with { Workspace = "shared_ro" }, parent,
                root.Permissions.Delegate() with { Locks = new(Effects: ToolEffect.Write) }, settings),
                "workspace choice cannot silently clear a locked effect");
            checks.Throws<UnauthorizedAccessException>(() => child.Identity!.Delegate("next", "team", "role", new() { Dispatch = new() { AllowFork = false } }),
                "template cannot bypass a locked dispatch setting");

            AgentIdentity? active = expanded.Identity;
            var authority = new ModelAuthority(() => projectMask, ModelGrant.Parameters | ModelGrant.SessionScripts, () => active);
            checks.Equal(ModelGrant.Parameters | ModelGrant.SessionScripts, authority.Effective, "model grant intersection includes live identity");
            active = child.Identity;
            checks.Equal(ModelGrant.SessionScripts, authority.Effective, "changed member permissions immediately restrict authority");
            active = null;
            checks.Throws<UnauthorizedAccessException>(() => authority.Demand(ModelGrant.SessionScripts), "loss of session identity revokes model grants");
            static TeamCommand Parse(string body) => TeamTools.Parse(new("id", "team", body), "team");
            checks.Throws<ArgumentException>(() => Parse("""{"action":"policy","memberId":"child","policy":{"locks":{}}}"""), "tool rejects human-only locks");
            checks.Throws<ArgumentException>(() => Parse("""{"action":"policy","memberId":"child","policy":{"reset":true}}"""), "tool rejects human-only reset");
            var parsed = Parse("""{"action":"policy","memberId":"child","policy":{"modelGrants":"Parameters, SessionScripts","restore":"Tools, MaxDepth"}}""");
            checks.Check(parsed.Policy?.ModelGrants == (ModelGrant.Parameters | ModelGrant.SessionScripts) &&
                parsed.Policy.Restore == (AgentPolicyField.Tools | AgentPolicyField.MaxDepth), "tool accepts unlocked policy fields");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckNonTransferable(Checks checks, string project)
    {
        var denied = new AgentPolicyLocks(AgentPolicyField.Approval | AgentPolicyField.RequirePublishCheck | AgentPolicyField.Tools |
            AgentPolicyField.AllowAttach | AgentPolicyField.AllowSkills | AgentPolicyField.AllowMcp | AgentPolicyField.AllowScripts |
            AgentPolicyField.AllowExtensions | AgentPolicyField.AllowApprovalOverride | AgentPolicyField.AllowMaxDepthOverride |
            AgentPolicyField.AllowModelOverride | AgentPolicyField.DefaultModel | AgentPolicyField.DefaultEffort,
            AgentGrants.Publish, AgentEdges.Host, ToolEffect.Write, MemberWorkspaceFlags.Worktree, ModelGrant.SessionScripts);
        var local = new AgentPolicyLocks(AgentPolicyField.AllowFork, Grants: AgentGrants.Introduce);
        var issuer = AgentPermissions.UnrestrictedTemplate with
        {
            Transferable = AgentGrants.All & ~AgentGrants.ShareTools, NonTransferable = denied,
            Dispatch = new() { MaxDepth = 4, AllowedModels = ["fast-*"], DefaultModel = "fast-a", DefaultEffort = "high" },
        };
        var template = AgentPermissions.UnrestrictedTemplate with
        {
            NonTransferable = local, Dispatch = new() { DefaultModel = "fast-b", DefaultEffort = "low" },
        };
        var child = issuer.Delegate(template);
        checks.Check(child is { Approval: ApprovalLevel.Human, RequirePublishCheck: true } && child.Dispatch is
            { Enabled: true, MaxDepth: 3, AllowAttach: false, AllowFork: true, AllowSkills: false, AllowMcp: false, AllowScripts: false,
              AllowExtensions: false, AllowApprovalOverride: false, AllowMaxDepthOverride: false, AllowModelOverride: false,
              DefaultModel: null, DefaultEffort: null }, "delegation uses restrictive scalar values before applying a role");
        checks.Check(child.NonTransferable == denied.Union(local) && child.Grants == (issuer.Transferable & ~denied.Grants) &&
            child.Edges == (issuer.Edges & ~denied.Edges) && child.ModelGrants == (issuer.ModelGrants & ~denied.ModelGrants) &&
            child.Dispatch.AllowedEffects == (ToolEffect.All & ~denied.Effects) &&
            child.Dispatch.AllowedWorkspaces == (MemberWorkspaceFlags.All & ~denied.Workspaces),
            "negative masks compose with the original grant allow-mask and independently trim every flag set");
        var grandchild = child.Delegate();
        checks.Check(grandchild.NonTransferable == child.NonTransferable && !grandchild.Dispatch.AllowFork &&
            grandchild.Grants == (child.Grants & ~local.Grants) && grandchild.Dispatch.MaxDepth == 2,
            "a template's downstream deny mask starts one generation later and cannot undo inherited restrictions");
        checks.Throws<ArgumentException>(() => (issuer with { NonTransferable = new(Effects: (ToolEffect)1024) }).Delegate(),
            "reject unknown deny bits before issuance");
        checks.Throws<UnauthorizedAccessException>(() => (issuer with { Locks = new(AgentPolicyField.Transferable) }).Delegate(template),
            "a template cannot replace locked transfer rules");
        AgentPermissions Block(AgentPolicyField fields) => (issuer with { NonTransferable = new(fields) }).Delegate();
        var oneHop = Block(AgentPolicyField.Transferable);
        checks.Check(oneHop.Grants == issuer.Transferable && oneHop.Transferable == AgentGrants.None && oneHop.Delegate().Grants == AgentGrants.None,
            "a non-transferable grant mask permits direct use but forbids onward grants");
        foreach (var field in new[] { AgentPolicyField.Enabled, AgentPolicyField.MaxDepth, AgentPolicyField.MaxConcurrency,
                     AgentPolicyField.MaxBatchSize, AgentPolicyField.AllowedModels })
            checks.Throws<UnauthorizedAccessException>(() => Block(field).Delegate(), $"denying {field} stops further dispatch");
        var bounded = Block(AgentPolicyField.MaxDepth | AgentPolicyField.MaxConcurrency | AgentPolicyField.MaxBatchSize |
            AgentPolicyField.MaxTurnsCeiling | AgentPolicyField.AllowedModels).Dispatch;
        checks.Check(bounded is { MaxDepth: 0, MaxConcurrency: 1, MaxBatchSize: 1, MaxTurnsCeiling: 1, AllowModelOverride: false } &&
            bounded.IsModelAllowed("fast-a") && !bounded.IsModelAllowed("slow-a"),
            "denied bounds cannot turn into null or an unrestricted empty model list");
        checks.Throws<UnauthorizedAccessException>(() => (issuer with { NonTransferable = new(AgentPolicyField.AllowedModels) })
            .Delegate(new() { Dispatch = new() { AllowedModels = ["slow-*"] } }),
            "a disjoint role cannot turn a protected allowlist into an empty unrestricted one");

        var owner = new TeamMember("owner", "owner", "goal", "idle", null, "shared_rw", Project: project,
            Identity: new("owner", "team") { Permissions = issuer });
        var raw = new TeamMember("child", "child", "goal", "idle", owner.Id, "shared_rw", Project: project,
            Identity: owner.Identity!.Delegate("child", "team", "role", template), Tools: ["read_file"]);
        var settings = new SecuritySettings { ModelGrants = ModelGrant.All, MemberTools = ["read_file"],
            MemberDefaults = AgentPermissions.UnrestrictedTemplate with { Dispatch = template.Dispatch }, Dispatch = template.Dispatch };
        var issued = TeamRuntime.InitializeMember(raw, owner, issuer.Delegate(), settings);
        var replay = JsonSerializer.Deserialize<TeamMember>(JsonSerializer.Serialize(issued))!;
        TeamMember Patch(TeamMember m, TeamPolicy patch) => TeamRuntime.ApplyPolicy(m, patch, true, owner, settings);
        checks.Check(replay.PolicyCeiling is { Tools.Count: 0 } ceiling && ceiling.NonTransferable == denied &&
            replay.PolicyPrefill?.NonTransferable == child.NonTransferable && TeamRuntime.Issued(replay).NonTransferable == child.NonTransferable,
            "signed ceiling, prefill and current deny masks survive a journal round trip");
        foreach (var (name, patch) in new (string, TeamPolicy)[]
        {
            ("tools", new(Tools: ["read_file"])), ("model default", new(DefaultModel: "fast-c")), ("effort", new(DefaultEffort: "high")),
            ("model allowlist", new(AllowedModels: [])), ("effects", new(Effects: ToolEffect.Write)), ("edge", new(Edges: AgentEdges.Host)),
            ("grants", new(Grants: AgentGrants.Publish)), ("transfer rules", new(NonTransferable: new())),
        })
            checks.Throws<UnauthorizedAccessException>(() => Patch(replay, patch), $"a policy patch cannot regain blocked {name}");
        var cleared = Patch(replay, new(NonTransferable: denied));
        var reset = Patch(cleared, new(Reset: true));
        checks.Check(cleared.Identity!.Permissions.NonTransferable == denied && reset.Identity!.Permissions.NonTransferable == child.NonTransferable &&
            reset.Tools is { Length: 0 } && reset.Identity.Permissions.Dispatch is { DefaultModel: null, DefaultEffort: null },
            "human reset restores the local prefill but no fallback reintroduces denied tools or model defaults");
        var oldPermissions = JsonSerializer.Deserialize<AgentPermissions>("""{"Transferable":1}""")!;
        checks.Check(oldPermissions.NonTransferable == default && oldPermissions.Delegate().Grants == AgentGrants.Publish,
            "a pre-mask identity retains its original grant delegation limit");
        var legacy = JsonSerializer.Deserialize<TeamPolicy>("{}")!;
        var migrated = Patch(replay with { PolicyCeiling = legacy, PolicyPrefill = legacy }, new(Reset: true));
        checks.Check(migrated.PolicyCeiling?.NonTransferable == child.NonTransferable && migrated.PolicyPrefill?.NonTransferable == child.NonTransferable,
            "a legacy snapshot freezes the signed deny mask rather than inventing an unrestricted one");
        checks.Throws<UnauthorizedAccessException>(() => Patch(migrated, new(NonTransferable: denied)),
            "a legacy hard mask survives human reset");
    }

    private static async Task CheckRootPolicyAsync(Checks checks, string data)
    {
        var storeInit = new SecurityPolicyStore(data);
        var settings = storeInit.Current with { ModelGrants = ModelGrant.Defaults };
        storeInit.Update(_ => settings);
        var root = new TeamMember("root", "root", "goal", "idle", null, "shared_rw", Identity: new("root", "team"), Project: data);
        TeamMember Issue(TeamMember parent, string id)
        {
            var issuer = parent.Identity!;
            var member = new TeamMember(id, id, "goal", "idle", parent.Id, "shared_rw",
                Identity: issuer.Delegate(id, "team", "default"), Project: data);
            return TeamRuntime.InitializeMember(member, parent, issuer.Permissions.Delegate(), settings);
        }
        const AgentGrants extra = AgentGrants.Escalate | AgentGrants.SharedRollback | AgentGrants.ShareTools;
        var optIn = new TeamPolicy(Grants: AgentGrants.Default | extra, Edges: AgentEdges.All);
        var left = Issue(root, "left");
        var right = Issue(root, "right");
        var leaf = Issue(left, "leaf");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(root, optIn, false, null),
            "a model cannot use a missing parent to modify the root");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(left, optIn, true, null),
            "a missing issuer never turns a subordinate into a root");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(root with { PolicyCeiling = TeamRuntime.Issued(root) }, optIn, true, null),
            "the signed root ceiling overrides the built-in opt-in defaults");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(root, new(AllowFork: true), true, null,
            settings with { Dispatch = new() { AllowFork = false } }), "a human cannot override the security dispatch ceiling");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(root, new(ModelGrants: ModelGrant.All), true, null, settings),
            "the root cannot override the project model ceiling");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(root, new(Effects: ToolEffect.Write), true, null, settings, plan: true),
            "plan mode applies to the root too");
        var launch = new SessionLaunch(null, null, 3, new(AllowedEffects: ToolEffect.Read | ToolEffect.Session,
            GrantCeiling: ModelGrant.SessionScripts, AllowedToolNames: ["team", "read_file"], PlanSafeOnly: true));
        var bounded = TeamRuntime.ApplyPolicy(root, optIn, true, null, settings, launch);
        foreach (var (name, attempt) in new (string, TeamPolicy)[]
        {
            ("effects", new(Effects: ToolEffect.Execute)), ("workspace", new(Workspaces: MemberWorkspaceFlags.All)),
            ("tools", new(Tools: ["write_file"])), ("model", new(ModelGrants: ModelGrant.Defaults)), ("turns", new(MaxTurnsCeiling: 4)),
        })
            checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(bounded, attempt, true, null, settings),
                $"root rebind retains the execution {name} ceiling");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(root, new(Tools: ["team"]), true, null, settings,
            new(null, null, Execution: new(BlockAllTools: true))), "a blocked execution cannot re-enable tools");
        var openedRoot = TeamRuntime.ApplyPolicy(root, optIn, true, null, settings);
        var attached = TeamRuntime.InitializeMember(left, openedRoot, left.Identity!.Permissions, settings, incoming: new());
        checks.Check(TeamRuntime.ApplyPolicy(attached, optIn, true, openedRoot, settings).Identity!.Permissions.Edges == AgentEdges.All,
            "an attached ordinary identity may opt in under an authorized root");
        var restricted = TeamRuntime.InitializeMember(left, openedRoot,
            left.Identity.Permissions with { Grants = AgentGrants.None, Edges = AgentEdges.Operator }, settings, incoming: new());
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(restricted, optIn, true, openedRoot, settings),
            "a separate execution ceiling on an attached identity still wins");
        var limited = root with { Identity = root.Identity! with { Permissions = new() { Transferable = AgentGrants.Default } } };
        var limitedChild = Issue(limited, "limited");
        limited = TeamRuntime.ApplyPolicy(limited, optIn, true, null, settings);
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(limitedChild, optIn, true, limited, settings),
            "non-transferable opt-in rights never reach a child");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(limited, new(Transferable: AgentGrants.All), true, null, settings),
            "a human cannot remove a host-issued root transfer ceiling");
        var incoming = TeamRuntime.InitializeMember(left, root, left.Identity.Permissions, settings,
            incoming: new() { Transferable = AgentGrants.Publish });
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(incoming, new(Transferable: AgentGrants.All), true, root, settings),
            "an attached identity retains its own transfer ceiling");
        var locked = TeamRuntime.ApplyPolicy(left, new(Transferable: AgentGrants.Publish, Locks: new(AgentPolicyField.Transferable)), true, root, settings);
        var noTransfer = TeamRuntime.ApplyPolicy(root, new(Transferable: AgentGrants.None), true, null, settings);
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(locked, new(), false, noTransfer, settings),
            "a model cannot indirectly change a locked transfer mask");
        var legacyPolicy = JsonSerializer.Deserialize<TeamPolicy>("{}")!;
        var legacy = locked with { PolicyCeiling = legacyPolicy, PolicyPrefill = legacyPolicy };
        var frozen = TeamRuntime.ApplyPolicy(legacy, new(Transferable: AgentGrants.None, Locks: new()), true, root, settings);
        checks.Check(frozen.PolicyCeiling?.Transferable == AgentGrants.Publish && frozen.PolicyPrefill?.Transferable == AgentGrants.Publish,
            "missing legacy transfer fields freeze the signed mask, not All");
        checks.Throws<UnauthorizedAccessException>(() => TeamRuntime.ApplyPolicy(frozen, new(Transferable: AgentGrants.All), true, root, settings),
            "unlocking a legacy mask cannot widen its hard ceiling");
        var restored = TeamRuntime.ApplyPolicy(frozen, new(Reset: true), true, root, settings);
        checks.Check(restored.Identity!.Permissions.Transferable == AgentGrants.Publish && restored.Identity.Permissions.Locks == default,
            "human reset restores the original transfer prefill without re-locking it");

        // Replay an idle tree with no running model or external session. Exercise the same locked
        // journal transition as a real policy command, including peer materialization and revocation.
        using (var store = new TeamStore(data))
            store.Append("team", "created", new("team", "goal", DateTimeOffset.UtcNow, [leaf, left, right, root],
                [new("root", "left", "operator"), new("root", "right", "operator"), new("left", "leaf", "operator")],
                [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0)));
        await using var host = await HostRuntime.StartAsync(new(new(data)) { ExtensionRoots = [], SchedulePollInterval = TimeSpan.Zero });
        var runtime = host.Hub.Teams;
        Task<TeamResult> Policy(string id, TeamPolicy patch, string? actor = null) =>
            runtime.ExecuteAsync(new("policy", "team", id, Policy: patch), actor, default);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("root", optIn, "root"), "root model cannot edit itself");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("root", optIn, "left"), "a child cannot edit the root");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", optIn), "human opt-in must start at the root");
        var opened = (await Policy("root", optIn)).Teams.Single();
        var signed = opened.Members.Single(m => m.Id == "root");
        checks.Check(signed.Policy is { Edges: AgentEdges.All } current && current.Grants == optIn.Grants &&
            signed.PolicyPrefill?.Grants == AgentGrants.Default && signed.PolicyPrefill.Edges == (AgentEdges.All & ~AgentEdges.Peer) &&
            opened.Members.Where(m => m.OperatorId != null).All(m => m.Policy!.Grants == AgentGrants.Default),
            "human opt-in changes root authority without implicitly granting existing descendants");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("leaf", optIn), "a stricter intermediate operator remains binding");
        var one = (await Policy("left", optIn)).Teams.Single();
        checks.Check(!one.Edges.Any(e => e.Kind == "peer"), "one sibling opt-in does not create a peer edge");
        var both = (await Policy("right", optIn)).Teams.Single();
        checks.Check(both.Edges.Count(e => e.Kind == "peer") == 1, "both sibling opt-ins create one peer edge");
        var granted = await Policy("leaf", optIn, "left");
        checks.Check(granted.Policy is { Edges: AgentEdges.All } delegated && delegated.Grants == optIn.Grants,
            "unlocked opt-ins propagate when delegated through every issuer");
        const AgentGrants reduced = AgentGrants.All & ~AgentGrants.ShareTools;
        var narrow = new TeamPolicy(Transferable: reduced);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", narrow, "root"),
            "an operator model cannot narrow an unlocked transfer mask via the runtime");
        var cut = (await Policy("root", narrow)).Teams.Single();
        bool DescendantsRestricted(TeamSnapshot team) => team.Members.Where(m => m.OperatorId != null).All(m =>
            m.Policy?.Grants == (optIn.Grants & reduced) && m.Policy?.Transferable == reduced && m.PolicyPrefill?.Transferable == AgentGrants.All);
        checks.Check(cut.Members.Single(m => m.Id == "root").Policy?.Grants == optIn.Grants && DescendantsRestricted(cut),
            "a transfer cut preserves the issuer's own grant but strips grants and transfer masks at every lower level");
        var widen = new TeamPolicy(Transferable: AgentGrants.All);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", widen), "even a human cannot exceed the live issuer's transfer mask");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", optIn), "the child cannot regain a non-transferable grant");
        var reopened = (await Policy("root", widen)).Teams.Single();
        checks.Check(DescendantsRestricted(reopened), "widening the issuer's mask cannot silently regrant child or grandchild authority");
        await Policy("left", optIn);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("leaf", optIn), "the intermediate mask must be reopened independently");
        var opted = (await Policy("left", widen)).Teams.Single();
        checks.Check(opted.Members.Single(m => m.Id == "leaf").Policy?.Transferable == reduced &&
            opted.Members.Single(m => m.Id == "leaf").Policy?.Grants == (optIn.Grants & reduced),
            "an explicit intermediate opt-in still does not regrant the leaf");
        var revoked = (await Policy("root", new(Reset: true))).Teams.Single();
        checks.Check(!revoked.Edges.Any(e => e.Kind == "peer") && revoked.Members.All(m => m.Policy!.Grants == AgentGrants.Default &&
            m.Policy.Edges == (AgentEdges.All & ~AgentEdges.Peer)), "root reset atomically revokes peer and extra grants across the entire subtree");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", optIn, "root"), "the root model cannot restore revoked authority");

        var local = new AgentPolicyLocks(AgentPolicyField.AllowFork, ModelGrants: ModelGrant.SessionCSharp);
        var deny = new AgentPolicyLocks(AgentPolicyField.Tools | AgentPolicyField.Approval | AgentPolicyField.RequirePublishCheck |
            AgentPolicyField.MaxDepth | AgentPolicyField.MaxTurnsCeiling, AgentGrants.Publish, AgentEdges.Introduction,
            ToolEffect.Write, MemberWorkspaceFlags.SharedRw, ModelGrant.SessionScripts);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", new(NonTransferable: local), "root"),
            "a model cannot change even an unlocked downstream deny mask");
        await Policy("left", new(NonTransferable: local));
        var capped = (await Policy("root", new(NonTransferable: deny))).Teams.Single();
        var sender = capped.Members.Single(m => m.Id == "root").Policy!;
        checks.Check(sender is { Approval: ApprovalLevel.Full, RequirePublishCheck: false, Tools: null, MaxDepth: null, MaxTurnsCeiling: null } &&
            sender.NonTransferable == deny && sender.Grants == AgentGrants.Default, "deny masks never cut the issuer's own authority");
        checks.Check(capped.Members.Where(m => m.OperatorId != null).All(m => m.Policy is
            { Tools.Count: 0, Approval: ApprovalLevel.Human, RequirePublishCheck: true, MaxDepth: 0, MaxTurnsCeiling: 1 } p &&
            p.Grants == (AgentGrants.Default & ~AgentGrants.Publish) && (p.Effects & ToolEffect.Write) == ToolEffect.None &&
            (p.Edges & AgentEdges.Introduction) == AgentEdges.None && (p.Workspaces & MemberWorkspaceFlags.SharedRw) == MemberWorkspaceFlags.Empty &&
            (p.ModelGrants & ModelGrant.SessionScripts) == ModelGrant.None && p.NonTransferable == (m.Id == "right" ? deny : deny.Union(local))),
            "one idle-tree transition cuts all dimensions and unions locally added restrictions through depth zero");
        checks.Check(capped.Members.Single(m => m.Id == "left").Policy!.AllowFork == true &&
            capped.Members.Single(m => m.Id == "leaf").Policy is { AllowFork: false, ModelGrants: ModelGrant.None },
            "an intermediate restriction applies only to the next generation");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => Policy("left", new(NonTransferable: local)),
            "a human cannot remove the live ancestor mask from a child");
        var released = (await Policy("root", new(NonTransferable: new()))).Teams.Single();
        checks.Check(released.Members.Where(m => m.OperatorId != null).All(m => m.Policy is { Tools.Count: 0, MaxDepth: 0 } &&
            m.Policy.NonTransferable == (m.Id == "right" ? deny : deny.Union(local))),
            "loosening an ancestor mask does not silently elevate existing descendants");

        // Single-lock authority: AllowApprovalOverride=false / AllowMaxDepthOverride=false without Locks bits
        // no longer double-block an unlocked child's Approval / MaxDepth changes inside the host ceiling.
        var unlockIdentity = new AgentIdentity("unlock-root", "team")
        {
            Permissions = new() { Dispatch = new() { MaxDepth = 4 } }
        };
        var unlockParent = new TeamMember("unlock-root", "operator", "goal", "idle", null, "shared_rw",
            Identity: unlockIdentity, Tools: ["read_file"], Project: data);
        var unlockPolicy = new SecuritySettings
        {
            Dispatch = new()
            {
                Enabled = true,
                MaxDepth = 4,
                AllowApprovalOverride = false,
                AllowMaxDepthOverride = false,
            },
            MemberDefaults = new()
            {
                Approval = ApprovalLevel.Rules,
                Dispatch = new() { MaxDepth = 1 },
                Locks = default,
            }
        };
        var singleLockChild = TeamRuntime.InitializeMember(
            new TeamMember("unlock-child", "member", "goal", "idle", "unlock-root", "shared_rw",
                Identity: unlockIdentity.Delegate("unlock-child", "team", "role"), Tools: unlockParent.Tools, Project: data),
            unlockParent,
            unlockIdentity.Permissions.Delegate(),
            unlockPolicy);
        var singleLockPatched = TeamRuntime.ApplyPolicy(
            singleLockChild,
            new(Approval: ApprovalLevel.Full, MaxDepth: 3),
            human: false,
            unlockParent,
            unlockPolicy);
        checks.Check(singleLockPatched.Identity!.Permissions is { Approval: ApprovalLevel.Full, Dispatch.MaxDepth: 3 },
            "single-lock authority allows unlocked Approval and MaxDepth updates even when legacy override flags are false");

        CheckChildSubsetParentMatrix(checks, data);
        CheckCliUnifiedLocksAsync(checks, data).GetAwaiter().GetResult();
    }

    private static void CheckChildSubsetParentMatrix(Checks checks, string data)
    {
        var rng = new Random(20261218);
        ApprovalLevel[] approvals = [ApprovalLevel.Full, ApprovalLevel.Automatic, ApprovalLevel.Rules, ApprovalLevel.Human];
        string[] workspaces = ["shared_rw", "shared_ro", "worktree", "none"];
        string[][] toolPools = [["read_file"], ["read_file", "write_file"], ["read_file", "write_file", "run_command"]];
        string[][] modelPools = [[], ["fast-*"], ["fast-a", "fast-b"]];

        for (var i = 0; i < 48; i++)
        {
            var parentApproval = approvals[rng.Next(approvals.Length)];
            var parentGrants = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1);
            var parentTransferable = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1);
            var parentEdges = (AgentEdges)rng.Next(0, (int)AgentEdges.All + 1);
            var parentModels = (ModelGrant)rng.Next(0, (int)ModelGrant.All + 1);
            var parentEffects = (ToolEffect)rng.Next(1, (int)ToolEffect.All + 1);
            var parentWorkspaces = (MemberWorkspaceFlags)rng.Next(1, (int)MemberWorkspaceFlags.All + 1);
            var parentMaxDepth = rng.Next(1, 5);
            var parentMaxConc = rng.Next(1, 6);
            var parentAllowedModels = modelPools[rng.Next(modelPools.Length)];
            var parentTools = toolPools[rng.Next(toolPools.Length)];

            var parentPerms = new AgentPermissions
            {
                Approval = parentApproval,
                Grants = parentGrants,
                Transferable = parentTransferable,
                Edges = parentEdges,
                ModelGrants = parentModels,
                RequirePublishCheck = rng.Next(2) == 0,
                Dispatch = new()
                {
                    Enabled = true,
                    AllowAttach = rng.Next(2) == 0,
                    AllowFork = rng.Next(2) == 0,
                    AllowSkills = rng.Next(2) == 0,
                    AllowMcp = rng.Next(2) == 0,
                    AllowScripts = rng.Next(2) == 0,
                    AllowExtensions = rng.Next(2) == 0,
                    MaxDepth = parentMaxDepth,
                    MaxConcurrency = parentMaxConc,
                    AllowedEffects = parentEffects,
                    AllowedWorkspaces = parentWorkspaces,
                    AllowedModels = parentAllowedModels,
                }
            };
            var template = new AgentPermissions
            {
                Approval = approvals[rng.Next(approvals.Length)],
                Grants = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1),
                Edges = (AgentEdges)rng.Next(0, (int)AgentEdges.All + 1),
                ModelGrants = (ModelGrant)rng.Next(0, (int)ModelGrant.All + 1),
                RequirePublishCheck = rng.Next(2) == 0,
                Dispatch = new()
                {
                    Enabled = rng.Next(2) == 0,
                    AllowAttach = rng.Next(2) == 0,
                    AllowFork = rng.Next(2) == 0,
                    MaxDepth = rng.Next(0, 6),
                    MaxConcurrency = rng.Next(1, 8),
                    AllowedEffects = (ToolEffect)rng.Next(0, (int)ToolEffect.All + 1),
                    AllowedWorkspaces = (MemberWorkspaceFlags)rng.Next(0, (int)MemberWorkspaceFlags.All + 1),
                    AllowedModels = modelPools[rng.Next(modelPools.Length)],
                }
            };
            var settings = new SecuritySettings
            {
                ModelGrants = (ModelGrant)rng.Next(0, (int)ModelGrant.All + 1),
                Dispatch = new()
                {
                    Enabled = true,
                    MaxDepth = rng.Next(1, 6),
                    MaxConcurrency = rng.Next(1, 8),
                    AllowedEffects = (ToolEffect)rng.Next(1, (int)ToolEffect.All + 1),
                    AllowedWorkspaces = (MemberWorkspaceFlags)rng.Next(1, (int)MemberWorkspaceFlags.All + 1),
                }
            };
            var ws = workspaces[rng.Next(workspaces.Length)];
            var rootId = new AgentIdentity($"m-root-{i}", "team") { Permissions = parentPerms };
            var parent = new TeamMember(rootId.MemberId, "operator", "goal", "idle", null, "shared_rw",
                Identity: rootId, Tools: parentTools, Project: data);
            var childId = rootId.Delegate($"m-child-{i}", "team", "role", template);
            var rawChild = new TeamMember(childId.MemberId, "member", "goal", "idle", rootId.MemberId, ws,
                Identity: childId, Tools: parentTools, Project: data);
            var issued = TeamRuntime.InitializeMember(rawChild, parent, parentPerms.Delegate(template), settings);
            var cp = issued.Identity!.Permissions;

            checks.Check(cp.Approval >= parentPerms.Approval, $"matrix[{i}] child Approval >= parent Approval");
            checks.Check((cp.Grants & ~parentPerms.Grants) == AgentGrants.None, $"matrix[{i}] child Grants subset parent");
            checks.Check((cp.Edges & ~parentPerms.Edges) == AgentEdges.None, $"matrix[{i}] child Edges subset parent");
            checks.Check((cp.Transferable & ~parentPerms.Transferable) == AgentGrants.None, $"matrix[{i}] child Transferable subset parent");
            checks.Check((cp.ModelGrants & ~parentPerms.ModelGrants) == ModelGrant.None, $"matrix[{i}] child ModelGrants subset parent");
            checks.Check(!parentPerms.RequirePublishCheck || cp.RequirePublishCheck, $"matrix[{i}] child RequirePublishCheck monotonic");
            checks.Check(cp.Dispatch.MaxDepth < parentPerms.Dispatch.MaxDepth || parentPerms.Dispatch.MaxDepth == 0,
                $"matrix[{i}] child MaxDepth strictly less than positive parent MaxDepth");
            checks.Check((cp.Dispatch.AllowedEffects & ~parentPerms.Dispatch.AllowedEffects) == ToolEffect.None,
                $"matrix[{i}] child AllowedEffects subset parent");
            checks.Check((cp.Dispatch.AllowedWorkspaces & ~parentPerms.Dispatch.AllowedWorkspaces) == MemberWorkspaceFlags.Empty,
                $"matrix[{i}] child AllowedWorkspaces subset parent");
            checks.Check(issued.Tools!.All(t => parentTools.Contains(t, StringComparer.OrdinalIgnoreCase)),
                $"matrix[{i}] child Tools subset parent");

            // Attempt superset elevation via ApplyPolicy (human: false and human: true)
            if (parentPerms.Approval > ApprovalLevel.Full)
            {
                var weaker = (ApprovalLevel)((int)parentPerms.Approval - 1);
                checks.Throws<UnauthorizedAccessException>(() =>
                    TeamRuntime.ApplyPolicy(issued, new(Approval: weaker), human: false, parent, settings),
                    $"matrix[{i}] AI cannot elevate approval past parent ceiling");
                checks.Throws<UnauthorizedAccessException>(() =>
                    TeamRuntime.ApplyPolicy(issued, new(Approval: weaker), human: true, parent, settings),
                    $"matrix[{i}] human patch cannot violate hard parent approval ceiling");
            }
            checks.Throws<UnauthorizedAccessException>(() =>
                TeamRuntime.ApplyPolicy(issued, new(MaxDepth: parentPerms.Dispatch.MaxDepth + 1), human: true, parent, settings),
                $"matrix[{i}] cannot exceed hard delegated MaxDepth ceiling");
        }
    }

    private static async Task CheckCliUnifiedLocksAsync(Checks checks, string root)
    {
        var dataDir = Directory.CreateDirectory(Path.Combine(root, "cli-locks-data")).FullName;
        var projectDir = Directory.CreateDirectory(Path.Combine(root, "cli-locks-proj")).FullName;
        var store = new AppSettingsStore(new AppDataLayout(dataDir));
        var creds = new EnvironmentCredentialResolver();

        var out1 = new StringWriter();
        await CliSettingsCommands.RunAsync(["set", "session.approval.locked", "true"], store, creds, json: false, out1);
        await CliSettingsCommands.RunAsync(["set", "browser.enabled.locked", "true"], store, creds, json: false, out1);
        await CliSettingsCommands.RunAsync(["set", "fumo.shell.locked", "true", "--project", projectDir], store, creds, json: false, out1);

        var globalLocks = new PermissionLockStore(dataDir);
        var mergedLocks = new PermissionLockStore(dataDir, projectDir);
        checks.Check(globalLocks.IsLocked("session.approval") && globalLocks.IsLocked("browser.enabled"),
            "CLI settings set locks session.approval and browser.enabled in global locks.json");
        checks.Check(!globalLocks.IsLocked("fumo.shell") && mergedLocks.IsLocked("fumo.shell") &&
                     File.Exists(Path.Combine(projectDir, ".fumo", "locks.json")),
            "CLI settings set --project writes lock into project .fumo/locks.json");

        var getOut = new StringWriter();
        await CliSettingsCommands.RunAsync(["get", "approval.level.locked"], store, creds, json: false, getOut);
        checks.Check(getOut.ToString().Trim() == "session.approval.locked=true",
            "CLI settings get normalizes alias approval.level.locked -> session.approval.locked");

        await CliSettingsCommands.RunAsync(["set", "fumo.model-grant.parameters", "false"], store, creds, json: false, new StringWriter());
        checks.Check(globalLocks.IsLocked("fumo.model-grant.parameters"),
            "CLI revoking fumo.model-grant.parameters automatically locks it in locks.json (D3)");

        await checks.ThrowsAsync<ArgumentException>(() =>
            CliSettingsCommands.RunAsync(["set", "unknown.bogus.locked", "true"], store, creds, json: false, new StringWriter()),
            "CLI rejects unknown lock key explicitly (D8)");
        await checks.ThrowsAsync<ArgumentException>(() =>
            CliSettingsCommands.RunAsync(["set", "project.trusted.locked", "true"], store, creds, json: false, new StringWriter()),
            "CLI rejects read-only lock key explicitly (D8)");
    }
}
