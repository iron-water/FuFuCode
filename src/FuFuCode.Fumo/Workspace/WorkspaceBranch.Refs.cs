#if FUFUREFS_STORE
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    // Keep optional Store types out of the factory signature and the daemon's metadata.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WorkspaceBranch OpenStore(string location, string branch, string? source, CancellationToken ct)
    {
        var store = SnapshotStore.Open(location, new()
        {
            PolicyVersion = "labmen-1",
            Policy = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                ? EntryPolicy.Exclude : EntryPolicy.Track
        });
        if (source != null)
        {
            // Only a fresh, exclusively reserved location reaches this path. Do not strand a format
            // marker with no head after cancellation; existing stores are never repaired this way.
            try { store.Initialize(branch, source, ct); }
            catch { WorkspaceFiles.DeleteTree(location); throw; }
        }
        else if (!store.TryHead(branch, out _)) throw new InvalidDataException("团队工作区分支已丢失。");
        return new StoreBranch(store, branch);
    }

    public WarmPool CreateWarmPool() => this is StoreBranch branch ? branch.CreatePool() :
        throw new NotSupportedException("影子 Git 不提供 Store 预热池。");

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IConflictWatch CreateStoreWatch(TimeSpan? rescanInterval)
    {
        var options = new ConflictWatchOptions { Ignore = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase) };
        if (rescanInterval is { } interval) options = options with { RescanInterval = interval };
        return new StoreWatch(ConflictWatch.Open(options));
    }

    private sealed class StoreWatch(ConflictWatch watch) : IConflictWatch
    {
        public void Add(string root, string memberId) => watch.Add(root, memberId);
        public void Remove(string root) => watch.Remove(root);
        public void Resolve(string relativePath) => watch.Resolve(relativePath);
        public void Dispose() => watch.Dispose();
        public WatchPoll Poll(CancellationToken ct)
        {
            var poll = watch.Poll(ct);
            // Pending can gain participants without another fresh conflict for this path. Never
            // publish a raw fallback reason: filesystem exceptions may contain absolute root paths.
            return new(watch.Pending.Select(c => new PathConflict(c.RelativePath,
                c.Changes.Select(x => x.Workspace).Distinct(StringComparer.Ordinal).ToArray())).ToArray(),
                poll.Fallbacks.Select(f => new WatchFallback(f.Workspace, f.Recovered)).ToArray());
        }
    }

    private sealed class StoreBranch(SnapshotStore store, string branch) : WorkspaceBranch(store.Root, branch)
    {
        internal WarmPool CreatePool() => new(store, Branch);
        public override string Backend => CheckpointBackends.Refs;
        public override string Head => store.Head(Branch).Value;
        internal override WorkspaceBranch OpenBranch(string name, string? checkpoint)
        {
            if (checkpoint != null) AddReference(name, checkpoint);
            else if (!store.TryHead(name, out _)) throw new InvalidDataException("嵌套工作区分支已丢失。");
            return new StoreBranch(store, name);
        }

        internal override Lease Create(string root, string generation, bool deferred, CancellationToken ct)
        {
            var id = new GenerationId(generation);
#if FUFUREFS_DEFERRED
            if (deferred)
                return new StoreLease(store, store.ForkDeferred(id, root, new() { InitialPaths = [".gitignore", "AGENTS.md", ".fumo"] }, ct));
#endif
            return new StoreLease(store, store.Fork(id, root, ct));
        }
        public override Lease Resume(string memberId) => new StoreLease(store, store.OpenWorkspace(MemberRoot(memberId)));

        private static Merge Conflicts(MergePlan plan) => new(plan.Changes.Where(c => c.Strategy == MergeStrategy.Conflict)
            .Select(c => c.RelativePath).ToArray());
        public override Merge PlanMerge(string ours, string theirs) => Conflicts(store.PlanMerge(new(ours), new(theirs), new()));
        internal override Publication Advance(Lease member, string expected, CancellationToken ct)
        {
            var result = store.Publish(((StoreLease)member).Workspace, Branch, new(expected), new MergeRules(), ct);
            return new(result.Published, result.Head.Value, result.Plan == null ? null : Conflicts(result.Plan), result.WorkspaceUpdateError);
        }
        internal override bool ValidId(string generation) => Guid.TryParseExact(generation, "N", out var id) && id.ToString("N") == generation;
        internal override void AddReference(string name, string generation)
        {
            if (!store.TryHead(name, out var current)) store.CreateBranch(name, new(generation));
            else if (current.Value != generation) throw new InvalidDataException("工作区引用的版本不匹配。");
        }
        internal override void RemoveReference(string name, string generation)
        {
            if (store.TryHead(name, out _) && !store.DeleteBranch(name, new(generation)))
                throw new IOException("工作区引用已改变，未释放。");
        }
        public override void CollectGarbage(CancellationToken ct = default) => store.CollectGarbage(new() { KeepLast = 32 }, ct);
        internal override IEnumerable<string> ChangedPaths(string from, string to, CancellationToken ct)
        {
            foreach (var change in store.Manifest(new(from)).Compare(store.Manifest(new(to))))
            {
                ct.ThrowIfCancellationRequested();
                if (change.Before?.Kind is not (null or EntryKind.Directory or EntryKind.File) ||
                    change.After?.Kind is not (null or EntryKind.Directory or EntryKind.File))
                    throw new NotSupportedException("导出不支持链接变更：" + change.RelativePath);
                if (change.Before?.Kind == EntryKind.File || change.After?.Kind == EntryKind.File)
                    yield return change.RelativePath.Replace(Path.DirectorySeparatorChar, '/');
            }
        }
    }

    private sealed class StoreLease(SnapshotStore store, Workspace workspace) : Lease
    {
        internal Workspace Workspace { get; } = workspace;
        public override string Root => Workspace.Root;
        public override string Base => Workspace.Base.Value;
        public override string Current => Workspace.Current.Value;
        public override string Checkpoint(CancellationToken ct = default) => Workspace.Checkpoint(ct).Id.Value;
        public override Merge RefreshFrom(string newer, CancellationToken ct = default)
        {
            var target = new GenerationId(newer);
            var common = store.FindMergeBase(Workspace.Current, target, ct);
            if (common == Workspace.Base)
            {
                var result = Workspace.RefreshFrom(target, ct);
                // Refresh seals its own undo before applying. Once the binding is durable the undo is
                // already an ancestor; retain it under the ordinary policy rather than a permanent pin.
                store.Unpin(result.Previous);
                return new(result.Conflicts);
            }

            // A nested fork may have started *after* edits in the parent. RefreshFrom compares against
            // Workspace.Base, not that later fork point. Plan against the DAG instead, on a throwaway
            // branch: a child editing an inherited parent edit is not by itself a conflict.
            Workspace.Checkpoint(ct);
            if (common == target) return new([]);
            var name = "import-" + Guid.NewGuid().ToString("N");
            store.CreateBranch(name, target);
            try
            {
                var merge = store.Publish(Workspace, name, target, new MergeRules(), ct);
                if (!merge.Published)
                    return new(merge.Plan!.Changes.Where(c => c.Strategy == MergeStrategy.Conflict).Select(c => c.RelativePath).ToArray());
                if (Workspace.InspectChanges(ct).Changes.Count != 0) throw new IOException("合并期间上级工作区已改变。");
                var undo = Workspace.Restore(merge.Head, ct);
                store.Unpin(undo.Id);
                return new([]);
            }
            finally { store.DeleteBranch(name, store.Head(name)); }
        }
        public override void Destroy() => Workspace.Destroy();
        public override void Dispose() => Workspace.Dispose();
#if FUFUREFS_DEFERRED
        public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default) => Workspace.EnsureMaterializedAsync(path, ct);
        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default) => Workspace.GetExecutionRootAsync(ct);
#else
        public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return new(Root); }
#endif
    }
}
#endif
