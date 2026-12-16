namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    // A head is already a GC root. Protect it *before* a CAS can displace it, including when a
    // merge produces a new head different from the attested member checkpoint. A lost CAS can
    // only retain an already published tip, never turn the losing draft into a publication.
    private string PublicationRef(string generation) => $"published-{Branch}-{generation}";
    private string RetentionLock => Path.Combine(Location, "publication.lock");
    private string RetainedRoots => Path.Combine(Location, "published-roots");

    public Publication PublishRetained(Lease member, string expected, CancellationToken ct = default)
    {
        // Shadow commits retain both parents through normal Git reachability; Store can reclaim
        // the payload of a reachable revision beyond KeepLast, so it needs independent roots.
        if (Backend != CheckpointBackends.Refs) return Publish(member, expected, ct);
        if (!WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(member.Root), views))
            throw new ArgumentException("Foreign team workspace.", nameof(member));
        using (WorkspaceFiles.LockAsync(RetentionLock, ct).GetAwaiter().GetResult())
        {
            var observed = Head;
            if (expected != observed) return new(false, observed);
            var root = Branch.StartsWith("team-", StringComparison.Ordinal);
            // BindExport already pins its own baseline until the next successful Git export.
            if (!root || !File.Exists(ExportFile) || WorkspaceFiles.Read<ExportBinding>(ExportFile).Generation != expected)
            {
                if (root)
                {
                    // Only index root publications for release. A child branch can contain work
                    // that was never refreshed into its parent, even after a successful root export.
                    WorkspaceFiles.NoLinks(RetainedRoots);
                    Directory.CreateDirectory(RetainedRoots);
                    var marker = Path.Combine(RetainedRoots, expected + ".json");
                    WorkspaceFiles.NoLinks(marker);
                    WorkspaceFiles.Save(marker, expected);
                }
                AddReference(PublicationRef(expected), expected);
            }
        }
        // Do not serialize merge planning, file copies or the provider's own CAS.
        return Publish(member, expected, ct);
    }

    /// <summary>Release only superseded root tips covered by the durable, still-current Git export.</summary>
    public void ReleaseExportedPublications(string exported)
    {
        if (Backend != CheckpointBackends.Refs || !Branch.StartsWith("team-", StringComparison.Ordinal)) return;
        using var guard = WorkspaceFiles.LockAsync(RetentionLock, default).GetAwaiter().GetResult();
        // A later publisher or an incomplete export invalidates this cleanup. Keep everything
        // until a later successful export instead of accidentally unpinning a newer generation.
        if (Head != exported || !File.Exists(ExportFile) ||
            WorkspaceFiles.Read<ExportBinding>(ExportFile).Generation != exported) return;
        WorkspaceFiles.NoLinks(RetainedRoots);
        if (!Directory.Exists(RetainedRoots)) return;
        foreach (var marker in Directory.EnumerateFiles(RetainedRoots, "*.json"))
        {
            var generation = Path.GetFileNameWithoutExtension(marker);
            if (!ValidId(generation) || WorkspaceFiles.Read<string>(marker) != generation)
                throw new InvalidDataException("已发布工作区的保留记录不匹配，拒绝释放。");
            RemoveReference(PublicationRef(generation), generation);
            File.Delete(marker);
        }
    }
}
