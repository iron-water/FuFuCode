#if FUFUREFS_DEFERRED
using System.Collections.Concurrent;
using FuFuReFS.Store;

namespace FuFuCode.Core.Backend;

// A view is usable early only by this process. The durable Ready flag stays false until the store has
// flushed its complete binding. Another process cannot accidentally adopt a partly materialized tree.
internal sealed class DeferredRefsFork(Workspace workspace, WorkspaceRecord record, CancellationTokenSource lifetime)
{
    private static readonly ConcurrentDictionary<string, DeferredRefsFork> Active = new(WorkspaceFiles.Comparer);
    private readonly TaskCompletionSource<Exception?> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Workspace fork = workspace;

    internal static bool IsLocal(string root) => Active.ContainsKey(root);
    internal static bool CanOpen(string root) => Active.TryGetValue(root, out var state) && !state.finished.Task.IsCompleted;

    internal static void Begin(SnapshotStore store, GenerationId id, WorkspaceRecord record, CancellationToken ct)
    {
        var root = record.Identity.ViewRoot;
        var lifetime = new CancellationTokenSource();
        try
        {
            // After handoff this is a persistent session view. Cancelling the request that created it
            // must not strand an incomplete tree when the caller closes its window or ends a round.
            Workspace workspace;
            using (ct.Register(static state => ((CancellationTokenSource)state!).Cancel(), lifetime))
                workspace = store.ForkDeferred(id, root, new() { InitialPaths = [".fumo", ".gitignore", "AGENTS.md"] }, lifetime.Token);
            if (lifetime.IsCancellationRequested)
            {
                workspace.Destroy();
                ct.ThrowIfCancellationRequested();
            }
            var state = new DeferredRefsFork(workspace, record, lifetime);
            if (!Active.TryAdd(root, state))
            {
                workspace.Destroy();
                throw new IOException("工作区已有后台物化任务。");
            }
            _ = state.Complete();
        }
        catch { lifetime.Dispose(); throw; }
    }

    private async Task Complete()
    {
        try
        {
            await fork.WaitForReadyAsync().ConfigureAwait(false);
            fork.Dispose();
            WorkspaceFiles.Save(WorkspaceService.Metadata(fork.Root), record with { Ready = true });
            finished.TrySetResult(null);
            Active.TryRemove(fork.Root, out _);
        }
        catch (Exception e)
        {
            fork.Dispose();
            // Keep the failed registration until explicit disposal. Shell and checkpoint calls must fail closed.
            finished.TrySetResult(e);
        }
        finally { lock (lifetime) lifetime.Dispose(); }
    }

    private void Stop()
    {
        lock (lifetime)
            if (!finished.Task.IsCompleted) lifetime.Cancel();
    }

    // Reuse the primitive's single/multi-file path claims. Prioritize every destination before the
    // primitive computes diffs, checks preconditions or opens a file for append. Missing parents may
    // themselves be pending files, so an ambiguous claim falls back to the whole-tree barrier.
    internal static async Task BeforeWrite(string root, IReadOnlyList<ResourceClaim> claims, CancellationToken ct)
    {
        foreach (var claim in claims)
        {
            if (claim.Access != ResourceAccess.Write || !Directory.Exists(Path.GetDirectoryName(claim.Key)))
            {
                await BeforeAccess(root, null, ct).ConfigureAwait(false);
                return;
            }
            await BeforeAccess(root, claim.Key, ct).ConfigureAwait(false);
        }
    }

    internal static async Task BeforeExecution(string root, CancellationToken ct)
    {
        if (!Active.TryGetValue(root, out var state)) return;
        if (!state.finished.Task.IsCompleted)
        {
            try { await state.fork.GetExecutionRootAsync(ct).ConfigureAwait(false); }
            catch (ObjectDisposedException) { /* Completion released the store lease. */ }
        }
        // The durable Ready record must also have succeeded before starting a process.
        await state.RequireReady(ct).ConfigureAwait(false);
    }

    internal static async Task BeforeAccess(string root, string? path, CancellationToken ct)
    {
        if (!Active.TryGetValue(root, out var state)) return;
        if (!string.IsNullOrWhiteSpace(path) && !state.finished.Task.IsCompleted)
        {
            var full = Path.GetFullPath(path, root);
            string rel = Path.GetRelativePath(root, full);
            if (rel != "." && WorkspaceFiles.Within(full, root))
            {
                try
                {
                    await state.fork.EnsureMaterializedAsync(rel, ct).ConfigureAwait(false);
                    // Traversal rules in ancestor directories are part of the tool's read set.
                    for (var dir = Path.GetDirectoryName(rel); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                        await state.fork.EnsureMaterializedAsync(Path.Combine(dir, ".gitignore"), ct).ConfigureAwait(false);
                    return;
                }
                catch (ObjectDisposedException) { /* Completion released the store lease. */ }
            }
        }
        await state.RequireReady(ct).ConfigureAwait(false);
    }

    private async Task RequireReady(CancellationToken ct)
    {
        if (await finished.Task.WaitAsync(ct).ConfigureAwait(false) is { } failure)
            throw new IOException("工作区后台物化失败，已阻止在不完整目录上执行操作。", failure);
    }

    internal static async Task FinishRemoval(string root)
    {
        if (!Active.TryGetValue(root, out var state)) return;
        state.Stop();
        await state.finished.Task.ConfigureAwait(false);
        Active.TryRemove(root, out _);
    }
}
#endif
