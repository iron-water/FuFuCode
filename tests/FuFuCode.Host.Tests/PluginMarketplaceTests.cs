using System;
using System.IO;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Host.Tests;

/// <summary>扩展目录（manifest.json sdk 2）扫描、端可见性过滤与用户显式状态持久化。</summary>
internal static class PluginMarketplaceTests
{
    public static void Run(Checks checks)
    {
        CatalogDefaults(checks);
        LifecycleAndPersistence(checks);
        FaceOfferFiltering(checks);
    }

    /// <summary>按端过滤：只有无头 fumo 部件或声明当前端 faces 的扩展才在该端列出。</summary>
    private static void FaceOfferFiltering(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-face-offer-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteManifest(root, "app-only", """
                {
                  "sdk": 2,
                  "id": "ui.app-only",
                  "version": "1.0.0",
                  "name": "仅桌面扩展",
                  "faces": { "app": "AppOnly.dll" }
                }
                """);
            WriteManifest(root, "headless", """
                {
                  "sdk": 2,
                  "id": "tool.headless",
                  "version": "1.0.0",
                  "name": "全端无头扩展",
                  "fumo": "Headless.dll",
                  "enabledByDefault": true
                }
                """);

            var catalog = ExtensionCatalog.Scan([root]);
            checks.Equal(0, catalog.Errors.Count, "合法 sdk 2 清单扫描无错误");
            var appOnly = catalog.Find("ui.app-only");
            var headless = catalog.Find("tool.headless");
            checks.Check(appOnly is not null && headless is not null, "两个扩展都被发现");

            checks.Check(appOnly!.Manifest.IsOfferedOn(ExtensionFaces.App), "仅声明 app 端的扩展在桌面端可见");
            checks.Check(!appOnly.Manifest.IsOfferedOn(ExtensionFaces.Fui), "仅声明 app 端的扩展在 FUI 端不可用");
            checks.Check(!appOnly.Manifest.IsOfferedOn(ExtensionFaces.Cli), "仅声明 app 端的扩展在 CLI 端不可用");
            checks.Check(!appOnly.Manifest.IsOfferedOn(null), "仅声明 app 端的扩展在无头宿主不可用");

            checks.Check(headless!.Manifest.IsOfferedOn(ExtensionFaces.App) &&
                         headless.Manifest.IsOfferedOn(ExtensionFaces.Fui) &&
                         headless.Manifest.IsOfferedOn(ExtensionFaces.Cli) &&
                         headless.Manifest.IsOfferedOn(null),
                "声明 fumo 部件的扩展在全部端都可用");
            checks.Check(headless.Manifest.EnabledByDefault, "清单正确解析 enabledByDefault=true");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void CatalogDefaults(Checks checks)
    {
        var repoExt = FindRepoExtDirectory();
        checks.Check(repoExt is not null, "定位到仓库顶层 ext/ 源码清单目录");

        ExtensionManifest LoadRepoManifest(string slug) =>
            ExtensionManifest.Load(Path.Combine(repoExt!, slug, "manifest.json"));

        // 完整打包集合由 scripts/packaging/test-plugin-staging.ps1 守卫；这里覆盖 SDK 对省略、true 的解析及隔离区过滤。
        var headless = LoadRepoManifest("headless-ui");
        var antifufu = LoadRepoManifest("antifufu");
        var sessions = LoadRepoManifest("sidebar-sessions");
        var tokenMeter = LoadRepoManifest("island-token-meter");
        checks.Check(headless.Id == "tool.headless-ui" && !headless.EnabledByDefault && headless.Permissions.Count > 0,
            "可选无头 UI 未指定启用状态时默认关闭并声明权限");
        checks.Check(antifufu.Id == "tool.antifufu" && antifufu.EnabledByDefault && antifufu.Permissions.Count > 0,
            "随安装包提供的 AntifuFu 默认启用并声明权限");
        checks.Check(sessions.Id == "sidebar.sessions" && sessions.EnabledByDefault,
            "随安装包提供的会话侧栏默认启用");
        checks.Check(tokenMeter.Id == "island.token-meter" && tokenMeter.EnabledByDefault,
            "随安装包提供的令牌速率微件默认启用");

        var defaultCatalog = ExtensionCatalog.ScanDefault();
        checks.Check(defaultCatalog.Find("core.csharp") is null, "FUMO 原生内核内建，不作为扩展目录条目");
        checks.Check(defaultCatalog.Find("automation.auto-dev") is null, "AutoDev 已退役，不进入扩展目录");
        foreach (var retiredId in new[] { "automation.cron", "workspace.sidechat", "workspace.notifications", "tool.memory", "workspace.sidebar-jobs" })
            checks.Check(defaultCatalog.Find(retiredId) is null, $"隔离区 ext/future 的 {retiredId} 不进入扩展目录");
        checks.Check(!defaultCatalog.All.Any(p => p.Id.StartsWith("backend.", StringComparison.Ordinal)),
            "隔离区 ext/future 的可选后端不进入扩展目录");
    }

    private static void LifecycleAndPersistence(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-state-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = new ExtensionManifest
            {
                Id = "fixture.optional",
                Version = "1.0.0",
                Name = "可选测试扩展",
                EnabledByDefault = false,
                Fumo = "Optional.dll",
            };

            using var store = new ExtensionStateStore(root, watch: false);

            // 1. 默认状态来自清单，无显式覆盖
            checks.Check(store.Explicit(manifest.Id) is null, "首次查询无显式用户选择");
            checks.Check(!store.IsEnabled(manifest), "无显式选择时沿用清单默认值（默认停用）");

            // 2. 非法扩展标识拒绝写入
            checks.Throws<InvalidDataException>(() => store.SetEnabled("../escape", true), "路径穿越扩展标识被拒绝");
            checks.Throws<InvalidDataException>(() => store.SetEnabled("CON", true), "保留设备名扩展标识被拒绝");

            // 3. 启用触发 Changed 并落盘 extensions.json
            var changed = 0;
            store.Changed += () => changed++;
            store.SetEnabled(manifest.Id, true);
            checks.Check(store.Explicit(manifest.Id) == true && store.IsEnabled(manifest),
                "显式启用覆盖清单的默认停用状态");
            checks.Equal(1, changed, "启用触发 Changed 事件");
            store.SetEnabled(manifest.Id, true);
            checks.Equal(1, changed, "重复写入相同状态幂等不重复触发 Changed");

            // 4. 持久化落盘与跨实例恢复
            var jsonFile = Path.Combine(root, "extensions.json");
            checks.Check(File.Exists(jsonFile), "扩展配置 extensions.json 已真实落盘");
            using (var reopened = new ExtensionStateStore(root, watch: false))
            {
                checks.Check(reopened.Explicit(manifest.Id) == true && reopened.IsEnabled(manifest),
                    "新实例恢复扩展的显式启用状态");
            }

            // 5. 即使新版清单改为默认启用，用户的显式停用也优先。
            var enabledByDefaultManifest = manifest with { EnabledByDefault = true };
            store.SetEnabled(manifest.Id, false);
            checks.Check(store.Explicit(manifest.Id) == false && !store.IsEnabled(enabledByDefaultManifest),
                "显式停用覆盖清单的默认启用状态");

            // 6. Reset 撤销显式选择，回到清单默认值
            store.Reset(manifest.Id);
            checks.Check(store.Explicit(manifest.Id) is null, "Reset 清除显式选择");
            checks.Check(!store.IsEnabled(manifest) && store.IsEnabled(enabledByDefaultManifest),
                "清除显式选择后回到当前清单默认值");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteManifest(string root, string folder, string json)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }

    private static string? FindRepoExtDirectory()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var current = new DirectoryInfo(start); current is not null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "FuFuCode.sln")))
                {
                    var ext = Path.Combine(current.FullName, "ext");
                    if (Directory.Exists(ext)) return ext;
                }
            }
        }
        return null;
    }
}
