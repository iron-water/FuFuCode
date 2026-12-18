using System.Diagnostics;

namespace FuFuCode.Fumo.Tests;

internal static class Program
{
    private readonly record struct CaseSpec(string Name, bool Heavy, bool ParallelSafe);

    private static readonly CaseSpec[] AllCases =
    [
        new("01", Heavy: false, ParallelSafe: true),
        new("02", Heavy: false, ParallelSafe: true),
        new("03", Heavy: false, ParallelSafe: true),
        new("04", Heavy: false, ParallelSafe: true),
        new("05", Heavy: true, ParallelSafe: false), // EnvMut
        new("06", Heavy: false, ParallelSafe: true),
        new("07", Heavy: false, ParallelSafe: true),
        new("08", Heavy: false, ParallelSafe: true),
        new("09", Heavy: false, ParallelSafe: false), // EnvMut
        new("10", Heavy: false, ParallelSafe: true),
        new("11", Heavy: false, ParallelSafe: true),
        new("12", Heavy: false, ParallelSafe: true),
        new("13", Heavy: false, ParallelSafe: true),
        new("14", Heavy: false, ParallelSafe: true),
        new("16", Heavy: false, ParallelSafe: true),
        new("grep", Heavy: true, ParallelSafe: false), // OS handle delta check
        new("18", Heavy: false, ParallelSafe: true),
        new("19", Heavy: true, ParallelSafe: true),
        new("20", Heavy: false, ParallelSafe: true),
        new("shared", Heavy: false, ParallelSafe: true),
        new("kernel", Heavy: false, ParallelSafe: true),
        new("services", Heavy: false, ParallelSafe: true),
        new("scheduler", Heavy: false, ParallelSafe: true),
        new("scripts", Heavy: false, ParallelSafe: true),
        new("csharp", Heavy: false, ParallelSafe: true),
        new("sandbox", Heavy: true, ParallelSafe: true),
        new("read", Heavy: false, ParallelSafe: true),
        new("output", Heavy: true, ParallelSafe: true),
        new("sources", Heavy: false, ParallelSafe: true),
        new("microkernel", Heavy: false, ParallelSafe: true),
        new("kernel-events", Heavy: false, ParallelSafe: true),
        new("core-session-index", Heavy: false, ParallelSafe: true),
        new("kernel-locks", Heavy: false, ParallelSafe: true),
        new("permission-governance", Heavy: false, ParallelSafe: true),
        new("permission-locks", Heavy: false, ParallelSafe: true),
        new("elevation", Heavy: false, ParallelSafe: true),
        new("team-grants", Heavy: false, ParallelSafe: true),
        new("checkpoint-backend", Heavy: true, ParallelSafe: false), // EnvMut
        new("security", Heavy: true, ParallelSafe: false), // EnvMut
        new("gitsnapshot", Heavy: true, ParallelSafe: true),
        new("contracts", Heavy: false, ParallelSafe: true),
        new("protocols", Heavy: false, ParallelSafe: true),
        new("sse", Heavy: false, ParallelSafe: true),
        new("loop", Heavy: false, ParallelSafe: true),
        new("shell", Heavy: true, ParallelSafe: true),
        new("longhorizon", Heavy: false, ParallelSafe: true),
        new("context", Heavy: true, ParallelSafe: true),
        new("catalog", Heavy: false, ParallelSafe: true),
        new("streaming", Heavy: false, ParallelSafe: true),
        new("concurrency", Heavy: false, ParallelSafe: false), // EnvMut
        new("inbound-wake", Heavy: false, ParallelSafe: true),
        new("kernel-inbound", Heavy: false, ParallelSafe: true),
        new("workspace-batch", Heavy: false, ParallelSafe: true),
        new("logical-workspace", Heavy: false, ParallelSafe: true),
    ];

    private static async Task<int> Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--fake-mcp-stdio")
            return await FakeMcpServer.RunStdioAsync();
        if (args is ["--bench-grep"]) return await NativeTaskBench.MeasureGrepAsync();
        if (args is ["--bench-grep-tree", var benchRoot, var benchArgs])
            return await NativeTaskBench.MeasureGrepTreeAsync(benchRoot, benchArgs);
        if (args is ["--live-task-bench", var model, var sample] && int.TryParse(sample, out var seed) && seed >= 0)
            return await NativeTaskBench.RunLiveAsync(model, seed);
        if (args.Length >= 2 && args[0] == "--live-sse")
            return await LiveSseProbe.RunAsync(args[1], args.Length >= 3 ? args[2] : "devin/swe-2", args.Length >= 4 ? args[3] : null);
        if (args.Length >= 4 && args[0] == "--live-protocol")
            return await LiveProtocolProbe.RunAsync(args[1], args[2], args[3], args.Length >= 5 ? args[4] : null);
        if (args.Length >= 4 && args[0] == "--live-web-search")
            return await LiveProtocolProbe.RunWebSearchAsync(args[1], args[2], args[3], args.Length >= 5 ? args[4] : null);
        if (args.Length >= 3 && args[0] == "--live-agent-loop")
            return await LiveAgentLoopProbe.RunAsync(args[1], args[2], args.Length >= 4 ? args[3] : null);
        if (args.Length >= 2 && args[0] == "--live-session")
            return await NativeChatSessionStreamingTests.RunLiveAsync(args[1], args.Length >= 3 ? args[2] : "devin/swe-2", args.Length >= 4 ? args[3] : null);

        var requested = new List<string>();
        string? tag = null;
        var parallel = ResolveDefaultParallel();
        var listOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--all") { requested.AddRange(AllCases.Select(c => c.Name)); continue; }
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
            foreach (var c in AllCases)
                Console.WriteLine($"{c.Name} [{(c.Heavy ? "heavy" : "fast")}] [{(c.ParallelSafe ? "parallel" : "serial")}]");
            return 0;
        }

        var byName = AllCases.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var unknown = requested.Distinct(StringComparer.Ordinal).Where(n => !byName.ContainsKey(n)).ToArray();
        if (unknown.Length > 0)
        {
            foreach (var u in unknown) Console.Error.WriteLine($"CASE {u}: unknown");
            return 2;
        }

        var selected = (requested.Count > 0
                ? requested.Distinct(StringComparer.Ordinal).Select(n => byName[n])
                : AllCases.AsEnumerable())
            .Where(c => tag is null || (tag == "heavy" ? c.Heavy : !c.Heavy))
            .ToArray();
        if (selected.Length == 0)
        {
            Console.Error.WriteLine("No cases matched the requested filter.");
            return 2;
        }

        var failures = 0;
        var totalPassed = 0;
        var consoleLock = new Lock();
        var parallelCases = selected.Where(c => c.ParallelSafe).ToArray();
        var serialCases = selected.Where(c => !c.ParallelSafe).ToArray();

        async Task ExecuteCaseAsync(CaseSpec spec, bool bufferOutput)
        {
            var lines = bufferOutput ? new List<string>() : null;
            var checks = new Checks(lines is null ? null : lines.Add);
            var sw = Stopwatch.StartNew();
            try
            {
                await RunCaseAsync(spec.Name, checks);
                Interlocked.Add(ref totalPassed, checks.Passed);
                lock (consoleLock)
                {
                    if (lines is not null) foreach (var l in lines) Console.WriteLine(l);
                    Console.WriteLine($"CASE {spec.Name}: PASS ({checks.Passed} assertions, {sw.ElapsedMilliseconds} ms)");
                }
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref failures);
                lock (consoleLock)
                {
                    if (lines is not null) foreach (var l in lines) Console.WriteLine(l);
                    Console.Error.WriteLine($"CASE {spec.Name}: FAIL {error.Message}");
                    Console.Error.WriteLine(error);
                }
            }
        }

        var isChildWorker = Environment.GetEnvironmentVariable("FUFUCODE_FUMO_WORKER") == "1";

        // Isolate EnvMut & OS-handle-delta suites into dedicated child processes so they
        // run concurrently with the parallel pool without polluting handle counts or env vars.
        Task? serialWorkerTask = null;
        if (!isChildWorker && parallel > 1 && serialCases.Length >= 2)
        {
            var grepGroup = serialCases.Where(c => c.Name == "grep").Select(c => c.Name).ToArray();
            var envGroup = serialCases.Where(c => c.Name != "grep").Select(c => c.Name).ToArray();
            var groups = new[] { grepGroup, envGroup }.Where(g => g.Length > 0).ToArray();
            var exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine process path.");
            var entryDll = typeof(Program).Assembly.Location;
            var baseTestRoot = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } tr ? tr : Path.GetTempPath();
            var baseDataRoot = Environment.GetEnvironmentVariable("FUFUCODE_DATA_ROOT");

            serialWorkerTask = Task.Run(() => Task.WhenAll(groups.Select(async (ids, idx) =>
            {
                var psi = new ProcessStartInfo(exePath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    psi.ArgumentList.Add(entryDll);
                psi.ArgumentList.Add("--parallel");
                psi.ArgumentList.Add("1");
                foreach (var id in ids) { psi.ArgumentList.Add("--case"); psi.ArgumentList.Add(id); }
                psi.Environment["FUFUCODE_FUMO_WORKER"] = "1";
                psi.Environment["FUFUCODE_TEST_ROOT"] = Directory.CreateDirectory(Path.Combine(baseTestRoot, $"fumo-w{idx}-{Guid.NewGuid():N}")).FullName;
                if (!string.IsNullOrEmpty(baseDataRoot))
                    psi.Environment["FUFUCODE_DATA_ROOT"] = Directory.CreateDirectory(Path.Combine(baseDataRoot, $"fumo-w{idx}")).FullName;

                using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch Fumo worker.");
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                var match = System.Text.RegularExpressions.Regex.Match(stdout, @"FuFuCode\.Fumo\.Tests:\s+(\d+)\s+passed,\s+(\d+)\s+failed");
                if (match.Success)
                {
                    Interlocked.Add(ref totalPassed, int.Parse(match.Groups[1].Value));
                    Interlocked.Add(ref failures, int.Parse(match.Groups[2].Value));
                }
                else if (proc.ExitCode != 0)
                {
                    Interlocked.Increment(ref failures);
                }
                lock (consoleLock)
                {
                    if (!string.IsNullOrEmpty(stdout)) Console.Write(stdout);
                    if (!string.IsNullOrEmpty(stderr)) Console.Error.Write(stderr);
                }
                try { Directory.Delete(psi.Environment["FUFUCODE_TEST_ROOT"]!, recursive: true); } catch { }
            })));
        }

        if (parallel <= 1 || parallelCases.Length <= 1)
        {
            foreach (var spec in parallelCases) await ExecuteCaseAsync(spec, bufferOutput: false);
        }
        else
        {
            // Run heaviest parallel-safe cases first to shorten the tail.
            using var gate = new SemaphoreSlim(parallel, parallel);
            await Task.WhenAll(parallelCases
                .OrderByDescending(c => c.Heavy)
                .Select(async spec =>
                {
                    await gate.WaitAsync();
                    try { await ExecuteCaseAsync(spec, bufferOutput: true); }
                    finally { gate.Release(); }
                }));
        }

        if (serialWorkerTask is not null)
            await serialWorkerTask;
        else
            foreach (var spec in serialCases)
                await ExecuteCaseAsync(spec, bufferOutput: false);

        Console.WriteLine($"FuFuCode.Fumo.Tests: {totalPassed} passed, {failures} failed (parallel={parallel}).");
        return failures == 0 ? 0 : 1;
    }

    private static int ResolveDefaultParallel()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("FUFUCODE_TEST_PARALLEL"), out var p) && p >= 1)
            return p;
        return Math.Clamp(Environment.ProcessorCount / 3, 2, 6);
    }

    private static Task RunCaseAsync(string name, Checks checks) => name switch
    {
        "01" => Case01InvalidJsonTests.RunAsync(checks),
        "02" => Case02CompactionTests.RunAsync(checks),
        "03" => Case03PlanGuardTests.RunAsync(checks),
        "04" => Case04HandoffTests.RunAsync(checks),
        "05" => Case05HistoryIdentityTests.RunAsync(checks),
        "06" => Case06TailBudgetTests.RunAsync(checks),
        "07" => Case07FactoryChainTests.RunAsync(checks),
        "08" => Case08ForkHistoryTests.RunAsync(checks),
        "09" => Case09DispatcherLockTests.RunAsync(checks),
        "10" => Case10ShutdownTests.RunAsync(checks),
        "11" => Case11TimeoutTests.RunAsync(checks),
        "12" => SseBoundaryTests.RunAsync(checks),
        "13" => Case13LedgerTests.RunAsync(checks),
        "14" => Case14RoundRecorderTests.RunAsync(checks),
        "16" => Case16ReasoningTests.RunAsync(checks),
        "grep" => RunGrepAsync(checks),
        "18" => Case18MemberEvidenceTests.RunAsync(checks),
        "19" => Case19CommandDirectoryTests.RunAsync(checks),
        "20" => Case20CacheRecordTests.RunAsync(checks),
        "shared" => Task.Run(() => GroupBoundaryTests.Run(checks)),
        "kernel" => KernelContractTests.RunAsync(checks),
        "services" => ServiceRegistryTests.RunAsync(checks),
        "scheduler" => ExecutionSchedulerTests.RunAsync(checks),
        "scripts" => ScriptLimitsTests.RunAsync(checks),
        "csharp" => DynamicCSharpTests.RunAsync(checks),
        "sandbox" => WindowsSandboxTests.RunAsync(checks),
        "read" => ReadToolTests.RunAsync(checks),
        "output" => OutputToolsTests.RunAsync(checks),
        "sources" => DynamicSourcesTests.RunAsync(checks),
        "microkernel" => KernelMicrokernelBoundaryTests.RunAsync(checks),
        "team-grants" => TeamGrantTests.RunAsync(checks),
        "kernel-locks" => KernelApprovalLockTests.RunAsync(checks),
        "permission-governance" => PermissionGovernanceTests.RunAsync(checks),
        "permission-locks" => PermissionLocksTests.RunAsync(checks),
        "elevation" => ElevationTests.RunAsync(checks),
        "checkpoint-backend" => CheckpointBackendTests.RunAsync(checks),
        "kernel-events" => KernelEventLifecycleTests.RunAsync(checks),
        "core-session-index" => CoreSessionIndexTests.RunAsync(checks),
        "security" => SecurityTests.RunAsync(checks),
        "gitsnapshot" => GitSnapshotTests.RunAsync(checks),
        "contracts" => PureCSharpContractTests.RunAsync(checks),
        "protocols" => NativeProtocolClientTests.RunAsync(checks),
        "sse" => RunSseAsync(checks),
        "loop" => StreamingLoopTests.RunAsync(checks),
        "shell" => CommandShellTests.RunAsync(checks),
        "longhorizon" => LongHorizonTests.RunAsync(checks),
        "context" => ContextInjectionTests.RunAsync(checks),
        "catalog" => ModelCatalogTests.RunAsync(checks),
        "streaming" => NativeChatSessionStreamingTests.RunAsync(checks),
        "concurrency" => ConcurrencyRegressionTests.RunAsync(checks),
        "kernel-inbound" => KernelInboundTests.RunAsync(checks),
        "inbound-wake" => InboundWakeTests.RunAsync(checks),
        "workspace-batch" => WorkspacePowerShellBatchTests.RunAsync(checks),
        "logical-workspace" => LogicalWorkspaceToolTests.RunAsync(checks),
        _ => throw new InvalidOperationException("unknown case " + name),
    };

    private static async Task RunGrepAsync(Checks checks)
    {
        await GrepUpgradeTests.RunAsync(checks);
        await GrepAlignmentTests.RunAsync(checks);
        await GrepScopeTests.RunAsync(checks);
    }

    private static async Task RunSseAsync(Checks checks)
    {
        await SseProtocolTests.RunAsync(checks);
        await ModelClientStreamingTests.RunAsync(checks);
    }
}
