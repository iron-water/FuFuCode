namespace FuFuCode.Host.Tests;

internal static class Program
{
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

        // Default: full Host test suite
        HistoryMappingTests.Run();
        ClaudeImportTests.Run(root);
        SessionAdoptionTests.Run(root);
        SessionAttentionTests.Run(root);
        ReviewRegressionTests.Run(root);
        await CliTests.RunAsync(root, dotnet);
        await CliUpdateTests.RunAsync();
        await A13ContractTests.RunAsync(root);
        await SettingsAndDiagnosticsTests.RunAsync(root);

        await RunUpdateAndRuntimeAsync();
        await BrowserRelayTests.RunAsync();
        await ArchitectureTests.RunAsync(root, shrink: false);

        var daemonResult = await DaemonTests.RunAsync();
        if (daemonResult != 0) return daemonResult;

        Console.WriteLine("PASS FuFuCode.Host.Tests completed.");
        return 0;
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
