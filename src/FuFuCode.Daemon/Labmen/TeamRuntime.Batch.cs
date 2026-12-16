using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Admission shares _creation with SummonAsync, but approvals and commands never hold it.
    private readonly HashSet<(string Team, string Fork)> _batchViews = [];

    // Human opt-in only: the CLI's `team batch` is the sole caller (actor == null) and the
    // model-visible team surface has neither the action nor the steps field. One complete
    // PowerShell 7 script runs as a single run_command through the member's own guarded
    // dispatcher. Every finished step seals a checkpoint on the member's fork lease and nothing
    // is ever published: the existing human `team publish` remains the only publication path.
    private async Task<TeamResult> BatchAsync(TeamSnapshot team, TeamCommand command, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("前台 PowerShell 批次仅支持 Windows。");
        if (command.Steps is not { Length: > 0 } steps || steps.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("批次需要至少一个非空的完整 PowerShell 步骤。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        var ct = linked.Token;
        TeamMember member;
        await _creation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                member = BatchTarget(Get(team.Id), Require(command.MemberId));
                if (!_batchViews.Add((team.Id, member.ForkKey!)))
                    throw new InvalidOperationException("该工作区已有前台批次。");
            }
        }
        finally { _creation.Release(); }
        try { return await RunBatchAsync(team.Id, member, steps, ct).ConfigureAwait(false); }
        finally { lock (_gate) _batchViews.Remove((team.Id, member.ForkKey!)); }
    }

    private async Task<TeamResult> RunBatchAsync(string teamId, TeamMember member, string[] steps, CancellationToken ct)
    {
        // Pin the member session first: loading it binds the kernel host to the fork root. The short
        // lease is resumed only afterwards, because a live view refuses a second Resume of itself.
        var (session, pin) = await _hub.AcquireAsync(member.Id, ct).ConfigureAwait(false);
        using (pin)
            return await session.RunForegroundAsync(ExecuteAsync, ct).ConfigureAwait(false);

        async Task<TeamResult> ExecuteAsync()
        {
            if (session.Session.Chat is not NativeCSharpChatSession chat)
                throw new InvalidOperationException("成员会话不是原生内核会话，无法执行前台批次。");
            var current = BatchTarget(Get(teamId), member.Id);
            if (current.ForkKey != member.ForkKey || current.Project != member.Project || current.ForkBranch != member.ForkBranch)
                throw new InvalidOperationException("工作区已切换，请重新执行批次。");
            var workspace = OpenFork(member, ct);
            using var lease = workspace.Resume(member.ForkKey!);
            // A deferred fork is complete only after this barrier. The dispatcher reports the same
            // root, so a mismatched binding fails before any process starts.
            var root = await lease.GetExecutionRootAsync(ct).ConfigureAwait(false);
            if (chat.Host is not { } host || !SamePath(host.Workspace, root))
                throw new InvalidOperationException("成员会话的工作目录与该工作区租约不一致。");
            var last = lease.Current;
            var completed = 0;
            var result = await WorkspacePowerShellBatch.RunAsync(lease,
                (call, callToken) => chat.DispatchForegroundAsync(call, callToken), steps,
                (step, stepToken) =>
                {
                    stepToken.ThrowIfCancellationRequested();
                    // The owning session is reserved for this batch. Revalidate its team binding too.
                    var live = BatchTarget(Get(teamId), member.Id);
                    if (live.ForkKey != member.ForkKey || live.Project != member.Project || live.ForkBranch != member.ForkBranch ||
                        session.State.BackgroundCommands.Count != 0)
                        throw new InvalidOperationException("成员绑定或后台任务已变化，后续步骤已停止。");
                    last = lease.Checkpoint(stepToken);
                    RecordCheckpoint(member, workspace.Branch, last);
                    completed = step;
                    return Task.CompletedTask;
                }, ct).ConfigureAwait(false);

            var ok = result.Success && !result.Cancelled && result.ExitCode == 0;
            var message = (ok
                ? $"前台批次完成 {completed}/{steps.Length} 步，已封存检查点 {last}（未发布；发布仍由人类 team publish 决定）。"
                : $"前台批次未完成：已封存 {completed}/{steps.Length} 步，最后检查点 {last}，未发布。")
                + "\n" + Head(result.Content, 4000);
            var notice = new TeamNotice(Key(), "host", "human", Head(message, 4000), "passive", DateTimeOffset.UtcNow,
                Refs: [workspace.Branch, last]);
            TeamSnapshot latest;
            lock (_gate) latest = Save(Get(teamId), ok ? "batch" : "batch_failed", notice);
            if (!ok) throw new InvalidOperationException(message);
            return new([View(latest, null)], message);
        }
    }

    // The target must be a host-issued fork member with no other writer on the same fork view.
    private static TeamMember BatchTarget(TeamSnapshot team, string memberId)
    {
        var member = Member(team, memberId);
        if (member.Workspace != "fork" || member.ForkKey == null || member.Identity is not { } identity ||
            identity.MemberId != member.Id || identity.TeamId != team.Id ||
            string.IsNullOrWhiteSpace(member.Project) || !Path.IsPathFullyQualified(member.Project))
            throw new UnauthorizedAccessException("只能对宿主签发的 fork 成员执行前台批次。");
        if (member.State != "idle") throw new InvalidOperationException("只有空闲成员可以执行前台批次。");
        // An idle shared writer can start a turn outside the reserved member's coordinator.
        if (team.Members.Any(m => m.Id != member.Id && m.ForkKey == member.ForkKey &&
            !IsTerminated(m) && (m.Workspace == "shared_rw" || m.State == "running")))
            throw new InvalidOperationException("该工作区还有其他写入者，不能独占运行批次。");
        return member;
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Head(string value, int limit) =>
        value.Length <= limit ? value : value[..limit] + "\n…（已截断）";
}
