using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // A journal may have been opened from an existing human conversation. Only a durable summon
    // proves that a session belongs to this team; an attach (or an old, ambiguous record) does not.
    private async Task<TeamResult> DeleteAsync(string id, CancellationToken token)
    {
        await _creation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _handoff.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ids = Get(id).Members.Select(m => m.Id).ToArray();
                TeamSnapshot Ready()
                {
                    var team = Get(id);
                    if (team.Members.Any(m => Unsettled(m) || m.WaitCall != null || m.WaitingFor != null) ||
                        team.Inbox.Any(n => n.Delivery is "ask" or "approval") || _scribes.Contains(id) || _publishing.ContainsKey(id))
                        throw new InvalidOperationException("请先停止或完成成员、未决提问和发布，再删除团队。");
                    return team;
                }
                return await _hub.RebindIdleAsync(ids, false, _ =>
                {
                    lock (_gate) Ready();
                    return new([], "团队已删除，原对话与接入的会话已保留。");
                }, token, afterUnload: () =>
                {
                    // Still under the hub loading barrier. If deletion fails the old binding must
                    // remain in force; no isolated member may reopen as a privileged local session.
                    lock (_gate)
                    {
                        var team = Ready();
                        var manager = _services.Manager;
                        foreach (var member in team.Members.Where(m => m.OperatorId != null && _store.WasSummoned(id, m.Id)))
                        {
                            if (manager.Metadata.TryGetSession(member.Id) == null) continue; // retry after interruption
                            var project = member.Project ?? team.Members.Single(m => m.OperatorId == null).Project;
                            if (project == null) throw new InvalidDataException("无法验证受管成员的项目目录。");
                            SessionDeletion.Delete(manager.Layout, manager.Metadata, project, member.Id);
                            _services.Launches.Forget(member.Id);
                        }
                        _store.Delete(id);
                        _pausedWaitTeams.Remove(id);
                        DisarmRoutesLocked(id);
                        foreach (var member in team.Members) DisarmWaitLocked(member.Id);
                        foreach (var key in _routeTimes.Keys.Where(k => k.Team == id).ToArray()) _routeTimes.Remove(key);
                        NotifyJournalChanged();
                        QueueWorkspaceCollection(team, retire: true);
                    }
                }).ConfigureAwait(false);
            }
            finally { _handoff.Release(); }
        }
        finally { _creation.Release(); }
    }

    // A per-team reference count prevents retirement during a publish/export without serializing
    // independent publishers. The provider, not this bookkeeping, implements compare-and-swap.
    private readonly Dictionary<string, int> _publishing = new(StringComparer.Ordinal);
    private async Task<TeamResult> PublishOrExportAsync(TeamSnapshot team, TeamCommand command, string? actor, CancellationToken token)
    {
        lock (_gate)
        {
            team = Get(team.Id);
            _publishing[team.Id] = _publishing.GetValueOrDefault(team.Id) + 1;
        }
        try
        {
            return command.Action == "export"
                ? await ExportAsync(team, command.MemberId, actor, token).ConfigureAwait(false)
                : Publish(team, Require(command.MemberId), actor, token, command.VerifiedGeneration, command.Id);
        }
        finally
        {
            lock (_gate) if (--_publishing[team.Id] == 0) _publishing.Remove(team.Id);
        }
    }
}
