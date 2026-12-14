namespace FuFuCode.App.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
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

        // Initialize headless Avalonia once on main Thread #1, and pump the Dispatcher across all async suites
        // so Thread #1 never loses UI thread affinity (Dispatcher.UIThread.CheckAccess() stays true).
        TestUiHost.EnsureInitialized();
        TestUiHost.RestoreUiSync();

        var checks = new Checks();
        LabmenTests.Run(checks);
        SessionPdfExportTests.Run(checks);
        StreamingRebuilderTests.Run(checks);
        Task.Run(() => ExternalBrowserBridgeAppTests.RunAsync(checks)).GetAwaiter().GetResult();
        Task.Run(() => FilePreviewTests.RunAsync()).GetAwaiter().GetResult();
        TestUiHost.PumpTask(ArchiveSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m)));
        TestUiHost.PumpTask(CrossGlobalSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m)));
        if (TestUiHost.PumpTask(StorageTests.RunAsync()) != 0) return 1;
        if (Task.Run(() => LocalReviewTests.RunAsync()).GetAwaiter().GetResult() != 0) return 1;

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
