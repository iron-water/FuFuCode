using System.Reflection;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 权限锁重构总验收套件（T1–T10，对应 docs/design/permission-lock-project.md §6–§7）：
/// T1 键目录、T2 锁存储读写/缓存/fail-closed/并发、T3 三层合并、T4 模型写入与无棘轮、
/// T5 人类撤回授权自动上锁、T6 kernel 工具面、T7 session 自锁与回放、
/// T8 权限摘要与代内尾巴差量注记、T9 差量注记结构化消费方、T10 子 ⊆ 母属性矩阵。
/// </summary>
internal static class PermissionLocksTests
{
    public static async Task RunAsync(Checks checks)
    {
        await T1KeyRegistryAsync(checks);
        await T2LockStoreAsync(checks);
        T3LayerMerge(checks);
        T4ModelWriteAndNoRatchet(checks);
        T5RevokeLocks(checks);
        await T6KernelToolSurfaceAsync(checks);
        await T7SessionSelfLockAndReplayAsync(checks);
        await T8PromptSummaryAndHotDeltaAsync(checks);
        await T9StructuredDeltaNotesAsync(checks);
        T10ChildSubsetParentMatrix(checks);
    }

    private static async Task T1KeyRegistryAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t1");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("root", "team")
            };
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, project);
            var entries = gov.ListEntries();

            foreach (var entry in entries)
            {
                if (entry.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase)) continue;
                checks.Check(PermissionKeyRegistry.TryResolve(entry.Key, out var def) && def is not null,
                    $"T1: PermissionKeyRegistry covers ListEntries key '{entry.Key}'");
                checks.Equal(entry.PromptVisible, def!.PromptVisible,
                    $"T1: PromptVisible matches registry for '{entry.Key}'");
            }

            foreach (var browserKey in new[]
            {
                "browser.enabled", "browser.site-tools", "browser.default-browse",
                "browser.default-download", "browser.full-cdp"
            })
            {
                checks.Check(PermissionKeyRegistry.TryResolve(browserKey, out var bDef) && bDef.Lockable,
                    $"T1: browser key '{browserKey}' is registered and lockable");
            }

            checks.Equal("session.approval", PermissionKeyRegistry.TryCanonicalize("approval.level"),
                "T1: alias approval.level normalizes to session.approval");
            checks.Equal("fumo.model-grant.parameters", PermissionKeyRegistry.TryCanonicalize("FUMO.MODEL-GRANT.PARAMETERS"),
                "T1: case-insensitive canonicalization for model grant keys");
            checks.Equal("ext.diagram.mermaid", PermissionKeyRegistry.TryCanonicalize("EXT.Diagram.Mermaid"),
                "T1: dynamic ext.<id> canonicalizes cleanly");

            checks.Throws<ArgumentException>(() => PermissionKeyRegistry.RequireLockable("totally.unknown.key"),
                "T1: unknown key rejected by RequireLockable");
            foreach (var ro in new[] { "project.trusted", "security.rules.summary", "agent.grants", "agent.edges" })
            {
                checks.Throws<ArgumentException>(() => PermissionKeyRegistry.RequireLockable(ro),
                    $"T1: read-only key '{ro}' rejected by RequireLockable");
            }

            await Task.CompletedTask;
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task T2LockStoreAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t2");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var store = new PermissionLockStore(data, project);

            // SetHuman Locked & Bounded + version field + history
            var r1 = store.SetHuman("approval.level", new LockSpec(PermissionLockState.Locked));
            checks.Check(r1.Success && store.IsLocked("session.approval"),
                "T2: SetHuman locks via alias approval.level");

            var bound10To120 = JsonDocument.Parse("""{"minimum":10,"maximum":120}""").RootElement.Clone();
            var r2 = store.SetHuman("fumo.command-timeout", new LockSpec(PermissionLockState.Bounded, bound10To120));
            checks.Check(r2.Success && store.Resolve("fumo.command-timeout").IsBounded,
                "T2: SetHuman writes Bounded lock");

            var jsonText = File.ReadAllText(store.GlobalFilePath);
            using (var doc = JsonDocument.Parse(jsonText))
            {
                checks.Equal(1, doc.RootElement.GetProperty("version").GetInt32(), "T2: locks.json carries version=1");
                checks.Check(doc.RootElement.GetProperty("locks").TryGetProperty("session.approval", out _),
                    "T2: locks.json stores canonical key session.approval");
                checks.Check(doc.RootElement.GetProperty("history").GetArrayLength() >= 2,
                    "T2: locks.json records lock change history");
            }

            // File-stamp caching: repeated Resolve calls do not re-read disk until file changes
            var readerStore = new PermissionLockStore(data, project);
            _ = readerStore.Resolve("session.approval");
            var readsAfterFirst = readerStore.GlobalDiskReadCount;
            checks.Equal(1, readsAfterFirst, "T2: first Resolve performs one disk read");
            for (var i = 0; i < 10; i++) _ = readerStore.Resolve("fumo.command-timeout");
            checks.Equal(readsAfterFirst, readerStore.GlobalDiskReadCount,
                "T2: unchanged locks.json hits file-stamp cache with zero extra disk reads");

            store.ClearHuman("session.approval");
            checks.Check(!readerStore.IsLocked("session.approval") && readerStore.GlobalDiskReadCount > readsAfterFirst,
                "T2: modified locks.json invalidates stamp cache and reloads");

            // Project lock layer rejects Free
            checks.Throws<ArgumentException>(() => store.SetProject("fumo.shell", new LockSpec(PermissionLockState.Free)),
                "T2: SetProject rejects Free state");
            store.SetProject("fumo.shell", new LockSpec(PermissionLockState.Locked));
            checks.Check(File.Exists(store.ProjectFilePath!) && store.IsLocked("fumo.shell"),
                "T2: SetProject persists .fumo/locks.json");
            store.ClearProject("fumo.shell");
            checks.Check(!store.IsLocked("fumo.shell"), "T2: ClearProject removes project lock");

            // Concurrent multi-task writes under cross-process named mutex
            string[] concurrentKeys =
            [
                "fumo.shell", "fumo.shell-profile", "fumo.checkpoints", "fumo.native-web-search",
                "team.completion-delivery", "team.busy-operator-send", "security.enabled", "browser.enabled"
            ];
            await Task.WhenAll(concurrentKeys.Select(k => Task.Run(() =>
            {
                var local = new PermissionLockStore(data);
                local.SetHumanLocked(k, true);
            })));
            var verifyConcurrent = new PermissionLockStore(data);
            checks.Check(concurrentKeys.All(k => verifyConcurrent.IsLocked(k)),
                "T2: concurrent multi-writer SetHumanLocked preserves all keys without clobbering");

            // Corrupt locks.json fails closed
            var corruptData = Directory.CreateDirectory(Path.Combine(root, "corrupt-json")).FullName;
            File.WriteAllText(Path.Combine(corruptData, "locks.json"), "{ invalid json !!!");
            var corruptStore = new PermissionLockStore(corruptData);
            var corruptRes = corruptStore.Resolve("fumo.shell");
            checks.Check(corruptRes.IsLocked &&
                         corruptStore.LoadError is not null &&
                         (corruptRes.SetBy?.StartsWith("corrupt-locks-file:", StringComparison.Ordinal) == true),
                "T2: corrupt JSON locks.json fails closed (Locked + LoadError)");
            checks.Throws<InvalidDataException>(() => corruptStore.SetHumanLocked("fumo.shell", false),
                "T2: corrupt locks.json refuses silent overwrite");

            // Wrong version fails closed
            var badVerData = Directory.CreateDirectory(Path.Combine(root, "bad-ver")).FullName;
            File.WriteAllText(Path.Combine(badVerData, "locks.json"), """{"version":99,"locks":{}}""");
            var badVerStore = new PermissionLockStore(badVerData);
            checks.Check(badVerStore.IsLocked("fumo.shell") && badVerStore.LoadError is not null,
                "T2: unsupported locks.json version fails closed");

            // Project layer containing "free" fails closed
            var badProjData = Directory.CreateDirectory(Path.Combine(root, "bad-proj-data")).FullName;
            var badProjDir = Directory.CreateDirectory(Path.Combine(root, "bad-proj")).FullName;
            Directory.CreateDirectory(Path.Combine(badProjDir, ".fumo"));
            File.WriteAllText(Path.Combine(badProjDir, ".fumo", "locks.json"),
                """{"version":1,"locks":{"fumo.shell":{"state":"free"}}}""");
            var badProjStore = new PermissionLockStore(badProjData, badProjDir);
            checks.Check(badProjStore.IsLocked("fumo.shell") && badProjStore.LoadError is not null,
                "T2: project .fumo/locks.json with free/unlock state fails closed");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void T3LayerMerge(Checks checks)
    {
        var b10To100 = JsonDocument.Parse("""{"minimum":10,"maximum":100}""").RootElement.Clone();
        var b30To200 = JsonDocument.Parse("""{"minimum":30,"maximum":200}""").RootElement.Clone();
        var b150To300 = JsonDocument.Parse("""{"minimum":150,"maximum":300}""").RootElement.Clone();
        var enumAB = JsonDocument.Parse("""{"enum":["a","b"]}""").RootElement.Clone();
        var enumBC = JsonDocument.Parse("""{"enum":["b","c"]}""").RootElement.Clone();
        var enumC = JsonDocument.Parse("""{"enum":["c"]}""").RootElement.Clone();

        // Any layer Locked -> Locked, global > project > session
        var gLock = new PermissionLockRecord(PermissionLockState.Locked, null, "global", "human");
        var pBound = new PermissionLockRecord(PermissionLockState.Bounded, b30To200, "project", "human");
        var sLock = new PermissionLockRecord(PermissionLockState.Locked, null, "session", "model");
        var m1 = PermissionLockStore.Merge("fumo.command-timeout", gLock, pBound, sLock);
        checks.Check(m1.IsLocked && m1.Layer == "global" && m1.SetBy == "human",
            "T3: global Locked dominates project Bounded and session Locked");

        var m2 = PermissionLockStore.Merge("fumo.command-timeout", null, pBound, sLock);
        checks.Check(m2.IsLocked && m2.Layer == "session" && m2.SetBy == "model",
            "T3: session Locked overrides project Bounded");

        // Bounded intersection across layers
        var gBound = new PermissionLockRecord(PermissionLockState.Bounded, b10To100, "global", "human");
        var m3 = PermissionLockStore.Merge("fumo.command-timeout", gBound, pBound, null);
        checks.Check(m3.IsBounded &&
                     m3.Bound!.Value.GetProperty("minimum").GetDecimal() == 30 &&
                     m3.Bound!.Value.GetProperty("maximum").GetDecimal() == 100 &&
                     m3.Layer == "global",
            "T3: multi-layer numeric Bounded intersects to [30..100]");

        // Disjoint bounds -> empty intersection -> Locked
        var m4 = PermissionLockStore.Merge("fumo.command-timeout", gBound,
            new PermissionLockRecord(PermissionLockState.Bounded, b150To300, "project", "human"), null);
        checks.Check(m4.IsLocked && m4.SetBy == "empty-intersection",
            "T3: disjoint numeric bounds collapse to Locked (empty-intersection)");

        // Enum intersection & disjoint enum
        var m5 = PermissionLockStore.Merge("fumo.checkpoints",
            new PermissionLockRecord(PermissionLockState.Bounded, enumAB, "global", "human"),
            new PermissionLockRecord(PermissionLockState.Bounded, enumBC, "project", "human"), null);
        checks.Check(m5.IsBounded &&
                     m5.Bound!.Value.GetProperty("enum").GetArrayLength() == 1 &&
                     m5.Bound!.Value.GetProperty("enum")[0].GetString() == "b",
            "T3: multi-layer enum Bounded intersects to [\"b\"]");

        var m6 = PermissionLockStore.Merge("fumo.checkpoints",
            new PermissionLockRecord(PermissionLockState.Bounded, enumAB, "global", "human"),
            new PermissionLockRecord(PermissionLockState.Bounded, enumC, "project", "human"), null);
        checks.Check(m6.IsLocked && m6.SetBy == "empty-intersection",
            "T3: disjoint enum bounds collapse to Locked (empty-intersection)");

        // All null -> Free
        var m7 = PermissionLockStore.Merge("fumo.checkpoints", null, null, null);
        checks.Check(m7.IsFree, "T3: no records resolves to Free");
    }

    private static void T4ModelWriteAndNoRatchet(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t4");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var locks = new PermissionLockStore(data, project);
            var host = new KernelHost(project, project) { Permissions = new KernelPermissions(ApprovalLevel.Rules) };
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, project, locks: locks);

            // 1. Locked blocks model write and reports layer/setBy source
            locks.SetHumanLocked("fumo.native-web-search", true);
            var lockedRes = gov.SetValue("fumo.native-web-search", JsonSerializer.SerializeToElement(false), human: false);
            checks.Check(!lockedRes.Success &&
                         lockedRes.Message.Contains("global", StringComparison.Ordinal) &&
                         lockedRes.Message.Contains("human", StringComparison.Ordinal),
                "T4: Locked key rejects model mutation with layer/setBy source");

            // Human write succeeds even when key is locked
            var humanRes = gov.SetValue("fumo.native-web-search", JsonSerializer.SerializeToElement(false), human: true);
            checks.Check(humanRes.Success && !(settingsStore.Current.Fumo ?? new FumoSettings()).NativeWebSearch,
                "T4: human write is unaffected by lock");

            // 2. Bounded numeric key: out-of-range rejected, full bidirectional movement inside bound (NO RATCHET!)
            var bound = JsonDocument.Parse("""{"minimum":10,"maximum":120}""").RootElement.Clone();
            locks.SetHuman("fumo.command-timeout", new LockSpec(PermissionLockState.Bounded, bound));

            checks.Check(!gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(5), human: false).Success,
                "T4: Bounded rejects value below minimum");
            checks.Check(!gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(121), human: false).Success,
                "T4: Bounded rejects value above maximum");
            checks.Check(gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(60), human: false).Success,
                "T4: Bounded allows 60");
            checks.Check(gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(110), human: false).Success,
                "T4: Bounded allows moving up 60 -> 110 (no ratchet)");
            checks.Check(gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(20), human: false).Success,
                "T4: Bounded allows moving down 110 -> 20 (no ratchet)");
            checks.Check(gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(120), human: false).Success,
                "T4: Bounded allows returning to default 120 (no ratchet)");

            // 3. session.approval ceiling bound [Rules..Human]: bidirectional inside bound, blocked below Minimum
            var approvalEntry = gov.FindEntry("session.approval")!;
            checks.Check(approvalEntry.Bound is { } ab &&
                         ab.GetProperty("enum").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["Rules", "Human"]),
                "T4: session.approval exposes ceiling bound [Rules, Human]");
            checks.Check(gov.SetValue("session.approval", JsonSerializer.SerializeToElement("Human"), human: false).Success,
                "T4: session.approval moves Rules -> Human");
            checks.Check(gov.SetValue("session.approval", JsonSerializer.SerializeToElement("Rules"), human: false).Success,
                "T4: session.approval moves back Human -> Rules (no ratchet)");
            checks.Check(!gov.SetValue("session.approval", JsonSerializer.SerializeToElement("Automatic"), human: false).Success,
                "T4: session.approval refuses loosening below Minimum (Automatic)");
            checks.Check(!gov.SetValue("session.approval", JsonSerializer.SerializeToElement("Full"), human: false).Success,
                "T4: session.approval refuses loosening below Minimum (Full)");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void T5RevokeLocks(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t5");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var locks = new PermissionLockStore(data, project);
            var host = new KernelHost(project, project);
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, project, locks: locks);

            // Human revokes fumo.model-grant.parameters true -> false => auto-locked!
            var revoke = gov.SetValue("fumo.model-grant.parameters", JsonSerializer.SerializeToElement(false), human: true);
            checks.Check(revoke.Success &&
                         !securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters) &&
                         locks.IsLocked("fumo.model-grant.parameters"),
                "T5: human revoking fumo.model-grant.parameters automatically locks it");

            // Model cannot turn it back on
            var modelReenable = gov.SetValue("fumo.model-grant.parameters", JsonSerializer.SerializeToElement(true), human: false);
            checks.Check(!modelReenable.Success && !securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "T5: model cannot re-enable auto-locked revoked grant");

            // Human unlocks -> model CAN turn it back on (no ratchet!)
            locks.ClearHuman("fumo.model-grant.parameters");
            var afterUnlock = gov.SetValue("fumo.model-grant.parameters", JsonSerializer.SerializeToElement(true), human: false);
            checks.Check(afterUnlock.Success && securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "T5: after human unlock, model can re-enable grant (no ratchet)");

            // Human revokes multiple bits via fumo.model-grants -> each cleared bit locked individually (D3 + D7)
            var bulkRevoke = gov.SetValue("fumo.model-grants", JsonSerializer.SerializeToElement("Parameters"), human: true);
            checks.Check(bulkRevoke.Success &&
                         !locks.IsLocked("fumo.model-grant.parameters") &&
                         locks.IsLocked("fumo.model-grant.sessionscripts") &&
                         locks.IsLocked("fumo.model-grant.timeout") &&
                         !locks.IsLocked("fumo.model-grants"),
                "T5: human clearing bits via fumo.model-grants locks each revoked bit individually without locking untouched bits or parent");

            // Model self-revoking fumo.model-grant.parameters does NOT auto-lock
            var modelRevoke = gov.SetValue("fumo.model-grant.parameters", JsonSerializer.SerializeToElement(false), human: false);
            checks.Check(modelRevoke.Success && !locks.IsLocked("fumo.model-grant.parameters"),
                "T5: model self-revoking grant does NOT auto-lock");
            checks.Check(gov.SetValue("fumo.model-grant.parameters", JsonSerializer.SerializeToElement(true), human: false).Success,
                "T5: model can re-enable grant it revoked itself");

            // Non-grant human change does NOT auto-lock
            checks.Check(gov.SetValue("security.audit", JsonSerializer.SerializeToElement(false), human: true).Success &&
                         !locks.IsLocked("security.audit"),
                "T5: human changing non-grant security key does NOT auto-lock");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task T6KernelToolSurfaceAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t6");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var locks = new PermissionLockStore(data, project);
            var log = new KernelEventLog();
            var sessionLocks = new SessionLockTracker(log);
            var host = new KernelHost(project, project) { Permissions = new KernelPermissions(ApprovalLevel.Automatic) };
            var engine = new PureCSharpAgentEngine { Host = host };
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, project,
                locks: locks, sessionLocks: sessionLocks);
            var kernelTool = KernelCapability.For(log, host.Permissions, engine: () => engine, governance: gov);

            Task<PureToolResult> Call(object args) =>
                kernelTool.Execute(new(Guid.NewGuid().ToString("N"), CapabilityNames.Kernel, JsonSerializer.Serialize(args)), default);

            locks.SetHuman("fumo.command-timeout", new LockSpec(
                PermissionLockState.Bounded,
                JsonDocument.Parse("""{"minimum":15,"maximum":90}""").RootElement.Clone()));
            locks.SetHumanLocked("security.audit", true);

            var listed = await Call(new { action = "permissions" });
            checks.Check(listed.Success, "T6: kernel(permissions) succeeds");
            using (var doc = JsonDocument.Parse(listed.Content))
            {
                var map = doc.RootElement.GetProperty("entries").EnumerateArray()
                    .ToDictionary(e => e.GetProperty("key").GetString()!, e => e);
                checks.Check(map["fumo.command-timeout"].GetProperty("bound").GetProperty("maximum").GetDecimal() == 90 &&
                             map["fumo.command-timeout"].GetProperty("layer").GetString() == "global" &&
                             map["fumo.command-timeout"].GetProperty("setBy").GetString() == "human",
                    "T6: kernel(permissions) exposes bound/layer/setBy for Bounded key");
                checks.Check(map["security.audit"].GetProperty("locked").GetBoolean() &&
                             map["security.audit"].GetProperty("layer").GetString() == "global",
                    "T6: kernel(permissions) exposes locked/layer for Locked key");
                checks.Check(map["session.approval"].GetProperty("bound").GetProperty("enum").GetArrayLength() == 3,
                    "T6: kernel(permissions) exposes approval ceiling bound [Automatic, Rules, Human]");
            }

            // Alias approval.level works in set_permission
            var setAlias = await Call(new { action = "set_permission", key = "approval.level", value = "Rules" });
            checks.Check(setAlias.Success && host.Permissions.Level == ApprovalLevel.Rules,
                "T6: set_permission accepts alias approval.level");

            // Lock session.approval in locks.json -> inspect reports approvalLocked=true & tighten_approval/set_permission blocked!
            locks.SetHumanLocked("session.approval", true);
            var inspect = await Call(new { action = "inspect" });
            using (var inspectDoc = JsonDocument.Parse(inspect.Content))
            {
                checks.Check(inspectDoc.RootElement.GetProperty("approvalLocked").GetBoolean(),
                    "T6: kernel(inspect) reports approvalLocked=true when locked in locks.json");
            }
            var tightenBlocked = await Call(new { action = "tighten_approval", level = "Human" });
            checks.Check(!tightenBlocked.Success && host.Permissions.Level == ApprovalLevel.Rules,
                "T6: kernel(tighten_approval) blocked when session.approval locked in locks.json");
            var setBlocked = await Call(new { action = "set_permission", key = "session.approval", value = "Human" });
            checks.Check(!setBlocked.Success && host.Permissions.Level == ApprovalLevel.Rules,
                "T6: kernel(set_permission) blocked when session.approval locked in locks.json");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task T7SessionSelfLockAndReplayAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t7");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var eventFile = Path.Combine(root, "session.jsonl");
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var locks = new PermissionLockStore(data, project);
            var log = new KernelEventLog();
            log.Bind(eventFile);
            var sessionLocks = new SessionLockTracker(log);
            var host = new KernelHost(project, project);
            var engine = new PureCSharpAgentEngine { Host = host };
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, project,
                locks: locks, sessionLocks: sessionLocks);
            var kernelTool = KernelCapability.For(log, host.Permissions, engine: () => engine, governance: gov);

            Task<PureToolResult> Call(object args) =>
                kernelTool.Execute(new(Guid.NewGuid().ToString("N"), CapabilityNames.Kernel, JsonSerializer.Serialize(args)), default);

            // Move timeout to 60 first so it sits inside [20..90]
            checks.Check((await Call(new { action = "set_permission", key = "fumo.command-timeout", value = 60 })).Success,
                "T7: setup fumo.command-timeout=60");

            // 1. Model narrows with Bounded lock at session layer
            var narrow1 = await Call(new { action = "lock", key = "fumo.command-timeout", bound = new { minimum = 20, maximum = 90 } });
            checks.Check(narrow1.Success &&
                         sessionLocks.Get("fumo.command-timeout")?.State == PermissionLockState.Bounded,
                "T7: kernel(lock) sets session Bounded lock");

            // 2. Model cannot widen bound
            var widenFail = await Call(new { action = "lock", key = "fumo.command-timeout", bound = new { minimum = 10, maximum = 120 } });
            checks.Check(!widenFail.Success, "T7: kernel(lock) rejects widening prior bound");

            // 3. Model cannot exclude current value (60)
            var excludeCurrent = await Call(new { action = "lock", key = "fumo.command-timeout", bound = new { minimum = 70, maximum = 90 } });
            checks.Check(!excludeCurrent.Success, "T7: kernel(lock) rejects bound excluding current value");

            // 4. Model can narrow further
            var narrow2 = await Call(new { action = "lock", key = "fumo.command-timeout", bound = new { minimum = 30, maximum = 80 } });
            checks.Check(narrow2.Success, "T7: kernel(lock) allows narrowing bound further");
            checks.Check(!(await Call(new { action = "set_permission", key = "fumo.command-timeout", value = 25 })).Success,
                "T7: narrowed session bound blocks value 25");
            checks.Check((await Call(new { action = "set_permission", key = "fumo.command-timeout", value = 45 })).Success,
                "T7: narrowed session bound permits value 45");

            // 5. Hard session self-lock on fumo.checkpoints (cannot unlock or mutate)
            var hardLock = await Call(new { action = "lock", key = "fumo.checkpoints" });
            checks.Check(hardLock.Success, "T7: kernel(lock) hard-locks fumo.checkpoints");
            checks.Check(!(await Call(new { action = "set_permission", key = "fumo.checkpoints", value = "off" })).Success,
                "T7: session hard-lock blocks subsequent set_permission");
            checks.Check(!(await Call(new { action = "lock", key = "fumo.checkpoints" })).Success,
                "T7: already locked key refuses re-lock");

            // 6. Unknown / read-only key rejected
            checks.Check(!(await Call(new { action = "lock", key = "unknown.key" })).Success,
                "T7: kernel(lock) rejects unknown key");
            checks.Check(!(await Call(new { action = "lock", key = "project.trusted" })).Success,
                "T7: kernel(lock) rejects read-only key");

            // 7. Replay from persisted JSONL event log
            var replayedLog = new KernelEventLog();
            replayedLog.Bind(eventFile);
            var replayedTracker = new SessionLockTracker(replayedLog);
            var replayedGov = new PermissionCatalogService(settingsStore, securityStore, host, project,
                locks: locks, sessionLocks: replayedTracker);
            checks.Check(replayedTracker.Get("fumo.checkpoints")?.State == PermissionLockState.Locked &&
                         replayedTracker.Get("fumo.command-timeout")?.State == PermissionLockState.Bounded &&
                         replayedTracker.Get("fumo.command-timeout")!.Bound!.Value.GetProperty("minimum").GetDecimal() == 30 &&
                         replayedTracker.Get("fumo.command-timeout")!.Bound!.Value.GetProperty("maximum").GetDecimal() == 80,
                "T7: SessionLockTracker replays persisted Kind='lock' events idempotently");
            checks.Check(!replayedGov.SetValue("fumo.checkpoints", JsonSerializer.SerializeToElement("off"), human: false).Success,
                "T7: replayed session lock enforces identically");
            checks.Check(!replayedGov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(20), human: false).Success,
                "T7: replayed session bound enforces identically");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task T8PromptSummaryAndHotDeltaAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t8");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var locks = new PermissionLockStore(data, project);
            var host = new KernelHost(project, project) { Permissions = new KernelPermissions(ApprovalLevel.Rules) };
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, project, locks: locks);

            // 1. BuildPromptSummary covers every PromptVisible == true entry and approval ceiling range
            var summary = gov.BuildPromptSummary();
            foreach (var entry in gov.ListEntries().Where(e => e.PromptVisible))
            {
                checks.Check(summary.Contains(entry.Label, StringComparison.Ordinal),
                    $"T8: BuildPromptSummary includes PromptVisible entry label '{entry.Label}'");
            }
            checks.Check(summary.Contains("可调范围：Rules…Human", StringComparison.Ordinal),
                "T8: BuildPromptSummary includes approval ceiling range Rules…Human");

            // 2. End-to-end 2-turn session: mid-generation lock change preserves prefix & emits delta note
            var client = new CapturingTextClient("ok");
            var engine = new PureCSharpAgentEngine(modelClient: client) { Host = host };
            await using var session = new NativeCSharpChatSession(engine, "perm-delta", "m", workspaceRoot: project)
            {
                Governance = gov,
            };

            async Task SendTurnAsync(string prompt)
            {
                var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Handler(object? _, SessionEvent e) { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); }
                session.Event += Handler;
                try
                {
                    await session.SendAsync(prompt);
                    await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { session.Event -= Handler; }
            }

            await SendTurnAsync("turn one");
            checks.Equal(1, client.Requests.Count, "T8: Turn 1 issued 1 request");
            var turn1System = client.Requests[0].Messages.First(m => m.Role == PureAgentRole.System).Content;
            checks.Check(turn1System.Contains("可调范围：Rules…Human", StringComparison.Ordinal) &&
                         !client.Requests[0].Messages.Any(m => m.Content.Contains("【权限与模式已更新】", StringComparison.Ordinal)),
                "T8: Turn 1 embeds summary in system prompt without spurious delta note");

            // Human locks session.approval mid-generation!
            locks.SetHumanLocked("session.approval", true);

            await SendTurnAsync("turn two");
            checks.Equal(2, client.Requests.Count, "T8: Turn 2 issued 2nd request");
            var turn2System = client.Requests[1].Messages.First(m => m.Role == PureAgentRole.System).Content;
            checks.Equal(turn1System, turn2System,
                "T8: system prompt prefix stays byte-for-byte identical mid-generation (cache preserved)");

            var deltaMsg = client.Requests[1].Messages.FirstOrDefault(m =>
                m.Role == PureAgentRole.User && m.Content.Contains("【权限与模式已更新】", StringComparison.Ordinal));
            checks.Check(deltaMsg is not null &&
                         deltaMsg.Origin == PureAgentMessage.OriginKernelNote &&
                         deltaMsg.Content.Contains("已锁定", StringComparison.Ordinal) &&
                         deltaMsg.Content.Contains("（以上覆盖系统提示中同名项）", StringComparison.Ordinal),
                "T8: mid-generation lock change emits trailing 【权限与模式已更新】 delta note with Origin=kernel-note");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task T9StructuredDeltaNotesAsync(Checks checks)
    {
        var root = TestTemp.Create("perm-locks-t9");
        try
        {
            var realUser1 = new PureAgentMessage(PureAgentRole.User, "真实用户请求一");
            var teamNote = new PureAgentMessage(PureAgentRole.User, "【团队角色模板已更新】\n- planner")
            {
                Origin = PureAgentMessage.OriginKernelNote
            };
            var permNote = new PureAgentMessage(PureAgentRole.User, "【权限与模式已更新】\n## 权限与模式")
            {
                Origin = PureAgentMessage.OriginKernelNote
            };
            var customOriginNote = new PureAgentMessage(PureAgentRole.User, "arbitrary text marked kernel-note")
            {
                Origin = PureAgentMessage.OriginKernelNote
            };
            var legacyTeamNote = new PureAgentMessage(PureAgentRole.User, "【团队角色模板已更新】\nlegacy without origin");
            var legacyPermNote = new PureAgentMessage(PureAgentRole.User, "【权限与模式已更新】\nlegacy without origin");

            // 1. NativeCSharpChatSession.LastUserPrompt
            var engine = new PureCSharpAgentEngine();
            engine.RestoreHistory([
                new(PureAgentRole.System, "sys"),
                realUser1,
                new(PureAgentRole.Assistant, "ack"),
                teamNote,
                permNote,
                customOriginNote,
                legacyTeamNote,
                legacyPermNote
            ]);
            await using var session = new NativeCSharpChatSession(engine, "t9", "m");
            checks.Equal("真实用户请求一", session.LastUserPrompt,
                "T9: LastUserPrompt skips Origin=kernel-note and legacy team/permission notes");

            // 2. RemoteChatSession.ExtractLastUserPrompt (L-07 fix)
            var nativeHistory = new[] { realUser1, teamNote, permNote, customOriginNote, legacyTeamNote };
            var entriesResponse = NativeEntries.BuildEntriesResponse(nativeHistory);
            var hostHistory = new HostHistory(entriesResponse, nativeHistory, null);
            checks.Equal("真实用户请求一", RemoteChatSession.ExtractLastUserPrompt(hostHistory),
                "T9: RemoteChatSession.ExtractLastUserPrompt filters structured & legacy delta notes (L-07)");

            var treeOnlyHistory = new HostHistory(entriesResponse, [], null);
            checks.Equal("真实用户请求一", RemoteChatSession.ExtractLastUserPrompt(treeOnlyHistory),
                "T9: RemoteChatSession.ExtractLastUserPrompt branch fallback also filters delta notes");

            // 3. NativeEntries display mapping: Origin=kernel-note -> role="system"
            var mappedRoles = entriesResponse.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("message").GetProperty("role").GetString())
                .ToArray();
            checks.Equal("user", mappedRoles[0], "T9: NativeEntries keeps real user message as role=user");
            checks.Check(mappedRoles.Skip(1).All(r => r == "system"),
                "T9: NativeEntries maps Origin=kernel-note and legacy team/permission notes to role=system");

            // 4. SessionHistory display mapping
            var hist = new SessionHistory();
            hist.LoadNativeMessages(nativeHistory);
            checks.Equal(1, hist.CurrentBranchMessages.Count(m => m.Role == "user"),
                "T9: SessionHistory.LoadNativeMessages excludes structured and legacy delta notes from user role");

            // 5. EventStorage.InspectSummary: persisted Origin=kernel-note and legacy notes are not treated as human preview
            var summaryFile = Path.Combine(root, "summary.jsonl");
            var sumLog = new KernelEventLog();
            sumLog.Bind(summaryFile);
            sumLog.Append(new KernelEvent("message", Message: customOriginNote));
            sumLog.Append(new KernelEvent("message", Message: legacyTeamNote));
            sumLog.Append(new KernelEvent("message", Message: legacyPermNote));
            sumLog.Append(new KernelEvent("message", Message: realUser1));
            KernelLogSummary inspected;
            using (var stream = File.OpenRead(summaryFile))
                inspected = KernelEventLog.InspectSummary(stream);
            checks.Equal("真实用户请求一", inspected.FirstUserText,
                "T9: EventStorage.InspectSummary skips Origin=kernel-note and legacy team/permission notes");

            // 6. Compaction FindPinnedInstructions skips Origin=kernel-note
            var compactEngine = new PureCSharpAgentEngine(modelClient: new CapturingTextClient("summary-body"));
            var findPinned = typeof(PureCSharpAgentEngine).GetMethod("FindPinnedInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var historyList = new List<PureAgentMessage>
            {
                new(PureAgentRole.System, "sys"),
                realUser1,
                new(PureAgentRole.Assistant, "ack"),
                customOriginNote,
                teamNote,
                permNote,
                new(PureAgentRole.User, "最新真实追问")
            };
            var pinned = (List<PureAgentMessage>)findPinned.Invoke(compactEngine, [historyList, 1])!;
            checks.Check(pinned.Any(m => m.Content == "真实用户请求一") &&
                         pinned.Any(m => m.Content == "最新真实追问") &&
                         !pinned.Any(m => m.Origin == PureAgentMessage.OriginKernelNote),
                "T9: FindPinnedInstructions pins real user instructions and excludes Origin=kernel-note");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void T10ChildSubsetParentMatrix(Checks checks)
    {
        var rng = new Random(4201218);
        ApprovalLevel[] approvals = [ApprovalLevel.Full, ApprovalLevel.Automatic, ApprovalLevel.Rules, ApprovalLevel.Human];
        string[][] modelPools = [[], ["fast-*"], ["fast-a", "fast-b"], ["slow-a"]];

        for (var i = 0; i < 64; i++)
        {
            var parent = new AgentPermissions
            {
                Approval = approvals[rng.Next(approvals.Length)],
                Grants = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1),
                Transferable = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1),
                Edges = (AgentEdges)rng.Next(0, (int)AgentEdges.All + 1),
                ModelGrants = (ModelGrant)rng.Next(0, (int)ModelGrant.All + 1),
                RequirePublishCheck = rng.Next(2) == 0,
                NonTransferable = new AgentPolicyLocks(
                    (AgentPolicyField)(rng.Next(2) == 0 ? 0 : (int)AgentPolicyField.AllowAttach),
                    (AgentGrants)(rng.Next(2) == 0 ? 0 : (int)AgentGrants.Publish),
                    (AgentEdges)(rng.Next(2) == 0 ? 0 : (int)AgentEdges.Host),
                    (ToolEffect)(rng.Next(2) == 0 ? 0 : (int)ToolEffect.Write),
                    (MemberWorkspaceFlags)(rng.Next(2) == 0 ? 0 : (int)MemberWorkspaceFlags.Worktree),
                    (ModelGrant)(rng.Next(2) == 0 ? 0 : (int)ModelGrant.SessionScripts)),
                Dispatch = new()
                {
                    Enabled = rng.Next(2) == 0,
                    AllowAttach = rng.Next(2) == 0,
                    AllowFork = rng.Next(2) == 0,
                    AllowSkills = rng.Next(2) == 0,
                    AllowMcp = rng.Next(2) == 0,
                    AllowScripts = rng.Next(2) == 0,
                    AllowExtensions = rng.Next(2) == 0,
                    MaxDepth = rng.Next(0, 6),
                    MaxConcurrency = rng.Next(2) == 0 ? null : rng.Next(1, 8),
                    MaxBatchSize = rng.Next(2) == 0 ? null : rng.Next(1, 8),
                    AllowedEffects = (ToolEffect)rng.Next(0, (int)ToolEffect.All + 1),
                    AllowedWorkspaces = (MemberWorkspaceFlags)rng.Next(0, (int)MemberWorkspaceFlags.All + 1),
                    AllowedModels = modelPools[rng.Next(modelPools.Length)],
                }
            };
            var template = new AgentPermissions
            {
                Approval = approvals[rng.Next(approvals.Length)],
                Grants = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1),
                Transferable = (AgentGrants)rng.Next(0, (int)AgentGrants.All + 1),
                Edges = (AgentEdges)rng.Next(0, (int)AgentEdges.All + 1),
                ModelGrants = (ModelGrant)rng.Next(0, (int)ModelGrant.All + 1),
                RequirePublishCheck = rng.Next(2) == 0,
                Dispatch = new()
                {
                    Enabled = rng.Next(2) == 0,
                    AllowAttach = rng.Next(2) == 0,
                    AllowFork = rng.Next(2) == 0,
                    AllowSkills = rng.Next(2) == 0,
                    AllowMcp = rng.Next(2) == 0,
                    AllowScripts = rng.Next(2) == 0,
                    AllowExtensions = rng.Next(2) == 0,
                    MaxDepth = rng.Next(0, 6),
                    MaxConcurrency = rng.Next(2) == 0 ? null : rng.Next(1, 8),
                    MaxBatchSize = rng.Next(2) == 0 ? null : rng.Next(1, 8),
                    AllowedEffects = (ToolEffect)rng.Next(0, (int)ToolEffect.All + 1),
                    AllowedWorkspaces = (MemberWorkspaceFlags)rng.Next(0, (int)MemberWorkspaceFlags.All + 1),
                    AllowedModels = modelPools[rng.Next(modelPools.Length)],
                }
            };

            if (!parent.Dispatch.Enabled || parent.Dispatch.MaxDepth == 0)
            {
                checks.Throws<UnauthorizedAccessException>(() => parent.Delegate(template),
                    $"Delegate[{i}]: disabled or zero-depth parent refuses delegation");
            }
            else
            {
                var child = parent.Delegate(template);
                AssertSubset(checks, $"Delegate[{i}]", child, parent);
            }

            var ceiling = parent.DescendantCeiling();
            AssertSubset(checks, $"DescendantCeiling[{i}]", ceiling, parent);

            var intersected = parent.Intersect(template);
            AssertSubset(checks, $"Intersect[{i}]", intersected, parent);
            AssertSubset(checks, $"IntersectTpl[{i}]", intersected, template);
        }
    }

    private static void AssertSubset(Checks checks, string label, AgentPermissions child, AgentPermissions parent)
    {
        checks.Check(child.Approval >= parent.Approval, $"{label}: Approval >= parent");
        checks.Check((child.Grants & ~parent.Grants) == AgentGrants.None, $"{label}: Grants subset parent");
        checks.Check((child.Edges & ~parent.Edges) == AgentEdges.None, $"{label}: Edges subset parent");
        checks.Check((child.Transferable & ~parent.Transferable) == AgentGrants.None, $"{label}: Transferable subset parent");
        checks.Check((child.ModelGrants & ~parent.ModelGrants) == ModelGrant.None, $"{label}: ModelGrants subset parent");
        checks.Check(!parent.RequirePublishCheck || child.RequirePublishCheck, $"{label}: RequirePublishCheck monotonic");
        checks.Check(!(!parent.Dispatch.AllowAttach && child.Dispatch.AllowAttach), $"{label}: AllowAttach <= parent");
        checks.Check(!(!parent.Dispatch.AllowFork && child.Dispatch.AllowFork), $"{label}: AllowFork <= parent");
        checks.Check(!(!parent.Dispatch.AllowSkills && child.Dispatch.AllowSkills), $"{label}: AllowSkills <= parent");
        checks.Check(!(!parent.Dispatch.AllowMcp && child.Dispatch.AllowMcp), $"{label}: AllowMcp <= parent");
        checks.Check(!(!parent.Dispatch.AllowScripts && child.Dispatch.AllowScripts), $"{label}: AllowScripts <= parent");
        checks.Check(!(!parent.Dispatch.AllowExtensions && child.Dispatch.AllowExtensions), $"{label}: AllowExtensions <= parent");
        checks.Check(child.Dispatch.MaxDepth <= parent.Dispatch.MaxDepth, $"{label}: MaxDepth <= parent");
        if (parent.Dispatch.MaxConcurrency is { } pmc)
            checks.Check(child.Dispatch.MaxConcurrency is { } cmc && cmc <= pmc, $"{label}: MaxConcurrency <= parent");
        if (parent.Dispatch.MaxBatchSize is { } pmb)
            checks.Check(child.Dispatch.MaxBatchSize is { } cmb && cmb <= pmb, $"{label}: MaxBatchSize <= parent");
        checks.Check((child.Dispatch.AllowedEffects & ~parent.Dispatch.AllowedEffects) == ToolEffect.None,
            $"{label}: AllowedEffects subset parent");
        checks.Check((child.Dispatch.AllowedWorkspaces & ~parent.Dispatch.AllowedWorkspaces) == MemberWorkspaceFlags.Empty,
            $"{label}: AllowedWorkspaces subset parent");
        checks.Check((parent.NonTransferable.Fields & ~child.NonTransferable.Fields) == AgentPolicyField.None &&
                     (parent.NonTransferable.Grants & ~child.NonTransferable.Grants) == AgentGrants.None &&
                     (parent.NonTransferable.Edges & ~child.NonTransferable.Edges) == AgentEdges.None &&
                     (parent.NonTransferable.Effects & ~child.NonTransferable.Effects) == ToolEffect.None &&
                     (parent.NonTransferable.Workspaces & ~child.NonTransferable.Workspaces) == MemberWorkspaceFlags.Empty &&
                     (parent.NonTransferable.ModelGrants & ~child.NonTransferable.ModelGrants) == ModelGrant.None,
            $"{label}: NonTransferable superset parent");
    }
}
