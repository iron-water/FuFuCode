using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Shell;

namespace FuFuCode.Fumo.Tests;

internal static class WorkspacePowerShellBatchTests
{
    public static async Task RunAsync(Checks checks)
    {
        if (!OperatingSystem.IsWindows() || CommandShells.FindExecutable(CommandShells.Pwsh) is null)
        {
            Console.WriteLine("SKIP workspace-batch requires Windows and PowerShell 7");
            return;
        }
        // Keep the native process start directory short, including on legacy Store layouts.
        var home = Directory.CreateTempSubdirectory("fb");
        try
        {
            var source = home.CreateSubdirectory("p").FullName;
            File.WriteAllText(Path.Combine(source, "seed"), "ready");
            var branch = WorkspaceBranch.Open(Path.Combine(home.FullName, "s"), source, "batch");
            var lease = branch.Fork("writer", deferred: true);
            try
            {
                var starts = new List<int>();
                var exits = new List<int>();
                var dispatcher = new ProductionToolDispatcher(lease.Root)
                {
                    FumoSettingsProvider = () => new FumoSettings(CommandTimeoutSeconds: 20),
                    HostExecutionAudit = (call, state, pid) =>
                    {
                        if (state == "process-started") starts.Add(pid!.Value);
                        if (state == "process-exited") exits.Add(pid!.Value);
                    }
                };
                await PublishAsync(checks, branch, lease, dispatcher, starts);
                await InterruptAsync(checks, lease, dispatcher);
                checks.Check(starts.SequenceEqual(exits), "every started Job exited before returning the lease");
            }
            finally { lease.Destroy(); }
            checks.Check(!Directory.Exists(lease.Root), "execution directory released");
            branch.RetireStorage();
        }
        finally
        {
            // The store owns read-only payloads until retirement. Don't mask the original assertion
            // or teardown failure with DirectoryInfo.Delete's access-denied error on these files.
            foreach (var file in Directory.EnumerateFiles(home.FullName, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            home.Delete(recursive: true);
        }
    }

    private static async Task PublishAsync(Checks checks, WorkspaceBranch branch, WorkspaceBranch.Lease lease,
        ProductionToolDispatcher dispatcher, List<int> starts)
    {
        var checkpoints = new List<string>();
        var expected = branch.Head;
        var mark = "FF_BATCH_" + Guid.NewGuid().ToString("N");
        var dispatches = 0;
        Task<PureToolResult> Dispatch(PureToolCall call, CancellationToken token)
        {
            dispatches++;
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            checks.Check(call.Name == "run_command" && doc.RootElement.GetProperty("shell").GetString() == "pwsh" &&
                doc.RootElement.GetProperty("cwd").GetString() == lease.Root, "one inspectable pwsh call at the lease root");
            return dispatcher.DispatchAsync(call, token);
        }
        var result = await WorkspacePowerShellBatch.RunAsync(lease, Dispatch,
        [
            $"if ((Get-Content seed) -ne 'ready') {{ throw 'incomplete fork' }}\n$env:{mark} = 'set'\nAdd-Content steps $PID\nWrite-Output 'ack 99'",
            "if ((Get-Content gate) -ne '1') { throw 'missing first checkpoint' }\nAdd-Content steps $PID",
            "if ((Get-Content gate) -ne '2') { throw 'missing second checkpoint' }\nAdd-Content steps $PID\n[Console]::Error.WriteLine('中文')"
        ], (step, token) =>
        {
            checks.Equal(checkpoints.Count + 1, step, "ordered checkpoint");
            var id = lease.Checkpoint(token);
            var published = branch.Publish(lease, expected, token);
            checks.Check(published.Published && published.WorkspaceUpdateError == null && published.Head == id && id != expected,
                "publish the completed step before acknowledging");
            checkpoints.Add(expected = id);
            File.WriteAllText(Path.Combine(lease.Root, "gate"), step.ToString());
            return Task.CompletedTask;
        });
        checks.Check(result.Success && result.ExitCode == 0 && result.Content.Contains("ack 99") && result.Content.Contains("中文"),
            "command streams stay separate from the control channel " + result.Content);
        checks.Check(dispatches == 1 && starts.Count == 1 && checkpoints.Distinct().Count() == 3, "one process and three published generations");

        var verify = branch.Fork("verify", deferred: true);
        try
        {
            var clean = new ProductionToolDispatcher(verify.Root);
            var next = await WorkspacePowerShellBatch.RunAsync(verify, clean.DispatchAsync,
                [$"if ($env:{mark}) {{ throw 'environment leaked' }}"], (_, _) => Task.CompletedTask);
            checks.Check(next.Success && next.ExitCode == 0, "a fresh lease starts with a fresh process environment");
            var lines = File.ReadAllLines(Path.Combine(verify.Root, "steps"));
            checks.Check(lines.SequenceEqual(Enumerable.Repeat(starts.Single().ToString(), 3)), "independent fork contains all three writes from the audited PID");
            var wrongRoot = await WorkspacePowerShellBatch.RunAsync(verify, dispatcher.DispatchAsync,
                ["throw 'must not start'"], (_, _) => throw new CheckFailed("unexpected checkpoint"));
            checks.Check(!wrongRoot.Success && starts.Count == 1, "existing directory policy rejects an unrelated lease before launch");
            await checks.ThrowsAsync<ObjectDisposedException>(() => WorkspacePowerShellBatch.RunAsync(verify,
                clean.DispatchAsync, ["Write-Output first", "Set-Content leaked 1"], async (_, token) =>
                {
                    await checks.ThrowsAsync<InvalidOperationException>(() => WorkspacePowerShellBatch.RunAsync(verify,
                        clean.DispatchAsync, ["Set-Content leaked 2"], (_, _) => Task.CompletedTask, token),
                        "concurrent batches must not share a working directory");
                    verify.Dispose();
                }), "lease lost during a callback prevents the next step");
            checks.Check(!File.Exists(Path.Combine(verify.Root, "leaked")), "a retired lease never resumes the previous writer");
        }
        finally
        {
            verify.Dispose();
            using var reopened = branch.Resume("verify");
            reopened.Destroy();
        }
    }

    private static async Task InterruptAsync(Checks checks, WorkspaceBranch.Lease lease, ProductionToolDispatcher dispatcher)
    {
        const string forbidden = "Set-Content forbidden 'ran'";
        var done = 0;
        Task Complete(int step, CancellationToken ct) { done++; return Task.CompletedTask; }
        var suspended = await WorkspacePowerShellBatch.RunAsync(lease, (call, _) =>
            Task.FromResult(new PureToolResult(call.Id, true, "pending") { Suspension = new("approval") { BeforeApproval = true } }),
            [forbidden], Complete);
        checks.Check(!suspended.Success && suspended.Suspension == null && done == 0, "a transient batch cannot be replayed after approval suspension");
        var failed = await WorkspacePowerShellBatch.RunAsync(lease, dispatcher.DispatchAsync,
            ["Write-Output ok", "cmd.exe /d /c exit 7", forbidden], Complete);
        checks.Check(failed.Success && failed.ExitCode == 7 && done == 1, "native exit code survives without checkpointing the failed step");
        var early = await WorkspacePowerShellBatch.RunAsync(lease, dispatcher.DispatchAsync, ["exit 0", forbidden], Complete);
        checks.Check(!early.Success && early.ExitCode == 0 && done == 1, "early exit cannot claim a complete batch");

        var error = new IOException("checkpoint conflict");
        var caught = await checks.CapturesAsync<IOException>(() => WorkspacePowerShellBatch.RunAsync(lease,
            dispatcher.DispatchAsync, ["Write-Output first", forbidden], (_, _) => throw error));
        checks.Check(ReferenceEquals(caught, error), "the caller receives the original checkpoint failure");
        using var cancel = new CancellationTokenSource();
        await checks.ThrowsAsync<OperationCanceledException>(() => WorkspacePowerShellBatch.RunAsync(lease,
            dispatcher.DispatchAsync, ["Write-Output first", forbidden], (_, _) =>
            {
                cancel.Cancel();
                return Task.CompletedTask;
            }, cancel.Token), "cancellation interrupts the waiting shell");

        dispatcher.FumoSettingsProvider = () => new FumoSettings(CommandTimeoutSeconds: 1);
        var timeout = await WorkspacePowerShellBatch.RunAsync(lease, dispatcher.DispatchAsync,
            ["Start-Sleep -Seconds 20", forbidden], Complete);
        checks.Check(!timeout.Success && timeout.Content.Contains("ExitCode: aborted") && done == 1,
            "the dispatcher deadline also stops a batch");
        checks.Check(!File.Exists(Path.Combine(lease.Root, "forbidden")), "no step runs after a failure or cancellation");
    }
}
