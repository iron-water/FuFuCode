using FuFuCode.Core.Backend;

namespace FuFuCode.Host.Tests;

internal static class DeferredWorkspaceTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        var temp = Directory.CreateTempSubdirectory("lab-deferred-").FullName;
        const string flag = "FUFUCODE_REFS_DEFERRED_FORK";
        var old = Environment.GetEnvironmentVariable(flag);
        string? ownedPool = null;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName;
            var data = Path.Combine(temp, "data");
            var service = new WorkspaceService(data);
            var setup = CheckpointBackends.Create(source, source, data, "on", null, service, backendOverride: "refs");
            if (setup.History is not ICheckpointForkHistory forks)
            {
                checks.Equal(CheckpointBackends.ShadowGit, setup.Backend, "a Store-less build can still checkpoint via shadow Git");
                return;
            }
            if (Path.Exists(service.Pool.Root)) throw new IOException("Unexpected pre-existing test pool");
            ownedPool = service.Pool.Root;
            for (var i = 0; i < 256; i++) File.WriteAllText(Path.Combine(source, $"file{i:000}"), "original");
            var baseline = await setup.History.CheckpointAsync(default);
            var store = Directory.GetDirectories(Path.Combine(data, "workspace-history-refs")).Single();
            checks.Check(!Directory.EnumerateFiles(Path.Combine(store, "pins")).Any(), "ordinary checkpoints do not accumulate pins");
            Environment.SetEnvironmentVariable(flag, "1");
            await using var view = await forks.ForkAsync(new(source, source), baseline, default);
            var tools = new ProductionToolDispatcher(view.Root);
            var write = await tools.DispatchAsync(new("w", "write_file",
                """{"files":[{"file_path":"file255","content":"-added","append":true},{"path":"file254","content":"second"}]}"""));
            checks.Check(write.Success && File.ReadAllText(Path.Combine(view.Root, "file255")) == "original-added",
                "deferred multi-file append preserves its pending baseline");
            var edit = await tools.DispatchAsync(new("e", "edit_file",
                """{"path":"file253","old_string":"original","new_string":"replacement"}"""));
            checks.Check(edit.Success && File.ReadAllText(Path.Combine(view.Root, "file253")) == "replacement",
                "deferred edit waits for its target");
            var command = await tools.DispatchAsync(new("r", "run_command", OperatingSystem.IsWindows()
                ? """{"shell":"cmd","command":"type file252"}""" : """{"shell":"sh","command":"cat file252"}"""));
            checks.Check(command.Success && command.Content.Contains("original") &&
                Directory.GetFiles(view.Root, "file*").Length == 256 && File.ReadAllText(Path.Combine(view.Root, "file254")) == "second" &&
                File.ReadAllText(Path.Combine(source, "file255")) == "original", "process barrier sees the full tree and never overwrites edits");
        }
        finally
        {
            Environment.SetEnvironmentVariable(flag, old);
            if (ownedPool != null && Directory.Exists(ownedPool)) FuFuReFS.ReFS.DeleteDirectory(ownedPool);
            FuFuReFS.ReFS.DeleteDirectory(temp);
        }
    }
}
