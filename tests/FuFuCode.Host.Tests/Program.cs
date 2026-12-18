using System.Diagnostics;

namespace FuFuCode.Host.Tests;

internal static class Program
{
    private readonly record struct TopCase(string Name, bool Heavy, bool ParallelSafe, Func<Task> Run);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--browser-fixture", var browserUseDirectory])
        {
            await BrowserExtensionFixture.RunAsync(browserUseDirectory);
            return 0;
        }
        if (await WorkspaceScenarios.TryRunAsync(args)) return 0;
        var root = FindRepoRoot();
        var dotnet = Path.Combine(
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..")),
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

        // Legacy targeted flags kept intact.
        if (args.Contains("--shrink")) { await ArchitectureTests.RunAsync(root, shrink: true); return 0; }
        if (args.Contains("--cli-ui-only")) { await CliTests.RunUiAsync(root); return 0; }
        if (args.Contains("--cli-contract-only")) { await CliTests.RunContractsAsync(root); return 0; }
        if (args.Contains("--cli-only")) { await CliTests.RunAsync(root, dotnet); await CliUpdateTests.RunAsync(); return 0; }
        if (args.Contains("--a13-only")) { await A13ContractTests.RunAsync(root); return 0; }
        if (args.Contains("--adoption-only")) { SessionAdoptionTests.Run(root); ReviewRegressionTests.Run(root); return 0; }
        if (args.Contains("--attention-only")) { SessionAttentionTests.Run(root); return 0; }
        if (args.Contains("--import-only")) { ClaudeImportTests.Run(root); return 0; }
        if (args.Contains("--review-fixes-only")) { ReviewRegressionTests.Run(root); return 0; }
        if (args.Contains("--settings-only")) { await SettingsAndDiagnosticsTests.RunSettingsAsync(root); return 0; }
        if (args.Contains("--update-only")) { await CliUpdateTests.RunAsync(); return 0; }
        if (args.Contains("--arch-only")) { await ArchitectureTests.RunAsync(root, shrink: false); return 0; }
        if (args.Contains("--relay-only")) { await BrowserRelayTests.RunAsync(); return 0; }
        if (args.Contains("--updates-only")) { await RunUpdateAndRuntimeAsync(); return 0; }
        if (args.Contains("--daemon-only"))
        {
            var filter = args.SkipWhile(a => a != "--daemon-only").Skip(1).FirstOrDefault();
            return await DaemonTests.RunAsync(filter);
        }

        TopCase[] topCases =
        [
            new("history", Heavy: false, ParallelSafe: true, () => { HistoryMappingTests.Run(); return Task.CompletedTask; }),
            new("claude-import", Heavy: false, ParallelSafe: true, () => { ClaudeImportTests.Run(root); return Task.CompletedTask; }),
            new("adoption", Heavy: false, ParallelSafe: true, () => { SessionAdoptionTests.Run(root); return Task.CompletedTask; }),
            new("attention", Heavy: false, ParallelSafe: true, () => { SessionAttentionTests.Run(root); return Task.CompletedTask; }),
            new("review-fixes", Heavy: false, ParallelSafe: true, () => { ReviewRegressionTests.Run(root); return Task.CompletedTask; }),
            new("a13", Heavy: false, ParallelSafe: true, () => A13ContractTests.RunAsync(root)),
            new("arch", Heavy: false, ParallelSafe: true, () => ArchitectureTests.RunAsync(root, shrink: false)),
            new("settings", Heavy: true, ParallelSafe: true, () => SettingsAndDiagnosticsTests.RunAsync(root)),
            new("browser-relay", Heavy: true, ParallelSafe: true, BrowserRelayTests.RunAsync),
            new("cli", Heavy: true, ParallelSafe: false, () => CliTests.RunAsync(root, dotnet)), // EnvMut
            new("cli-update", Heavy: false, ParallelSafe: false, CliUpdateTests.RunAsync),
            new("updates", Heavy: true, ParallelSafe: false, RunUpdateAndRuntimeAsync), // EnvMut
        ];

        var requested = new List<string>();
        string? tag = null;
        var parallel = ResolveDefaultParallel();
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
            foreach (var c in topCases)
                Console.WriteLine($"{c.Name} [{(c.Heavy ? "heavy" : "fast")}] [{(c.ParallelSafe ? "parallel" : "serial")}]");
            await DaemonTests.RunAsync(listOnly: true);
            return 0;
        }

        var topByName = topCases.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var selectedTop = new List<TopCase>();
        var daemonFilters = new List<string>();
        var runDaemon = false;
        var daemonAll = false;

        if (requested.Count == 0)
        {
            selectedTop.AddRange(topCases);
            runDaemon = true;
            daemonAll = true;
        }
        else
        {
            foreach (var raw in requested.Distinct(StringComparer.Ordinal))
            {
                if (topByName.TryGetValue(raw, out var tc))
                {
                    selectedTop.Add(tc);
                }
                else if (raw == "daemon")
                {
                    runDaemon = true;
                    daemonAll = true;
                }
                else if (raw.StartsWith("daemon:", StringComparison.Ordinal))
                {
                    var sub = raw["daemon:".Length..];
                    runDaemon = true;
                    if (sub.Length == 0) daemonAll = true;
                    else daemonFilters.Add(sub);
                }
                else if (raw == "labmen")
                {
                    runDaemon = true;
                    daemonFilters.Add("labmen:");
                }
                else
                {
                    Console.Error.WriteLine($"Unknown case: {raw}");
                    return 2;
                }
            }
        }

        var filteredTop = selectedTop
            .Where(c => tag is null || (tag == "heavy" ? c.Heavy : !c.Heavy))
            .ToArray();

        if (filteredTop.Length == 0 && !runDaemon)
        {
            Console.Error.WriteLine("No cases matched the requested filter.");
            return 2;
        }

        var failures = 0;
        var consoleLock = new Lock();

        async Task RunTopAsync(TopCase c)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await c.Run();
                lock (consoleLock) Console.WriteLine($"HOST CASE {c.Name}: PASS ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref failures);
                lock (consoleLock)
                {
                    Console.Error.WriteLine($"HOST CASE {c.Name}: FAIL {error.Message}");
                    Console.Error.WriteLine(error);
                }
            }
        }

        var topParallel = filteredTop.Where(c => c.ParallelSafe).ToArray();
        var topSerial = filteredTop.Where(c => !c.ParallelSafe).ToArray();

        // Run parallel-safe top cases alongside DaemonTests when parallel > 1.
        // Keep topSerial (cli redirects Console.Out and may spawn detached FumoHost) in-process after DaemonTests.
        Task<int>? daemonTask = null;
        if (runDaemon && parallel > 1)
        {
            daemonTask = DaemonTests.RunAsync(
                caseFilters: daemonAll ? null : [.. daemonFilters],
                tag: tag,
                parallel: parallel);
        }

        if (parallel <= 1 || topParallel.Length <= 1)
        {
            foreach (var c in topParallel) await RunTopAsync(c);
        }
        else
        {
            using var gate = new SemaphoreSlim(parallel, parallel);
            await Task.WhenAll(topParallel.Select(async c =>
            {
                await gate.WaitAsync();
                try { await RunTopAsync(c); }
                finally { gate.Release(); }
            }));
        }

        var daemonResult = 0;
        if (daemonTask is not null)
        {
            daemonResult = await daemonTask;
        }
        else if (runDaemon)
        {
            daemonResult = await DaemonTests.RunAsync(
                caseFilters: daemonAll ? null : [.. daemonFilters],
                tag: tag,
                parallel: parallel);
        }
        if (daemonResult != 0) failures++;

        foreach (var c in topSerial) await RunTopAsync(c);

        if (failures > 0) return 1;
        Console.WriteLine($"PASS FuFuCode.Host.Tests completed (parallel={parallel}).");
        return 0;
    }

    private static int ResolveDefaultParallel()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("FUFUCODE_TEST_PARALLEL"), out var p) && p >= 1)
            return p;
        return Math.Clamp(Environment.ProcessorCount / 3, 2, 6);
    }

    private static async Task RunUpdateAndRuntimeAsync()
    {
        var checks = new Checks();
        await UpdateDiscoveryTests.RunAsync(checks);
        await AppUpdateServiceTests.RunAsync(checks);
        await SelfUpdateTests.RunAsync(checks);
        PluginMarketplaceTests.Run(checks);
        await PluginDependencyTests.RunAsync(checks);
        Console.WriteLine($"Host update & extension-runtime checks passed: {checks.Passed}");
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return dir.FullName;
        }
        throw new InvalidOperationException("Cannot locate repository root (FuFuCode.sln).");
    }
}
