using System.Diagnostics;

namespace FuFuCode.Extensions.Tests;

internal static class Program
{
    private readonly record struct CaseSpec(string Id, bool Heavy, bool UiThread, bool ParallelSafe, Func<Checks, Task<int>> Run);

    private static int Main(string[] args)
    {
        CaseSpec[] cases =
        [
            new("capabilities", Heavy: false, UiThread: false, ParallelSafe: true, async c => { await PluginCapabilityTests.RunAsync(c); return 0; }),
            new("browser-use", Heavy: false, UiThread: false, ParallelSafe: true, async c => { await BrowserUseExtensionTests.RunAsync(c); return 0; }),
            new("antifufu", Heavy: false, UiThread: false, ParallelSafe: true, async c => { await AntiFuFuBridgeTests.RunAsync(c); return 0; }),
            new("install", Heavy: true, UiThread: false, ParallelSafe: false, async c => { await PluginDistributionInstallTests.RunAsync(c); return 0; }), // EnvMut
            new("runtime", Heavy: true, UiThread: false, ParallelSafe: false, _ => ExtensionRuntimeTests.RunAsync()),
            new("sidebar", Heavy: false, UiThread: true, ParallelSafe: false, async c => { await SidebarPluginsTests.RunAsync(c); return 0; }),
            new("host-detail", Heavy: false, UiThread: true, ParallelSafe: false, c => { HostExtensionDetailTests.Run(c.Check); return Task.FromResult(0); }), // EnvMut
        ];

        var requested = new List<string>();
        string? tag = null;
        var parallel = int.TryParse(Environment.GetEnvironmentVariable("FUFUCODE_TEST_PARALLEL"), out var envPar) && envPar >= 1
            ? envPar
            : 4;
        var listOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--list") { listOnly = true; continue; }
            if (args[i] == "--case" && i + 1 < args.Length)
            {
                requested.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                continue;
            }
            if (args[i] == "--tag" && i + 1 < args.Length)
            {
                var next = args[++i].ToLowerInvariant();
                if (next is not ("fast" or "heavy")) { Console.Error.WriteLine($"Unknown tag: {next}"); return 2; }
                tag = next;
                continue;
            }
            if (args[i] == "--parallel" && i + 1 < args.Length && int.TryParse(args[++i], out var p) && p >= 1)
            {
                parallel = p;
                continue;
            }
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
        }

        if (listOnly)
        {
            foreach (var c in cases)
                Console.WriteLine($"{c.Id} [{(c.Heavy ? "heavy" : "fast")}] [{(c.ParallelSafe ? "parallel" : "serial")}]");
            return 0;
        }

        var byId = cases.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var unknown = requested.Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !byId.ContainsKey(id)).ToArray();
        if (unknown.Length > 0)
        {
            foreach (var u in unknown) Console.Error.WriteLine($"Unknown case: {u}");
            return 2;
        }

        var selected = (requested.Count > 0
                ? requested.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => byId[id])
                : cases.AsEnumerable())
            .Where(c => tag is null || (tag == "heavy" ? c.Heavy : !c.Heavy))
            .ToArray();
        if (selected.Length == 0)
        {
            Console.Error.WriteLine("No cases matched the requested filter.");
            return 2;
        }

        // 主线程先初始化 Avalonia Dispatcher，再在后台跑无头扩展测试，UI 相关用例回到主线程泵运行。
        TestUiHost.EnsureInitialized();
        var totalPassed = 0;
        var consoleLock = new Lock();
        var backendParallel = selected.Where(c => !c.UiThread && c.ParallelSafe).ToArray();
        var backendSerial = selected.Where(c => !c.UiThread && !c.ParallelSafe).ToArray();
        var uiCases = selected.Where(c => c.UiThread).ToArray();

        var backendResult = Task.Run(async () =>
        {
            if (parallel <= 1 || backendParallel.Length <= 1)
            {
                var checks = new Checks();
                foreach (var c in backendParallel)
                {
                    var sw = Stopwatch.StartNew();
                    var rc = await c.Run(checks);
                    if (rc != 0) return rc;
                    Console.WriteLine($"EXT CASE {c.Id}: PASS ({sw.ElapsedMilliseconds} ms)");
                }
                Interlocked.Add(ref totalPassed, checks.Passed);
            }
            else
            {
                using var gate = new SemaphoreSlim(parallel, parallel);
                var results = await Task.WhenAll(backendParallel.Select(async c =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var local = new Checks();
                        var sw = Stopwatch.StartNew();
                        var rc = await c.Run(local);
                        Interlocked.Add(ref totalPassed, local.Passed);
                        lock (consoleLock) Console.WriteLine($"EXT CASE {c.Id}: {(rc == 0 ? "PASS" : "FAIL")} ({sw.ElapsedMilliseconds} ms)");
                        return rc;
                    }
                    finally { gate.Release(); }
                }));
                var bad = results.FirstOrDefault(r => r != 0);
                if (bad != 0) return bad;
            }
            var serialChecks = new Checks();
            foreach (var c in backendSerial)
            {
                var sw = Stopwatch.StartNew();
                var rc = await c.Run(serialChecks);
                if (rc != 0) return rc;
                Console.WriteLine($"EXT CASE {c.Id}: PASS ({sw.ElapsedMilliseconds} ms)");
            }
            Interlocked.Add(ref totalPassed, serialChecks.Passed);
            return 0;
        }).GetAwaiter().GetResult();
        if (backendResult != 0) return backendResult;

        if (uiCases.Length > 0)
        {
            var uiChecks = new Checks();
            TestUiHost.RestoreUiSync();
            foreach (var c in uiCases)
            {
                var sw = Stopwatch.StartNew();
                var rc = TestUiHost.PumpTask(c.Run(uiChecks));
                if (rc != 0) return rc;
                Console.WriteLine($"EXT CASE {c.Id}: PASS ({sw.ElapsedMilliseconds} ms)");
            }
            totalPassed += uiChecks.Passed;
        }
        Console.WriteLine($"PASS FuFuCode.Extensions.Tests completed ({selected.Length} suites, {totalPassed} checks, parallel={parallel}).");
        return 0;
    }
}
