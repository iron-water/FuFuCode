using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Tests;

/// <summary>历史状态隔离与自定义贡献的启停回收。</summary>
internal static class PluginCapabilityTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-capability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await RetiredAutoDevIsolation(checks, root);
            await ContributionLifecycle(checks, root);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RetiredAutoDevIsolation(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "legacy-autodev");
        var extRoot = Path.Combine(root, "legacy-autodev-ext");
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(extRoot);
        // 旧版 plugins.json 不得自动变成 extensions.json 中的启用状态
        File.WriteAllText(Path.Combine(dataRoot, "plugins.json"), """
            {"version":1,"states":{"automation.auto-dev":{"id":"automation.auto-dev","isInstalled":true,"isEnabled":true}}}
            """);

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
        });
        await runtime.StartAsync(root);
        checks.Check(runtime.Status("automation.auto-dev") is null && !runtime.IsActive("automation.auto-dev"),
            "旧 plugins.json 不会重新启用已移除的 AutoDev");
        checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == "autodev_status"),
            "旧状态文件不会向扩展工具总线注入 AutoDev 工具");
    }

    /// <summary>自定义端挂载点贡献生命周期：停用/启用可逆回收。</summary>
    private static async Task ContributionLifecycle(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "contrib-ext");
        var dataRoot = Path.Combine(root, "contrib-data");
        WriteManifest(extRoot, "composer", """
            {
              "sdk": 2,
              "id": "fixture.composer",
              "version": "1.0.0",
              "name": "示例",
              "faces": { "app": "Composer.dll" }
            }
            """);

        var composerRegistry = new Contributions<string>();
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["fixture.composer"] = () => [new ComposerOnlyExtension()],
            },
        });
        runtime.Register(composerRegistry);
        await runtime.StartAsync(root);

        checks.Check(!composerRegistry.For("fixture.composer").Any(), "未启用时端挂载点没有示例入口");

        await runtime.SetEnabledAsync("fixture.composer", true);
        checks.Equal("绘制示例", composerRegistry.For("fixture.composer").Single(), "启用后输入栏出现示例入口");

        await runtime.SetEnabledAsync("fixture.composer", false);
        checks.Check(!composerRegistry.For("fixture.composer").Any(), "停用后示例入口自动撤回");

        await runtime.SetEnabledAsync("fixture.composer", true);
        checks.Equal("绘制示例", composerRegistry.For("fixture.composer").Single(), "重新启用后示例入口恢复");
    }

    private sealed class ComposerOnlyExtension : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.Add(scope.Require<Contributions<string>>().Add(scope.Context.Id, "绘制示例"));
            return Task.CompletedTask;
        }
    }

    private static void WriteManifest(string root, string folder, string json)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }
}
