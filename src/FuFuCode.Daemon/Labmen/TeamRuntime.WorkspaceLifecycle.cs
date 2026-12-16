using System.Diagnostics;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static IEnumerable<TeamMember> ForkOwners(TeamSnapshot team) => team.Members.Where(m =>
        m.Workspace == "fork" && m.Identity is { } identity && identity.TeamId == team.Id && identity.MemberId == m.Id &&
        !string.IsNullOrWhiteSpace(m.ForkKey) && !string.IsNullOrWhiteSpace(m.Project));

    private void PinBoardRefs(TeamSnapshot team, BoardEntry entry)
    {
        if (entry.Refs is not { Length: > 0 } refs) return;
        try
        {
            // Nested generations live in the same object store. Pin once at its root, not once per view.
            foreach (var owner in ForkOwners(team).DistinctBy(m => m.Project))
            {
                var root = LabmenWorkspace.Open(_services.Manager.Layout.Root, owner.Project!, team.Id, _shutdown.Token, initialize: false);
                foreach (var id in refs.Distinct(StringComparer.Ordinal)) root.TryPinReference(entry.Id, id);
            }
        }
        catch { ReleaseBoardRefs(team, entry); throw; }
    }

    private void ReleaseBoardRefs(TeamSnapshot team, BoardEntry entry)
    {
        if (entry.Refs is not { Length: > 0 } refs) return;
        // Include older, branch-scoped pins written before the host deduplicated by object store.
        foreach (var owner in ForkOwners(team).DistinctBy(m => (m.Project, m.ForkBranch)))
        {
            try
            {
                var workspace = OpenFork(owner, default);
                foreach (var id in refs.Distinct(StringComparer.Ordinal)) workspace.ReleaseReference(entry.Id, id);
            }
            catch (Exception error) { Trace.TraceWarning($"未能释放黑板引用 {entry.Id}：{error.Message}"); }
        }
    }

    private readonly Lock _workspaceQueue = new();
    private Task _workspaceCollection = Task.CompletedTask;
    private void EnqueueWorkspaceCleanup(Action work)
    {
        lock (_workspaceQueue)
        {
            var previous = _workspaceCollection;
            _workspaceCollection = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try { work(); }
                catch (Exception error) { Trace.TraceWarning("团队工作区回收延后：" + error.Message); }
            });
        }
    }
    private void DrainWorkspaceCollection()
    {
        Task pending;
        lock (_workspaceQueue) pending = _workspaceCollection;
        pending.GetAwaiter().GetResult();
    }
    private void TryDestroyFork(TeamMember member) => EnqueueWorkspaceCleanup(() => DestroyFork(member));
    private void DestroyFork(TeamMember member)
    {
        if (member.Workspace != "fork") return; // Never destroy a shared child's inherited binding.
        var workspace = OpenFork(member, default);
        using var fork = workspace.Resume(member.ForkKey!);
        fork.Destroy();
        NoteLogical(member.Id, false);
        if (!string.IsNullOrEmpty(member.ForkBranch)) workspace.RetireChild();
    }

    // A terminal turn is not a deletion: leave restartable member bindings and published versions intact.
    // Only explicit retirement may destroy member views, in dependency order, off the journal lock.
    private void QueueWorkspaceCollection(TeamSnapshot team, bool retire = false)
    {
        var owners = ForkOwners(team).ToArray();
        if (owners.Length == 0) return;
        EnqueueWorkspaceCleanup(() =>
        {
            // Delete has already removed the durable team. Let the single-reader monitor finish
            // any in-flight scan and dispose its subscriptions before deleting the view roots.
            if (retire) SyncConflictWatchAsync(team.Id).GetAwaiter().GetResult();
            var superseded = team.Board.SelectMany(e => e.Supersedes ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in team.Board.Where(e => retire || superseded.Contains(e.Id))) ReleaseBoardRefs(team, entry);
            if (retire)
            {
                foreach (var member in owners.OrderByDescending(m => m.ForkBranch?.Length ?? 0))
                {
                    try { DestroyFork(member); }
                    catch (Exception error) { Trace.TraceWarning($"保留无法回收的工作区 {member.Id}：{error.Message}"); }
                }
            }
            foreach (var member in owners.DistinctBy(m => m.Project))
            {
                var root = LabmenWorkspace.Open(_services.Manager.Layout.Root, member.Project!, team.Id, initialize: false);
                if (retire) root.RetireStorage();
                else root.CollectGarbage();
            }
        });
    }

    private async Task<TeamResult> ExportAsync(TeamSnapshot team, string? memberId, string? actor, CancellationToken token)
    {
        if (actor != null) throw new UnauthorizedAccessException("导出到真实 Git 仓库必须由人类单独发起。");
        team = Get(team.Id);
        var owners = ForkOwners(team).Where(m => string.IsNullOrEmpty(m.ForkBranch));
        var choices = (memberId == null ? owners.DistinctBy(m => m.Project) : owners.Where(m => m.Id == memberId)).Take(2).ToArray();
        if (choices.Length != 1) throw new InvalidOperationException("请指定已发布到团队根分支的 fork 成员。");
        var member = choices[0];
        var workspace = OpenFork(member, token);
        var expected = workspace.Head;
        var intent = new TeamNotice(Key(), "human", member.Id, "导出已发布的团队分支", "passive", DateTimeOffset.UtcNow,
            Refs: [workspace.Branch, expected]);
        lock (_gate)
        {
            var current = Get(team.Id);
            var bound = Member(current, member.Id);
            if (bound.ForkKey != member.ForkKey || bound.Project != member.Project || bound.ForkBranch != member.ForkBranch)
                throw new InvalidOperationException("工作区已切换，请重新导出。");
            token.ThrowIfCancellationRequested();
            Save(current, "export_intent", intent);
        }
        string commit;
        try { commit = await workspace.ExportAsync(member.Project!, expected, token).ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (_gate) Save(Get(team.Id), "export_error", intent with { Body = error.GetType().Name });
            throw;
        }
        var notice = intent with { Body = $"已导出到本地 Git 提交 {commit}，未推送。", Time = DateTimeOffset.UtcNow,
            Refs = [workspace.Branch, expected, commit] };
        lock (_gate)
        {
            var updated = Save(Get(team.Id), "export", notice);
            // The durable Git binding and journal must both be committed first. Only this project's
            // displaced root heads are eligible; never destroy a view or unpin another owner here.
            EnqueueWorkspaceCleanup(() =>
            {
                workspace.ReleaseExportedPublications(expected);
                workspace.CollectGarbage();
            });
            return new([View(updated, actor)], notice.Body);
        }
    }
}
