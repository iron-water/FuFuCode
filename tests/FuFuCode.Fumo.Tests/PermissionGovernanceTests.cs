using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Fumo.Tests;

internal static class PermissionGovernanceTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-governance");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            Directory.CreateDirectory(Path.Combine(extRoot, "sample"));
            File.WriteAllText(Path.Combine(extRoot, "sample", "manifest.json"), """
                {
                  "sdk": 2,
                  "id": "fixture.sample",
                  "name": "Sample Tool",
                  "version": "1.0.0",
                  "category": "tool",
                  "enabledByDefault": false,
                  "fumo": "sample.dll"
                }
                """);

            var layout = new AppDataLayout(data);
            var settingsStore = new AppSettingsStore(layout);
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);

            // 1. Open defaults + unified locks.json round-trips across security, fumo, team, extensions
            checks.Equal(ModelGrant.All, securityStore.Current.ModelGrants,
                "SecuritySettings defaults all 9 ModelGrant bits open");

            lockStore.SetHumanLocked(SecurityPolicyKeys.SecurityAudit, true);
            checks.Check(new PermissionLockStore(data, project).IsLocked(SecurityPolicyKeys.SecurityAudit),
                "Unified locks.json persists security key lock");
            lockStore.SetHumanLocked(SecurityPolicyKeys.SecurityAudit, false);

            lockStore.SetHumanLocked("fumo.native-web-search", true);
            lockStore.SetHumanLocked(SettingKeys.TeamCompletionDelivery, true);
            var reloadedLocks = new PermissionLockStore(data, project);
            checks.Check(reloadedLocks.IsLocked("fumo.native-web-search") &&
                         reloadedLocks.IsLocked(SettingKeys.TeamCompletionDelivery),
                "Unified locks.json persists fumo and team locks cleanly");
            lockStore.SetHumanLocked("fumo.native-web-search", false);
            lockStore.SetHumanLocked(SettingKeys.TeamCompletionDelivery, false);

            using var extStore = new ExtensionStateStore(data, watch: false);
            lockStore.SetHumanLocked("ext.fixture.sample", true);
            checks.Throws<UnauthorizedAccessException>(() => extStore.SetEnabled("fixture.sample", true, byModel: true),
                "locked extension blocks model enable");
            extStore.SetEnabled("fixture.sample", true, byModel: false);
            checks.Check(extStore.Explicit("fixture.sample") == true,
                "human can still toggle locked extension state");
            extStore.Reset("fixture.sample", byModel: false);
            lockStore.SetHumanLocked("ext.fixture.sample", false);

            await using var extRuntime = new ExtensionRuntime(new()
            {
                DataRoot = data,
                Roots = [extRoot],
                WatchState = false,
            });
            await extRuntime.StartAsync(project);

            // 2. PermissionCatalogService + KernelCapability Three-Gate contract
            var host = new KernelHost(project, project);
            var engine = new PureCSharpAgentEngine { Host = host };
            var governance = new PermissionCatalogService(
                settingsStore,
                securityStore,
                host,
                project,
                extensions: extRuntime,
                projectTrusted: () => true,
                syncSessionApproval: null);
            var kernelTool = KernelCapability.For(new(), host.Permissions, engine: () => engine, governance: governance);

            Task<PureToolResult> Kernel(object args) =>
                kernelTool.Execute(new(Guid.NewGuid().ToString("N"), CapabilityNames.Kernel, JsonSerializer.Serialize(args)), default);

            var listed = await Kernel(new { action = "permissions" });
            checks.Check(listed.Success, "kernel(permissions) succeeds");
            using (var doc = JsonDocument.Parse(listed.Content))
            {
                var items = doc.RootElement.GetProperty("entries").EnumerateArray().ToDictionary(
                    e => e.GetProperty("key").GetString()!,
                    e => e);
                checks.Check(items["session.approval"].GetProperty("promptVisible").GetBoolean() &&
                             items[SecurityPolicyKeys.SecurityEnabled].GetProperty("promptVisible").GetBoolean() &&
                             items[SecurityPolicyKeys.WriteIsolation].GetProperty("promptVisible").GetBoolean(),
                    "Gate 2 marks key core entries PromptVisible");
                checks.Check(!items["fumo.native-web-search"].GetProperty("promptVisible").GetBoolean() &&
                             !items[SettingKeys.TeamCompletionDelivery].GetProperty("promptVisible").GetBoolean() &&
                             !items["ext.fixture.sample"].GetProperty("promptVisible").GetBoolean(),
                    "Gate 2 keeps granular settings, team reports and extensions as on-demand Pull entries");
                checks.Check(items.ContainsKey("fumo.model-grant.parameters") && items["fumo.model-grant.parameters"].GetProperty("value").GetBoolean(),
                    "fumo.model-grant.* entries expose open default true");
            }

            // 3. Bidirectional unlocked session.approval vs one-way tighten_approval + lock enforcement
            var tightenViaSet = await Kernel(new { action = "set_permission", key = "session.approval", value = "Human" });
            checks.Check(tightenViaSet.Success && host.Permissions.Level == ApprovalLevel.Human,
                "unlocked session.approval can tighten to Human via set_permission");
            var widenViaTighten = await Kernel(new { action = "tighten_approval", level = "Automatic" });
            checks.Check(!widenViaTighten.Success && host.Permissions.Level == ApprovalLevel.Human,
                "tighten_approval remains strictly one-way even when unlocked");
            var widenViaSet = await Kernel(new { action = "set_permission", key = "session.approval", value = "Full" });
            checks.Check(widenViaSet.Success && host.Permissions.Level == ApprovalLevel.Full,
                "unlocked session.approval supports bidirectional loosening back to Full via set_permission");

            host.Permissions.SetLocked(true);
            var blockedSet = await Kernel(new { action = "set_permission", key = "session.approval", value = "Human" });
            using (var blockedDoc = JsonDocument.Parse(blockedSet.Content))
            {
                checks.Check(!blockedSet.Success &&
                             !blockedDoc.RootElement.GetProperty("ok").GetBoolean() &&
                             (blockedDoc.RootElement.GetProperty("message").GetString()?.Contains("已锁定", StringComparison.Ordinal) ?? false) &&
                             host.Permissions.Level == ApprovalLevel.Full,
                    "locked session.approval refuses model mutation");
            }
            host.Permissions.SetLocked(false);

            // 4. Per-key ModelGrant locks (D7: no parent-lock inheritance) + Fumo/Team/Extension Three-Gate mutations
            var offGrant = await Kernel(new { action = "set_permission", key = "fumo.model-grant.parameters", value = false });
            checks.Check(offGrant.Success && !securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "unlocked fumo.model-grant.parameters can be toggled by model without auto-locking");
            lockStore.SetHumanLocked(SecurityPolicyKeys.ModelGrants, true);
            var notBlockedByParentLock = await Kernel(new { action = "set_permission", key = "fumo.model-grant.parameters", value = true });
            checks.Check(notBlockedByParentLock.Success && securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "D7: locking fumo.model-grants does NOT implicitly lock child fumo.model-grant.* keys");
            lockStore.SetHumanLocked(SecurityPolicyKeys.ModelGrants, false);

            lockStore.SetHumanLocked("fumo.model-grant.parameters", true);
            var blockedByExactKeyLock = await Kernel(new { action = "set_permission", key = "fumo.model-grant.parameters", value = false });
            checks.Check(!blockedByExactKeyLock.Success && securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "locking fumo.model-grant.parameters directly blocks model mutation");
            lockStore.SetHumanLocked("fumo.model-grant.parameters", false);

            var fumoToggle = await Kernel(new { action = "set_permission", key = "fumo.native-web-search", value = false });
            checks.Check(fumoToggle.Success && !(settingsStore.Current.Fumo ?? new FumoSettings()).NativeWebSearch,
                "unlocked fumo.native-web-search toggles via set_permission");
            lockStore.SetHumanLocked("fumo.native-web-search", true);
            checks.Check(!(await Kernel(new { action = "set_permission", key = "fumo.native-web-search", value = true })).Success,
                "locked fumo.native-web-search refuses model mutation");

            var extToggle = await Kernel(new { action = "set_permission", key = "ext.fixture.sample", value = true });
            checks.Check(extToggle.Success && extRuntime.State.Explicit("fixture.sample") == true,
                "unlocked extension toggles via set_permission");
            await extRuntime.SetLockedAsync("fixture.sample", true);
            checks.Check(!(await Kernel(new { action = "set_permission", key = "ext.fixture.sample", value = false })).Success,
                "locked extension refuses model toggle");

            // 5. Subordinate agent cannot mutate host-wide settings via set_permission
            var subHost = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("worker", "team") { OperatorChain = ["root"] }
            };
            var subGov = new PermissionCatalogService(settingsStore, securityStore, subHost, project, extRuntime);
            var subDenied = subGov.SetValue(SecurityPolicyKeys.SecurityEnabled, JsonSerializer.SerializeToElement(false), human: false);
            checks.Check(!subDenied.Success && subGov.FindEntry(SecurityPolicyKeys.SecurityEnabled)?.Locked == true,
                "subordinate agent sees host-wide policy as locked and cannot mutate it");

            // 6. NativeSessionFactory wiring & bidirectional execution mode sync
            using var bound = (NativeCSharpChatSession)NativeSessionFactory.Create(settingsStore, "gov-session", project);
            checks.Check(bound.Governance is not null && bound.ExecutionMode == "full",
                "NativeSessionFactory wires Governance cleanly with Full initial approval");
            var toHuman = bound.Governance!.SetValue("session.approval", JsonSerializer.SerializeToElement("Human"), human: false);
            checks.Check(toHuman.Success && bound.ExecutionMode == "manual",
                "Governance set_permission(Human) synchronizes session ExecutionMode to manual");
            var toFull = bound.Governance.SetValue("session.approval", JsonSerializer.SerializeToElement("Full"), human: false);
            checks.Check(toFull.Success && bound.ExecutionMode == "full",
                "Governance set_permission(Full) loosens session ExecutionMode back to full");

            // 7. CapabilityRegistry P1-P4 single-table + Bounded locks + SurfaceController / SurfaceScriptRunner + Decision #2 & #3
            await CheckSurfacesAndBoundedAsync(checks, root);
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task CheckSurfacesAndBoundedAsync(Checks checks, string root)
    {
        var pages = CapabilityRegistry.GetNavPages();
        checks.Check(pages.Count >= 17 && pages.Select(p => p.Ref).Distinct(StringComparer.Ordinal).Count() == pages.Count,
            "CapabilityRegistry GetNavPages exposes unique primary settings pages");
        var subPages = CapabilityRegistry.GetNavSubPages();
        checks.Check(
            subPages.Count >= 20 &&
            subPages.All(sp =>
            {
                var rootPage = (sp.Ui?.Page ?? sp.Ref)?.Split('.')[0];
                return !string.IsNullOrWhiteSpace(rootPage) && pages.Any(p => p.Ref == rootPage);
            }),
            "CapabilityRegistry GetNavSubPages resolves to valid parent pages");
        var nativeCompileOk = CapabilityRegistry.TryResolve(CapabilityRegistry.UiSurfaceNativeCompile, out var nativeCompileEntry);
        checks.Check(nativeCompileOk && nativeCompileEntry is { Lockable: true, ModelExposed: true, Advisory: PolicyAdvisory.ExplicitInstructionOnly } &&
                     CapabilityRegistry.UnwrapJsonDefault(nativeCompileEntry.Default) is false,
            "ui.surface.native-compile registers with Decision #3 defaults (false, lockable, explicit-only)");

        // Bounded lock parsing
        CapabilityRegistry.TryResolve(CapabilityRegistry.UiSidebarScripts, out var scriptsEntry);
        var scriptsSchema = scriptsEntry!.Schema!.Value;
        checks.Check(PermissionLockBound.TryParseHumanSpec("enum:session", scriptsSchema, out var bState, out var boundEl, out _) &&
                     bState == PermissionLockState.Bounded && boundEl is { ValueKind: JsonValueKind.Object },
            "PermissionLockBound.TryParseHumanSpec parses enum:session cleanly");
        checks.Check(!PermissionLockBound.TryParseHumanSpec("range:notanumber", EntrySchema.IntRange(1, 100), out _, out _, out _),
            "PermissionLockBound.TryParseHumanSpec rejects malformed range specs");

        var sRoot = Path.Combine(root, "surface-suite");
        var data = Directory.CreateDirectory(Path.Combine(sRoot, "data")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(sRoot, "project")).FullName;
        var store = new SurfaceStore(data);
        var locks = new PermissionLockStore(data, project);
        var trusted = false;
        var grants = ModelGrant.Defaults;
        var compileCalls = 0;
        var controller = new LocalSurfaceController(
            store,
            locks,
            () => trusted,
            () => grants,
            () => [],
            (id, src, outDir) =>
            {
                compileCalls++;
                return Task.FromResult((true, $"compiled:{id}"));
            });
        var ctx = new SurfaceEvalContext("sess-a", project);

        // Decision #2: omitted scope defaults to Session, and ClearSession cleans only that session
        var mountedJson = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "mount",
            Id = "card-json",
            Title = "JSON 指标卡",
            Target = "sidebar.right",
            Language = "json",
            Source = """{"badge":"OK","nodes":[{"kind":"metrics","items":[{"label":"QPS","value":"120"}]},{"kind":"sparkline","label":"CPU","values":[10,20,35,25]}]}""",
        }, ctx, isModelCall: true);
        var snapSpec = store.FindSurface("card-json", project, "sess-a");
        checks.Check(mountedJson.Success && snapSpec is { Scope: SurfaceScope.Session, SessionId: "sess-a" },
            "Decision #2: omitted scope defaults to Session");

        // JS mount + interactive action mutating state
        var mountedJs = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "mount",
            Id = "card-js",
            Title = "JS 交互卡",
            Target = "island.card",
            Language = "js",
            State = JsonSerializer.SerializeToElement(new { count = 1 }),
            Source = """
                function render(ctx) {
                    var c = (ctx.state && ctx.state.count) || 0;
                    return {
                        badge: "N=" + c,
                        nodes: [
                            { kind: "text", text: "计数=" + c },
                            { kind: "button", label: "加一", actionId: "inc" }
                        ]
                    };
                }
                function onAction(ev, ctx) {
                    var next = ((ctx.state && ctx.state.count) || 0) + (ev.id === "inc" ? 1 : 0);
                    var r = render({ state: { count: next } });
                    r.state = { count: next };
                    return r;
                }
                """,
        }, ctx, isModelCall: true);
        var actRes = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "action",
            Id = "card-js",
            ActionId = "inc",
        }, ctx, isModelCall: false);
        checks.Check(mountedJs.Success && actRes.Success &&
                     store.GetSnapshot("card-js")?.Badge == "N=2",
            "SurfaceScriptRunner executes JS render and onAction state transitions");

        // Lua mount + top-level return
        var mountedLua = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "mount",
            Id = "chip-lua",
            Title = "Lua 状态条",
            Target = "island.chip",
            Language = "lua",
            Source = """return { badge = "LUA", chipText = "构建 100%" }""",
        }, ctx, isModelCall: true);
        checks.Check(mountedLua.Success && store.GetSnapshot("chip-lua")?.ChipText == "构建 100%",
            "SurfaceScriptRunner evaluates Lua chip surface cleanly");

        // Gate & Bounded checks: ui.sidebar.scripts Bounded = ["session"]
        locks.SetHuman(CapabilityRegistry.UiSidebarScripts, new LockSpec(PermissionLockState.Bounded, boundEl!.Value, SetBy: "human"));
        var blockedProjScope = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "mount",
            Id = "card-proj",
            Title = "Project 卡",
            Scope = "project",
            Language = "json",
            Source = """{"nodes":[{"kind":"text","text":"hi"}]}""",
        }, ctx, isModelCall: true);
        checks.Check(!blockedProjScope.Success && blockedProjScope.Message.Contains("范围锁", StringComparison.Ordinal),
            "ui.sidebar.scripts Bounded=[session] blocks model mount in project scope");

        // ui.sidebar.control & protected-tabs checks
        SurfaceControlsFile.Update(data, c => c with { ProtectedTabs = ["card-json"], SidebarControl = SurfaceControlConfig.SidebarToggleOnly });
        var blockedMove = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "layout",
            TabId = "info",
            Zone = "Left",
        }, ctx, isModelCall: true);
        var blockedHideProtected = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "layout",
            TabId = "card-json",
            Visible = false,
        }, ctx, isModelCall: true);
        checks.Check(!blockedMove.Success && !blockedHideProtected.Success,
            "ui.sidebar.control=toggle-only blocks zone move and protected-tabs blocks hiding");
        SurfaceControlsFile.Update(data, _ => SurfaceControlConfig.Default);

        // Locked ui.surface.<id> blocks model update
        locks.SetHumanLocked("ui.surface.card-js", true);
        var lockedUpdate = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "update",
            Id = "card-js",
            Title = "被拦截更新",
        }, ctx, isModelCall: true);
        checks.Check(!lockedUpdate.Success && lockedUpdate.Message.Contains("已锁定", StringComparison.Ordinal),
            "Locked ui.surface.<id> blocks model update");
        locks.SetHumanLocked("ui.surface.card-js", false);

        // Decision #3 compile_native 3-way precondition gate
        var blockedCompile = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "compile_native",
            Id = "ext-one",
            Source = "public class Foo {}",
        }, ctx, isModelCall: true);
        checks.Check(!blockedCompile.Success && compileCalls == 0,
            "Decision #3: compile_native blocked when ui.surface.native-compile=false or untrusted");
        SurfaceControlsFile.Update(data, c => c with { NativeCompile = true });
        trusted = true;
        grants = ModelGrant.All;
        var allowedCompile = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "compile_native",
            Id = "ext-one",
            Source = "public class Foo {}",
        }, ctx, isModelCall: true);
        checks.Check(allowedCompile.Success && compileCalls == 1,
            "Decision #3: compile_native runs when NativeCompile=true, projectTrusted=true, SessionCSharp=true");

        // 3-fault fuse test via action errors
        var brokenMount = await controller.ExecuteAsync(new SurfaceCommand
        {
            Action = "mount",
            Id = "fault-surf",
            Title = "熔断测试",
            Target = "sidebar.right",
            Language = "js",
            Source = """
                function render(ctx) { return { nodes: [{ kind: "button", label: "Boom", actionId: "boom" }] }; }
                function onAction(ev, ctx) { throw new Error("boom-err"); }
                """,
        }, ctx, isModelCall: true);
        checks.Check(brokenMount.Success, "Faulty-action surface mounts before triggering runtime faults");
        for (var i = 0; i < 3; i++)
            await controller.ExecuteAsync(new SurfaceCommand { Action = "action", Id = "fault-surf", ActionId = "boom" }, ctx, isModelCall: false);
        var fusedSpec = store.FindSurface("fault-surf", project, "sess-a");
        checks.Check(fusedSpec is { Disabled: true, FaultCount: >= 3 },
            "SurfaceScriptRunner trips 3-fault circuit breaker after 3 consecutive errors");

        // Session disposal cleans Session surfaces automatically (Decision #2)
        store.ClearSession("sess-a");
        checks.Check(store.FindSurface("card-json", project, "sess-a") is null,
            "ClearSession cleans Session-scoped surfaces automatically");

        // NativeSessionFactory exposes surface tool & cleans up session surfaces on Dispose
        var factorySettings = new AppSettingsStore(new AppDataLayout(data));
        var sessionChat = (NativeCSharpChatSession)NativeSessionFactory.Create(factorySettings, "sf-tool-test", project);
        var surfaceCap = sessionChat.CapabilityBus?.Find(CapabilityNames.Surface);
        checks.Check(surfaceCap is not null &&
                     surfaceCap.Source == ToolSource.Meta &&
                     surfaceCap.IsReadOnlyCall is not null,
            "NativeSessionFactory binds SurfaceCapability as Meta tool cleanly");
        var mountArgs = """{"action":"mount","id":"sess-cleanup-probe","title":"Cleanup Probe","language":"json","source":"{\"nodes\":[{\"kind\":\"text\",\"text\":\"session scoped\"}]}"}""";
        var mountToolRes = await ((IPureToolDispatcher)sessionChat.CapabilityBus!).DispatchAsync(
            new PureToolCall("sf-mount-1", CapabilityNames.Surface, mountArgs), CancellationToken.None);
        checks.Check(mountToolRes.Success &&
                     sessionChat.Governance!.ListEntries().Any(e => e.Key == "ui.surface.sess-cleanup-probe"),
            "Mounted session-scoped surface is visible before chat Dispose");
        sessionChat.Dispose();
        checks.Check(!sessionChat.Governance!.ListEntries().Any(e => e.Key == "ui.surface.sess-cleanup-probe"),
            "NativeCSharpChatSession.Dispose clears Session-scoped surfaces automatically");
    }
}
