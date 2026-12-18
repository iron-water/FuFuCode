using System.Diagnostics;

namespace FuFuCode.App.Tests;

internal static class Program
{
    private readonly record struct CaseSpec(string Id, bool Heavy, Func<Checks, int> Run);

    private static int Main(string[] args)
    {
        CaseSpec[] cases =
        [
            new("labmen", false, checks => { LabmenTests.Run(checks); return 0; }),
            new("session-pdf", true, checks => { SessionPdfExportTests.Run(checks); return 0; }),
            new("streaming-rebuilder", false, checks => { StreamingRebuilderTests.Run(checks); return 0; }),
            new("cross-global", false, checks => { TestUiHost.PumpTask(CrossGlobalSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m))); return 0; }),
            new("storage", true, _ => TestUiHost.PumpTask(StorageTests.RunAsync())),
            new("ui1", true, _ => { Ui1Tests.Run(); return 0; }),
            new("settings", true, _ => { using (TestUiHost.UseBackgroundSync()) return SettingsTests.Run(); }),
            new("chat-attachments", false, checks => { ChatAttachmentsSelfTest.Run(m => checks.Check(true, m), m => checks.Check(false, m)); return 0; }),
            new("dock-interaction", false, checks => { DockInteractionSelfTest.Run(m => checks.Check(true, m), m => checks.Check(false, m)); return 0; }),
            new("timeline-history", false, checks => { TestUiHost.PumpTask(TimelineHistorySelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m))); return 0; }),
            new("provider-protocol", false, checks => { TestUiHost.PumpTask(ProviderProtocolSelfTest.RunAsync(m => checks.Check(true, m), m => checks.Check(false, m))); return 0; }),
        ];

        var requested = new List<string>();
        string? tag = null;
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
            if (args[i] == "--parallel" && i + 1 < args.Length && int.TryParse(args[++i], out _))
            {
                continue; // Single UI thread affinity requires serial execution.
            }
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
        }

        if (listOnly)
        {
            foreach (var c in cases)
                Console.WriteLine($"{c.Id} [{(c.Heavy ? "heavy" : "fast")}] [serial]");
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

        // Initialize headless Avalonia once on main Thread #1, and pump the Dispatcher across all async suites
        // so Thread #1 never loses UI thread affinity (Dispatcher.UIThread.CheckAccess() stays true).
        TestUiHost.EnsureInitialized();
        TestUiHost.RestoreUiSync();

        var checks = new Checks();
        foreach (var c in selected)
        {
            var sw = Stopwatch.StartNew();
            var rc = c.Run(checks);
            if (rc != 0) return rc;
            Console.WriteLine($"APP CASE {c.Id}: PASS ({sw.ElapsedMilliseconds} ms)");
        }

        Console.WriteLine($"PASS FuFuCode.App.Tests completed ({selected.Length} suites, {checks.Passed} wrapper checks).");
        return 0;
    }
}
