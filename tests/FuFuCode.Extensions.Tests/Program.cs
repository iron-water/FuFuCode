namespace FuFuCode.Extensions.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["call", var tool, "-", "--socket", ComputerObservationTests.FixtureSocket])
            return ComputerObservationTests.Reply(tool, Console.In.ReadToEndAsync().GetAwaiter().GetResult());

        if (args.Contains("--terminal-only"))
            return TerminalTests.Run(args.Where(a => a != "--terminal-only").ToArray());
        if (args.Contains("--browser-only"))
            return BrowserTests.Run();
        if (args.Contains("--layerfs-live") && args.Length > 1)
            return LayerFsTests.RunAsync(args.Where(a => a != "--layerfs-live").ToArray()).GetAwaiter().GetResult();
        if (args.Contains("--perf-only"))
            return PerformanceMonitorTests.Run(args.Where(a => a != "--perf-only").ToArray());

        // Async headless/backend extension suites run on a clean threadpool Task while Thread #1 stays Thread #1.
        var checks = new Checks();
        var backendResult = Task.Run(async () =>
        {
            await PluginCapabilityTests.RunAsync(checks);
            await PluginDistributionInstallTests.RunAsync(checks);
            await SeepReverseLabPluginTests.RunAsync(checks);
            if (await MemoryTests.RunAsync() != 0) return 1;
            if (await SpeechAndExtensionTests.RunAsync() != 0) return 1;
            if (await LayerFsTests.RunAsync([]) != 0) return 1;
            return 0;
        }).GetAwaiter().GetResult();
        if (backendResult != 0) return backendResult;

        // UI / Dispatcher suites initialize Avalonia on Thread #1 (UseHeadlessDrawing = false for Terminal pixel checks).
        TestUiHost.EnsureInitialized();
        TestUiHost.RestoreUiSync();

        LayerFsUiTests.PumpRunAsync().GetAwaiter().GetResult();
        if (PerformanceMonitorTests.Run([]) != 0) return 1;
        if (BrowserTests.Run() != 0) return 1;
        if (TerminalTests.Run([]) != 0) return 1;

        Console.WriteLine($"PASS FuFuCode.Extensions.Tests completed ({checks.Passed} capability/seep checks + all Extension suites).");
        return 0;
    }
}
