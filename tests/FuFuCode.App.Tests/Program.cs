namespace FuFuCode.App.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        // Initialize headless Avalonia once on main Thread #1, and pump the Dispatcher across all async suites
        // so Thread #1 never loses UI thread affinity (Dispatcher.UIThread.CheckAccess() stays true).
        TestUiHost.EnsureInitialized();
        TestUiHost.RestoreUiSync();

        var checks = new Checks();
        LabmenTests.Run(checks);
        SessionPdfExportTests.Run(checks);
        StreamingRebuilderTests.Run(checks);
        Task.Run(() => ExternalBrowserBridgeAppTests.RunAsync(checks)).GetAwaiter().GetResult();
        TestUiHost.PumpTask(ArchiveSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m)));
        TestUiHost.PumpTask(CrossGlobalSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m)));
        if (TestUiHost.PumpTask(StorageTests.RunAsync()) != 0) return 1;

        Ui1Tests.Run();
        using (TestUiHost.UseBackgroundSync())
        {
            if (SettingsTests.Run() != 0) return 1;
        }
        if (GraphUiTests.Run(args) != 0) return 1;
        ChatAttachmentsSelfTest.Run(m => checks.Check(true, m), m => checks.Check(false, m));
        DockInteractionSelfTest.Run(m => checks.Check(true, m), m => checks.Check(false, m));
        TestUiHost.PumpTask(TimelineHistorySelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m)));
        TestUiHost.PumpTask(ProviderProtocolSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m)));

        Console.WriteLine($"PASS FuFuCode.App.Tests completed ({checks.Passed} wrapper checks + all App suites).");
        return 0;
    }
}
