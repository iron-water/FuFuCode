using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamHookTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }

    public static async Task LifecycleAsync()
    {
        var clock = new Clock();
        var actions = new List<string>();
        TeamSnapshot[] teams = [];
        var hooks = new TeamHooks(() => teams, (team, action) =>
        {
            actions.Add(team + "/" + action);
            return Task.CompletedTask;
        }, clock);
        var first = new object();
        var second = new object();
        var replacement = new object();
        void Expect(params string[] expected)
        {
            if (!actions.SequenceEqual(expected)) throw new InvalidOperationException("Unexpected hook transitions: " + string.Join(", ", actions));
            actions.Clear();
        }
        TeamSnapshot Snapshot(string state) => new("team", "goal", DateTimeOffset.UnixEpoch,
            [new("root", "root", "", "idle", null, "shared_rw"), new("child", "child", "", state, "root", "shared_rw")],
            [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));

        await hooks.SubscribeAsync(first, "one", "root", true);
        teams = [Snapshot("running")];
        await hooks.SubscribeAsync(second, "two", "child", new HostSubscribeArgs("child").ConversationHook);
        await hooks.DisconnectAsync(second, "two");
        await hooks.SubscribeAsync(first, "one", "child", true);
        await hooks.SubscribeAsync(first, "one", "root", false);
        await hooks.SubscribeAsync(replacement, "one", "child", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
        await hooks.DisconnectAsync(replacement, "one");
        await hooks.DisconnectAsync(replacement, "one");
        Expect("team/cancel");

        // A reconnect reuses the window ID, never a closed transport's owner token.
        first = new object();
        second = new object();
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.SubscribeAsync(second, "two", "child", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
        clock.Advance(TimeSpan.FromMinutes(5));
        await hooks.SubscribeAsync(second, "two", "child", false);
        Expect("team/suspend");
        teams = [Snapshot("suspended")];
        first = new object();
        await hooks.SubscribeAsync(first, "one", "child", true);
        await hooks.SubscribeAsync(first, "one", "child", true);
        Expect("team/resume");
        teams = [Snapshot("running")];
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1));
        await hooks.DisconnectAsync(first, "one");
        Expect("team/cancel");
        async Task OpenAndCloseAsync(bool stopping = false)
        {
            var owner = new object();
            await hooks.SubscribeAsync(owner, "one", "root", true);
            await hooks.DisconnectAsync(owner, "one", stopping);
        }
        await OpenAndCloseAsync(stopping: true);
        Expect();
        teams = [Snapshot("running") with { KeepAlive = "suspend" }];
        await OpenAndCloseAsync();
        Expect("team/suspend");
        teams = [Snapshot("running") with { KeepAlive = "finish" }];
        await OpenAndCloseAsync();
        Expect();
        teams = [Snapshot("running") with { KeepAlive = "cancel", Headless = true }];
        await OpenAndCloseAsync();
        Expect("team/cancel");
        teams = [Snapshot("running") with { Headless = true }];
        await OpenAndCloseAsync();
        Expect();

        teams = [Snapshot("idle") with { KeepAlive = "suspend" }];
        await OpenAndCloseAsync();
        Expect();
        teams = [teams[0] with { Inbox = [new("pending", "child", "root", "question", "ask", DateTimeOffset.UnixEpoch)] }];
        await OpenAndCloseAsync();
        Expect("team/suspend"); // An idle nonblocking question may still wake its sender on expiry.

        var barrier = false;
        var raced = new TeamHooks(() => teams, (team, action) =>
        {
            barrier = action == "suspend";
            actions.Add(team + "/" + action);
            return Task.CompletedTask;
        }, clock, isPaused: _ => barrier);
        teams = [Snapshot("running") with { KeepAlive = "suspend" }];
        var before = new object();
        await raced.MoveAsync(before, "window", "root");
        await raced.DisconnectAsync(before, "window");
        teams = [Snapshot("idle")]; // settlement won the race with the per-member suspension
        var after = new object();
        await raced.MoveAsync(after, "window", "child");
        await raced.MoveAsync(after, "window", "root");
        await raced.DisconnectAsync(after, "window");
        await raced.MoveAsync(new object(), "window", "root");
        Expect("team/suspend", "team/resume");

        var source = Snapshot("running");
        var destination = Snapshot("suspended") with
        {
            Id = "next",
            Members = [new("next-root", "operator", "", "idle", null, "none"),
                new("next-child", "member", "", "suspended", "next-root", "none")],
        };
        await FirstSummonAsync(source);
        await ReplacementAsync(source, destination);
        await QueuedCloseAsync(source, destination);
    }

    private static async Task FirstSummonAsync(TeamSnapshot team)
    {
        using var creation = new SemaphoreSlim(1, 1);
        var checks = new Checks();
        var owner = new object();
        var observed = new List<bool>();
        var effects = new List<string>();
        TeamSnapshot[] committed = [];
        TeamHooks? hooks = null;
        hooks = new TeamHooks(() =>
        {
            observed.Add(hooks!.HasInteractiveSubscriber("root"));
            return committed;
        }, (id, effect) =>
        {
            checks.Check(creation.CurrentCount == 1, "lifetime callbacks can acquire creation themselves");
            effects.Add(id + "/" + effect);
            return Task.CompletedTask;
        }, new Clock(), creation);

        await hooks.MoveAsync(owner, "window", "root");
        checks.Check(observed is [true], "publish the hook before resolving membership for the first time");
        // Reproduce SummonAsync's gate, headless read, delayed admission and single journal commit.
        await creation.WaitAsync();
        var headless = !hooks.HasInteractiveSubscriber("root");
        var closing = hooks.DisconnectAsync(owner, "window");
        checks.Check(!headless && !closing.IsCompleted && observed.Count == 1,
            "a close between first headless classification and commit cannot miss the new team");
        committed = [team with { Headless = headless }];
        creation.Release();
        await closing;
        checks.Check(observed is [true, false] && effects is ["team/cancel"],
            "last window closure applies to the first committed roster exactly once");
    }

    private static async Task ReplacementAsync(TeamSnapshot source, TeamSnapshot destination)
    {
        var checks = new Checks();
        var effects = new List<string>();
        var hooks = new TeamHooks(() => [destination, source], (team, action) =>
        {
            effects.Add(team + "/" + action);
            return Task.CompletedTask;
        }, new Clock());
        var slow = new object();
        var first = new object();
        var fresh = new object();
        hooks.BindConnection(slow, "window", TeamHooks.NextConnectionOrder());
        hooks.BindConnection(first, "window", TeamHooks.NextConnectionOrder());
        hooks.BindConnection(fresh, "window", TeamHooks.NextConnectionOrder());
        checks.Check(!hooks.HasInteractiveSubscriber("root"), "binding a transport before session load is not a hook");
        await hooks.MoveAsync(first, "window", "root");
        await hooks.MoveAsync(fresh, "window", "next-child");
        checks.Check(effects is ["team/cancel", "next/resume"], "a cross-team move leaves before entering regardless of list order");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.MoveAsync(first, "window", "next-child"),
            "a displaced transport cannot take ownership back even for the same target");
        await hooks.MoveAsync(first, "window", null);
        await hooks.DisconnectAsync(first, "window");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.MoveAsync(first, "window", "root"),
            "a late callback from a disconnected transport cannot acquire a new generation");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.SubscribeAsync(slow, "window", "root", true),
            "a delayed first subscription cannot move the replacement back across teams");
        checks.Check(!hooks.HasInteractiveSubscriber("root") && hooks.HasInteractiveSubscriber("next-child") && effects.Count == 2,
            "stale positive and negative signals do not affect either team");
        await hooks.MoveAsync(fresh, "window", null);
        await hooks.DisconnectAsync(fresh, "window");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.MoveAsync(slow, "window", "root"),
            "a superseded connection cannot resurrect the window after its replacement leaves");
        await hooks.DisconnectAsync(slow, "window");
        checks.Check(effects is ["team/cancel", "next/resume", "next/cancel"], "only the actual owner can close the replacement");

        var pending = new object();
        var release = new object();
        hooks.BindConnection(pending, "empty", TeamHooks.NextConnectionOrder());
        hooks.BindConnection(release, "empty", TeamHooks.NextConnectionOrder());
        await hooks.MoveAsync(release, "empty", null);
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.SubscribeAsync(pending, "empty", "root", true),
            "explicit release also fences an earlier session load before the first hook");
    }

    private static async Task QueuedCloseAsync(TeamSnapshot source, TeamSnapshot destination)
    {
        var checks = new Checks();
        var clock = new Clock();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new List<string>();
        var hooks = new TeamHooks(() => [source, destination], (id, action) =>
        {
            effects.Add(id + "/" + action);
            return action == "resume" ? resume.Task : Task.CompletedTask;
        }, clock);
        var first = new object();
        var second = new object();
        await hooks.MoveAsync(first, "first", "root");
        await hooks.MoveAsync(second, "second", "child");
        await hooks.DisconnectAsync(first, "first");
        var blocked = hooks.MoveAsync(new object(), "third", "next-root");
        clock.Advance(TimeSpan.FromMinutes(4));
        var close = hooks.DisconnectAsync(second, "second");
        clock.Advance(TimeSpan.FromMinutes(2));
        resume.SetResult();
        await Task.WhenAll(blocked, close);
        checks.Check(effects is ["next/resume", "team/suspend"],
            "five-minute lookback uses window event time, not time spent waiting behind a slow resume");
    }
}
