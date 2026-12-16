using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // A conversation may ask before its first summon. Use the same creation gate as summon/attach:
    // one conversation must not acquire two competing operator identities or inboxes.
    internal async Task<string> HumanTeamAsync(HostSessionInfo info, KernelHost host, long usageThrough, CancellationToken token)
    {
        await _creation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_store.ForMember(info.Id) is { } existing)
                {
                    var member = Member(existing, info.Id);
                    if (member.Identity?.MemberId != info.Id || member.State is "ended" or "failed" or "canceled")
                        throw new InvalidOperationException("成员已结束或没有有效身份。");
                    return existing.Id;
                }
                if (host.Agent is not { } identity || identity.MemberId != info.Id ||
                    identity.TeamId != null || identity.OperatorChain.Count != 0)
                    throw new UnauthorizedAccessException("未找到当前操作者，不得越级提问。");
                var id = Key();
                var root = new TeamMember(info.Id, info.Name ?? "operator", info.Name ?? "对话", "running", null,
                    "shared_rw", Identity: identity with { TeamId = id, Permissions = identity.Permissions with
                        { Approval = host.Permissions.Level } }, Project: info.ProjectPath) { UsageThrough = usageThrough };
                return Save(new(id, root.Goal, DateTimeOffset.UtcNow, [root], [], [], [], new(0,0,0,0,0,0,0,0,0),
                    Headless: !Hooks.HasInteractiveSubscriber(info.Id)), "created").Id;
            }
        }
        finally { _creation.Release(); }
    }

    internal async Task<ToolSuspension> AskHumanAsync(string teamId, string session, string callId,
        string question, CancellationToken token)
    {
        // RouteAsync is also the authority for the operator edge, escalation grant and wait-cycle check.
        var result = await RouteAsync(teamId, new("ask", teamId, "human", Body: question, Id: callId), session, token)
            .ConfigureAwait(false);
        var notice = result.Teams.Single().Inbox.Single(n => n.Delivery == "ask" && n.From == session && n.Id == callId);
        return new(notice.To);
    }

    // Approval is a human-only capability. Never create an "ask" here: neither an operator reply
    // nor WakeWaitersLocked's synthetic completion is a decision about permission to run code.
    internal void ShowHumanApproval(string teamId, string session, string id, string message, DateTimeOffset time)
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested) return;
            var team = Get(teamId);
            if (Member(team, session).State is "ended" or "failed" or "canceled" ||
                team.Inbox.Any(n => n.Delivery == "approval" && n.From == session && n.Id == id)) return;
            var notice = new TeamNotice(id, session, "human", message, "approval", time);
            Save(team with { Inbox = [.. team.Inbox, notice] }, "approval");
        }
    }

    internal void CloseHumanWait(string teamId, string session, string id, bool approval, bool stopped)
    {
        var wakeups = new List<TeamNotice>();
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested) return;
            var team = Get(teamId);
            var member = Member(team, session);
            var delivery = approval ? "approval" : "ask";
            var inbox = team.Inbox.Where(n => n.From != session || n.Id != id || n.Delivery != delivery).ToArray();
            if (inbox.Length == team.Inbox.Length && !(approval && stopped)) return;
            if (stopped && !approval && member.WaitCall == id)
                member = member with { WaitCall = null, WaitingFor = null, WaitDeadline = null };
            if (member.State == "suspended" && member.WaitCall == null && member.WaitingFor == null &&
                !inbox.Any(n => n.From == session && n.Delivery is "approval" or "ask"))
                member = member with { State = stopped ? "idle" : "running" };
            var saved = Save(Replace(team with { Inbox = inbox }, member), "interaction-closed");
            if (stopped && member.State == "idle") WakeWaitersLocked(saved, wakeups, session);
        }
        foreach (var wake in wakeups) Dispatch(teamId, wake);
    }
}
