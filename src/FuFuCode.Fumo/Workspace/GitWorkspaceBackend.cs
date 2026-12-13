using System.Text;
using FuFuReFS.Store;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 使用 Git 的分离工作树。每个发布目标使用来源仓库下独立的 refs/fumo/publications 引用，不修改用户分支。
/// </summary>
public sealed class GitWorkspaceBackend : IWorkspaceBackend
{
    private GitWorkspaceBackend() { }

    public static GitWorkspaceBackend Shared { get; } = new();

    public string Name => "git";

    public WorkspaceCapability Capabilities =>
        WorkspaceCapability.ExternalHistory | WorkspaceCapability.Links |
        WorkspaceCapability.PublishCompareAndSwap | WorkspaceCapability.PublishOwnNamespace;

    public async ValueTask<WorkspaceHandle> ForkAsync(ForkRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Source is not { Length: > 0 } source)
            throw new ArgumentException("git 后端需要 Source 指向来源仓库。", nameof(request));
        var repository = WorkspaceFiles.Full(source);
        if (!Directory.Exists(repository)) throw new DirectoryNotFoundException(repository);
        var destination = WorkspaceFiles.Full(request.Destination);
        var parent = Path.GetDirectoryName(destination) ?? throw new IOException("目标不能是盘根：" + destination);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        // 已有目标一律拒绝：本后端只创建新目录，绝不接管或覆盖调用方内容。
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("目标已存在，拒绝覆盖：" + destination);
        if (WorkspaceFiles.Within(destination, repository) || WorkspaceFiles.Within(repository, destination))
            throw new IOException("工作区与来源仓库不能重叠。");
        // 目标分支名在创建目录之前就校验，配置错误不会留下半成品工作区。
        if (request.Branch is not null) _ = BranchRef(request.Branch);
        WorkspaceFiles.NoLinks(destination);

        var saved = request.Branch == null ? "" : await Head(repository, BranchRef(request.Branch), cancellationToken);
        var commit = request.Generation is { } generation ? WorkspaceGit.Oid(generation.Value) :
            saved.Length != 0 ? WorkspaceGit.Oid(saved) :
            WorkspaceGit.Oid(await WorkspaceGit.Text(null, repository, ["rev-parse", "--verify", "HEAD^{commit}"], cancellationToken));
        var id = Guid.NewGuid().ToString("N");
        var stage = destination + ".fork-" + id;
        try
        {
            await WorkspaceGit.Run(null, repository, ["worktree", "add", "--detach", "--", stage, commit], cancellationToken);
            if (request.Branch != null && saved.Length == 0)
            {
                var reference = BranchRef(request.Branch);
                try { await WorkspaceGit.Run(null, repository, ["update-ref", reference, commit, new string('0', commit.Length)], cancellationToken); }
                catch (WorkspaceGitException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (await Head(repository, reference, cancellationToken) != commit) throw;
                }
            }
            var git = await WorkspaceGit.Text(null, stage, ["rev-parse", "--absolute-git-dir"], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.Exists(destination)) throw new IOException("目标在创建期间已被占用。");
            await WorkspaceGit.Run(null, repository, ["worktree", "move", "--", stage, destination], default);
            return new GitWorkspaceHandle(this, destination, request.Branch, new GenerationId(commit), repository, git, id);
        }
        catch
        {
            if (File.Exists(Path.Combine(stage, ".git")))
                try { await WorkspaceGit.Run(null, repository, ["worktree", "remove", "--force", "--", stage], default); }
                catch (IOException) { /* Keep the original checkout error. */ }
            throw;
        }
    }

    public async ValueTask<CheckpointResult> CheckpointAsync(WorkspaceHandle workspace, CancellationToken cancellationToken = default)
    {
        var handle = Own(workspace);
        using var lease = await EnterAsync(handle, cancellationToken);
        var commit = await Capture(handle, cancellationToken);
        var names = await WorkspaceGit.Run(null, handle.Root, ["diff", "--no-renames", "--name-only", "-z", handle.Generation.Value, commit, "--"], cancellationToken);
        handle.SetGeneration(new GenerationId(commit));
        return new CheckpointResult(handle.Generation, names.Count(b => b == 0));
    }

    public async ValueTask<PublishResult> PublishAsync(WorkspaceHandle workspace, GenerationId expected,
        CancellationToken cancellationToken = default)
    {
        var handle = Own(workspace);
        using var lease = await EnterAsync(handle, cancellationToken);
        var reference = BranchRef(handle.Branch);
        var wanted = WorkspaceGit.Oid(expected.Value ?? "");
        var head = await Head(handle.Root, reference, cancellationToken);
        // 显式比较：分支头不是调用方声明的旧代就明确失败，不覆盖任何人的发布。
        if (!string.Equals(head, wanted, StringComparison.Ordinal))
            return new PublishResult(false, new GenerationId(head));
        try
        {
            await WorkspaceGit.Run(null, handle.Root, ["update-ref", reference, handle.Generation.Value, wanted], cancellationToken);
        }
        catch (WorkspaceGitException error) when (error.Code is 1 or 128)
        {
            // 并发发布抢先一步：返回当前头，由调用方决定重新分叉或合并。
            var observed = await Head(handle.Root, reference, cancellationToken);
            if (observed == wanted) throw;
            return new PublishResult(false, new GenerationId(observed));
        }
        return new PublishResult(true, handle.Generation);
    }

    public async ValueTask<RestoreResult> RestoreAsync(WorkspaceHandle workspace, GenerationId generation,
        CancellationToken cancellationToken = default)
    {
        var handle = Own(workspace);
        using var lease = await EnterAsync(handle, cancellationToken);
        var target = WorkspaceGit.Oid(generation.Value);
        if (await Head(handle.Root, handle.CheckpointRef(target), cancellationToken) != target)
            await WorkspaceGit.Run(null, handle.Root, ["merge-base", "--is-ancestor", target, handle.Generation.Value], cancellationToken);
        var protective = await Capture(handle, cancellationToken);
        // Seed a private index with the exact protected contents. The checkout index may still describe the original fork.
        var index = Path.Combine(handle.GitDirectory, "restore-" + Guid.NewGuid().ToString("N") + ".index");
        try
        {
            await WorkspaceGit.Run(null, handle.Root, ["read-tree", protective], cancellationToken, index);
            await WorkspaceGit.Run(null, handle.Root, ["update-index", "--refresh"], cancellationToken, index);
            await WorkspaceGit.Run(null, handle.Root, ["read-tree", "-m", "-u", protective, target], cancellationToken, index);
        }
        finally { File.Delete(index); File.Delete(index + ".lock"); }
        handle.SetGeneration(generation);
        return new RestoreResult(generation, new GenerationId(protective));
    }

    public async ValueTask DestroyAsync(WorkspaceHandle workspace, CancellationToken cancellationToken = default)
    {
        var handle = Own(workspace, allowDestroyed: true);
        if (handle.Destroyed) return;
        using var lease = await EnterAsync(handle, cancellationToken);
        await WorkspaceGit.Run(null, handle.Repository, ["worktree", "remove", "--force", "--", handle.Root], cancellationToken);
        handle.MarkDestroyed();
        await handle.DisposeAsync();
    }

    private static async Task<FileStream> EnterAsync(GitWorkspaceHandle handle, CancellationToken ct)
    {
        handle.ThrowIfUnusable();
        WorkspaceFiles.NoLinks(handle.Root);
        WorkspaceFiles.NoLinks(handle.GitDirectory);
        var live = await WorkspaceGit.Text(null, handle.Root, ["rev-parse", "--absolute-git-dir"], ct);
        if (!WorkspaceFiles.Comparer.Equals(live, handle.GitDirectory)) throw new IOException("工作树身份已变化。");
        // Keep the lease outside the per-worktree directory, which Git removes on destroy.
        var lease = await WorkspaceFiles.LockAsync(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(handle.GitDirectory))!,
            "fumo-locks", WorkspaceFiles.Hash(handle.GitDirectory) + ".lock"), ct);
        try { handle.ThrowIfUnusable(); return lease; }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>每个保留的提交有独立引用，回退后仍可通过保护检查点撤销。</summary>
    private static async Task<string> Capture(GitWorkspaceHandle handle, CancellationToken ct)
    {
        var root = handle.Root;
        var index = Path.Combine(handle.GitDirectory, "fumo-" + Guid.NewGuid().ToString("N") + ".index");
        try
        {
            await WorkspaceGit.Run(null, root, ["read-tree", handle.Generation.Value], ct, index);
            await WorkspaceGit.Run(null, root, ["add", "--all", "--", ":/"], ct, index);
            // 嵌套仓库或 gitlink 会得到不完整的检查点，直接拒绝而不是保存半个树。
            var modes = await WorkspaceGit.Run(null, root, ["ls-files", "--format=%(objectmode)"], ct, index);
            if (Encoding.UTF8.GetString(modes).Contains("160000", StringComparison.Ordinal))
                throw new NotSupportedException("工作区含嵌套 Git 仓库，不能建立完整检查点。");
            var tree = Encoding.UTF8.GetString(await WorkspaceGit.Run(null, root, ["write-tree"], ct, index)).Trim();
            var arguments = new List<string> { "commit-tree", tree };
            if (handle.Generation.Value is { Length: > 0 } parent) { arguments.Add("-p"); arguments.Add(parent); }
            arguments.Add("-m");
            arguments.Add("FUMO workspace checkpoint");
            var commit = WorkspaceGit.Oid(Encoding.UTF8.GetString(await WorkspaceGit.Run(null, root, arguments, ct)).Trim());
            await WorkspaceGit.Run(null, root, ["update-ref", handle.CheckpointRef(commit), commit], ct);
            return commit;
        }
        finally { File.Delete(index); File.Delete(index + ".lock"); }
    }

    private static async Task<string> Head(string root, string reference, CancellationToken ct) =>
        Encoding.UTF8.GetString(await WorkspaceGit.Run(null, root, ["rev-parse", "--quiet", "--verify", reference + "^{commit}"], ct,
            missingOk: true)).Trim();

    /// <summary>发布只写入受管引用，用户分支保持不变。</summary>
    private static string BranchRef(string? branch)
    {
        if (branch is not { Length: > 0 })
            throw new NotSupportedException("git 后端需要显式目标分支；分叉时通过 ForkRequest.Branch 指定，否则不发布。");
        if (branch.StartsWith("refs/", StringComparison.Ordinal) || branch.StartsWith('-') || branch.StartsWith('/') ||
            branch.EndsWith('/') || branch.EndsWith(".", StringComparison.Ordinal) || branch.Contains("..") || branch.Contains("//") ||
            branch.Contains(".lock") || branch.Any(c => char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\'))
            throw new ArgumentException("目标分支名不合法：" + branch, nameof(branch));
        return "refs/fumo/publications/" + WorkspaceFiles.Hash(branch);
    }

    private GitWorkspaceHandle Own(WorkspaceHandle workspace, bool allowDestroyed = false)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace is not GitWorkspaceHandle handle || !ReferenceEquals(handle.Backend, this))
            throw new ArgumentException("该句柄不是 git 后端创建的。", nameof(workspace));
        if (!allowDestroyed) handle.ThrowIfUnusable();
        return handle;
    }
}

/// <summary>git 后端的工作区句柄：没有库租约，释放只让句柄失效，删除只经销毁动作。</summary>
internal sealed class GitWorkspaceHandle(GitWorkspaceBackend backend, string root, string? branch, GenerationId generation,
    string repository, string gitDirectory, string id)
    : WorkspaceHandle(root, branch, generation)
{
    private bool disposed;

    internal GitWorkspaceBackend Backend { get; } = backend;
    internal string Repository { get; } = repository;
    internal string GitDirectory { get; } = gitDirectory;
    internal string CheckpointRef(string commit) => "refs/fumo/checkpoints/" + id + "/" + commit;

    internal bool Destroyed { get; private set; }

    internal void SetGeneration(GenerationId value) => Advance(value);
    internal void MarkDestroyed() => Destroyed = true;

    internal void ThrowIfUnusable()
    {
        if (Destroyed || disposed) throw new ObjectDisposedException(nameof(GitWorkspaceHandle), "工作区已销毁或已释放。");
    }

    public override ValueTask DisposeAsync()
    {
        disposed = true;
        return default;
    }
}
