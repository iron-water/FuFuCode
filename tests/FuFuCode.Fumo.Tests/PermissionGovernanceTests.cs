using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;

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

            // 1. Open defaults + lock round-trips across SecuritySettings, FumoSettings, TeamReportSettings, ExtensionStateStore
            checks.Equal(ModelGrant.All, securityStore.Current.ModelGrants,
                "SecuritySettings defaults all 9 ModelGrant bits open");

            securityStore.Update(s => SecurityPolicyKeys.WithLocked(s, SecurityPolicyKeys.SecurityAudit, true));
            checks.Check(new SecurityPolicyStore(data).Current.IsLocked(SecurityPolicyKeys.SecurityAudit),
                "SecuritySettings LockedKeys persists through SecurityPolicyStore");
            securityStore.Update(s => SecurityPolicyKeys.WithLocked(s, SecurityPolicyKeys.SecurityAudit, false));

            settingsStore.Update(s => s with
            {
                Fumo = (s.Fumo ?? new FumoSettings()).WithLocked("fumo.native-web-search", true),
                TeamReports = s.EffectiveTeamReports.WithLocked(SettingKeys.TeamCompletionDelivery, true),
            });
            var reloadedApp = new AppSettingsStore(layout).Current;
            checks.Check((reloadedApp.Fumo ?? new FumoSettings()).IsLocked("fumo.native-web-search") &&
                         reloadedApp.EffectiveTeamReports.IsLocked(SettingKeys.TeamCompletionDelivery),
                "FumoSettings and TeamReportSettings LockedKeys persist cleanly");
            settingsStore.Update(_ => new AppSettings());

            using var extStore = new ExtensionStateStore(data, watch: false);
            extStore.SetLocked("fixture.sample", true);
            checks.Throws<UnauthorizedAccessException>(() => extStore.SetEnabled("fixture.sample", true, byModel: true),
                "locked extension blocks model enable");
            extStore.SetEnabled("fixture.sample", true, byModel: false);
            checks.Check(extStore.Explicit("fixture.sample") == true,
                "human can still toggle locked extension state");
            extStore.Reset("fixture.sample", byModel: false);
            extStore.SetLocked("fixture.sample", false);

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

            // 4. Individual & aggregate ModelGrant locks + Fumo/Team/Extension Three-Gate mutations
            var offGrant = await Kernel(new { action = "set_permission", key = "fumo.model-grant.parameters", value = false });
            checks.Check(offGrant.Success && !securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "unlocked fumo.model-grant.parameters can be toggled by model");
            securityStore.Update(s => SecurityPolicyKeys.WithLocked(s, SecurityPolicyKeys.ModelGrants, true));
            var blockedByGroupLock = await Kernel(new { action = "set_permission", key = "fumo.model-grant.parameters", value = true });
            checks.Check(!blockedByGroupLock.Success && !securityStore.Current.ModelGrants.HasFlag(ModelGrant.Parameters),
                "locking fumo.model-grants blocks child fumo.model-grant.* mutations");
            securityStore.Update(s => SecurityPolicyKeys.WithLocked(s, SecurityPolicyKeys.ModelGrants, false) with { ModelGrants = ModelGrant.All });

            var fumoToggle = await Kernel(new { action = "set_permission", key = "fumo.native-web-search", value = false });
            checks.Check(fumoToggle.Success && !(settingsStore.Current.Fumo ?? new FumoSettings()).NativeWebSearch,
                "unlocked fumo.native-web-search toggles via set_permission");
            settingsStore.Update(s => s with { Fumo = (s.Fumo ?? new FumoSettings()).WithLocked("fumo.native-web-search", true) });
            checks.Check(!(await Kernel(new { action = "set_permission", key = "fumo.native-web-search", value = true })).Success,
                "locked fumo.native-web-search refuses model mutation");

            var extToggle = await Kernel(new { action = "set_permission", key = "ext.fixture.sample", value = true });
            checks.Check(extToggle.Success && extRuntime.State.Explicit("fixture.sample") == true,
                "unlocked extension toggles via set_permission");
            extRuntime.State.SetLocked("fixture.sample", true);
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
        }
        finally { TestTemp.Delete(root); }
    }
}
