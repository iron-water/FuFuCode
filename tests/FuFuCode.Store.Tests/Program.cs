using System.Diagnostics;
using FuFuCode.Core.Backend;
using FuFuReFS.Store;

var root = Directory.CreateTempSubdirectory("fumo-checkpoints-").FullName;
try
{
    string tree = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
    string file = Path.Combine(tree, "a.txt");
    string data = Path.Combine(root, "data");
    File.WriteAllText(file, "one");
    var history = new RefsCheckpointHistory(tree, data);
    string one = await history.CheckpointAsync(default);
    File.WriteAllText(file, "two");
    string two = await history.CheckpointAsync(default);
    Check((await history.DiffAsync(one, two, default)).Contains("a.txt"), "refs diff");
    await history.RestoreAsync(one, default);
    Check(File.ReadAllText(file) == "one", "refs restore");
    await history.RestoreAsync(history.LastProtectionCheckpoint!, default);
    Check(File.ReadAllText(file) == "two", "refs undo");
    var services = new WorkspaceService(data);
    Check(CheckpointBackends.Create(tree, tree, data, "on", null, services, backendOverride: "shadow-git", currentCheckpoint: one).History is RefsCheckpointHistory,
        "reopening a refs history preserves the identifier format");
    var poolRoot = services.Pool.Root;
    bool poolCreated = !Directory.Exists(poolRoot);
    using var requestLifetime = new CancellationTokenSource();
    await using (var fork = await history.ForkAsync(new(tree, tree, "sample"), one, requestLifetime.Token))
    {
        requestLifetime.Cancel();
        var child = CheckpointBackends.Create(fork.Root, tree, data, "on", null, services, backendOverride: "shadow-git");
        var tools = new ProductionToolDispatcher(fork.Root);
        var initialRead = await tools.DispatchAsync(new("first", "read_file", """{"path":"a.txt:1"}"""));
        Check(initialRead.Success && initialRead.Content.Contains("one"), "persistent fork remains readable after the request ends");
        Check(child.History is RefsCheckpointHistory && File.ReadAllText(Path.Combine(fork.Root, "a.txt")) == "one", "fork at an old checkpoint");
        File.WriteAllText(Path.Combine(fork.Root, "a.txt"), "child");
        var childId = await child.History!.CheckpointAsync(default);
        Check((await child.History.DiffAsync(one, childId, default)).Contains("a.txt") && File.ReadAllText(file) == "two", "isolated child history");
    }
    if (args is ["--fork-source", var sourcePath, var firstPath])
    {
        var sample = new RefsCheckpointHistory(sourcePath, data, services);
        var checkpointId = await sample.CheckpointAsync(default);
        var count = SnapshotStore.Open(sample.StorePath).Manifest(new(checkpointId)).FileCount;
        var watch = Stopwatch.StartNew();
        await using var view = await sample.ForkAsync(new(sourcePath, sourcePath, "probe"), checkpointId, default);
        var skeleton = watch.Elapsed.TotalMilliseconds;
        var dispatcher = new ProductionToolDispatcher(view.Root);
        var read = await dispatcher.DispatchAsync(new("read", "read_file", System.Text.Json.JsonSerializer.Serialize(new { path = firstPath, limit = 1 })));
        var first = watch.Elapsed.TotalMilliseconds;
        Check(read.Success, "read first file from real fork");
        string command = $"$files = [IO.Directory]::GetFiles([Environment]::CurrentDirectory, '*', [IO.SearchOption]::AllDirectories).Length; Write-Output ('COUNT=' + $files); if ($files -ne {count}) {{ exit 1 }}";
        var shell = await dispatcher.DispatchAsync(new("run", "run_command", System.Text.Json.JsonSerializer.Serialize(new { command, shell = "pwsh" })));
        Check(shell.Success && shell.Content.Contains("COUNT=" + count), "run_command sees complete fork " + shell.Content.Trim());
        Console.WriteLine($"TIMING skeletonMs={skeleton:F2} firstReadMs={first:F2} shellDoneMs={watch.Elapsed.TotalMilliseconds:F2} files={count}");
    }
    if (poolCreated && Directory.Exists(poolRoot) && File.Exists(Path.Combine(poolRoot, "store.json")) &&
        System.Text.Json.JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(poolRoot, "store.json"))) == data)
        FuFuReFS.ReFS.DeleteDirectory(poolRoot);
    var log = new List<string>();
    var setup = CheckpointBackends.Create(tree, tree, data, "on", null, null, log.Add, "dual");
    var id = await setup.History!.CheckpointAsync(default);
    Check(setup.Shadow != null && id.Length is 40 or 64 && log.Any(x => x.Contains("不一致路径数=0")), "dual content comparison: " + string.Join(" | ", log));
    void Git(params string[] all)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = tree };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(key);
        foreach (var arg in new[] {"-c", "core.hooksPath=", "-c", "commit.gpgSign=false", "-c", "user.name=Test", "-c", "user.email=test@example.org"}.Concat(all)) info.ArgumentList.Add(arg);
        using var git = Process.Start(info)!;
        git.WaitForExit();
        if (git.ExitCode != 0) throw new IOException("git " + all[0]);
    }
    Git("init", "--quiet", "--template="); Git("add", "a.txt"); Git("commit", "--quiet", "-m", "seed");
    foreach (IWorkspaceBackend backend in new IWorkspaceBackend[] { RefsWorkspaceBackend.Open(Path.Combine(root,"refs")), PhysicalCopyWorkspaceBackend.Open(Path.Combine(root,"copy")), GitWorkspaceBackend.Shared })
    {
        await using var handle = await backend.ForkAsync(new() { Source = tree, Destination = Path.Combine(root, "fork-" + backend.Name), Branch = "test" });
        var before = handle.Generation;
        string copy = Path.Combine(handle.Root, "a.txt");
        File.WriteAllText(copy, "three");
        var checkpoint = await backend.CheckpointAsync(handle);
        Check(checkpoint.Generation != before && checkpoint.ChangedPaths == 1,
            $"{backend.Name} save, changed paths = {checkpoint.ChangedPaths}");
        Check((await backend.PublishAsync(handle, before)).Published, backend.Name + " CAS");
        Check(!(await backend.PublishAsync(handle, before)).Published, backend.Name + " stale head");
        var restore = await backend.RestoreAsync(handle, before);
        Check(File.ReadAllText(copy) == "two", backend.Name + " restore");
        await backend.RestoreAsync(handle, restore.Protective!.Value);
        Check(File.ReadAllText(copy) == "three", backend.Name + " undo");
        await backend.DestroyAsync(handle);
        Check(!Directory.Exists(handle.Root) && File.ReadAllText(file) == "two", backend.Name + " destroy");
    }
}
finally { FuFuReFS.ReFS.DeleteDirectory(root); }

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}
