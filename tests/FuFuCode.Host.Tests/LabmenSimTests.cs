using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// Seeded deterministic pure-memory simulation of Labmen hooks, durable journal projection,
/// receipt deduplication, billing monotonicity, and settlement recovery invariants.
/// Zero HostRuntime, zero HTTP, zero Task.Delay.
/// </summary>
internal static class LabmenSimTests
{
    private sealed class VirtualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public DateTimeOffset UtcNowOffset => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private sealed class WindowSlot(string window)
    {
        public string Window { get; } = window;
        public object Owner { get; set; } = new();
        public string? Session { get; set; }
        public bool Connected { get; set; } = true;
    }

    public static async Task RunAsync()
    {
        var checks = new Checks();
        foreach (var seed in new[] { 20261219, 42, 1337 })
        {
            await SimulateHooksAsync(checks, seed, steps: 200);
            SimulateProjectionAndBilling(checks, seed, steps: 200);
            SimulateRecoveryBoundary(checks, seed, steps: 120);
        }
        Console.WriteLine($"Labmen deterministic simulation passed ({checks.Passed} assertions).");
    }

    private static async Task SimulateHooksAsync(Checks checks, int seed, int steps)
    {
        var rng = new Random(seed);
        var clock = new VirtualClock();
        string[] sessions = ["root", "m1", "m2", "t2-root", "t2-m1"];
        string[] keepAlives = ["auto", "suspend", "cancel", "finish"];
        var stateA = "running";
        var stateB = "running";
        var keepA = "auto";
        var keepB = "auto";
        var headlessA = false;
        var headlessB = false;
        var effects = new List<(string Team, string Action)>();

        TeamSnapshot[] Snapshot() =>
        [
            new("a", "goal-a", clock.UtcNowOffset,
                [new("root", "root", "", "idle", null, "none"), new("m1", "m1", "", stateA, "root", "none"), new("m2", "m2", "", "idle", "root", "none")],
                [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0), Headless: headlessA, KeepAlive: keepA),
            new("b", "goal-b", clock.UtcNowOffset,
                [new("t2-root", "r2", "", "idle", null, "none"), new("t2-m1", "c2", "", stateB, "t2-root", "none")],
                [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0), Headless: headlessB, KeepAlive: keepB),
        ];

        var hooks = new TeamHooks(Snapshot, (team, action) =>
        {
            effects.Add((team, action));
            if (team == "a")
            {
                if (action == "suspend" && stateA == "running") stateA = "suspended";
                else if (action == "resume" && stateA == "suspended") stateA = "running";
                else if (action == "cancel") stateA = "canceled";
            }
            else
            {
                if (action == "suspend" && stateB == "running") stateB = "suspended";
                else if (action == "resume" && stateB == "suspended") stateB = "running";
                else if (action == "cancel") stateB = "canceled";
            }
            return Task.CompletedTask;
        }, clock);

        var windows = new[] { new WindowSlot("w1"), new WindowSlot("w2"), new WindowSlot("w3") };
        foreach (var w in windows)
            hooks.BindConnection(w.Owner, w.Window, TeamHooks.NextConnectionOrder());

        for (var step = 0; step < steps; step++)
        {
            clock.Advance(TimeSpan.FromSeconds(rng.Next(0, 180)));
            var w = windows[rng.Next(windows.Length)];
            var op = rng.Next(100);
            var effectsBefore = effects.Count;

            if (op < 10)
            {
                keepA = keepAlives[rng.Next(keepAlives.Length)];
                keepB = keepAlives[rng.Next(keepAlives.Length)];
                headlessA = rng.Next(4) == 0;
                headlessB = rng.Next(4) == 0;
                if (stateA == "canceled" && rng.Next(3) == 0) stateA = "running";
                if (stateB == "canceled" && rng.Next(3) == 0) stateB = "running";
                continue;
            }

            if (op < 25)
            {
                // Reconnect transport with a higher connection order; stale owner must never hijack the window.
                var stale = w.Owner;
                var fresh = new object();
                hooks.BindConnection(fresh, w.Window, TeamHooks.NextConnectionOrder());
                await hooks.MoveAsync(fresh, w.Window, sessions[rng.Next(sessions.Length)]);
                var target = sessions[rng.Next(sessions.Length)];
                var rejected = false;
                try { await hooks.MoveAsync(stale, w.Window, target); }
                catch (InvalidOperationException) { rejected = true; }
                checks.Check(rejected, $"seed={seed} step={step}: superseded connection cannot take over {w.Window}");
                await hooks.DisconnectAsync(stale, w.Window);
                w.Owner = fresh;
                w.Connected = true;
                // Reflect the session fresh moved into.
                w.Session = sessions.FirstOrDefault(s => hooks.HasInteractiveSubscriber(s) && s != null);
                continue;
            }

            if (op < 55)
            {
                var target = sessions[rng.Next(sessions.Length)];
                if (!w.Connected)
                {
                    w.Owner = new object();
                    hooks.BindConnection(w.Owner, w.Window, TeamHooks.NextConnectionOrder());
                    w.Connected = true;
                }
                await hooks.MoveAsync(w.Owner, w.Window, target);
                w.Session = target;
            }
            else if (op < 80)
            {
                await hooks.DisconnectAsync(w.Owner, w.Window);
                w.Connected = false;
                w.Session = null;
            }
            else
            {
                var target = sessions[rng.Next(sessions.Length)];
                if (!w.Connected)
                {
                    w.Owner = new object();
                    hooks.BindConnection(w.Owner, w.Window, TeamHooks.NextConnectionOrder());
                    w.Connected = true;
                }
                await hooks.SubscribeAsync(w.Owner, w.Window, target, interactive: rng.Next(2) == 0);
            }

            // Invariant 1: RunsWithoutWindow teams (KeepAlive=="finish" or Headless&&auto) never receive cancel/suspend from window hooks.
            foreach (var (team, action) in effects.Skip(effectsBefore))
            {
                var isHeadless = team == "a" ? headlessA : headlessB;
                var keep = team == "a" ? keepA : keepB;
                var runsWithoutWindow = keep == "finish" || (keep == "auto" && isHeadless);
                if (runsWithoutWindow && action is "cancel" or "suspend")
                    checks.Check(false, $"seed={seed} step={step}: RunsWithoutWindow team {team} (headless={isHeadless}, keep={keep}) received {action}");
                if (keep == "suspend" && action == "cancel")
                    checks.Check(false, $"seed={seed} step={step}: keepAlive=suspend team {team} received cancel");
            }
        }

        // Clean disconnect leaves no dangling interactive subscribers.
        foreach (var w in windows)
            if (w.Connected) await hooks.DisconnectAsync(w.Owner, w.Window);
        checks.Check(sessions.All(s => !hooks.HasInteractiveSubscriber(s)),
            $"seed={seed}: all disconnected windows release every subscriber");
    }

    private static void SimulateProjectionAndBilling(Checks checks, int seed, int steps)
    {
        var rng = new Random(seed);
        var proj = new TeamProjection();
        var t = DateTimeOffset.UnixEpoch;
        var rootId = new AgentIdentity("root", "sim");
        var m1Id = rootId.Delegate("m1", "sim", "worker", new AgentPermissions());
        var m2Id = rootId.Delegate("m2", "sim", "worker", new AgentPermissions());

        TeamMember[] members =
        [
            new("root", "root", "lead", "idle", null, "none", Identity: rootId),
            new("m1", "m1", "work", "running", "root", "none", Identity: m1Id),
            new("m2", "m2", "work", "running", "root", "none", Identity: m2Id),
        ];
        var initial = new TeamSnapshot("sim", "goal", t, members, [new("root", "m1", "operator"), new("root", "m2", "operator")],
            [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
        var created = proj.Diff("summon", initial, null);
        proj.Apply(created);

        var prevBill = proj.Current!.Bill;
        var deliveredIds = new HashSet<string>(StringComparer.Ordinal);
        var pendingList = new List<TeamNotice>();
        var nextNoticeId = 1;
        string[] states = ["idle", "running", "suspended", "failed", "canceled"];

        for (var step = 0; step < steps; step++)
        {
            t = t.AddSeconds(rng.Next(0, 30));
            var cur = TeamProjection.Copy(proj.Current!);
            var action = rng.Next(4);
            TeamEvent ev;

            if (action == 0)
            {
                var idx = rng.Next(cur.Members.Length);
                var m = cur.Members[idx];
                var nextState = states[rng.Next(states.Length)];
                cur.Members[idx] = m with
                {
                    State = nextState,
                    Tokens = m.Tokens + rng.Next(0, 50),
                    Activity = rng.Next(2) == 0 ? "transient-phase" : null,
                };
                ev = proj.Diff("updated", cur with { Updated = t }, null);
            }
            else if (action == 1)
            {
                var id = $"n{nextNoticeId++}";
                var delivery = rng.Next(3) == 0 ? "ask" : "send";
                var from = rng.Next(2) == 0 ? "root" : "m1";
                var to = from == "root" ? "m1" : "root";
                var notice = new TeamNotice(id, from, to, $"body-{id}", delivery, t);
                ev = proj.Diff("intent", cur with { Updated = t }, notice);
                pendingList.Add(notice);
            }
            else if (action == 2 && pendingList.Count > 0)
            {
                // Intentionally allow duplicate delivery attempts to verify idempotency.
                var idx = rng.Next(pendingList.Count);
                var notice = pendingList[idx];
                ev = proj.Diff("delivered", cur with { Updated = t }, notice);
                deliveredIds.Add(notice.DeliveryId);
            }
            else
            {
                proj.AfterRestart = rng.Next(4) == 0;
                ev = proj.Diff("checkpoint", cur with { Updated = t }, null);
            }

            proj.Apply(ev);
            proj.AfterRestart = false;

            var snap = proj.Current!;
            // Invariant 2: transient activity is never persisted into journal snapshots.
            checks.Check(snap.Members.All(m => m.Activity == null), $"seed={seed} step={step}: no transient activity leaked");
            // Invariant 3: monotonic cumulative billing counters.
            checks.Check(snap.Bill.ActiveSeconds >= prevBill.ActiveSeconds &&
                         snap.Bill.WaitSeconds >= prevBill.WaitSeconds &&
                         snap.Bill.WallSeconds >= prevBill.WallSeconds &&
                         snap.Bill.Tokens >= prevBill.Tokens &&
                         snap.Bill.Messages >= prevBill.Messages &&
                         snap.Bill.Questions >= prevBill.Questions,
                $"seed={seed} step={step}: bill counters stay monotonic");
            // Invariant 4: delivered receipt count never exceeds distinct delivered IDs.
            checks.Check(snap.Bill.Messages <= deliveredIds.Count,
                $"seed={seed} step={step}: messages deduplicated ({snap.Bill.Messages} <= {deliveredIds.Count})");
            prevBill = snap.Bill;
        }
    }

    private static void SimulateRecoveryBoundary(Checks checks, int seed, int steps)
    {
        var rng = new Random(seed);
        var identity = new AgentIdentity("m1", "sim");
        for (var i = 0; i < steps; i++)
        {
            var settledThrough = rng.Next(0, 5);
            var startSeq = settledThrough + rng.Next(0, 4);
            var terminalSeq = startSeq + rng.Next(1, 5);
            var includeAgentTag = rng.Next(3) != 0;
            var outcomeChoice = rng.Next(3) switch
            {
                0 => SessionOutcome.Completed,
                1 => SessionOutcome.Failed,
                _ => SessionOutcome.Suspended,
            };
            var member = new TeamMember("m1", "m1", "work", "suspended", "root", "none",
                Identity: identity, SettledThrough: settledThrough);
            var events = new List<KernelEvent>
            {
                new("turn-started") { Sequence = startSeq, Agent = includeAgentTag ? identity : null },
                new("settled", Detail: $"{outcomeChoice}:ok") { Sequence = terminalSeq, Agent = includeAgentTag ? identity : null },
            };
            var addNewWorkAfter = rng.Next(4) == 0;
            if (addNewWorkAfter)
                events.Add(new("turn-started") { Sequence = terminalSeq + 1, Agent = identity });

            var addUnconsumedPending = rng.Next(4) == 0;
            TeamNotice[] pending = addUnconsumedPending
                ? [new("p1", "root", "m1", "hi", "send", DateTimeOffset.UnixEpoch)]
                : [];
            var consumePending = addUnconsumedPending && rng.Next(2) == 0;
            if (consumePending)
                events.Insert(1, new("consumed") { Sequence = startSeq + 1, ConsumedInboundId = pending[0].DeliveryId, Agent = includeAgentTag ? identity : null });

            var result = TeamRuntime.RecoverableOutcome("sim", member, events, pending);
            var expectedRecoverable = startSeq > settledThrough &&
                                      startSeq < terminalSeq &&
                                      !addNewWorkAfter &&
                                      outcomeChoice != SessionOutcome.Suspended &&
                                      (settledThrough > 0 || includeAgentTag) &&
                                      (!addUnconsumedPending || consumePending);
            if (expectedRecoverable)
                checks.Equal(outcomeChoice, result, $"seed={seed} rec={i}: expected recoverable {outcomeChoice}");
            else
                checks.Check(result is null, $"seed={seed} rec={i}: refused unsafe recovery");
        }
    }
}
