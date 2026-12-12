namespace FuFuCode.AutoDev.Tests;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "fixture")
            return await ManagedValidationTests.RunFixtureAsync(args);

        if (args is ["--fork-child", var dataRoot, var project])
        {
            await new FuFuCode.Core.Backend.WorkspaceService(dataRoot)
                .ForkAsync(new(project, project, "P", "crash", "graph", Trusted: () => true), "HEAD");
            return 0;
        }
        if (args is ["--retire-child", var retireData, var retireView])
        {
            await new FuFuCode.Core.Backend.WorkspaceService(retireData).Open(retireView).DisposeAsync();
            return 0;
        }
        if (args is ["--clone-quota", var quotaDrive])
        {
            await WorkspaceScenarios.CloneQuota(quotaDrive);
            return 0;
        }
        if (args is ["--workspace-hotpaths", var drive, var count, var runs, .. var shape] && shape.Length <= 1)
        {
            await WorkspaceHotPaths.Run(drive, int.Parse(count), int.Parse(runs), shape.FirstOrDefault() ?? "deep");
            return 0;
        }
        if (args.Contains("--workspace") || args.Contains("--refs-bench"))
        {
            await WorkspaceScenarios.Run(args);
            return 0;
        }

        if (args.Contains("--validation-only")) { return await ManagedValidationTests.RunAsync(); }
        if (args.Contains("--git-only")) { await ManagedGitIntegrationTests.RunAsync(); await HostGitIntegrationTests.RunAsync(); return 0; }
        if (args.Contains("--domain-only")) { return await GraphDomainTests.RunAsync(); }
        if (args.Contains("--org-only")) { await GraphOrganizationTests.RunAsync(); return 0; }

        // Default: full AutoDev suite
        var validationExit = await ManagedValidationTests.RunAsync();
        if (validationExit != 0) return validationExit;

        await ManagedGitIntegrationTests.RunAsync();

        var domainExit = await GraphDomainTests.RunAsync();
        if (domainExit != 0) return domainExit;

        await GraphOrganizationTests.RunAsync();
        await HostGitIntegrationTests.RunAsync();

        Console.WriteLine("PASS FuFuCode.AutoDev.Tests completed.");
        return 0;
    }
}
