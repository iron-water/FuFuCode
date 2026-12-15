using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // Capture the same signal Save completes, together with the snapshot it follows. No gap between
    // initial enumeration and subscription, and no serialization or network I/O under the journal lock.
    internal (TeamResult Snapshot, Task Changed) CaptureTeamWatch()
    {
        TeamSnapshot[] teams;
        Task changed;
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            teams = List();
            changed = _changed.Task;
        }
        return (new(teams.Select(t => View(t, null)).ToArray()), changed);
    }
}
