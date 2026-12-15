using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private WorkspaceBranch OpenFork(TeamMember member, CancellationToken token, bool initialize = false)
    {
        if (member.Identity is not { } identity || identity.MemberId != member.Id ||
            string.IsNullOrWhiteSpace(identity.TeamId) || string.IsNullOrWhiteSpace(member.ForkKey) ||
            string.IsNullOrWhiteSpace(member.Project) || !Path.IsPathFullyQualified(member.Project))
            throw new InvalidDataException("成员缺少宿主签发的工作区绑定。");
        var ws = LabmenWorkspace.Open(_services.Manager.Layout.Root, member.Project, identity.TeamId, token, initialize);
        if (!string.IsNullOrEmpty(member.ForkBranch))
        {
            var segments = member.ForkBranch.Split('/');
            if (segments.Any(string.IsNullOrWhiteSpace) || segments[^1] != member.ForkKey)
                throw new InvalidDataException("嵌套工作区绑定不匹配。");
            foreach (var segment in segments) ws = ws.OpenChild(segment);
        }
        return ws;
    }

    private void PrepareFork(TeamSnapshot team, TeamMember member, TeamMember owner, CancellationToken token)
    {
        if (member.Workspace != "fork") return;
        if (member.Identity?.TeamId != team.Id || member.ForkKey == null || member.OperatorId != owner.Id ||
            owner.ForkKey != null && (owner.Identity?.TeamId != team.Id || member.Project != owner.Project))
            throw new InvalidDataException("工作区与操作者的绑定不匹配。");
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
        var baseCheckpoint = sharedWriterBusy ? ownerFork.Current : ownerFork.Checkpoint(token);
        var childWs = parentWs.Child(member.ForkKey, baseCheckpoint);
        try { using var childFork = childWs.Fork(member.ForkKey, ct: token); }
        catch { childWs.RetireChild(); throw; }
    }

    internal string? WorkingDirectory(TeamMember? member)
    {
        // A shared child of an isolated member inherits its ForkKey. Never fall back to the original project.
        if (member == null || member.ForkKey == null && member.Workspace != "fork") return null;
        var team = OpenFork(member, _shutdown.Token);
        using var fork = team.Resume(member.ForkKey!);
        return fork.GetExecutionRootAsync(_shutdown.Token).AsTask().GetAwaiter().GetResult();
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
                DateTimeOffset.UtcNow, Refs: [team.Branch, checkpoint]));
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
            if (caller.Identity?.Permissions.RequirePublishCheck == true || identity.Permissions.RequirePublishCheck)
                throw new InvalidOperationException("发布策略要求人类在宿主核验封存版本后发布，成员不能自行确认。");
        }
        return member;
    }

    private TeamResult Publish(TeamSnapshot team, string memberId, string? actor, CancellationToken token,
        string? verifiedGeneration = null)
    {
        // This is a per-request human attestation, not a durable grant. Tool calls, board entries,
        // previous journals and model output cannot attest a version or bypass either policy.
        if (verifiedGeneration != null && actor != null)
            throw new UnauthorizedAccessException("只有人类可确认工作区封存版本。");
        var member = PublishTarget(Get(team.Id), memberId, actor);
        var workspace = OpenFork(member, token);
        // The store lease serializes checkpoints and publications of this member only. Never read
        // live files here: a running member may still be writing them. Publish the last sealed generation.
        using var fork = workspace.Resume(member.ForkKey!);
        if (fork.Current == fork.Base)
            throw new InvalidOperationException("尚无新的工作区检查点，请等待回合结束后发布。");
        var expected = workspace.Head;
        var request = new TeamNotice(Key(), actor ?? "human", memberId, "发布团队分支", "passive",
            DateTimeOffset.UtcNow, Refs: [workspace.Branch, expected, fork.Current]);
        lock (_gate)
        {
            var current = Get(team.Id);
            var target = PublishTarget(current, memberId, actor);
            if (member.Project != target.Project || member.ForkKey != target.ForkKey || member.ForkBranch != target.ForkBranch)
                throw new InvalidOperationException("工作区已切换，请重新发布。");
            token.ThrowIfCancellationRequested();
            // Under both the member lease and the journal lock, tie the human decision to the exact
            // immutable candidate and the CAS target recorded by publish_intent. Never trust a prefix.
            if (verifiedGeneration != null)
            {
                if (!string.Equals(verifiedGeneration, fork.Current, StringComparison.Ordinal))
                    throw new InvalidOperationException($"核验版本与当前封存版本 {fork.Current} 不一致，请重新核验。");
                current = Save(current, "publish_check", request with
                {
                    Body = $"人类已核验封存版本 {fork.Current}，仅授权本次发布。"
                });
            }
            else if (target.Identity!.Permissions.RequirePublishCheck)
                throw new InvalidOperationException($"发布策略要求人类核验当前封存版本 {fork.Current}，确认后请携带完整 verifiedGeneration 发布。");
            Save(current, "publish_intent", request);
        }

        WorkspaceBranch.Publication result;
        try { result = workspace.Publish(fork, expected, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            lock (_gate) Save(Get(team.Id), "publish_error", request with { Body = ex.GetType().Name });
            throw;
        }
        var conflicts = result.Plan?.Conflicts.ToArray() ?? [];
        var message = result.Published ? $"已发布到分支 {workspace.Branch}，版本 {result.Head}。"
            : conflicts.Length != 0 ? "发布冲突，分支未改变。" + string.Join("、", conflicts.Take(20))
            : "分支已被其他成员推进，请重新发布。";
        var publishedToParent = result.Published;
        if (result.Published && member.OperatorId is { } parentId)
        {
            var latestTeam = Get(team.Id);
            var owner = latestTeam.Members.FirstOrDefault(m => m.Id == parentId);
            if (owner is { ForkKey: not null } && !string.IsNullOrEmpty(member.ForkBranch))
            {
                var busyShared = latestTeam.Members.Any(m => m.Id != actor && m.ForkKey == owner.ForkKey && m.State == "running");
                if (busyShared)
                {
                    message += " 上级工作区仍有并发成员运行，未自动合入上级工作目录。";
                }
                else
                {
                    var parentWs = OpenFork(owner, token);
                    using var ownerFork = parentWs.Resume(owner.ForkKey);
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
            Refs = [.. request.Refs!, result.Head, .. conflicts] };
        lock (_gate)
        {
            var updated = Save(Get(team.Id), publishedToParent ? "publish" : "publish_conflict", outcome);
            return new([View(updated, actor)], message);
        }
    }
}
