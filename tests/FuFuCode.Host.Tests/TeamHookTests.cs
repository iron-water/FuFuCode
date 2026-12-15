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

        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.SubscribeAsync(second, "two", "child", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
        clock.Advance(TimeSpan.FromMinutes(5));
        await hooks.SubscribeAsync(second, "two", "child", false);
        Expect("team/suspend");
        teams = [Snapshot("suspended")];
        await hooks.SubscribeAsync(first, "one", "child", true);
        await hooks.SubscribeAsync(first, "one", "child", true);
        Expect("team/resume");
        teams = [Snapshot("running")];
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1));
        await hooks.DisconnectAsync(first, "one");
        Expect("team/cancel");
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.DisconnectAsync(first, "one", stopping: true);
        Expect();

        teams = [Snapshot("running") with { KeepAlive = "suspend" }];
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.DisconnectAsync(first, "one");
        Expect("team/suspend");
        teams = [Snapshot("running") with { KeepAlive = "finish" }];
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
        teams = [Snapshot("running") with { KeepAlive = "cancel", Headless = true }];
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.DisconnectAsync(first, "one");
        Expect("team/cancel");
        teams = [Snapshot("running") with { Headless = true }];
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
    }
}
