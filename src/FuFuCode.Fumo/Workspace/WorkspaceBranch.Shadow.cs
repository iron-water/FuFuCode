using System.Text;

namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    // The object database, refs and temporary indexes belong to this team. A view has NO .git file,
    // worktree registration, alternates or hard links to either the source or another member.
    private sealed class ShadowBranch : WorkspaceBranch
    {
        private string Repository => Path.Combine(Location, "git");
        private static string ReferenceName(string name) => "refs/fumo/branches/" + WorkspaceFiles.Hash(name);
        private static string MemberRef(string root) => "refs/fumo/views/" + WorkspaceFiles.Hash(WorkspaceFiles.Key(root));
        public override string Backend => CheckpointBackends.ShadowGit;
        public override string Head => Resolve(ReferenceName(Branch));
        // Git for Windows limits the spelling of --work-tree even with core.longpaths enabled.
        private ShadowBranch(string location, string branch) : base(location, branch, keyLength: 32) { }

        internal static ShadowBranch OpenShadow(string location, string branch, string? source, CancellationToken ct)
        {
            var ws = new ShadowBranch(location, branch);
            var marker = Path.Combine(location, "shadow-format");
            WorkspaceFiles.NoLinks(ws.Repository);
            if (source == null)
            {
                if (WorkspaceFiles.Read<string>(marker) != "shadow-git/1" || !Directory.Exists(ws.Repository))
                    throw new InvalidDataException("影子 Git 绑定缺失或格式错误。");
                _ = ws.Head;
                return ws;
            }
            Directory.CreateDirectory(location);
            try
            {
                ws.Git(["init", "--quiet", "--template=", "--initial-branch=history"], ct);
                ws.Git(["config", "core.autocrlf", "false"], ct);
                var info = Directory.CreateDirectory(Path.Combine(ws.Repository, "info"));
                File.WriteAllText(Path.Combine(info.FullName, "attributes"), "* -text -filter -ident !eol !working-tree-encoding\n");
                var initial = ws.Capture(source, null, ct);
                ws.Git(["update-ref", ReferenceName(branch), initial, new string('0', initial.Length)], ct);
                WorkspaceFiles.Save(marker, "shadow-git/1");
                return ws;
            }
            catch
            {
                WorkspaceFiles.DeleteTree(location);
                WorkspaceFiles.DeleteTree(location + ".views");
                throw;
            }
        }

        private string Git(string[] args, CancellationToken ct = default, string? index = null, string? root = null,
            bool missingOk = false, string? input = null)
        {
            WorkspaceFiles.NoLinks(Repository);
            var result = WorkspaceGit.Run(Repository, root ?? Location, args, ct, index,
                input == null ? null : Encoding.UTF8.GetBytes(input), missingOk: missingOk).GetAwaiter().GetResult();
            return Encoding.UTF8.GetString(result).TrimEnd('\r', '\n');
        }
        private string Resolve(string name) => WorkspaceGit.Oid(Git(["rev-parse", "--verify", name + "^{commit}"]));
        private string? TryResolve(string name)
        {
            var value = Git(["rev-parse", "-q", "--verify", name + "^{commit}"], missingOk: true);
            return value.Length == 0 ? null : WorkspaceGit.Oid(value);
        }
        private T WithIndex<T>(Func<string, T> use)
        {
            var index = Path.Combine(Location, Guid.NewGuid().ToString("N") + ".index");
            try { return use(index); }
            finally { File.Delete(index); File.Delete(index + ".lock"); }
        }
        private string Commit(string tree, string[] parents, CancellationToken ct) => WorkspaceGit.Oid(Git(
            ["commit-tree", WorkspaceGit.Oid(tree), .. parents.SelectMany(p => new[] { "-p", WorkspaceGit.Oid(p) }), "-m", "FUMO checkpoint"], ct));
        private string Capture(string root, string? parent, CancellationToken ct) => WithIndex(index =>
        {
            WorkspaceFiles.NoLinks(root);
            ShadowLayout.Check(Repository, root, [], ShadowCheckpointLimits.Unlimited, ct).GetAwaiter().GetResult();
            if (parent != null) Git(["read-tree", parent], ct, index, root);
            Git(["add", "--all", "--", ":/"], ct, index, root);
            if (Git(["ls-files", "--format=%(objectmode)"], ct, index, root).Split('\n').Any(m => m is "120000" or "160000"))
                throw new NotSupportedException("影子工作区不能安全地复制链接或嵌套 Git 仓库。");
            return Commit(Git(["write-tree"], ct, index, root), parent == null ? [] : [parent], ct);
        });
        internal override WorkspaceBranch OpenBranch(string name, string? checkpoint)
        {
            if (checkpoint != null) AddReference(name, checkpoint);
            else _ = Resolve(ReferenceName(name));
            return new ShadowBranch(Location, name);
        }
        internal override bool ValidId(string generation) => generation?.Length is 40 or 64 && generation.All(char.IsAsciiHexDigit);
        internal override void AddReference(string name, string generation)
        {
            var id = WorkspaceGit.Oid(generation);
            if (TryResolve(id) != id) throw new KeyNotFoundException("版本不属于此工作区。");
            var reference = ReferenceName(name);
            if (TryResolve(reference) != id) Git(["update-ref", reference, id, new string('0', id.Length)]);
        }
        internal override void RemoveReference(string name, string generation)
        {
            var reference = ReferenceName(name);
            if (TryResolve(reference) != null) Git(["update-ref", "-d", reference, WorkspaceGit.Oid(generation)]);
        }
        public override void CollectGarbage(CancellationToken ct = default) => Git(["gc", "--quiet"], ct);
        internal override IEnumerable<string> ChangedPaths(string from, string to, CancellationToken ct) =>
            Git(["diff", "--no-renames", "--name-only", "-z", WorkspaceGit.Oid(from), WorkspaceGit.Oid(to), "--"], ct)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);

        private static FileStream Acquire(string root)
        {
            WorkspaceFiles.NoLinks(root + ".lease");
            return new(root + ".lease", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        internal override Lease Create(string root, string generation, bool deferred, CancellationToken ct)
        {
            var lease = Acquire(root);
            var stage = Path.Combine(Location, "stage-" + Guid.NewGuid().ToString("N"));
            var reference = MemberRef(root);
            var moved = false;
            try
            {
                if (Path.Exists(root) || TryResolve(reference + "/current") != null) throw new IOException("工作区已存在。");
                Directory.CreateDirectory(stage);
                WithIndex(index =>
                {
                    Git(["read-tree", WorkspaceGit.Oid(generation)], ct, index, stage);
                    return Git(["checkout-index", "--all"], ct, index, stage);
                });
                ct.ThrowIfCancellationRequested();
                Directory.Move(stage, root);
                moved = true;
                Git(["update-ref", "--stdin"], input: $"create {reference}/base {generation}\ncreate {reference}/current {generation}\n");
                return new ShadowLease(this, root, lease, generation, generation);
            }
            catch
            {
                lease.Dispose();
                if (moved) WorkspaceFiles.DeleteTree(root);
                if (Directory.Exists(stage)) WorkspaceFiles.DeleteTree(stage);
                throw;
            }
        }
        public override Lease Resume(string memberId)
        {
            var root = MemberRoot(memberId);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            var lease = Acquire(root);
            var reference = MemberRef(root);
            try { return new ShadowLease(this, root, lease, Resolve(reference + "/base"), Resolve(reference + "/current")); }
            catch { lease.Dispose(); throw; }
        }

        // Three-tree read-tree resolves independent paths, while leaving all same-path conflicts in
        // a disposable index. No checkout or branch is mutated when planning fails.
        private (Merge Plan, string? Tree) Combine(string ours, string theirs, CancellationToken ct) =>
            WithIndex<(Merge, string?)>(index =>
            {
                var ancestor = WorkspaceGit.Oid(Git(["merge-base", WorkspaceGit.Oid(ours), WorkspaceGit.Oid(theirs)], ct));
                Git(["read-tree", "-i", "-m", ancestor, ours, theirs], ct, index);
                var conflicts = Git(["ls-files", "--unmerged", "-z"], ct, index).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line[(line.IndexOf('\t') + 1)..]).Distinct(WorkspaceFiles.Comparer).ToArray();
                return (new(conflicts), conflicts.Length == 0 ? Git(["write-tree"], ct, index) : null);
            });
        public override Merge PlanMerge(string ours, string theirs) => Combine(ours, theirs, default).Plan;
        internal override Publication Advance(Lease member, string expected, CancellationToken ct)
        {
            var view = (ShadowLease)member;
            view.CheckOpen();
            var observed = Head;
            if (observed != expected) return new(false, observed);
            var candidate = view.Current;
            if (view.Base != expected && candidate != expected)
            {
                var (plan, tree) = Combine(candidate, expected, ct);
                if (tree == null) return new(false, expected, plan);
                candidate = Commit(tree, [candidate, expected], ct);
            }
            // Commit the head and its resume record in one native ref transaction, or neither.
            var advance = $"update {ReferenceName(Branch)} {candidate} {expected}\n";
            if (candidate == view.Current) advance += $"update {MemberRef(view.Root)}/base {candidate} {view.Base}\n";
            ct.ThrowIfCancellationRequested();
            try { Git(["update-ref", "--stdin"], input: advance); }
            catch (WorkspaceGitException) when (Head != expected) { return new(false, Head); }
            if (candidate == view.Current) view.Published();
            return new(true, candidate);
        }

        private sealed class ShadowLease(ShadowBranch owner, string root, FileStream lease, string basis, string current) : Lease
        {
            private readonly string reference = MemberRef(root);
            public override string Root { get; } = root;
            public override string Base => basis;
            public override string Current => current;
            internal void Published() => basis = current;
            internal void CheckOpen()
            {
                ObjectDisposedException.ThrowIf(!lease.CanRead, this);
                WorkspaceFiles.NoLinks(Root);
                if (!Directory.Exists(Root)) throw new DirectoryNotFoundException(Root);
            }
            private string Advance(string next)
            {
                owner.Git(["update-ref", reference + "/current", next, current]);
                return current = next;
            }
            public override string Checkpoint(CancellationToken ct = default)
            {
                CheckOpen();
                return Advance(owner.Capture(Root, current, ct));
            }
            public override Merge RefreshFrom(string newer, CancellationToken ct = default)
            {
                Checkpoint(ct);
                var (plan, tree) = owner.Combine(current, newer, ct);
                if (tree == null) return plan;
                var next = owner.Commit(tree, [current, newer], ct);
                owner.WithIndex(index =>
                {
                    owner.Git(["read-tree", current], ct, index, Root);
                    owner.Git(["update-index", "--refresh"], ct, index, Root);
                    ct.ThrowIfCancellationRequested();
                    return owner.Git(["read-tree", "-m", "-u", current, next], default, index, Root);
                });
                Advance(next);
                return plan;
            }
            public override void Destroy()
            {
                var destroyed = false;
                try
                {
                    CheckOpen();
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            WorkspaceFiles.DeleteTree(Root);
                            break;
                        }
                        catch (Exception ex) when (attempt < 5 &&
                            (ex is UnauthorizedAccessException || (ex is IOException and not DirectoryNotFoundException and not FileNotFoundException)) &&
                            Directory.Exists(Root))
                        {
                            Thread.Sleep(25 * (attempt + 1));
                        }
                    }
                    owner.Git(["update-ref", "--stdin"], input: $"delete {reference}/current {current}\ndelete {reference}/base {basis}\n");
                    Dispose();
                    destroyed = true;
                }
                finally
                {
                    if (!destroyed) Dispose();
                }
            }
            public override void Dispose() => lease.Dispose();
            public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default)
            { ct.ThrowIfCancellationRequested(); CheckOpen(); return Task.CompletedTask; }
            public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default)
            { ct.ThrowIfCancellationRequested(); CheckOpen(); return new(Root); }
        }
    }
}
