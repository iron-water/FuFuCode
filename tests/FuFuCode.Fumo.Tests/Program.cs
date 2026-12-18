using System.Diagnostics;

namespace FuFuCode.Fumo.Tests;

internal static class Program
{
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

        string[] allCases =
        [
            "01", "02", "03", "04", "05", "06", "07", "08", "09", "10",
            "11", "12", "13", "14", "16", "grep", "18", "19", "20",
            "shared", "kernel", "services", "scheduler", "scripts", "csharp",
            "sandbox", "read", "output", "sources", "microkernel", "kernel-events", "core-session-index", "kernel-locks", "permission-governance", "permission-locks", "team-grants", "checkpoint-backend",
            "security", "gitsnapshot", "contracts", "protocols", "sse",
            "loop", "shell", "longhorizon", "context", "catalog", "streaming", "concurrency", "inbound-wake", "kernel-inbound",
            "workspace-batch", "logical-workspace",
        ];

        var requested = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--all") { requested.AddRange(allCases); continue; }
            if (args[i] == "--case" && i + 1 < args.Length) { requested.Add(args[++i]); continue; }
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
        }
        if (requested.Count == 0) requested.AddRange(allCases);

        var known = new HashSet<string>(allCases, StringComparer.Ordinal);
        var failures = 0;
        var totalPassed = 0;
        foreach (var name in requested.Distinct(StringComparer.Ordinal))
        {
            if (!known.Contains(name))
            {
                Console.Error.WriteLine($"CASE {name}: unknown");
                failures++;
                continue;
            }
            var checks = new Checks();
            var sw = Stopwatch.StartNew();
            try
            {
                await RunCaseAsync(name, checks);
                totalPassed += checks.Passed;
                Console.WriteLine($"CASE {name}: PASS ({checks.Passed} assertions, {sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"CASE {name}: FAIL {error.Message}");
                Console.Error.WriteLine(error);
            }
        }
        Console.WriteLine($"FuFuCode.Fumo.Tests: {totalPassed} passed, {failures} failed.");
        return failures == 0 ? 0 : 1;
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
