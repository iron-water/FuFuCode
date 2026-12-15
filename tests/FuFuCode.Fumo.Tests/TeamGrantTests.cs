using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.Fumo.Tests;

internal static class TeamGrantTests
{
    public static void Run() => RunAsync(new Checks()).GetAwaiter().GetResult();

    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("team-grants");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            await FileControls(checks, project, home, data);
            await DynamicSources(checks, project, home, data);
            await TeamSharing(checks, project, Path.Combine(root, "sharing"));
            await FactoryBindings(checks, project, data);
        }
        finally { TestTemp.Delete(root); }
    }

    private static PureToolCall Call(string name, object args) => new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args));

    private static async Task FileControls(Checks checks, string project, string home, string data)
    {
        const string template = ".fumo/agents/reviewer.md";
        var target = Path.Combine(project, template);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        const string original = "---\ngrants: [DynamicTools]\n---\nReview only.";
        File.WriteAllText(target, original);
        var roles = AgentRegistry.Discover(project, home);
        checks.Check(roles.TryGet("reviewer", out var role), "fixture role discovered from Markdown");
        var member = new AgentIdentity("parent").Delegate("worker", "team", role.Name, role.Permissions);
        var grants = member.Permissions.Grants;
        var evaluator = new SecurityPolicyEvaluator(new(data), project) { AgentGrantsProvider = () => grants };
        var tools = new ProductionToolDispatcher(project) { SecurityEvaluator = evaluator };
        var guard = new SecurityToolDispatcher(tools, evaluator, new SecurityAuditStore(data));
        var edit = Call("edit_file", new { file_path = template, old_string = "Review only.", new_string = "Edited." });
        var batch = Call("write_file", new { files = new[]
        {
            new { file_path = "other.md", content = "do not write" },
            new { file_path = ".fumo/agents/../agents/reviewer.md", content = "do not overwrite" },
        }});
        checks.Check(grants == AgentGrants.DynamicTools && !evaluator.Store.Current.Enabled &&
                     evaluator.Evaluate(batch) is { Action: SecurityAction.Deny, Category: "member-grant" } &&
                     !(await tools.DispatchAsync(batch)).Success && !File.Exists(Path.Combine(project, "other.md")),
            "EditTemplates protects the entire native batch before writing, even with the security center off");
        checks.Check((await guard.DispatchAsync(edit)) is { Success: false } refusal && refusal.Content.Contains("EditTemplates") &&
                     !(await tools.DispatchAsync(edit)).Success && File.ReadAllText(target) == original &&
                     (await tools.DispatchAsync(Call("read_file", new { path = template }))).Success,
            "guarded and direct edits denied; reading the same template remains allowed");
        foreach (var source in new[] { ".fumo", ".agents", ".claude" })
        {
            var path = Path.Combine(home, source, "agents", "example.md");
            checks.Check(evaluator.FileAction(path, "write") == SecurityAction.Deny &&
                         evaluator.FileAction(path, "delete") == SecurityAction.Deny &&
                         evaluator.FileAction(path, "read") == SecurityAction.Allow,
                $"absolute user-level {source} role writes and deletes require EditTemplates");
        }
        checks.Check(new[] { "AGENTS.md", "agents/example.md", ".fumo/agents/example.txt", ".fumo/agents/docs/readme.md" }
                         .All(path => evaluator.FileAction(path, "write") == SecurityAction.Allow) &&
                     evaluator.Evaluate(Call("run_command", new { command = "echo .fumo/agents/reviewer.md" })).Action == SecurityAction.Allow,
            "grant checks do not censor command text, project instructions or unrelated files");
        var wrapped = guard.Wrap(tools, project, managedWorkspace: true);
        checks.Check(wrapped.Evaluator.Evaluate(edit) is { Action: SecurityAction.Deny, Category: "member-grant" },
            "managed workspace wrappers preserve member grants");
        grants = AgentGrants.EditTemplates;
        var changed = await guard.DispatchAsync(edit);
        checks.Check(changed.Success && File.ReadAllText(target).Contains("Edited."),
            "live EditTemplates grant enables the normal editor independently of DynamicTools");
        var pending = Call("write_file", new { path = template, content = "unexpected" });
        var approval = await guard.ExecuteCheckedAsync(pending, (_, _) =>
        {
            grants = AgentGrants.None;
            return Task.FromResult(true);
        }, true, () => null, default);
        checks.Check(!approval.Success && File.ReadAllText(target).Contains("Edited."),
            "template permission is checked again after approval");
        evaluator.Store.Update(settings => settings with { Enabled = true });
        checks.Check(evaluator.Evaluate(edit) is { Action: SecurityAction.Deny, Category: "member-grant" },
            "the same member decision also applies with policy evaluation enabled");
        evaluator.Store.Update(settings => settings with { Enabled = false });
        foreach (var path in new[] { ".fumo/mcp.json", ".fumo/tools/tool.json", ".agents/skills/review/SKILL.md",
                     ".claude/skills/review/review.md", ".fumo/skills/review/SKILL.md" })
            checks.Check(evaluator.FileAction(path, "write") == SecurityAction.Deny && evaluator.FileAction(path) == SecurityAction.Allow,
                $"direct model writes to dynamic definition {path} require DynamicTools, reads do not");
        checks.Check(evaluator.FileAction(".fumo/skills/review/notes.md", "write") == SecurityAction.Allow &&
                     evaluator.FileAction("docs/mcp.json", "write") == SecurityAction.Allow,
            "dynamic definition guard leaves other Markdown and JSON files alone");
    }

    private static async Task TeamSharing(Checks checks, string project, string data)
    {
        const string red = "../红队:review", blue = "blue", name = "shared_value";
        const AgentGrants share = AgentGrants.DynamicTools | AgentGrants.ShareTools;
        string Folder(string id) => Path.Combine(data, "teams", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))), "tools");
        string Manifest(string id) => Path.Combine(Folder(id), name + ".json");
        static Task<PureToolResult> Invoke(ScriptCatalog catalog, object args) => catalog.Tool().Execute(Call("script", args), default);
        static object Mount(object tool) => new { action = "mount", scope = "team", teamId = blue, path = "../tools", tool };
        var tool = new { name, description = "red only", language = "json", source = "{\"constant\":41}" };
        var call = new { action = "call", name, scope = "team" };
        var unmount = new { action = "unmount", name, scope = "team" };
        var grants = AgentGrants.Default;
        var language = ModelGrant.SessionScripts;
        await using var writer = new ScriptCatalog(project, data, new(() => language, ModelGrant.All), new(), () => new())
        {
            AgentGrantsProvider = () => grants, TeamIdProvider = () => red,
        };
        await using var standalone = new ScriptCatalog(project, data, new(() => ModelGrant.All, ModelGrant.All), new(), () => new());
        checks.Check(!grants.HasFlag(AgentGrants.ShareTools) && !(await Invoke(writer, Mount(tool))).Success &&
                     !(await Invoke(standalone, Mount(tool))).Success && !Directory.Exists(data),
            "team scope cannot be requested by a model without host identity and an explicit ShareTools grant");
        standalone.TeamIdProvider = () => red;
        checks.Check(!(await Invoke(standalone, Mount(tool))).Success, "team ID alone grants no sharing authority");
        standalone.TeamIdProvider = null;
        standalone.AgentGrantsProvider = () => AgentGrants.All;
        checks.Check(!(await Invoke(standalone, Mount(tool))).Success, "ShareTools alone cannot supply a host-issued team ID");
        grants = share;
        checks.Check((await Invoke(writer, Mount(tool))).Success && File.Exists(Manifest(red)) && !File.Exists(Manifest(blue)) &&
                     !Directory.Exists(Path.Combine(data, "tools")) && !Directory.Exists(Path.Combine(project, ".fumo", "tools")),
            "team storage is derived from the host ID digest, never a caller path, global or project storage");
        checks.Check((await standalone.ListDynamicAsync(default)).Count == 0 && !standalone.Capabilities.Any(),
            "global-only readers never discover team manifests");

        var allowed = new AgentIdentity("reader", red) { Permissions = new() { Grants = share } };
        var reader = allowed;
        var user = ModelGrant.SessionScripts;
        await using var peer = new ScriptCatalog(project, data, new(() => user, ModelGrant.All, () => reader), new(), () => new())
        {
            AgentGrantsProvider = () => reader.Permissions.Grants, TeamIdProvider = () => reader.TeamId,
        };
        var entry = (await peer.ListDynamicAsync(default)).Single();
        var route = peer.Capabilities.Single();
        checks.Check(entry is { Scope: "team", Status: "active", CanSave: false, CanRemove: true } &&
                     route.Descriptor is { Source: ToolSource.Script, Origin: "script:team", Trust: TrustTier.External } &&
                     (await route.Execute(Call(name, new { }), default)).Content == "41" && (await Invoke(peer, call)).Content == "41",
            "authorized peers read and run an external team route using their own language grants");
        await checks.ThrowsAsync<ArgumentException>(() => peer.ManageDynamicAsync(DynamicCapabilityAction.SaveGlobal, name, "team", default),
            "human save operations cannot promote a team manifest into global scope");

        language = ModelGrant.All;
        var csharp = new { name = "unsafe_cs", description = "not allowed", language = "csharp", source = "return input;" };
        checks.Check(!(await Invoke(writer, Mount(csharp))).Success && !(await Invoke(writer, new { action = "test", scope = "team", tool = csharp })).Success &&
                     !(await Invoke(writer, Mount(new { name = "listener", tool.description, tool.source, tool.language, topic = "event" }))).Success &&
                     !(await Invoke(writer, Mount(new { name = "services", tool.description, tool.source, tool.language, requires = new[] { "kernel" } }))).Success,
            "team scripts cannot use C#, subscribe to events or request consumer host services even with all language grants");
        foreach (var reserved in new[] { "team", "msg", "board", "script", "read_file", "run_command" })
            await checks.ThrowsAsync<InvalidDataException>(() => Invoke(writer, Mount(tool with { name = reserved })),
                $"team script cannot impersonate {reserved}");
        foreach (var (lang, code) in new[] { ("js", "return 7;"), ("lua", "return 7") })
        {
            var safe = new { name = "safe_" + lang, language = lang, source = code, description = "pure" };
            checks.Check((await Invoke(writer, Mount(safe))).Success &&
                         (await Invoke(peer, new { call.action, call.scope, safe.name })).Content == "7" &&
                         (await Invoke(writer, new { unmount.action, unmount.scope, safe.name })).Success,
                $"team {lang} uses the existing restricted interpreter and authorized withdrawal");
        }

        var manifest = JsonSerializer.Deserialize<ScriptTool>(File.ReadAllText(Manifest(red)), JsonSerializerOptions.Web)!;
        foreach (var invalid in new[] { manifest with { Name = "fake_cs", Language = "csharp" }, manifest with { Name = "run_command" },
                     manifest with { Name = "msg" }, manifest with { Name = "subscriber", Topic = "hidden" } })
            File.WriteAllText(Path.Combine(Folder(red), invalid.Name + ".json"), JsonSerializer.Serialize(invalid));
        var statuses = await peer.ListDynamicAsync(default);
        checks.Check(statuses.Count(e => e.Status == "error") == 4 && peer.Capabilities.Single().Descriptor.Name == name,
            "consumers revalidate shared manifests independently of the publishing tool");
        foreach (var (restriction, permissions, model) in new[]
        {
            ("ShareTools", allowed.Permissions with { Grants = AgentGrants.DynamicTools }, ModelGrant.All),
            ("DynamicTools", allowed.Permissions with { Grants = AgentGrants.ShareTools }, ModelGrant.All),
            ("AllowScripts", allowed.Permissions with { Dispatch = allowed.Permissions.Dispatch with { AllowScripts = false } }, ModelGrant.All),
            ("member language", allowed.Permissions with { ModelGrants = ModelGrant.SessionCSharp }, ModelGrant.All),
            ("user language", allowed.Permissions, ModelGrant.SessionCSharp),
        })
        {
            reader = allowed with { Permissions = permissions };
            user = model;
            var inspection = await peer.InspectJsonAsync();
            checks.Check(!peer.Capabilities.Any() && !inspection.Contains(name) && !inspection.Contains("fake_cs") &&
                         !(await Invoke(peer, call)).Success && !(await Invoke(peer, unmount)).Success &&
                         !(await Invoke(peer, Mount(tool))).Success && !(await Invoke(peer, new { action = "list", scope = "team" })).Success &&
                         File.Exists(Manifest(red)), $"loss of {restriction} hides team data, modules and diagnostics and prevents modifications");
            await checks.ThrowsAsync<UnauthorizedAccessException>(() => route.Execute(Call(name, new { }), default),
                $"previously captured route cannot outlive {restriction}");
        }
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => peer.ManageDynamicAsync(DynamicCapabilityAction.Remove, name, "team", default),
            "management removal cannot bypass the live team grants");
        checks.Check((await peer.ListDynamicAsync(default)).Count == 0 && !(await Invoke(peer, new { action = "list" })).Content.Contains(name),
            "revoked team sources leave neither disabled entries nor manifest errors on refresh");

        reader = allowed;
        user = ModelGrant.SessionScripts;
        await peer.RefreshAsync(default);
        var previous = peer.Capabilities.Single();
        reader = allowed with { TeamId = blue };
        checks.Check(!peer.Capabilities.Any() && !(await peer.InspectJsonAsync()).Contains(name) &&
                     !(await Invoke(peer, unmount)).Success && File.Exists(Manifest(red)),
            "team switch immediately hides the former routes and cannot remove the old team's file");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => previous.Execute(Call(name, new { }), default),
            "a route is bound to the issuing team even with identical grants");
        checks.Check((await Invoke(peer, Mount(tool))).Success && File.Exists(Manifest(blue)) &&
                     (await peer.ListDynamicAsync(default)).Count == 1 && (await Invoke(peer, call)).Content == "41",
            "equal names and manifest hashes in two teams get distinct leases; previous errors do not migrate");
        checks.Check((await Invoke(peer, unmount)).Success && !File.Exists(Manifest(blue)) && File.Exists(Manifest(red)),
            "team unmount cannot cross the host identity boundary");
        reader = allowed;
        await peer.RefreshAsync(default);
        var old = peer.Capabilities.Single();
        language = ModelGrant.SessionScripts;
        checks.Check((await Invoke(writer, Mount(tool with { source = "{\"constant\":42}" }))).Success,
            "producer updates its manifest without global persistence permissions");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => old.Execute(Call(name, new { }), default),
            "consumer cannot execute a replaced manifest between refreshes");
        checks.Check((await Invoke(peer, call)).Content == "42", "team call refreshes the newly published version");
        var local = tool with { source = "{\"constant\":99}" };
        checks.Check((await Invoke(peer, new { action = "mount", tool = local })).Success &&
                     (await Invoke(peer, new { action = "call", name })).Content == "99" &&
                     (await peer.ListDynamicAsync(default)).Any(e => e is { Scope: "team", Status: "shadowed" }) && !(await Invoke(peer, call)).Success,
            "team scripts do not displace local routes and explicit team calls never fall back to a local tool");
        var shared = writer.Capabilities.Single();
        await peer.ManageDynamicAsync(DynamicCapabilityAction.Remove, name, "team", default);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => shared.Execute(Call(name, new { }), default),
            "peer withdrawal makes an existing route unusable before the next turn");
        checks.Check(!File.Exists(Manifest(red)) && (await Invoke(peer, new { action = "call", name })).Content == "99",
            "withdrawal leaves the same-name session script intact");

        bool Pending() => Directory.EnumerateFiles(Folder(red)).Any(f => Path.GetFileName(f).StartsWith(name + ".json.", StringComparison.Ordinal));
        bool switched = false;
        writer.TeamIdProvider = () => (switched |= Pending()) ? blue : red;
        checks.Check(!(await Invoke(writer, Mount(tool))).Success && switched && !File.Exists(Manifest(red)) && !File.Exists(Manifest(blue)) && !Pending(),
            "identity change during asynchronous save aborts publication instead of redirecting the manifest");

        checks.Check((await Invoke(standalone, new { action = "mount", scope = "global", tool })).Success &&
                     (await Invoke(standalone, new { action = "mount", scope = "project", tool = local })).Success &&
                     (await Invoke(standalone, new { action = "call", name })).Content == "99",
            "unbound catalogs retain normal project-over-global script precedence");
        checks.Check((await Invoke(standalone, new { action = "unmount", scope = "project", name })).Success &&
                     (await Invoke(standalone, new { action = "call", name })).Content == "41" &&
                     (await Invoke(standalone, new { action = "unmount", scope = "global", name })).Success,
            "ordinary script manifests remain independently removable");
    }

    private static async Task FactoryBindings(Checks checks, string project, string data)
    {
        var parent = new AgentIdentity("operator");
        var issued = parent.Delegate("reviewer", "team", "default");
        var current = issued;
        var host = new KernelHost("member", project)
        {
            Agent = issued, ResolveAgent = () => current, CheckpointsMode = "off",
        };
        await using var session = (NativeCSharpChatSession)NativeSessionFactory.Create(new AppSettingsStore(new AppDataLayout(data)),
            issued.MemberId, project, host: host, skills: SkillRegistry.Empty(), mcp: McpManager.Create([]));
        var bus = session.CapabilityBus!;
        var template = Call("write_file", new { path = ".fumo/agents/factory.md", content = "Factory fixture." });
        var skill = Call("skill", new { action = "upsert", name = "factory", description = "test", instructions = "test" });
        var server = Call("mcp", new { action = "upsert_server", server = "factory",
            config = new { transport = "http", url = "http://127.0.0.1:1/mcp", enabled = false } });
        var mount = Call("script", new { action = "mount", tool = new
            { name = "factory_test", description = "test", language = "json", source = "{\"constant\":1}" } });
        checks.Check((await bus.DispatchAsync(mount)).Success && bus.Find("factory_test") != null,
            "factory exposes script tools to a fully authorized member");
        current = issued with { Permissions = issued.Permissions with { Grants = AgentGrants.None } };
        checks.Check(!(await bus.DispatchAsync(template)).Success && !File.Exists(Path.Combine(project, ".fumo/agents/factory.md")),
            "factory binds EditTemplates to the native file dispatcher");
        checks.Check(!(await bus.DispatchAsync(skill)).Success, "factory binds DynamicTools to skills");
        checks.Check(!(await bus.DispatchAsync(server)).Success, "factory binds DynamicTools to the MCP gateway");
        checks.Check(bus.Find("factory_test") is null, "factory binds DynamicTools to previously mounted scripts");
        current = issued;
        checks.Check((await bus.DispatchAsync(template)).Success && (await bus.DispatchAsync(skill)).Success &&
                     (await bus.DispatchAsync(server)).Success && bus.Find("factory_test") != null,
            "factory uses current grants after a host-authorized change, not a captured initial decision");
        var team = Call("script", new { action = "mount", scope = "team", tool = new
            { name = "factory_shared", description = "test", language = "json", source = "{\"constant\":1}" } });
        checks.Check(!(await bus.DispatchAsync(team)).Success, "factory issues no ShareTools grant by default");
        current = issued with { Permissions = issued.Permissions with { Grants = issued.Permissions.Grants | AgentGrants.ShareTools } };
        checks.Check((await bus.DispatchAsync(team)).Success && bus.Find("factory_shared")?.Origin == "script:team",
            "factory binds the live host-issued team identity for opted-in sharing");
        current = current with { TeamId = "elsewhere" };
        checks.Check(bus.Find("factory_shared") is null && bus.Find("factory_test") is not null,
            "changing the host team hides its tools without disturbing session scripts");
    }

    private static async Task DynamicSources(Checks checks, string project, string home, string data)
    {
        var grants = AgentGrants.EditTemplates;
        var authority = new ModelAuthority(() => ModelGrant.All, ModelGrant.All);
        Func<AgentGrants> current = () => grants;
        var evaluator = new SecurityPolicyEvaluator(new(data), project) { AgentGrantsProvider = current };
        var skills = SkillRegistry.DiscoverLive(project, home, authority);
        skills.AgentGrantsProvider = current;
        await using var manager = McpManager.LoadLive(project, home);
        var gateway = new McpGatewayDispatcher(new ProductionToolDispatcher(project), manager)
        {
            Authority = authority, AgentGrantsProvider = current,
        };
        var skill = Call("skill", new { action = " UpSeRt ", name = "fixture", description = "review", instructions = "review this" });
        var server = Call("mcp", new { action = "upsert_server", server = "fixture",
            config = new { transport = "http", url = "http://127.0.0.1:1/mcp", enabled = false } });
        checks.Check(evaluator.Evaluate(skill).Category == "member-grant" && evaluator.Evaluate(server).Category == "member-grant" &&
                     !(await skills.DispatchAsync(skill)).Success && !(await gateway.DispatchAsync(server)).Success &&
                     !skills.TryGet("fixture", out _) && manager.Find("fixture") is null,
            "EditTemplates alone cannot create a session skill or MCP server, even with all model grants");
        grants = AgentGrants.DynamicTools;
        checks.Check((await skills.DispatchAsync(skill)).Success && (await gateway.DispatchAsync(server)).Success,
            "dynamic source creation follows live member permission");
        grants = AgentGrants.None;
        checks.Check((await skills.DispatchAsync(Call("skill", new { name = "fixture" }))).Success &&
                     (await gateway.DispatchAsync(Call("mcp", new { action = "list_servers" }))).Success &&
                     !(await skills.DispatchAsync(Call("skill", new { name = "fixture", action = "delete" }))).Success &&
                     !(await gateway.DispatchAsync(Call("mcp", new { server = "fixture", action = "toggle_server", enabled = true }))).Success &&
                     !(await gateway.DispatchAsync(Call("mcp", new { server = "fixture", action = "remove_server" }))).Success,
            "revoked member can inspect existing sources without editing, enabling or removing them");
        await skills.ManageDynamicAsync(DynamicCapabilityAction.Remove, "fixture", "session", default);
        await manager.ManageDynamicAsync(DynamicCapabilityAction.Remove, "fixture", "session", default);
        checks.Check(!skills.TryGet("fixture", out _) && manager.Find("fixture") is null,
            "explicit human management is independent of member grants");

        await using var scripts = new ScriptCatalog(project, data, authority, new KernelEventLog(), () => new KernelPermissions())
        {
            AgentGrantsProvider = current,
        };
        var entry = scripts.Tool();
        Task<PureToolResult> Invoke(object args) => entry.Execute(Call("script", args), default);
        var tool = new { name = "fixture_json", description = "test", language = "json", source = "{\"constant\":42}" };
        checks.Check((await Invoke(new { action = "scaffold", language = "json" })).Success &&
                     (await Invoke(new { action = "list" })).Success &&
                     !(await Invoke(new { action = "test", tool })).Success &&
                     !(await Invoke(new { action = "mount", scope = "project", tool })).Success &&
                     !File.Exists(Path.Combine(project, ".fumo", "tools", "fixture_json.json")),
            "script list and scaffold are read-only; a trial or saved mount needs DynamicTools");
        grants = AgentGrants.DynamicTools;
        checks.Check((await Invoke(new { action = "mount", tool })).Success &&
                     (await Invoke(new { action = "call", name = tool.name })).Content == "42",
            "member can mount and call a declarative script with both permission layers");
        var route = scripts.Capabilities.Single();
        grants = AgentGrants.None;
        checks.Check(!scripts.Capabilities.Any() && !(await Invoke(new { action = "call", name = tool.name })).Success &&
                     !(await Invoke(new { action = "unmount", name = tool.name })).Success &&
                     (await scripts.ListDynamicAsync(default)).Single().Status == "disabled",
            "revocation immediately hides script routes and prevents invocation or unmount");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => route.Execute(Call(tool.name, new { }), default),
            "a previously obtained script delegate cannot outlive the grant");
        await scripts.ManageDynamicAsync(DynamicCapabilityAction.Remove, tool.name, "session", default);
        checks.Check((await scripts.ListDynamicAsync(default)).Count == 0, "human can still retire a disabled session script");
    }
}
