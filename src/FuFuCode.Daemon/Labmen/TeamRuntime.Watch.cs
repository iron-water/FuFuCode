using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // A phase change is transient. It invalidates a client projection, not a durable wait,
    // the activity bill, or the order of recently updated teams. No journal lock on event delivery.
    private TaskCompletionSource? _watchChanged;
    internal void NotifyTeamWatch() => Interlocked.Exchange(ref _watchChanged, null)?.TrySetResult();

    internal TeamResult WithActivity(TeamResult result, bool watch = false)
    {
        // Only direct control clients get this projection. Never acquire/load a session for display.
        foreach (var team in result.Teams)
        {
            for (var i = 0; i < team.Members.Length; ++i)
            {
                var member = team.Members[i];
                if (member.State == "running" && _hub.FindLive(member.Id)?.TeamActivity(watch) is { } activity)
                    team.Members[i] = member with { Activity = activity };
            }
        }
        return result;
    }

    internal (TeamResult Snapshot, Task Changed) CaptureTeamWatch()
    {
        TeamSnapshot[] teams;
        Task changed;
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            // Register before reading either source. A phase change during capture schedules
            // another snapshot; it cannot slip between the read and subscription.
            var watch = Volatile.Read(ref _watchChanged);
            if (watch == null) Volatile.Write(ref _watchChanged, watch = Signal());
            changed = watch.Task;
            teams = List();
        }
        return (WithActivity(new(teams.Select(t => View(t, null)).ToArray()), watch: true), changed);
    }
}
