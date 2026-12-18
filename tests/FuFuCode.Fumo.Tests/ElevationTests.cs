using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.Fumo.Tests;

internal static class ElevationTests
{
    public static async Task RunAsync(Checks checks)
    {
        TestAskUserParsing(checks);
        TestModelGrantElevationScopesAndReplay(checks);
        TestLockedAndBoundedElevationAndNewerSelfLock(checks);
        TestSubordinateCeilingAndAntiSpoof(checks);
        TestBrowserSetValueAtomicPatch(checks);
        TestCapabilityRegistryIncludesHumanSettings(checks);
        await Task.CompletedTask;
    }

    private static void TestAskUserParsing(Checks checks)
    {
        // Elevations-only request (no questions) is valid
        const string validJson = """
            {
              "elevations": [
                {
                  "key": "fumo.model-grant.saveproject",
                  "action": "grant",
                  "reason": "持久化项目级 MCP 配置",
                  "suggestedScope": "project"
                }
              ]
            }
            """;
        checks.Check(ProductionToolDispatcher.TryParseAskUserRequest(validJson, out var req, out var err),
            $"ask_user elevations-only parses cleanly ({err})");
        checks.Equal(1, req?.Elevations?.Count ?? 0, "parsed 1 elevation item");
        checks.Equal(0, req?.Questions.Count ?? -1, "questions can be omitted when elevations present");
        checks.Equal("fumo.model-grant.saveproject", req!.Elevations![0].Key, "elevation key preserved");

        // Reject invalid action / missing key / empty both
        checks.Check(!ProductionToolDispatcher.TryParseAskUserRequest("{}", out _, out _),
            "empty ask_user request rejected");
        checks.Check(!ProductionToolDispatcher.TryParseAskUserRequest(
                """{"elevations":[{"key":"fumo.command-timeout","action":"destroy"}]}""", out _, out _),
            "invalid elevation action rejected");
        checks.Check(!ProductionToolDispatcher.TryParseAskUserRequest(
                """{"elevations":[{"action":"grant"}]}""", out _, out _),
            "missing elevation key rejected");
    }

    private static void TestModelGrantElevationScopesAndReplay(Checks checks)
    {
        var root = TestTemp.Create("elev-grants");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.Defaults });
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("root", "team")
            };
            var authority = new ModelAuthority(
                () => securityStore.Current.GrantsFor(project),
                ModelGrant.All,
                () => host.Agent,
                sessionElevations.GetElevatedModelGrants);
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            checks.Check(!authority.Effective.HasFlag(ModelGrant.SaveProject), "precondition: SaveProject denied under Defaults");

            // Demand error mentions exact key and ask_user elevations
            string demandMsg = "";
            try { authority.Demand(ModelGrant.SaveProject | ModelGrant.SaveGlobal); }
            catch (UnauthorizedAccessException ex) { demandMsg = ex.Message; }
            checks.Check(demandMsg.Contains("SaveProject", StringComparison.Ordinal) &&
                         demandMsg.Contains("SaveGlobal", StringComparison.Ordinal) &&
                         demandMsg.Contains("fumo.model-grant.saveproject", StringComparison.Ordinal) &&
                         demandMsg.Contains("ask_user", StringComparison.Ordinal),
                $"ModelAuthority.Demand guides ask_user elevation cleanly: {demandMsg}");

            // 1. Deny leaves denied
            var prepSp = gov.PrepareElevation("e1", "fumo.model-grant.saveproject", "grant", "true", null, "保存 MCP", "project");
            checks.Check(prepSp.Supported && prepSp.AllowedScopes.Contains("session") &&
                         prepSp.AllowedScopes.Contains("project") && prepSp.AllowedScopes.Contains("global"),
                "root session SaveProject elevation offers session/project/global scopes");
            var denyRes = gov.ApplyHumanElevation(prepSp, ElevationDecisionScope.Deny);
            checks.Check(!denyRes.Applied && denyRes.Decision == ElevationDecisionScope.Deny && !authority.Effective.HasFlag(ModelGrant.SaveProject),
                "Deny leaves SaveProject denied");

            // 2. Session grant does NOT mutate security.json and survives event replay
            var sesRes = gov.ApplyHumanElevation(prepSp, ElevationDecisionScope.Session);
            checks.Check(sesRes.Applied && authority.Effective.HasFlag(ModelGrant.SaveProject),
                "Session elevation immediately grants SaveProject in ModelAuthority");
            checks.Check(!securityStore.Current.GrantsFor(project).HasFlag(ModelGrant.SaveProject),
                "Session elevation does NOT mutate security.json");

            var replayedLog = new KernelEventLog();
            replayedLog.Bind(eventLogPath);
            var replayedElevations = new SessionElevationTracker(replayedLog);
            checks.Check(replayedElevations.GetElevatedModelGrants().HasFlag(ModelGrant.SaveProject),
                "Session elevation survives KernelEventLog replay");

            // 3. Project grant writes ProjectModelGrants[projectRoot]
            var prepSg = gov.PrepareElevation("e2", "fumo.model-grant.saveglobal", "grant", "true", null, "保存全局 MCP", "project");
            var projRes = gov.ApplyHumanElevation(prepSg, ElevationDecisionScope.Project);
            checks.Check(projRes.Applied && securityStore.Current.GrantsFor(project).HasFlag(ModelGrant.SaveGlobal),
                "Project elevation writes ProjectModelGrants for project root");
            checks.Check(!securityStore.Current.ModelGrants.HasFlag(ModelGrant.SaveGlobal),
                "Project elevation does not alter global ModelGrants");

            // 4. Global grant unlocks locks.json and enables global ModelGrants
            lockStore.SetHumanLocked("fumo.model-grant.timeout", true);
            var prepTo = gov.PrepareElevation("e3", "fumo.model-grant.timeout", "grant", "true", null, "调整超时", "global");
            var globRes = gov.ApplyHumanElevation(prepTo, ElevationDecisionScope.Global);
            checks.Check(globRes.Applied &&
                         !lockStore.IsLocked("fumo.model-grant.timeout") &&
                         securityStore.Current.ModelGrants.HasFlag(ModelGrant.Timeout),
                "Global elevation unlocks locks.json and sets global ModelGrants");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestLockedAndBoundedElevationAndNewerSelfLock(Checks checks)
    {
        var root = TestTemp.Create("elev-locks");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("root", "team")
            };
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            // Global lock on fumo.command-timeout -> session unlock overrides temporarily
            var bound30To60 = JsonDocument.Parse("""{"minimum":30,"maximum":60}""").RootElement.Clone();
            lockStore.SetHuman("fumo.command-timeout", new LockSpec(PermissionLockState.Bounded, bound30To60));

            var blockedBefore = gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(120), human: false);
            checks.Check(!blockedBefore.Success && blockedBefore.Message.Contains("ask_user", StringComparison.Ordinal),
                $"Bounded rejection points to ask_user elevations: {blockedBefore.Message}");

            var widenPrep = gov.PrepareElevation("w1", "fumo.command-timeout", "widen", "120", "30..180", "运行长构建", "session");
            var widenRes = gov.ApplyHumanElevation(widenPrep, ElevationDecisionScope.Session);
            checks.Check(widenRes.Applied, $"Session widen applied: {widenRes.Message}");
            checks.Check(lockStore.Resolve("fumo.command-timeout").IsBounded, "Global bound remains untouched on disk");

            // Now a strictly newer model self-lock (Sequence >) must take precedence again!
            sessionLocks.AppendModelLock("fumo.command-timeout", PermissionLockState.Locked, null);
            var blockedAfterSelfLock = gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(120), human: false);
            checks.Check(!blockedAfterSelfLock.Success, "Strictly newer model self-lock supersedes earlier session elevation");

            // Global widen updates locks.json bound directly
            var globalWiden = gov.ApplyHumanElevation(widenPrep, ElevationDecisionScope.Global);
            checks.Check(globalWiden.Applied, $"Global widen applied: {globalWiden.Message}");
            var globalRes = lockStore.Resolve("fumo.command-timeout");
            checks.Check(globalRes.IsBounded && globalRes.Bound is { } gb &&
                         PermissionLockBound.Allows(gb, JsonSerializer.SerializeToElement(120)),
                "Global widen updates locks.json to allow 120");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestSubordinateCeilingAndAntiSpoof(Checks checks)
    {
        var root = TestTemp.Create("elev-sub");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("worker-1", "team")
                {
                    OperatorChain = ["root"],
                    Permissions = AgentPermissions.UnrestrictedTemplate with
                    {
                        ModelGrants = ModelGrant.SessionScripts
                    }
                }
            };
            var authority = new ModelAuthority(
                () => securityStore.Current.GrantsFor(project),
                ModelGrant.All,
                () => host.Agent,
                sessionElevations.GetElevatedModelGrants);
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            // Subordinate cannot elevate ModelGrants beyond parent ceiling (child ⊆ parent)
            var subGrant = gov.PrepareElevation("s1", "fumo.model-grant.saveproject", "grant", "true", null, "越权测试", "global");
            checks.Check(!subGrant.Supported && !subGrant.AllowedScopes.Contains("global"),
                "subordinate cannot elevate SaveProject");
            var subApply = gov.ApplyHumanElevation(subGrant, ElevationDecisionScope.Global);
            checks.Check(!subApply.Applied && !authority.Effective.HasFlag(ModelGrant.SaveProject),
                "subordinate SaveProject elevation refused at apply time");

            // Subordinate CAN request session-only approval elevation when approval isn't locked
            var subApp = gov.PrepareElevation("s2", "session.approval", "grant", "Full", null, "临时批准", "session");
            checks.Check(subApp.Supported && subApp.AllowedScopes.SequenceEqual(["deny", "session"]),
                "subordinate unlocked session.approval offers only deny/session");

            // Anti-spoof: composite fumo.model-grants, readonly, unknown rejected
            checks.Check(!gov.PrepareElevation("bad1", "fumo.model-grants", "grant", "all", null, null, "global").Supported,
                "composite fumo.model-grants rejected");
            checks.Check(!gov.PrepareElevation("bad2", "project.trusted", "grant", "true", null, null, "global").Supported,
                "readonly project.trusted rejected");
            checks.Check(!gov.PrepareElevation("bad3", "nonexistent.perm", "grant", "true", null, null, "global").Supported,
                "unknown permission key rejected");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestBrowserSetValueAtomicPatch(Checks checks)
    {
        var root = TestTemp.Create("elev-browser");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var browserPath = Path.Combine(data, "browser-settings.json");
            File.WriteAllText(browserPath, """{"version":1,"browserUseEnabled":false,"userAgent":"KeepMe/1.0","allowedSites":[{"host":"example.com","permission":"allow"}]}""");

            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);
            var gov = new PermissionCatalogService(settingsStore, securityStore, null, project, locks: lockStore);

            var r = gov.SetValue(CapabilityRegistry.BrowserEnabled, JsonSerializer.SerializeToElement(true), human: true);
            checks.Check(r.Success, $"browser.enabled SetValue succeeds: {r.Message}");

            var doc = JsonNode.Parse(File.ReadAllText(browserPath))!.AsObject();
            checks.Equal(true, doc["browserUseEnabled"]!.GetValue<bool>(), "browserUseEnabled updated");
            checks.Equal("KeepMe/1.0", doc["userAgent"]!.GetValue<string>(), "unrelated userAgent preserved");
            checks.Equal(1, doc["allowedSites"]!.AsArray().Count, "unrelated allowedSites preserved");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestCapabilityRegistryIncludesHumanSettings(Checks checks)
    {
        checks.Check(CapabilityRegistry.TryResolve("notifications.completion-policy", out var notif) && !notif.ModelExposed && !notif.Lockable,
            "App notifications setting registered as pure-human");
        checks.Check(CapabilityRegistry.TryResolve("fui.theme", out var fuiTheme) && !fuiTheme.ModelExposed && !fuiTheme.Lockable && fuiTheme.Ui?.Page is null,
            "FUI theme registered as pure-human with null App page");
        checks.Check(CapabilityRegistry.TryResolve("fui.key.settings", out var fuiKey) && !fuiKey.ModelExposed && !fuiKey.Lockable,
            "FUI keybinding registered as pure-human");

        // Verify pure-human settings do NOT leak into PermissionCatalogService.ListEntries()
        var root = TestTemp.Create("elev-reg");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var gov = new PermissionCatalogService(new AppSettingsStore(new AppDataLayout(data)), new SecurityPolicyStore(data), null, project);
            var keys = gov.ListEntries().Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            checks.Check(!keys.Contains("fui.theme") && !keys.Contains("notifications.completion-policy"),
                "pure-human settings do not pollute kernel(permissions)");
        }
        finally { TestTemp.Delete(root); }
    }
}
