using System.Diagnostics;
using FuFuCode.Fui;
using FuFuCode.Fui.Tests;

FuiAudioPlayer.SuppressPlaybackForTests = true;

(string Id, string Label, bool Heavy, bool ParallelSafe, Func<Task> Run)[] suites =
[
    ("labmen", "Labmen topology and inbox", false, true, Sync(LabmenTests.Run)),
    ("controller", "controller", false, true, Sync(ControllerTests.Run)),
    ("enter-protocol", "Enter protocol", false, true, Sync(EnterProtocolTests.Run)),
    ("permissions", "permissions", false, true, PermissionModeTests.RunAsync),
    ("rendering-prompt", "rendering prompt", false, true, Sync(RenderingPromptTests.Run)),
    ("credentials", "credentials", false, true, CredentialResolverTests.RunAsync),
    ("terminal", "terminal", false, true, Sync(TerminalTests.Run)),
    ("tool-cards", "tool cards", false, true, Sync(ToolCardTests.Run)),
    ("editor-features", "editor features", false, true, Sync(EditorFeatureTests.Run)),
    ("theme", "theme", false, false, Sync(ThemeTests.Run)), // EnvMut
    ("settings", "settings", false, true, SettingsTests.RunAsync),
    ("mouse", "mouse", true, true, Sync(MouseTests.Run)),
    ("fuzzy-picker", "fuzzy picker", false, true, Sync(FuzzyPickerTests.Run)),
    ("workbench-widgets", "workbench widgets", false, true, Sync(WorkbenchWidgetTests.Run)),
    ("markdown-features", "markdown features", false, true, MarkdownFeatureTests.RunAsync),
    ("image-render", "image render", true, true, ImageRenderTests.RunAsync),
    ("workbench-flows", "workbench flows", false, true, WorkbenchFlowTests.RunAsync),
    ("runtime", "runtime", true, false, RuntimeTests.RunAsync), // EnvMut
    ("project-trust", "project trust", false, false, ProjectTrustTests.RunAsync), // EnvMut
    ("workbench-sessions", "workbench sessions", true, false, WorkbenchSessionTests.RunAsync), // EnvMut
    ("provider-setup", "provider setup", false, false, ProviderSetupTests.RunAsync), // EnvMut
    ("provider-runtime", "provider runtime", true, false, ProviderRuntimeTests.RunAsync), // EnvMut
    ("transcript-workbench", "transcript workbench", false, true, TranscriptWorkbenchTests.RunAsync),
    ("catalog-workbench", "catalog workbench", false, true, CatalogWorkbenchTests.RunAsync),
    ("plugins-workbench", "plugins workbench", true, false, PluginsWorkbenchTests.RunAsync), // EnvMut
    ("omp-input", "OMP input", false, true, OmpInputTests.RunAsync),
    ("structured-input", "structured input & read_file media", false, true, StructuredInputAndReadImageTests.RunAsync),
    ("navigation-panel", "navigation & panel", false, true, Sync(NavigationPanelTests.Run)),
    ("session-titles", "session titles", true, false, SessionTitleTests.RunAsync), // EnvMut
    ("interactive-controls", "interactive GUI controls", true, true, InteractiveControlsTests.RunAsync),
    ("formula-typst-tikz", "formula, Typst & TikZ", true, true, Sync(FormulaTypstTikzTests.Run)),
    ("diagram-render", "diagram render", true, true, Sync(DiagramRenderTests.Run)),
    ("diagram-plugins", "diagram plugins", true, false, DiagramPluginTests.RunAsync), // EnvMut
    ("ask-audio-title", "ask_user, audio notifications & title wave", true, false, InteractiveAskAudioAndTitleTests.RunAsync), // EnvMut
    ("multi-tab-exit", "multi-tab & exit policy", true, false, MultiTabAndExitTests.RunAsync), // EnvMut
    ("self-update", "self-update & in-place relaunch", true, true, SelfUpdateFuiTests.RunAsync),
];

var requested = new List<string>();
string? tag = null;
var parallel = int.TryParse(Environment.GetEnvironmentVariable("FUFUCODE_TEST_PARALLEL"), out var envPar) && envPar >= 1
    ? envPar
    : Math.Clamp(Environment.ProcessorCount / 3, 2, 6);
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
    foreach (var s in suites)
        Console.WriteLine($"{s.Id} [{(s.Heavy ? "heavy" : "fast")}] [{(s.ParallelSafe ? "parallel" : "serial")}] — {s.Label}");
    return 0;
}

var byId = suites.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
var unknown = requested.Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !byId.ContainsKey(id)).ToArray();
if (unknown.Length > 0)
{
    foreach (var u in unknown) Console.Error.WriteLine($"Unknown case: {u}");
    return 2;
}

var selected = (requested.Count > 0
        ? requested.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => byId[id])
        : suites.AsEnumerable())
    .Where(s => tag is null || (tag == "heavy" ? s.Heavy : !s.Heavy))
    .ToArray();
if (selected.Length == 0)
{
    Console.Error.WriteLine("No cases matched the requested filter.");
    return 2;
}

var failed = new List<string>();
var consoleLock = new Lock();

async Task RunSuiteAsync((string Id, string Label, bool Heavy, bool ParallelSafe, Func<Task> Run) s)
{
    var sw = Stopwatch.StartNew();
    try
    {
        await s.Run();
        lock (consoleLock) Console.WriteLine($"PASS {s.Label} ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception e)
    {
        lock (consoleLock)
        {
            failed.Add(s.Id);
            Console.Error.WriteLine($"FAIL {s.Label}: {e}");
        }
    }
}

var parallelSuites = selected.Where(s => s.ParallelSafe).ToArray();
var serialSuites = selected.Where(s => !s.ParallelSafe).ToArray();
var isChildWorker = Environment.GetEnvironmentVariable("FUFUCODE_FUI_WORKER") == "1";

// Partition EnvMut suites across up to 3 isolated child processes when running the full suite,
// so process-global env mutations never collide while cutting the 65s serial tail down to ~25s.
Task<int>? serialPoolTask = null;
if (!isChildWorker && parallel > 1 && serialSuites.Length >= 4)
{
    // Two balanced buckets (~25s vs ~39s) keep worker count low to avoid starving shell/UI timeouts.
    var buckets = new List<string>[]
    {
        ["workbench-sessions"],
        ["runtime", "project-trust", "theme", "provider-runtime", "session-titles", "provider-setup", "plugins-workbench", "diagram-plugins", "ask-audio-title", "multi-tab-exit"],
    };
    var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var groups = new List<string[]>();
    foreach (var b in buckets)
    {
        var hit = serialSuites.Select(s => s.Id).Where(id => b.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (hit.Length > 0) { groups.Add(hit); foreach (var id in hit) chosen.Add(id); }
    }
    var leftover = serialSuites.Select(s => s.Id).Where(id => !chosen.Contains(id)).ToArray();
    if (leftover.Length > 0) groups.Add(leftover);

    var exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine current process path.");
    var entryDll = typeof(LabmenTests).Assembly.Location;
    var baseTestRoot = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } tr ? tr : Path.GetTempPath();
    var baseDataRoot = Environment.GetEnvironmentVariable("FUFUCODE_DATA_ROOT");

    serialPoolTask = Task.Run(async () =>
    {
        var childFailures = 0;
        await Task.WhenAll(groups.Select(async (ids, idx) =>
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
            psi.Environment["FUFUCODE_FUI_WORKER"] = "1";
            psi.Environment["FUFUCODE_TEST_ROOT"] = Directory.CreateDirectory(Path.Combine(baseTestRoot, $"fui-w{idx}-{Guid.NewGuid():N}")).FullName;
            if (!string.IsNullOrEmpty(baseDataRoot))
                psi.Environment["FUFUCODE_DATA_ROOT"] = Directory.CreateDirectory(Path.Combine(baseDataRoot, $"fui-w{idx}")).FullName;

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch FUI worker.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            lock (consoleLock)
            {
                if (!string.IsNullOrEmpty(stdout)) Console.Write(stdout);
                if (!string.IsNullOrEmpty(stderr)) Console.Error.Write(stderr);
                if (proc.ExitCode != 0)
                {
                    failed.Add($"worker-{idx}({string.Join(",", ids)})");
                    childFailures++;
                }
            }
            try { Directory.Delete(psi.Environment["FUFUCODE_TEST_ROOT"]!, recursive: true); } catch { }
        }));
        return childFailures;
    });
}

if (parallel <= 1 || parallelSuites.Length <= 1)
{
    foreach (var s in parallelSuites) await RunSuiteAsync(s);
}
else
{
    using var gate = new SemaphoreSlim(parallel, parallel);
    await Task.WhenAll(parallelSuites
        .OrderByDescending(s => s.Heavy)
        .Select(async s =>
        {
            await gate.WaitAsync();
            try { await RunSuiteAsync(s); }
            finally { gate.Release(); }
        }));
}

if (serialPoolTask is not null)
    await serialPoolTask;
else
    foreach (var s in serialSuites) await RunSuiteAsync(s);

if (failed.Count > 0)
{
    Console.Error.WriteLine($"\nTOTAL FAILED: {failed.Count} ({string.Join(", ", failed)})");
    return 1;
}
Console.WriteLine($"FuFuCode.Fui.Tests: {selected.Length} passed, 0 failed (parallel={parallel}).");
return 0;

static Func<Task> Sync(Action run) => () => { run(); return Task.CompletedTask; };
