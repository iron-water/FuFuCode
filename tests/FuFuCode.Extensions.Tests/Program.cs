namespace FuFuCode.Extensions.Tests;

internal static class Program
{
    private static int Main()
    {
        // 在后台线程跑无头扩展；主线程留给 Avalonia 的 Dispatcher。
        var checks = new Checks();
        var backendResult = Task.Run(async () =>
        {
            await SidebarPluginsTests.RunAsync(checks);
            await PluginCapabilityTests.RunAsync(checks);
            await PluginDistributionInstallTests.RunAsync(checks);
            await BrowserUseExtensionTests.RunAsync(checks);
            if (await MemoryTests.RunAsync() != 0) return 1;
            return await ExtensionRuntimeTests.RunAsync();
        }).GetAwaiter().GetResult();
        if (backendResult != 0) return backendResult;

        TestUiHost.EnsureInitialized();
        HostExtensionDetailTests.Run(checks.Check);
        Console.WriteLine($"PASS FuFuCode.Extensions.Tests completed ({checks.Passed} capability/sidebar/host checks + memory/runtime suites).");
        return 0;
    }
}
