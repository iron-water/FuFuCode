using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    // Separate from .export.json: publication retention must never interpret a proposed generation
    // as exported. The first record reserves private scratch names; only the second permits a merge.
    private sealed record ExportIntent(string Branch, string Attempt, ExportBinding Previous, string Generation,
        string? Commit = null, string? Tree = null);
    private sealed record ExportJournal(ExportIntent Intent, string Checksum);
    private string ExportIntentFile => Path.Combine(Location, "export-intent.json");
    private static string ExportMember(ExportIntent intent) => "export-" + intent.Attempt;
    private string ExportIndex(ExportIntent intent) => Path.Combine(Location, ExportMember(intent) + ".index");

    // Git for Windows still caps --work-tree during setup. Do not append two 64-character
    // Store member keys to this path. Shadow uses shorter keys and needs its native view refs.
    private string ExportView(ExportIntent intent) => Backend == CheckpointBackends.Refs
        ? Path.Combine(Location + ".views", ExportMember(intent)) : MemberRoot(ExportMember(intent));
    private Lease? ResumeExportView(ExportIntent intent)
    {
        var view = ExportView(intent);
        WorkspaceFiles.NoLinks(view);
        if (!Directory.Exists(view)) return null;
#if FUFUREFS_STORE
        if (Backend == CheckpointBackends.Refs) return ResumeStoreExportView(view);
#endif
        return Resume(ExportMember(intent));
    }
#if FUFUREFS_STORE
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Lease ResumeStoreExportView(string view)
    {
        // Only reopen and destroy the existing owned view; never capture or initialize a tree.
        var store = FuFuReFS.Store.SnapshotStore.Open(Location);
        return new StoreLease(store, store.OpenWorkspace(view));
    }
#endif

    private static void SaveExportRecord<T>(string path, T value)
    {
        WorkspaceFiles.NoLinks(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, value, WorkspaceFiles.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch { File.Delete(temp); throw; }
    }

    private static bool IsAttempt(string id) => Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id;
    private static bool IsOid(string? id) => id?.Length is 40 or 64 && id.All(char.IsAsciiHexDigit);
    private bool ValidBinding(ExportBinding binding) => binding?.Target is { Dirty: not null } target &&
        !string.IsNullOrEmpty(target.Project) && !string.IsNullOrEmpty(target.GitDir) &&
        target.Branch?.StartsWith("refs/heads/", StringComparison.Ordinal) == true && ValidId(binding.Generation) &&
        IsOid(target.Commit) && (binding.Attempt == null || IsAttempt(binding.Attempt));
    private ExportBinding ReadExportBinding()
    {
        var binding = WorkspaceFiles.Read<ExportBinding>(ExportFile);
        return ValidBinding(binding) ? binding : throw new InvalidDataException("Git 导出基线无效。");
    }

    private static bool Matches(ExportBinding a, ExportBinding b) => a.Generation == b.Generation && a.Attempt == b.Attempt &&
        a.Target.Project == b.Target.Project && a.Target.GitDir == b.Target.GitDir && a.Target.Branch == b.Target.Branch &&
        a.Target.Commit == b.Target.Commit && a.Target.Dirty.SequenceEqual(b.Target.Dirty);
    private static ExportBinding NextBinding(ExportIntent intent) => new(intent.Previous.Target with
        { Commit = intent.Commit ?? throw new InvalidDataException("Git 导出未就绪。") }, intent.Generation, intent.Attempt);

    private static bool ValidCandidate(ExportIntent intent)
    {
        if (intent.Commit == null) return intent.Tree == null;
        var parent = intent.Previous.Target.Commit;
        return IsOid(intent.Commit) && IsOid(intent.Tree) && intent.Commit != parent &&
            intent.Commit.Length == parent.Length && intent.Tree?.Length == parent.Length;
    }
    private static string Checksum(ExportIntent intent) => WorkspaceFiles.Hash(JsonSerializer.Serialize(intent, WorkspaceFiles.Json));
    private void WriteExportIntent(ExportIntent intent) => SaveExportRecord(ExportIntentFile, new ExportJournal(intent, Checksum(intent)));
    private ExportIntent? ReadExportIntent(ExportBinding binding)
    {
        WorkspaceFiles.NoLinks(ExportIntentFile);
        if (!Path.Exists(ExportIntentFile)) return null;
        var journal = WorkspaceFiles.Read<ExportJournal>(ExportIntentFile);
        var intent = journal.Intent;
        if (intent == null || journal.Checksum != Checksum(intent) || intent.Branch != Branch || !IsAttempt(intent.Attempt) ||
            !ValidBinding(intent.Previous) || !ValidId(intent.Generation) || intent.Generation == intent.Previous.Generation ||
            !ValidCandidate(intent) ||
            (!Matches(binding, intent.Previous) && (intent.Commit == null || !Matches(binding, NextBinding(intent)))))
            throw new InvalidDataException("Git 导出意图与工作区或基线不一致，保留现场。");
        return intent;
    }

    private ExportIntent BeginExport(ExportBinding binding, string generation)
    {
        var intent = new ExportIntent(Branch, Guid.NewGuid().ToString("N"), binding, generation);
        var view = ExportView(intent);
        var index = ExportIndex(intent);
        foreach (var path in new[] { view, view + ".lease", index, index + ".lock" })
        {
            WorkspaceFiles.NoLinks(path);
            if (Path.Exists(path)) throw new IOException("导出临时路径已被占用。");
        }
        WriteExportIntent(intent);
        return intent;
    }

    private void RemoveExportScratch(ExportIntent intent, Lease? snapshot)
    {
        // Never scan for lookalike names. Reopen through the backend's lease, identity and refs
        // rather than recursively deleting a directory named in a recovery file.
        if (snapshot != null)
        {
            if (snapshot.Base != intent.Generation || snapshot.Current != intent.Generation)
                throw new InvalidDataException("导出临时视图已改变，拒绝删除。");
            snapshot.Destroy();
        }
        var index = ExportIndex(intent);
        WorkspaceFiles.NoLinks(index);
        WorkspaceFiles.NoLinks(index + ".lock");
        File.Delete(index);
        File.Delete(index + ".lock");
    }

    private void DiscardUnmergedExport(ExportIntent intent)
    {
        // The exact previous binding and clean old HEAD were checked by the caller. Rebuild from
        // the sealed generation under today's ignore rules, never fast-forward to an orphan OID.
        if (intent.Commit == null)
        {
            using var snapshot = ResumeExportView(intent);
            RemoveExportScratch(intent, snapshot);
        }
        RemoveReference("export-" + intent.Generation, intent.Generation);
        File.Delete(ExportIntentFile);
    }

    private static async Task VerifyExportCommit(ExportIntent intent, CancellationToken ct)
    {
        var target = intent.Previous.Target;
        var raw = await UserGit(target.Project, ["cat-file", "commit", intent.Commit!], ct).ConfigureAwait(false);
        // commit-tree wrote a single parent. Neither an arbitrary direct descendant nor a commit
        // with a familiar subject is evidence that the fast-forward actually happened.
        if (!Encoding.UTF8.GetString(raw).StartsWith($"tree {intent.Tree}\nparent {target.Commit}\nauthor ", StringComparison.Ordinal))
            throw new InvalidDataException("Git 导出提交与预写的树或父提交不匹配。");
    }

    private ExportBinding CompleteExport(ExportIntent intent)
    {
        var next = NextBinding(intent);
        var current = ReadExportBinding();
        if (Matches(current, intent.Previous)) BindExport(next.Target, next.Generation, next.Attempt);
        else if (!Matches(current, next)) throw new InvalidDataException("导出期间 Git 基线已改变，保留现场。");
        // Also safe after a crash between the binding replacement and either cleanup operation.
        RemoveReference("export-" + intent.Previous.Generation, intent.Previous.Generation);
        File.Delete(ExportIntentFile);
        return next;
    }
}
