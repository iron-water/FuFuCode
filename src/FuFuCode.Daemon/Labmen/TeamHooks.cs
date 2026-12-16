using System.Runtime.CompilerServices;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Tracks interactive windows across subscription replay, member changes and transport replacement.</summary>
internal sealed class TeamHooks(Func<TeamSnapshot[]> list, Func<string, string, Task> setLifetime, TimeProvider clock,
    SemaphoreSlim? creation = null, Func<string, bool>? isPaused = null)
{
    internal TeamHooks(TeamRuntime runtime, SemaphoreSlim creationGate)
        : this(runtime.List, runtime.SetLifetimeAsync, TimeProvider.System, creationGate, runtime.HasWindowBarrier) { }

    // A transport has a host-issued order before its first request. Keep the high-water mark even
    // after an explicit release, until all transports bound to this window have disconnected.
    private sealed class Window
    {
        public int Connections;
        public long Latest;
        public string? Session;
    }

    private sealed class Connection(string window, long order)
    {
        public string Window { get; } = window;
        public long Order { get; } = order;
        public bool Closed;
    }

    // A late callback keeps its owner token alive, but the hook table must not keep closed sockets alive.
    private readonly ConditionalWeakTable<object, Connection> _connections = new();
    private static long _nextOrder;
    internal static long NextConnectionOrder() => Interlocked.Increment(ref _nextOrder);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _winLock = new();
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Team, string Window), long> _closed = [];
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(5);

    // Register before a session load can yield. A pending registration is not an interactive hook.
    internal void BindConnection(object owner, string window, long order)
    {
        lock (_winLock) Register(owner, window, order);
    }

    private Connection Register(object owner, string window, long order)
    {
        var connection = new Connection(window, order);
        _connections.Add(owner, connection);
        if (!_windows.TryGetValue(window, out var slot)) _windows.Add(window, slot = new());
        slot.Connections++;
        return connection;
    }

    // An idle member may still be waiting for a nonblocking reply. Revocation or expiry of
    // its route can wake the asker without any client input, so last-window rules still apply.
    internal static bool HasPendingWork(TeamSnapshot team) =>
        team.Members.Any(m => m.State is "running" or "suspended") ||
        team.Inbox.Any(n => n.Delivery == "ask" && n.To != "human");

    internal bool HasInteractiveSubscriber(string sessionId)
    {
        lock (_winLock) return _windows.Values.Any(w => w.Session == sessionId);
    }

    internal Task SubscribeAsync(object owner, string window, string session, bool interactive) =>
        interactive ? ChangeAsync(owner, window, session) : ChangeAsync(owner, window, null, unsubscribe: session);

    // Directly migrate between conversations; a retained session's socket need not be torn down.
    internal Task MoveAsync(object owner, string window, string? session) =>
        ChangeAsync(owner, window, session);

    internal Task DisconnectAsync(object owner, string window, bool stopping = false) =>
        ChangeAsync(owner, window, null, disconnect: true, stopping: stopping);

    private async Task ChangeAsync(object owner, string window, string? session, string? unsubscribe = null,
        bool disconnect = false, bool stopping = false)
    {
        var now = clock.GetTimestamp();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Window slot;
            long order;
            string? previous;
            lock (_winLock)
            {
                if (!_connections.TryGetValue(owner, out var connection))
                {
                    if (session == null) return;
                    connection = Register(owner, window, NextConnectionOrder());
                }
                if (connection.Closed || connection.Window != window)
                {
                    if (session == null) return;
                    throw new InvalidOperationException("该对话窗口连接已失效。");
                }
                slot = _windows[window];
                order = connection.Order;
                previous = slot.Session;
                // A late disconnect or a retained session's unsubscribe can only release its own
                // current hook. An explicit move (including null) establishes the new generation.
                if (order < slot.Latest)
                {
                    if (session == null) return;
                    throw new InvalidOperationException("该窗口已由更新的连接接管。");
                }
                if ((disconnect || unsubscribe != null) && order != slot.Latest) return;
                if (unsubscribe != null && previous != unsubscribe) return;
                if (previous == session)
                {
                    slot.Latest = order;
                    return;
                }
                if (stopping)
                {
                    slot.Session = null;
                    return;
                }
            }

            // Summon holds this same gate from the initial Headless decision through the journal
            // commit. Either it sees this mutation, or we see its team. Never hold it across
            // setLifetime: cancellation itself needs the creation gate.
            TeamSnapshot[] teams;
            if (creation != null) await creation.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_winLock)
                {
                    slot.Latest = order;
                    slot.Session = session;
                }
                teams = list();
            }
            finally { creation?.Release(); }

            foreach (var pair in _closed)
                if (clock.GetElapsedTime(pair.Value, now) > Lookback) _closed.Remove(pair.Key);

            TeamSnapshot? Find(string? id) => id == null ? null : teams.FirstOrDefault(t => t.Members.Any(m => m.Id == id));
            var left = Find(previous);
            var entered = Find(session);
            if (left?.Id == entered?.Id) return;
            // A cross-team switch has two independent obligations, in a fixed order regardless of
            // the team's sort position. A retiring source must not prevent the destination resuming.
            try
            {
                if (left is { RunsWithoutWindow: false })
                {
                    _closed[(left.Id, window)] = now;
                    if (!OtherWindow(left) && HasPendingWork(left))
                    {
                        var multiple = _closed.Keys.Any(k => k.Team == left.Id && k.Window != window);
                        var decision = left.KeepAlive switch
                        {
                            "suspend" or "cancel" => left.KeepAlive,
                            _ => multiple ? "suspend" : "cancel"
                        };
                        await setLifetime(left.Id, decision).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                // A last turn can settle while the host establishes the window barrier. The
                // next real window must release it even if no member is suspended any more.
                if (entered is { RunsWithoutWindow: false } && !OtherWindow(entered) &&
                    (entered.Members.Any(m => m.State == "suspended") || isPaused?.Invoke(entered.Id) == true))
                    await setLifetime(entered.Id, "resume").ConfigureAwait(false);
            }

            bool OtherWindow(TeamSnapshot team)
            {
                lock (_winLock) return _windows.Any(w => w.Key != window && w.Value.Session is { } id && team.Members.Any(m => m.Id == id));
            }
        }
        finally
        {
            if (disconnect)
            {
                lock (_winLock)
                {
                    if (_connections.TryGetValue(owner, out var connection) && !connection.Closed && connection.Window == window)
                    {
                        connection.Closed = true;
                        if (--_windows[window].Connections == 0) _windows.Remove(window);
                    }
                }
            }
            _gate.Release();
        }
    }
}
