#if FUFUREFS_LOGICAL
using FuFuReFS.Store;

namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    // One independent branch and one start reference per member view, both derived from the
    // managed root so a process restart can identify the view without any extra state file.
    private static string LogicalBranchName(string root) => "logical-" + WorkspaceFiles.Hash(WorkspaceFiles.Key(root));
    private static string LogicalBaseName(string root) => "logical-base-" + WorkspaceFiles.Hash(WorkspaceFiles.Key(root));
    // Short-lived source branch that pins one materialized checkpoint for a logical publication.
    private static string LogicalPublishName(string root) => "logical-publish-" + WorkspaceFiles.Hash(WorkspaceFiles.Key(root));

    private static void TryDeleteBranch(SnapshotStore store, string name, GenerationId expected)
    {
        try { store.DeleteBranch(name, expected); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("临时工作区引用延后清理：" + e.Message);
        }
    }

    private sealed partial class StoreBranch
    {
        // Short leases share the shadow layout's exclusive per-member lock file. A concurrent
        // ForkLogical or Resume of the same member fails before touching the logical branch.
        // Windows deletes the lock on close so RetireStorage never sees a stale view file.
        private static FileStream AcquireLogical(string root)
        {
            var path = root + ".lease";
            WorkspaceFiles.NoLinks(path);
            return OperatingSystem.IsWindows()
                ? new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)
                : new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private void DeleteLogicalBranch(string name)
        {
            if (!Store.TryHead(name, out var head)) return;
            if (!Store.DeleteBranch(name, head)) throw new IOException("逻辑工作区分支已改变，未释放。");
        }

        public override bool SupportsLogicalFork => true;

        public override Lease ForkLogical(string memberId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var root = MemberRoot(memberId);
            WorkspaceFiles.NoLinks(root);
            var source = LogicalBranchName(root);
            var baseName = LogicalBaseName(root);
            var lease = AcquireLogical(root);
            LogicalWorkspace? session = null;
            bool sourceCreated = false, baseCreated = false;
            GenerationId baseId = default;
            try
            {
                // A base without a source may be a materialized member whose directory is missing.
                // Never guess that it is stale and overwrite its only durable start reference.
                if (Path.Exists(root) || Store.TryHead(source, out _) || Store.TryHead(baseName, out _))
                    throw new IOException("工作区已存在，或有待恢复的工作区绑定。");
                DeleteLogicalBranch(LogicalPublishName(root));
                baseId = Store.Head(Branch);
                ct.ThrowIfCancellationRequested();
                // Create the start reference first: whenever the source branch exists, both exist.
                Store.CreateBranch(baseName, baseId);
                baseCreated = true;
                ct.ThrowIfCancellationRequested();
                var opened = Store.CreateLogicalWorkspace(source, baseId, ct);
                session = opened;
                sourceCreated = true;
                ct.ThrowIfCancellationRequested();
                var result = new LogicalLease(Store, Branch, root, source, baseName, baseId.Value, lease, opened, null);
                session = null;
                return result;
            }
            catch
            {
                try
                {
                    session?.Dispose();
                    if (sourceCreated && Store.TryHead(source, out var head) && head == baseId)
                        TryDeleteBranch(Store, source, baseId);
                    if (baseCreated && Store.TryHead(baseName, out var start) && start == baseId)
                        TryDeleteBranch(Store, baseName, baseId);
                }
                finally { lease.Dispose(); }
                throw;
            }
        }

        internal override void VerifyRetired()
        {
            // Pure logical views do not leave directories behind. An empty views directory alone
            // is therefore no proof that every member was successfully retired.
            if (Store.ListBranches().Any(b => b.Error != null || b.Name.StartsWith("logical-", StringComparison.Ordinal)))
                throw new IOException("仍有未释放或无法验证的逻辑工作区，保留存储。");
        }

        private Lease? ResumeLogical(string memberId)
        {
            var root = MemberRoot(memberId);
            var source = LogicalBranchName(root);
            var baseName = LogicalBaseName(root);
            if (!Store.TryHead(source, out _) && !Store.TryHead(baseName, out _)) return null;
            var lease = AcquireLogical(root);
            try
            {
                var hasSource = Store.TryHead(source, out var tip);
                if (!Store.TryHead(baseName, out var start))
                    throw new InvalidDataException("逻辑工作区起点引用已丢失。");
                DeleteLogicalBranch(LogicalPublishName(root));
                if (Path.Exists(root))
                {
                    Workspace? opened = null;
                    try { opened = Store.OpenWorkspace(root); }
                    catch (IncompleteForkException) when (hasSource)
                    {
                        if (!Store.DiscardIncompleteFork(root)) throw new IOException("未完成的逻辑物化无法回收。");
                    }
                    // A directory without a binding has unknown ownership. Propagate the open error
                    // and never remove it, even if the last process died in the middle of a fork.
                    if (opened != null)
                    {
                        try
                        {
                            if (hasSource && (opened.Base != tip || !Store.DeleteBranch(source, tip)))
                                throw new InvalidDataException("已物化工作区与逻辑源分支不一致。");
                            return new LogicalLease(Store, Branch, root, source, baseName, start.Value, lease,
                                null, new StoreLease(Store, opened));
                        }
                        catch { opened.Dispose(); throw; }
                    }
                }
                if (!hasSource) throw new InvalidDataException("已物化的工作区目录已丢失。");
                var session = Store.OpenLogicalWorkspace(source);
                return new LogicalLease(Store, Branch, root, source, baseName, start.Value, lease, session, null);
            }
            catch { lease.Dispose(); throw; }
        }
    }

    internal sealed class LogicalLease : Lease
    {
        private readonly SnapshotStore store;
        private readonly string branch;
        private readonly string root;
        private readonly string source;
        private readonly string baseName;
        private string initialBase;
        private readonly FileStream lease;
        private LogicalWorkspace? session;
        private StoreLease? physical;
        private bool disposed;

        internal LogicalLease(SnapshotStore store, string branch, string root, string source, string baseName,
            string initialBase, FileStream lease, LogicalWorkspace? session, StoreLease? physical)
        {
            (this.store, this.branch, this.root, this.source, this.baseName, this.initialBase, this.lease) =
                (store, branch, root, source, baseName, initialBase, lease);
            this.session = session;
            this.physical = physical;
        }

        public override string Root => root;
        // Base reflects the latest published/initial start generation: after materialization it
        // must stay the original start ref until a publication, otherwise Current == Base wrongly
        // reports that no new checkpoint exists while logical edits are unpublished.
        public override string Base => initialBase;
        public override string Current => session is { } logical ? logical.Head.Value : physical!.Current;
        public override bool IsLogical => !disposed && session is not null;
        internal override LogicalWorkspace? Logical => disposed ? null : session;

        private void CheckOpen() => ObjectDisposedException.ThrowIf(disposed || !lease.CanRead, this);

        private void DeleteLogicalBranch(string name)
        {
            if (!store.TryHead(name, out var head)) return;
            if (!store.DeleteBranch(name, head)) throw new IOException("逻辑工作区分支已改变，未释放。");
        }

        public override string Checkpoint(CancellationToken ct = default)
        {
            CheckOpen();
            ct.ThrowIfCancellationRequested();
            return session is { } logical ? logical.Head.Value : physical!.Checkpoint(ct);
        }

        public override Merge RefreshFrom(string newer, CancellationToken ct = default)
        {
            CheckOpen();
            if (physical is { } execution) return execution.RefreshFrom(newer, ct);
            var logical = session!;
            var incoming = new GenerationId(newer);
            var pin = LogicalPublishName(root);
            ct.ThrowIfCancellationRequested();
            store.CreateBranch(pin, incoming);
            try
            {
                var merge = store.MergeBranches(pin, source, logical.Head, ct: ct, expectedSource: incoming);
                if (merge.Published && logical.Refresh() == merge.Head) return new([]);
                if (merge.Plan is { HasConflicts: true } plan) return Map(plan);
                throw new IOException("逻辑工作区已推进，请重新同步。");
            }
            finally { TryDeleteBranch(store, pin, incoming); }
        }

        public override void Destroy()
        {
            CheckOpen();
            Workspace? prepared = null;
            try
            {
                if (session is { } logical)
                {
                    if (logical.ExecutionRoot is not null) prepared = logical.TakeWorkspace();
                    else logical.Dispose();
                }
                DeleteLogicalBranch(source);
                DeleteLogicalBranch(LogicalPublishName(root));
                prepared?.Destroy();
                physical?.Destroy();
                DeleteLogicalBranch(baseName);
            }
            finally
            {
                prepared?.Dispose();
                Dispose();
                // Windows closes with DeleteOnClose. On Unix never unlink a released lock inode:
                // a new owner could already have acquired it. RetireStorage removes idle lock files.
            }
        }

        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            physical?.Dispose();
            session?.Dispose();
            lease.Dispose();
        }

        public override async Task EnsureMaterializedAsync(string path, CancellationToken ct = default)
        {
            CheckOpen();
            if (physical is { } ws) { await ws.EnsureMaterializedAsync(path, ct).ConfigureAwait(false); return; }
            await GetExecutionRootAsync(ct).ConfigureAwait(false);
        }

        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default)
        {
            CheckOpen();
            if (physical is { } ws) return ws.GetExecutionRootAsync(ct);
            ct.ThrowIfCancellationRequested();
            var logical = session!;
            var rootPath = logical.GetExecutionRoot(root, ct);
            var taken = logical.TakeWorkspace();
            session = null;
            physical = new StoreLease(store, taken);
            // Only the logical edit branch is retired. The start reference remains the durable
            // Base marker and keeps the original parent base reachable until Destroy.
            DeleteLogicalBranch(source);
            return new(rootPath);
        }

        internal Publication Publish(string expected, CancellationToken ct)
        {
            CheckOpen();
            ct.ThrowIfCancellationRequested();
            var reviewed = new GenerationId(Current);
            var pin = physical is null ? source : LogicalPublishName(root);
            if (physical != null) store.CreateBranch(pin, reviewed);
            try
            {
                var result = store.MergeBranches(pin, branch, new(expected), ct: ct, expectedSource: reviewed);
                Merge? plan = result.Plan == null ? null : Map(result.Plan);
                string? error = result.WorkspaceUpdateError;
                if (result.Published)
                {
                    // Advance the member's own marker to its reviewed generation, not the merged
                    // destination. An atomic fast-forward never leaves a delete/recreate window.
                    // The destination CAS is final, even if that second update fails.
                    try
                    {
                        var advanced = store.MergeBranches(pin, baseName, new(initialBase), expectedSource: reviewed);
                        if (!advanced.Published || advanced.Head != reviewed)
                            throw new IOException("逻辑工作区发布标记无法快进。");
                        initialBase = reviewed.Value;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                        or InvalidOperationException or NotSupportedException or KeyNotFoundException) { error ??= e.Message; }
                }
                return new(result.Published, result.Head.Value, plan, error);
            }
            finally { if (physical != null) TryDeleteBranch(store, pin, reviewed); }
        }

        private static Merge Map(MergePlan plan) => new(plan.Changes
            .Where(c => c.Strategy == MergeStrategy.Conflict).Select(c => c.RelativePath).ToArray());
    }
}
#endif
