using FuFuCode.Core.Backend;

namespace FuFuCode.Daemon;

/// <summary>Only the host selects the storage root and team identity; clients cannot supply destinations.</summary>
internal static class LabmenWorkspace
{
    internal static WorkspaceBranch Open(string dataRoot, string projectRoot, string teamId, CancellationToken ct = default,
        bool initialize = true, bool storeAvailable = true) =>
        WorkspaceBranch.Open(Path.Combine(Path.GetFullPath(dataRoot), "labmen-workspaces"), projectRoot, teamId,
            ct, initialize, storeAvailable);
}
