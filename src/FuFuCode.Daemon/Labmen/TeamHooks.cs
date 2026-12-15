using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Tracks interactive windows across subscription replay, member changes and transport replacement.</summary>
internal sealed class TeamHooks(Func<TeamSnapshot[]> list, Func<string, string, Task> setLifetime, TimeProvider clock)
{
    internal TeamHooks(TeamRuntime runtime) : this(runtime.List, runtime.SetLifetimeAsync, TimeProvider.System) { }

    private sealed record Window(object Owner, string Session);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _winLock = new();
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Team, string Window), long> _closed = [];
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(5);

    internal bool HasInteractiveSubscriber(string sessionId)
    {
        lock (_winLock) return _windows.Values.Any(w => w.Session == sessionId);
    }

    internal Task SubscribeAsync(object owner, string window, string session, bool interactive) =>
        ChangeAsync(owner, window, session, interactive, false);

    // Unlike unsubscribe, moving a window doesn't need the retained session's socket. The old and new
    // memberships are compared in one transition, so moving between teammates never briefly closes a team.
    internal Task MoveAsync(object owner, string window, string? session) =>
        ChangeAsync(owner, window, session, session is not null, false);

    internal Task DisconnectAsync(object owner, string window, bool stopping = false) =>
        ChangeAsync(owner, window, null, false, stopping);

    private async Task ChangeAsync(object owner, string window, string? session, bool interactive, bool stopping)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Window? previous;
            lock (_winLock) _windows.TryGetValue(window, out previous);
            // A replaced connection may still report a late unsubscribe or disconnect.
            if (!interactive && (previous?.Owner != owner || session != null && previous.Session != session)) return;
            if (interactive && previous?.Session == session)
            {
                lock (_winLock) _windows[window] = new(owner, session!);
                return;
            }
            if (stopping)
            {
                lock (_winLock) _windows.Remove(window);
                return;
            }

            var now = clock.GetTimestamp();
            foreach (var pair in _closed)
                if (clock.GetElapsedTime(pair.Value, now) > Lookback) _closed.Remove(pair.Key);

            // Resolve membership at transition time. The conversation can predate its team.
            var teams = list();
            lock (_winLock)
            {
                if (interactive) _windows[window] = new(owner, session!);
                else _windows.Remove(window);
            }
            foreach (var team in teams)
            {
                if (team.RunsWithoutWindow) continue;
                bool Includes(string? id) => id != null && team.Members.Any(m => m.Id == id);
                var left = Includes(previous?.Session);
                var entered = interactive && Includes(session);
                if (left == entered) continue;
                if (left) _closed[(team.Id, window)] = now;
                // Only the first opening and the final closing change the team's lifetime.
                bool otherWindow;
                lock (_winLock) otherWindow = _windows.Any(w => w.Key != window && Includes(w.Value.Session));
                if (otherWindow) continue;
                if (entered)
                {
                    if (team.Members.Any(m => m.State == "suspended"))
                        await setLifetime(team.Id, "resume").ConfigureAwait(false);
                }
                else if (team.Members.Any(m => m.State is "running" or "suspended"))
                {
                    var multiple = _closed.Keys.Any(k => k.Team == team.Id && k.Window != window);
                    var decision = team.KeepAlive switch
                    {
                        "suspend" or "cancel" => team.KeepAlive,
                        _ => multiple ? "suspend" : "cancel"
                    };
                    await setLifetime(team.Id, decision).ConfigureAwait(false);
                }
            }
        }
        finally { _gate.Release(); }
    }
}
