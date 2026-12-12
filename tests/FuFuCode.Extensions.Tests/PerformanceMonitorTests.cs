using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Diagnostics.Perf;

namespace FuFuCode.Extensions.Tests;

internal static class PerformanceMonitorTests
{
    public static int Run(string[] args)
    {
        var only = args.FirstOrDefault(arg => arg.StartsWith("--", StringComparison.Ordinal));

        var tests = new (string Id, Action Run)[]
        {
            ("tracer", TracerTests.Run),
            ("aggregator", AggregatorTests.Run),
            ("rules", AnomalyRuleTests.Run),
            ("redactor", RedactorTests.Run),
            ("jsonl", JsonlTests.Run),
            ("recorder", RecorderTests.Run),
            ("plugin", PluginTests.Run),
            ("snapshot", SnapshotTests.Run),
            ("round-context", () => RoundContextTests.RunAsync().GetAwaiter().GetResult()),
            ("host", HostCollectorTests.Run),
            ("native", NativePipelineTests.Run),
            ("overview", OverviewRenderTests.Run),
        };

        var failures = 0;
        foreach (var (id, run) in tests)
        {
            if (only is not null && only != "--" + id) continue;
            try
            {
                if (id == "overview")
                {
                    TestUiHost.EnsureInitialized();
                    TestUiHost.RestoreUiSync();
                    run();
                }
                else
                {
                    using (TestUiHost.UseBackgroundSync()) run();
                }
                Console.WriteLine($"DONE {id}");
            }
            catch (Exception error)
            {
                failures++;
                Console.WriteLine($"FAILED {id}: {error}");
            }
        }
        Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} SUITE(S) FAILED");
        return failures == 0 ? 0 : 1;

    }
}
