namespace FuFuCode.Extensions.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["call", var tool, "-", "--socket", ComputerObservationTests.FixtureSocket])
            return ComputerObservationTests.Reply(tool, Console.In.ReadToEndAsync().GetAwaiter().GetResult());

        if (args.FirstOrDefault() == "--ce")
        {
            var ceFailures = 0;
            void CeCheck(bool condition, string name)
            {
                if (!condition) { ceFailures++; Console.WriteLine("FAIL " + name); return; }
                Console.WriteLine("PASS " + name);
            }
            Counterexamples.RunAsync(CeCheck).GetAwaiter().GetResult();
            Console.WriteLine(ceFailures == 0 ? "CE ALL PASS" : $"CE FAILURES={ceFailures}");
            return ceFailures == 0 ? 0 : 1;
        }
        if (args.FirstOrDefault() == "--protocol")
        {
            Counterexamples.ProtocolAsync(args.Length > 1 ? args[1] : "empty", args.Length > 2 ? args[2] : null)
                .GetAwaiter().GetResult();
            return 0;
        }
        if (args.FirstOrDefault() == "--ui")
        {
            void UiCheck(bool condition, string name)
            {
                if (!condition) throw new Exception("FAIL " + name);
                Console.WriteLine("PASS " + name);
            }
            var uiTotal = LocalReviewUiTests.Run(UiCheck);
            Console.WriteLine($"UI ALL PASS ({uiTotal})");
            return 0;
        }
        if (args.FirstOrDefault() == "--fake-reviewer")
        {
            LocalReviewTests.RunFakeReviewerAsync(args.Length > 1 ? args[1] : "empty").GetAwaiter().GetResult();
            return 0;
        }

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
            await SidebarPluginsTests.RunAsync(checks);
            await PluginCapabilityTests.RunAsync(checks);
            await PluginDistributionInstallTests.RunAsync(checks);
            await SeepReverseLabPluginTests.RunAsync(checks);
            if (await MemoryTests.RunAsync() != 0) return 1;
            if (await SpeechAndExtensionTests.RunAsync() != 0) return 1;
            if (await LayerFsTests.RunAsync([]) != 0) return 1;
            if (await LocalReviewTests.RunAsync() != 0) return 1;
            return 0;
        }).GetAwaiter().GetResult();
        if (backendResult != 0) return backendResult;

        // UI / Dispatcher suites initialize Avalonia on Thread #1 (UseHeadlessDrawing = false for Terminal pixel checks).
        TestUiHost.EnsureInitialized();
        TestUiHost.RestoreUiSync();

        Task.Run(() => FilePreviewTests.RunAsync()).GetAwaiter().GetResult();
        HostExtensionDetailTests.Run((ok, msg) => checks.Check(ok, msg));
        LayerFsUiTests.PumpRunAsync().GetAwaiter().GetResult();
        if (PerformanceMonitorTests.Run([]) != 0) return 1;
        if (BrowserTests.Run() != 0) return 1;
        if (TerminalTests.Run([]) != 0) return 1;

        Console.WriteLine($"PASS FuFuCode.Extensions.Tests completed ({checks.Passed} capability/sidebar/seep checks + all Extension suites).");
        return 0;
    }
}
