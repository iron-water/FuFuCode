using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // A local external client can inspect existing teams. Joining never turns the client into
    // a human or a member, and a connection cannot retain a grant revoked since attachment.
    internal async Task<TeamResult> ExecuteExternalAsync(TeamCommand command, HashSet<string> attached, HashSet<string> origins, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (command.Action == "list") return new(List().Select(ExternalView).ToArray());
        if (command.Action == "summon")
        {
            var origin = Require(command.MemberId);
            // Revalidate under the same creation gate as attach, policy, retirement and summon.
            // Knowing a session ID is not authority to adopt an unrelated conversation.
            void AuthorizeOrigin(TeamSnapshot? existing)
            {
                if (existing != null)
                {
                    if (RequireExternalOperator(existing, attached).Id != origin)
                        throw new UnauthorizedAccessException("请选择已接入团队的根会话。");
                    return;
                }
                lock (origins)
                    if (!origins.Contains(origin)) throw new UnauthorizedAccessException("外部操作者只能使用本连接创建的起源会话。");
            }
            var result = await SummonAsync(command, null, token, authorizeOrigin: AuthorizeOrigin).ConfigureAwait(false);
            lock (attached) attached.Add(result.Teams.Single().Id);
            return result with { Teams = result.Teams.Select(ExternalView).ToArray() };
        }
        var team = Get(Require(command.TeamId));
        if (command.Action is "status" or "observe" or "bill" or "board_list" or "read" or "read_result" or "wait")
        {
            var response = await ExecuteAsync(command, null, token).ConfigureAwait(false);
            return response with { Teams = response.Teams.Select(ExternalView).ToArray() };
        }
        var root = RequireExternalOperator(team, command.Action == "attach" ? null : attached);
        if (command.Action == "attach")
        {
            lock (_gate) team = Save(Get(team.Id), "external-attached");
            lock (attached) attached.Add(team.Id);
            return new([ExternalView(team)]);
        }
        var target = Member(team, command.MemberId);
        if (target.OperatorId != root.Id) throw new UnauthorizedAccessException("外部操作者只能指挥根会话直接调集的成员。");
        var action = command.Action switch
        {
            "send" or "steer" => await RouteAsync(team.Id, command, root.Id, token, external: true).ConfigureAwait(false),
            "stop" => await StopAsync(team.Id, target.Id, root.Id, token).ConfigureAwait(false),
            _ => throw new UnauthorizedAccessException("该操作不向外部操作者开放。")
        };
        return action with { Teams = action.Teams.Select(ExternalView).ToArray() };
    }

    private TeamMember RequireExternalOperator(TeamSnapshot team, HashSet<string>? attached)
    {
        if (attached != null)
            lock (attached)
                if (!attached.Contains(team.Id)) throw new UnauthorizedAccessException("请先接入团队。");
        var root = team.Members.Single(m => m.OperatorId == null);
        var ceiling = new SecurityPolicyStore(_services.Manager.Layout.Root).Current.Dispatch;
        if (!ceiling.Enabled || !ceiling.AllowAttach || root.Identity?.Permissions.Dispatch is not { Enabled: true, AllowAttach: true })
            throw new UnauthorizedAccessException("团队未获准接入。");
        return root;
    }

    private static TeamSnapshot ExternalView(TeamSnapshot team) => View(team, null) with
    {
        Inbox = [],
        Members = team.Members.Select(m => m with { Project = null, Identity = null, PolicyCeiling = null,
            PolicyPrefill = null, Policy = null, Tools = null, Excluded = null, OutputSchema = null, BoardSubscription = null,
            ForkKey = null, ForkBranch = null, WaitCall = null, WaitDeadline = null, UsageThrough = 0,
            ResultRevision = 0, ResultSeenRevision = 0 }).ToArray()
    };
}
