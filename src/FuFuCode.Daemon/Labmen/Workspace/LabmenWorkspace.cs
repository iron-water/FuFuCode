using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuCode.Daemon;

/// <summary>
/// One branch per team. A nested team shares the store and starts at a member checkpoint.
/// The host supplies all ids. Only generated paths below the private data root are writable here.
/// Disposing a member releases its lease without deleting its files. Destroy explicitly on retirement.
/// </summary>
internal sealed class LabmenWorkspace
{
    private readonly SnapshotStore _store;
    private readonly string _views;
    public string Branch { get; }
    public GenerationId Head => _store.Head(Branch);

    private LabmenWorkspace(SnapshotStore store, string branch)
    {
        _store = store;
        Branch = branch;
        _views = Directory.CreateDirectory(Path.Combine(store.Root + ".views", Key(branch))).FullName;
    }

    private static string Key(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }

    private static bool Within(string path, string root) => Path.GetRelativePath(root, path) is var r &&
        !Path.IsPathRooted(r) && r != ".." && !r.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    public static LabmenWorkspace Open(string dataRoot, string projectRoot, string teamId, CancellationToken ct = default,
        bool initialize = true)
    {
        ct.ThrowIfCancellationRequested();
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        if (initialize && !Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        var projectKey = Key(OperatingSystem.IsWindows() ? source.ToUpperInvariant() : source);
        var parent = Path.Combine(Path.GetFullPath(dataRoot), "labmen-workspaces");
        if (Within(parent, source) || Within(source, parent))
            throw new IOException("Labmen storage and the source tree must be disjoint.");
        var branch = "team-" + Key(teamId);
        var location = Path.Combine(parent, Key(projectKey + branch));
        if (!initialize && !File.Exists(Path.Combine(location, "format")))
            throw new InvalidDataException("团队工作区存储已丢失，拒绝从当前项目重新建立基线。");
        var store = SnapshotStore.Open(location, new StoreOptions
        {
            PolicyVersion = "labmen-1",
            Policy = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                ? EntryPolicy.Exclude : EntryPolicy.Track
        });
        if (!store.TryHead(branch, out _))
        {
            if (!initialize) throw new InvalidDataException("团队工作区分支已丢失。");
            try { store.Initialize(branch, source, ct); }
            catch (IOException) when (store.TryHead(branch, out _)) { /* Another first fork won. */ }
        }
        return new(store, branch);
    }

    public LabmenWorkspace Child(string teamId, GenerationId checkpoint)
    {
        var branch = "child-" + Key(Branch + Key(teamId));
        if (!_store.TryHead(branch, out _)) _store.CreateBranch(branch, checkpoint);
        return new(_store, branch);
    }

    public LabmenWorkspace OpenChild(string id)
    {
        var branch = "child-" + Key(Branch + Key(id));
        if (!_store.TryHead(branch, out _))
            throw new InvalidDataException("嵌套工作区分支已丢失。");
        return new(_store, branch);
    }

    public static LabmenWorkspace? TryOpenExisting(string dataRoot, string projectRoot, string teamId)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var projectKey = Key(OperatingSystem.IsWindows() ? source.ToUpperInvariant() : source);
        var branch = "team-" + Key(teamId);
        var location = Path.Combine(Path.GetFullPath(dataRoot), "labmen-workspaces", Key(projectKey + branch));
        if (!File.Exists(Path.Combine(location, "format"))) return null;
        var store = SnapshotStore.Open(location, new StoreOptions
        {
            PolicyVersion = "labmen-1",
            Policy = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                ? EntryPolicy.Exclude : EntryPolicy.Track
        });
        return store.TryHead(branch, out _) ? new LabmenWorkspace(store, branch) : null;
    }

    public string MemberRoot(string memberId) => Path.Combine(_views, Key(memberId));

    /// <summary>Deferred consumers must call EnsureMaterializedAsync for reads and GetExecutionRootAsync for processes.</summary>
    public Workspace Fork(string memberId, bool deferred = false, CancellationToken ct = default)
    {
        var root = MemberRoot(memberId);
        return deferred
            ? _store.ForkDeferred(Branch, root, new() { InitialPaths = [".gitignore", "AGENTS.md", ".fumo"] }, ct)
            : _store.Fork(Branch, root, ct);
    }

    public Workspace Resume(string memberId) => _store.OpenWorkspace(MemberRoot(memberId));
    public WarmPool CreateWarmPool() => new(_store, Branch);

    /// <summary>The host serializes polls and resolves paths after the participants reconcile their edits.</summary>
    public ConflictWatch Watch(IEnumerable<string> memberIds, CancellationToken ct = default)
    {
        var watch = ConflictWatch.Open(new() { Ignore = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase) });
        try
        {
            foreach (var memberId in memberIds) watch.Add(MemberRoot(memberId), memberId);
            watch.Poll(ct);
            return watch;
        }
        catch { watch.Dispose(); throw; }
    }

    /// <summary>Use the observed head on explicit retries. A stale expected head never advances the branch.</summary>
    public PublishResult Publish(Workspace member, GenerationId expected, CancellationToken ct = default)
    {
        if (!Within(member.Root, _views)) throw new ArgumentException("Foreign team workspace.", nameof(member));
        // Supplying merge rules is essential: after a competing publish, retrying with only
        // the new expected head would otherwise replace the winner's tree with ours.
        return _store.Publish(member, Branch, expected, new MergeRules(), ct);
    }

    public MergePlan PlanMerge(GenerationId ours, GenerationId theirs) => _store.PlanMerge(ours, theirs, new MergeRules());

    // Store.Pin is a set, not a reference count. Independent branch roots let two board entries
    // and a restore checkpoint protect the same generation without releasing each other's pins.
    private string Reference(string entryId, GenerationId generation) => $"board-{Branch}-{Key(entryId)}-{generation.Value}";

    public void PinReference(string entryId, GenerationId generation)
    {
        var name = Reference(entryId, generation);
        if (!_store.TryHead(name, out _)) _store.CreateBranch(name, generation);
    }

    public bool TryPinReference(string entryId, string generationValue)
    {
        if (string.IsNullOrWhiteSpace(generationValue)) return false;
        try
        {
            var gen = new GenerationId(generationValue);
            PinReference(entryId, gen);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidDataException or IOException)
        {
            return false;
        }
    }

    public void ReleaseReference(string entryId, GenerationId generation)
    {
        var name = Reference(entryId, generation);
        if (_store.TryHead(name, out _)) _store.DeleteBranch(name, generation);
    }

    public GcReport CollectGarbage(GcOptions? options = null, CancellationToken ct = default) => _store.CollectGarbage(options, ct);
}
