using System.Text;

namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    private sealed record GitTarget(string Project, string GitDir, string Branch, string Commit, string[] Dirty);
    private sealed record ExportBinding(GitTarget Target, string Generation, string? Attempt = null);
    private string ExportFile => Location + ".export.json";
    internal abstract IEnumerable<string> ChangedPaths(string from, string to, CancellationToken ct);

    private static Task<byte[]> UserGit(string project, string[] args, CancellationToken ct) => WorkspaceGit.Run(null,
        project, ["--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false", .. args], ct, userConfig: true);
    private static async Task<GitTarget> Inspect(string project, CancellationToken ct)
    {
        WorkspaceFiles.NoLinks(project);
        WorkspaceFiles.NoLinks(Path.Combine(project, ".git"));
        async Task<string> Read(params string[] args) => Encoding.UTF8.GetString(await UserGit(project, args, ct)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        var top = await Read("rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (!WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(top), project))
            throw new InvalidOperationException("导出目标必须是项目本身的 Git 根目录。");
        var git = WorkspaceFiles.Full(await Read("rev-parse", "--absolute-git-dir").ConfigureAwait(false));
        WorkspaceFiles.NoLinks(git);
        var branch = await Read("symbolic-ref", "--quiet", "HEAD").ConfigureAwait(false);
        if (!branch.StartsWith("refs/heads/", StringComparison.Ordinal)) throw new InvalidOperationException("导出需要本地分支。");
        var commit = WorkspaceGit.Oid(await Read("rev-parse", "--verify", "HEAD^{commit}").ConfigureAwait(false));
        var changes = await Read("status", "--porcelain=v1", "--no-renames", "-z", "--untracked-files=all", "--ignore-submodules=none")
            .ConfigureAwait(false);
        return new(project, git, branch, commit, changes.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(s => s[3..]).ToArray());
    }
    private static GitTarget? TryGitTarget(string source, CancellationToken ct)
    {
        if (!Path.Exists(Path.Combine(source, ".git"))) return null;
        try { return Inspect(source, ct).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // Snapshotting a non-repository, unborn branch or detached HEAD remains useful. Do not
            // retroactively trust a Git target first seen at export time.
            System.Diagnostics.Trace.TraceInformation("未绑定工作区 Git 出口：" + e.Message);
            return null;
        }
    }
    private void BindExport(GitTarget target, string generation, string? attempt = null)
    {
        AddReference("export-" + generation, generation);
        SaveExportRecord(ExportFile, new ExportBinding(target, generation, attempt));
    }
    private static async Task<string> RequireClean(GitTarget expected, CancellationToken ct, string? prepared = null)
    {
        var current = await Inspect(expected.Project, ct).ConfigureAwait(false);
        if (current.Dirty.Length != 0) throw new InvalidOperationException("工作树、暂存区或未跟踪文件不干净，拒绝导出。");
        if ((current.Commit != expected.Commit && current.Commit != prepared) || current.Branch != expected.Branch ||
            !WorkspaceFiles.Comparer.Equals(current.GitDir, expected.GitDir))
            throw new InvalidOperationException("目标仓库、分支或 HEAD 与工作区基线不一致，拒绝导出。");
        return current.Commit;
    }

    /// <summary>Only an explicit host-authorized export may advance a real, clean Git branch.</summary>
    public async Task<string> ExportAsync(string project, string expected, CancellationToken ct = default)
    {
        if (!Branch.StartsWith("team-", StringComparison.Ordinal)) throw new InvalidOperationException("嵌套工作区须先发布到团队根分支。");
        project = WorkspaceFiles.Full(project);
        var guard = Path.Combine(Path.GetDirectoryName(Location)!, "export-" + WorkspaceFiles.Hash(WorkspaceFiles.Key(project)) + ".lock");
        using var writer = await WorkspaceFiles.LockAsync(guard, ct).ConfigureAwait(false);
        if (!File.Exists(ExportFile)) throw new InvalidOperationException("创建工作区时没有可验证的 Git 基线，不能导出。");
        var binding = ReadExportBinding();
        if (!WorkspaceFiles.Comparer.Equals(project, binding.Target.Project)) throw new InvalidOperationException("导出目标与绑定项目不一致。");
        if (expected != Head) throw new InvalidOperationException("团队分支已推进，请重新导出。");
        var pending = ReadExportIntent(binding);
        var actual = await RequireClean(binding.Target, ct, pending?.Commit).ConfigureAwait(false);
        if (pending != null)
        {
            if (actual == pending.Commit)
            {
                await VerifyExportCommit(pending, ct).ConfigureAwait(false);
                binding = CompleteExport(pending);
                // A later publication still needs its own export from the recovered baseline.
                if (binding.Generation == expected) return actual;
            }
            else DiscardUnmergedExport(pending);
        }
        var target = binding.Target;
        if (binding.Generation == expected) throw new InvalidOperationException("没有新的已发布工作区变更。");
        var paths = ChangedPaths(binding.Generation, expected, ct).ToHashSet(WorkspaceFiles.Comparer);
        if (paths.Overlaps(target.Dirty)) throw new InvalidOperationException("导出路径含有最初分叉时未提交的用户编辑，拒绝夹带。");
        foreach (var path in paths)
        {
            if (Path.IsPathRooted(path) || path.Contains('\\') || path.Contains(':') || path.Split('/').Any(p =>
                p is "" or "." or ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("无效导出路径。" );
            WorkspaceFiles.NoLinks(Path.Combine(project, path));
        }
        // Snapshot stores also contain ignored build products. Consult the *destination's* current
        // ignore rules (including .git/info/exclude), not just rules supplied by the member.
        if (paths.Count > 0)
        {
            var ignored = await WorkspaceGit.Run(null, project,
                ["--no-optional-locks", "-c", "core.fsmonitor=false", "check-ignore", "-z", "--stdin"], ct,
                input: Encoding.UTF8.GetBytes(string.Join('\0', paths) + '\0'), userConfig: true, missingOk: true).ConfigureAwait(false);
            paths.ExceptWith(Encoding.UTF8.GetString(ignored).Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        if (paths.Count == 0) throw new InvalidOperationException("没有可导出的文件变更。");
        var intent = BeginExport(binding, expected);
        var index = ExportIndex(intent);
        using var snapshot = Create(ExportView(intent), expected, false, ct);
        string tree, commit;
        try
        {
            // Use only the sealed generation and a separate index. Never stage the user's working tree.
            foreach (var path in paths) WorkspaceFiles.NoLinks(Path.Combine(snapshot.Root, path));
            Task<byte[]> Stage(string[] args, byte[]? input = null) => WorkspaceGit.Run(target.GitDir, snapshot.Root,
                ["--no-replace-objects", "-c", "core.fsmonitor=false", "--literal-pathspecs", .. args], ct, index, input, userConfig: true);
            await Stage(["read-tree", WorkspaceGit.Oid(target.Commit)]).ConfigureAwait(false);
            await Stage(["add", "--all", "--pathspec-from-file=-", "--pathspec-file-nul"],
                Encoding.UTF8.GetBytes(string.Join('\0', paths) + '\0')).ConfigureAwait(false);
            var staged = Encoding.UTF8.GetString(await Stage(["diff", "--cached", "--no-renames", "--name-only", "-z", target.Commit, "--"])
                .ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (staged.Length == 0) throw new InvalidOperationException("没有可导出的 Git 变更。");
            if (staged.Any(p => !paths.Contains(p))) throw new InvalidDataException("候选提交超出了已发布的路径集合。");
            tree = WorkspaceGit.Oid(Encoding.UTF8.GetString(await Stage(["write-tree"]).ConfigureAwait(false)).Trim());
            commit = WorkspaceGit.Oid(Encoding.UTF8.GetString(await UserGit(project,
                ["commit-tree", tree, "-p", target.Commit, "-m", "Labmen: export " + expected], ct).ConfigureAwait(false)).Trim());
        }
        finally { RemoveExportScratch(intent, snapshot); }

        // No live view or temporary index crosses the Git/binding crash window. Protect both
        // generations and leave the previous binding authoritative until HEAD is verified.
        intent = intent with { Commit = commit, Tree = tree };
        AddReference("export-" + expected, expected);
        WriteExportIntent(intent);
        await RequireClean(target, ct).ConfigureAwait(false);
        if (Head != expected) throw new InvalidOperationException("团队分支已推进，请重新导出。");
        ct.ThrowIfCancellationRequested();
        // Native fast-forward keeps worktree/index/HEAD together. Do not interrupt this boundary,
        // use a forced checkout, reset, write a live ref by hand or push anything.
        await UserGit(project, ["merge", "--ff-only", "--no-edit", "--no-overwrite-ignore", "--no-autostash", commit], default)
            .ConfigureAwait(false);
        await RequireClean(target with { Commit = commit }, default).ConfigureAwait(false);
        CompleteExport(intent);
        return commit;
    }
}
