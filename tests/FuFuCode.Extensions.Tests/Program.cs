namespace FuFuCode.Extensions.Tests;

internal static class Program
{
    private static int Main()
    {
        // 主线程先初始化 Avalonia Dispatcher，再在后台跑无头扩展测试，UI 相关用例回到主线程泵运行。
        TestUiHost.EnsureInitialized();
        var checks = new Checks();
        var backendResult = Task.Run(async () =>
        {
            await PluginCapabilityTests.RunAsync(checks);
            await PluginDistributionInstallTests.RunAsync(checks);
            await BrowserUseExtensionTests.RunAsync(checks);
            await AntiFuFuBridgeTests.RunAsync(checks);
            return await ExtensionRuntimeTests.RunAsync();
        }).GetAwaiter().GetResult();
        if (backendResult != 0) return backendResult;

        TestUiHost.RestoreUiSync();
        TestUiHost.PumpTask(SidebarPluginsTests.RunAsync(checks));
        HostExtensionDetailTests.Run(checks.Check);
        Console.WriteLine($"PASS FuFuCode.Extensions.Tests completed ({checks.Passed} capability/sidebar/host checks + runtime suite).");
        return 0;
    }
}
