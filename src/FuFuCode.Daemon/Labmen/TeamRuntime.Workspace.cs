using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // 逻辑开关只影响创建：这里决定新成员 fork 用逻辑还是物理；已有成员的视图类型只由其持久绑定决定。
    private const string LogicalForkVariable = "FUFUCODE_LOGICAL_FORK";
    private static bool LogicalForkOptIn =>
        string.Equals(Environment.GetEnvironmentVariable(LogicalForkVariable), "1", StringComparison.Ordinal);

    // 已观察到的逻辑成员（持久视图类型，不随当前 env 变化）。冲突监测只对它们多探一次租约，
    // 物理与影子 Git 成员从不探针、也不多占锁。
    private readonly ConcurrentDictionary<string, byte> _logicalMembers = new(StringComparer.Ordinal);
    private void NoteLogical(string memberId, bool logical)
    {
        if (logical) _logicalMembers[memberId] = 1;
        else _logicalMembers.TryRemove(memberId, out _);
    }
    internal bool IsLogicalMember(string memberId) => _logicalMembers.ContainsKey(memberId);

    // 只有 Store refs 后端能交付尚未物化的成员视图；其他后端、未 opt-in 的宿主，以及未包含逻辑
    // 物化组件的构建一律维持原物理 fork，不因为宿主 opt-in 而让调集失败。
    private static WorkspaceBranch.Lease CreateMemberFork(WorkspaceBranch branch, string forkKey, CancellationToken token) =>
        LogicalForkOptIn && branch.SupportsLogicalFork ? branch.ForkLogical(forkKey, token) : branch.Fork(forkKey, ct: token);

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
            // A logical member receives its durable binding here, never an empty execution tree.
            using var fork = CreateMemberFork(rootWs, member.ForkKey!, token);
            NoteLogical(member.Id, fork.IsLogical);
            return;
        }
        var parentWs = OpenFork(owner, token, initialize: false);
        using var ownerFork = parentWs.Resume(owner.ForkKey);
        NoteLogical(owner.Id, ownerFork.IsLogical);
        var sharedWriterBusy = team.Members.Any(m => m.Id != owner.Id && m.ForkKey == owner.ForkKey && m.State == "running");
        // An unmaterialized logical parent has no local edits to seal: its durable current generation
        // is already the exact tree a child forks from. Never materialize the parent just to branch it.
        var sealedHere = !sharedWriterBusy && !ownerFork.IsLogical;
        var baseCheckpoint = sealedHere ? ownerFork.Checkpoint(token) : ownerFork.Current;
        if (sealedHere) RecordCheckpoint(owner, parentWs.Branch, baseCheckpoint);
        var childWs = parentWs.Child(member.ForkKey, baseCheckpoint);
        try
        {
            using var childFork = CreateMemberFork(childWs, member.ForkKey, token);
            NoteLogical(member.Id, childFork.IsLogical);
        }
        catch { childWs.RetireChild(); throw; }
    }

    // 一次 Resume 同时给出成员工作目录与取租约工厂。视图类型只看持久绑定（Resume 返回的租约），
    // 与当前宿主 env 无关：逻辑开关只影响创建，重启后未 opt-in 的宿主仍按逻辑租约处理，绝不把
    // 尚未物化的占位根当普通目录跑原语。物理与影子 Git 租约不产生工厂，也不多占任何锁。
    internal (string? Directory, Func<WorkspaceBranch.Lease>? LogicalLease) WorkspaceBinding(TeamMember? member)
    {
        // A shared child of an isolated member inherits its ForkKey. Never fall back to the original project.
        if (member == null || member.ForkKey == null && member.Workspace != "fork") return (null, null);
        var team = OpenFork(member, _shutdown.Token);
        using var fork = team.Resume(member.ForkKey!);
        var logical = fork.IsLogical;
        NoteLogical(member.Id, logical);
        if (!logical) return (fork.GetExecutionRootAsync(_shutdown.Token).AsTask().GetAwaiter().GetResult(), null);
        // 尚未物化的逻辑 fork 只有绝对占位根路径：按原样交出，由工具按需物化，绝不回落真实项目目录。
        // Keep only the branch handle and its validated immutable read-index cache. Resume still
        // rechecks the backing references and acquires a new exclusive lease for every call.
        var key = member.ForkKey!;
        return (fork.Root, () => { _shutdown.Token.ThrowIfCancellationRequested(); return team.Resume(key); });
    }

    internal string? WorkingDirectory(TeamMember? member) => WorkspaceBinding(member).Directory;

    private void Checkpoint(TeamMember member)
    {
        if (member.Workspace != "fork" && !(member.Workspace == "shared_rw" && member.ForkKey != null)) return;
        var token = _shutdown.Token;
        var team = OpenFork(member, token);
        using var fork = team.Resume(member.ForkKey!);
        NoteLogical(member.Id, fork.IsLogical);
        // 逻辑租约同样在这里封存：逻辑工具可以在不物化目录的前提下提交变更，检查点由租约自己决定
        // 是否需要物化，Daemon 不跳过、也不替它猜测。
        RecordCheckpoint(member, team.Branch, fork.Checkpoint(token));
    }

    private static string[]? PublishCheckRefs(TeamNotice notice) => notice is
        { From: "host", To: "human", Delivery: "publish_check", Refs: { Length: 4 } refs } ? refs : null;

    private void RecordCheckpoint(TeamMember member, string branch, string generation)
    {
        lock (_gate)
        {
            var current = Get(member.Identity!.TeamId!);
            // A shared writer, nested fork creation or parent refresh can seal a new version of
            // the same view. Withdraw only its stale prompt, preserving the journaled request.
            bool Stale(TeamNotice n) => PublishCheckRefs(n) is [var name, _, var candidate, var owner] &&
                name == branch && candidate != generation && current.Members.Any(m =>
                    m.Id == owner && m.ForkKey == member.ForkKey && m.Project == member.Project);
            var inbox = current.Inbox.Where(n => !Stale(n)).ToArray();
            Save(current with { Inbox = inbox }, "checkpoint", new(Key(), "host", member.Id, "工作区检查点", "passive",
                DateTimeOffset.UtcNow, Refs: [branch, generation]));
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
        }
        return member;
    }

    // doneWhen is untrusted descriptive text, not shell input, a script or a model prompt. Keep
    // international text readable while quoting control characters in the human-facing message.
    private static readonly JavaScriptEncoder ReviewEncoder = JavaScriptEncoder.Create(UnicodeRanges.All);

    // Called with the member lease and journal lock held. An inbox item is a request, never a
    // reusable grant. Repeated requests deduplicate only the exact candidate, target and criteria.
    private TeamNotice BeginPublication(TeamSnapshot team, TeamMember target, string? actor, string branch,
        string expected, string generation, string? verifiedGeneration, string? requestId)
    {
        var required = target.Identity!.Permissions.RequirePublishCheck ||
            actor != null && Member(team, actor).Identity!.Permissions.RequirePublishCheck;
        var request = new TeamNotice(Key(), actor ?? "human", target.Id, "发布团队分支", "passive",
            DateTimeOffset.UtcNow, Refs: [branch, expected, generation]);
        bool ForTarget(TeamNotice n) => PublishCheckRefs(n)?[3] == target.Id;
        var pending = team.Inbox.FirstOrDefault(ForTarget);
        if (required || verifiedGeneration != null)
        {
            static string Quote(string text) => $"\"{JsonEncodedText.Encode(text, ReviewEncoder)}\"";
            var hasCriterion = !string.IsNullOrWhiteSpace(team.DoneWhen) || target.BatchDoneWhen != null;
            var criterion = string.IsNullOrWhiteSpace(team.DoneWhen) ? "（未填写）" : Quote(team.DoneWhen);
            if (target.BatchDoneWhen is { } batch) criterion += $"；本批附加条件：{Quote(batch)}";
            var detail = $"成员 {target.Id} 的封存版本 {generation}，目标基线 {expected}。验收条件 doneWhen（仅作文本，不执行）：{criterion}。";
            var prompt = $"待人类核验：{detail} 核对后请携带完整 verifiedGeneration 发布。";
            var shown = pending is { Refs: [var name, var basis, var candidate, _] } && pending.Body == prompt &&
                name == branch && basis == expected && candidate == generation;
            if (!shown)
            {
                pending = new(request.Id, "host", "human", prompt, "publish_check", request.Time,
                    Refs: [branch, expected, generation, target.Id]);
                // The original journal's publish_check is a human approval, never a request.
                team = Save(team with { Inbox = [.. team.Inbox.Where(n => !ForTarget(n)), pending] }, "publish_check_requested", pending);
            }
            if (actor != null) throw new InvalidOperationException("已请求人类核验封存版本，成员不能自行确认。");
            if (verifiedGeneration == null) throw new InvalidOperationException(prompt);
            if (!string.Equals(verifiedGeneration, generation, StringComparison.Ordinal))
                throw new InvalidOperationException("核验版本不一致，请重新核验。" + prompt);
            // When criteria exist, even a caller who already knows a checkpoint ID must first
            // see the current review, including any change of the target since the prior attempt.
            if (requestId != null && (!shown || pending!.Id != requestId))
                throw new InvalidOperationException("核验请求已变更，请重新查看收件箱。" + prompt);
            if (!shown && hasCriterion) throw new InvalidOperationException(prompt);
            request = request with { Id = pending!.Id, Delivery = "verified" };
            team = Save(team with { Inbox = team.Inbox.Where(n => !ForTarget(n)).ToArray() }, "publish_check",
                request with { Body = $"人类已核验：{detail} 仅授权本次发布。" });
        }
        else if (pending != null)
        {
            // The policy may have been relaxed by the human. A normal publish is not a check.
            team = team with { Inbox = team.Inbox.Where(n => !ForTarget(n)).ToArray() };
        }
        Save(team, "publish_intent", request);
        return request;
    }

    private TeamResult Publish(TeamSnapshot team, string memberId, string? actor, CancellationToken token,
        string? verifiedGeneration, string? requestId)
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
        NoteLogical(member.Id, fork.IsLogical);
        if (fork.Current == fork.Base)
            throw new InvalidOperationException("尚无新的工作区检查点，请等待回合结束后发布。");
        var expected = workspace.Head;
        TeamNotice request;
        lock (_gate)
        {
            var current = Get(team.Id);
            var target = PublishTarget(current, memberId, actor);
            if (member.Project != target.Project || member.ForkKey != target.ForkKey || member.ForkBranch != target.ForkBranch)
                throw new InvalidOperationException("工作区已切换，请重新发布。");
            token.ThrowIfCancellationRequested();
            request = BeginPublication(current, target, actor, workspace.Branch, expected, fork.Current, verifiedGeneration, requestId);
        }

        WorkspaceBranch.Publication result;
        try { result = workspace.PublishRetained(fork, expected, token); }
        catch (Exception ex)
        {
            lock (_gate) Save(Get(team.Id), "publish_error", request with { Body = ex.GetType().Name });
            throw;
        }
        var conflicts = result.Plan?.Conflicts.ToArray() ?? [];
        var message = result.Published ? $"已发布到分支 {workspace.Branch}，版本 {result.Head}。"
            : conflicts.Length != 0 ? "发布冲突，分支未改变。" + string.Join("、", conflicts.Take(20))
            : "分支已被其他成员推进，请重新发布。";
        if (result.WorkspaceUpdateError != null) message += " 工作区恢复记录更新失败，请检查绑定。";
        var outcome = request with { Body = message, Time = DateTimeOffset.UtcNow,
            Refs = [.. request.Refs!, result.Head, .. conflicts] };
        TeamSnapshot latest;
        lock (_gate)
        {
            var current = Get(team.Id);
            // Other candidates reviewed against the old CAS target must be shown again.
            bool Stale(TeamNotice n) => PublishCheckRefs(n) is [var name, var basis, _, var ownerId] &&
                name == workspace.Branch && basis == expected && current.Members.Any(m => m.Id == ownerId && m.Project == member.Project);
            if (result.Head != expected) current = current with { Inbox = current.Inbox.Where(n => !Stale(n)).ToArray() };
            // The provider's CAS is final. A later refresh conflict, cancellation or failure must
            // never obscure that publication or be counted as a second publication attempt.
            latest = Save(current, result.Published ? "publish" : "publish_conflict", outcome);
        }
        if (!result.Published || string.IsNullOrEmpty(member.ForkBranch) ||
            latest.Members.FirstOrDefault(m => m.Id == member.OperatorId) is not { ForkKey: not null } owner)
            return new([View(latest, actor)], message);

        string kind;
        if (latest.Members.Any(m => m.Id != actor && m.ForkKey == owner.ForkKey && m.State == "running"))
        {
            kind = "publish_refresh_skipped";
            message += " 上级工作区仍有并发成员运行，未自动合入上级工作目录。";
        }
        else
        {
            try
            {
                var parentWs = OpenFork(owner, token);
                using var ownerFork = parentWs.Resume(owner.ForkKey);
                var prior = ownerFork.Current;
                WorkspaceBranch.Merge refresh;
                try { refresh = ownerFork.RefreshFrom(result.Head, ct: token); }
                finally
                {
                    if (prior != ownerFork.Current) RecordCheckpoint(owner, parentWs.Branch, ownerFork.Current);
                }
                kind = refresh.HasConflicts ? "publish_refresh_conflict" : "publish_refresh";
                conflicts = refresh.Conflicts.ToArray();
                message += refresh.HasConflicts
                    ? $" 合入上级工作区存在 {conflicts.Length} 处冲突：" + string.Join("、", conflicts.Take(20))
                    : " 已同步到上级工作区。";
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
            {
                kind = "publish_refresh_error";
                message += $" 合入上级工作区失败（{error.GetType().Name}），已保留发布分支，请人工检查。";
            }
        }
        lock (_gate)
        {
            latest = Save(Get(team.Id), kind, outcome with { Body = message, Time = DateTimeOffset.UtcNow,
                Refs = [.. request.Refs!, result.Head, .. conflicts] });
            return new([View(latest, actor)], message);
        }
    }
}
