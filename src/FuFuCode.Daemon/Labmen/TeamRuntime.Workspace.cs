using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuReFS.Store;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private LabmenWorkspace OpenFork(TeamMember member, CancellationToken token, bool initialize = false)
    {
        if (member.Identity is not { } identity || identity.MemberId != member.Id ||
            string.IsNullOrWhiteSpace(identity.TeamId) || string.IsNullOrWhiteSpace(member.ForkKey) ||
            string.IsNullOrWhiteSpace(member.Project) || !Path.IsPathFullyQualified(member.Project))
            throw new InvalidDataException("成员缺少宿主签发的工作区绑定。");
        var ws = LabmenWorkspace.Open(_services.Manager.Layout.Root, member.Project, identity.TeamId, token, initialize);
        if (!string.IsNullOrEmpty(member.ForkBranch))
        {
            foreach (var segment in member.ForkBranch.Split('/', StringSplitOptions.RemoveEmptyEntries))
                ws = ws.OpenChild(segment);
        }
        return ws;
    }

    private void PrepareFork(TeamSnapshot team, TeamMember member, TeamMember owner, CancellationToken token)
    {
        if (member.Workspace != "fork") return;
        if (owner.ForkKey == null)
        {
            var rootWs = OpenFork(member, token, initialize: true);
            // Session tools and child processes can run immediately after creation. Hand off only a complete tree.
            using var fork = rootWs.Fork(member.ForkKey!, ct: token);
            return;
        }
        var parentWs = OpenFork(owner, token, initialize: false);
        using var ownerFork = parentWs.Resume(owner.ForkKey);
        var sharedWriterBusy = team.Members.Any(m => m.Id != owner.Id && m.ForkKey == owner.ForkKey && m.State == "running");
        var baseCheckpoint = sharedWriterBusy ? ownerFork.Current : ownerFork.Checkpoint(token).Id;
        var childWs = parentWs.Child(member.ForkKey!, baseCheckpoint);
        using var childFork = childWs.Fork(member.ForkKey!, ct: token);
    }

    private void TryDestroyFork(TeamMember member)
    {
        try
        {
            var ws = OpenFork(member, _shutdown.Token, initialize: false);
            using var fork = ws.Resume(member.ForkKey!);
            fork.Destroy();
        }
        catch { }
    }

    private void PinBoardRefs(TeamSnapshot team, BoardEntry entry)
    {
        if (entry.Refs is not { Length: > 0 } refs) return;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in team.Members)
        {
            if (string.IsNullOrWhiteSpace(member.ForkKey) || string.IsNullOrWhiteSpace(member.Project)) continue;
            var branchKey = $"{member.Project}|{member.ForkBranch ?? ""}";
            if (!visited.Add(branchKey)) continue;
            try
            {
                if (LabmenWorkspace.TryOpenExisting(_services.Manager.Layout.Root, member.Project, team.Id) is null)
                    continue;
                var ws = OpenFork(member, _shutdown.Token);
                foreach (var r in refs) ws.TryPinReference(entry.Id, r);
            }
            catch { }
        }
    }

    internal string? WorkingDirectory(TeamMember? member)
    {
        // A shared child of an isolated member inherits its ForkKey. Never fall back to the original project.
        if (member == null || member.ForkKey == null && member.Workspace != "fork") return null;
        var team = OpenFork(member, _shutdown.Token);
        using var fork = team.Resume(member.ForkKey!);
        return fork.Root;
    }

    private void Checkpoint(TeamMember member)
    {
        if (member.Workspace != "fork" && !(member.Workspace == "shared_rw" && member.ForkKey != null)) return;
        var token = _shutdown.Token;
        var team = OpenFork(member, token);
        using var fork = team.Resume(member.ForkKey!);
        var checkpoint = fork.Checkpoint(token);
        lock (_gate)
        {
            var current = Get(member.Identity!.TeamId!);
            Save(current, "checkpoint", new(Key(), "host", member.Id, "工作区检查点", "passive",
                DateTimeOffset.UtcNow, Refs: [team.Branch, checkpoint.Id.Value]));
        }
    }

    private static TeamMember PublishTarget(TeamSnapshot team, string memberId, string? actor)
    {
        var member = Member(team, memberId);
        if (member.Workspace != "fork" || member.Identity is not { } identity || identity.TeamId != team.Id || identity.MemberId != memberId)
            throw new UnauthorizedAccessException("只能发布当前团队签发的 fork 工作区。");
        if (actor != null)
        {
            var caller = Member(team, actor);
            if (!Allowed(caller, AgentGrants.Publish) || actor != member.Id && actor != member.OperatorId &&
                !member.Identity.OperatorChain.Contains(actor))
                throw new UnauthorizedAccessException("只能发布自己或下属的工作区，且须持有发布权限。");
            if (caller.Identity?.Permissions.RequirePublishCheck == true)
                throw new InvalidOperationException("当前发布策略要求先完成宿主验证。");
        }
        if (member.Identity.Permissions.RequirePublishCheck)
            throw new InvalidOperationException("目标成员要求先完成宿主验证。");
        return member;
    }

    private TeamResult Publish(TeamSnapshot team, string memberId, string? actor, CancellationToken token)
    {
        var member = PublishTarget(Get(team.Id), memberId, actor);
        var workspace = OpenFork(member, token);
        // The store lease serializes checkpoints and publications of this member only. Never read
        // live files here: a running member may still be writing them. Publish the last sealed generation.
        using var fork = workspace.Resume(member.ForkKey!);
        if (fork.Current == fork.Base)
            throw new InvalidOperationException("尚无新的工作区检查点，请等待回合结束后发布。");
        var expected = workspace.Head;
        var request = new TeamNotice(Key(), actor ?? "human", memberId, "发布团队分支", "passive",
            DateTimeOffset.UtcNow, Refs: [workspace.Branch, expected.Value, fork.Current.Value]);
        lock (_gate)
        {
            var current = Get(team.Id);
            var target = PublishTarget(current, memberId, actor);
            if (member.Project != target.Project || member.ForkKey != target.ForkKey)
                throw new InvalidOperationException("工作区已切换，请重新发布。");
            token.ThrowIfCancellationRequested();
            Save(current, "publish_intent", request);
        }

        PublishResult result;
        try { result = workspace.Publish(fork, expected, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            lock (_gate) Save(Get(team.Id), "publish_error", request with { Body = ex.GetType().Name });
            throw;
        }
        var conflicts = result.Plan?.Changes.Where(c => c.Strategy == MergeStrategy.Conflict)
            .Select(c => c.RelativePath).ToArray() ?? [];
        var message = result.Published ? $"已发布到分支 {workspace.Branch}，版本 {result.Head.Value}。"
            : conflicts.Length != 0 ? "发布冲突，分支未改变。" + string.Join("、", conflicts.Take(20))
            : "分支已被其他成员推进，请重新发布。";
        var publishedToParent = result.Published;
        if (result.Published && member.OperatorId is { } parentId)
        {
            var latestTeam = Get(team.Id);
            var owner = latestTeam.Members.FirstOrDefault(m => m.Id == parentId);
            if (owner is { ForkKey: not null } && !string.IsNullOrEmpty(member.ForkBranch))
            {
                var busyShared = latestTeam.Members.Any(m => m.Id != actor && m.Id != owner.Id && m.ForkKey == owner.ForkKey && m.State == "running");
                if (busyShared)
                {
                    message += " 上级工作区仍有并发成员运行，未自动合入上级工作目录。";
                }
                else
                {
                    var parentWs = OpenFork(owner, token);
                    using var ownerFork = parentWs.Resume(owner.ForkKey);
                    ownerFork.Checkpoint(token);
                    var refresh = ownerFork.RefreshFrom(result.Head, ct: token);
                    if (refresh.Conflicts.Count > 0)
                    {
                        conflicts = [.. conflicts, .. refresh.Conflicts];
                        message += $" 合入上级工作区存在 {refresh.Conflicts.Count} 处冲突：" + string.Join("、", refresh.Conflicts.Take(20));
                    }
                    else message += " 已同步到上级工作区。";
                }
            }
        }
        if (result.WorkspaceUpdateError != null) message += " 工作区恢复记录更新失败，请检查绑定。";
        var outcome = request with { Body = message, Time = DateTimeOffset.UtcNow,
            Refs = [.. request.Refs!, result.Head.Value, .. conflicts] };
        lock (_gate)
        {
            var updated = Save(Get(team.Id), publishedToParent ? "publish" : "publish_conflict", outcome);
            return new([View(updated, actor)], message);
        }
    }
}
