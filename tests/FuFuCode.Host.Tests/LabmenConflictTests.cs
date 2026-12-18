using System.Collections.Concurrent;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenConflictTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        await StoreWatchAsync(checks, token);
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmen-conflicts");
        var runtime = fixture.Runtime.Hub.Teams;
        var watch = new ControlledWatch();
        runtime.ConflictSourceFactory = () => watch;
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), token);
        var initial = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "edit independently",
            Tasks: [new("left", "left", "fork"), new("right", "right", "fork")]), token)).Teams.Single();
        var id = initial.Id;
        var left = initial.Members.Single(m => m.Name == "left").Id;
        var right = initial.Members.Single(m => m.Name == "right").Id;
        await client.TeamAsync(new("wait", id, left), token);
        await client.TeamAsync(new("wait", id, right), token);
        TeamSnapshot Snapshot() => runtime.List().Single(t => t.Id == id);
        static TeamNotice[] Facts(TeamSnapshot t) => t.Inbox.Where(n => n.Delivery == "conflict").ToArray();
        static int Edges(TeamSnapshot t) => t.Edges.Count(e => e.Kind == "conflict");
        Task<TeamResult> Send() => runtime.ExecuteAsync(new("send", id, right, Body: "coordinate"), left, token);
        var received = new HashSet<string>(StringComparer.Ordinal);
        async Task AwaitNotice(TeamNotice fact, string recipient, string peer)
        {
            // Subscribe replays the durable prefix before tailing live events. Match this exact
            // observation and peer, not a different passive result or the earlier journal intent.
            var (session, lease) = await fixture.Runtime.Hub.AcquireAsync(recipient, token);
            using (lease)
            {
                var log = ((NativeCSharpChatSession)session.Session.Chat).KernelEvents;
                await foreach (var e in log.Subscribe(token: token))
                {
                    if (e.Inbound is not { From: "host", Authority: InboundAuthority.Host, Delivery: InboundDelivery.Passive,
                        External: true, Refs: [var observed, var other] } inbound || observed != fact.Id || other != peer) continue;
                    received.Add(inbound.Id);
                    break;
                }
            }
            // DeliverAsync appends the delivered receipt and releases its pin after kernel receipt.
            // Rebind checks this very property. Never retry a rejected policy command.
            while (session.Busy) await Task.Delay(5, token);
        }
        checks.Check(watch.Polls > 0 && watch.Roots.Count == 2 && watch.Roots.Values.ToHashSet().SetEquals([left, right]) &&
            watch.Roots.Keys.All(p => Directory.Exists(p) && p.StartsWith(fixture.Layout.Root, StringComparison.OrdinalIgnoreCase)),
            "before dispatch the host baselines two distinct managed fork roots with their actual session IDs");
        await checks.ThrowsAsync<UnauthorizedAccessException>(Send, "fork siblings start without peer communication");

        // Block a real worker poll, not the journal. A board append must succeed while I/O is pending.
        var block = watch.PauseNext();
        var scan = runtime.SyncConflictWatchAsync(id);
        await block.Started.Task.WaitAsync(token);
        try
        {
            await Task.Run(() => runtime.ExecuteAsync(new("post", id, Title: "active", Body: "observation"), null, token), token)
                .WaitAsync(token);
            checks.Check(Snapshot().Board.Any(b => b.Title == "active"), "watch I/O never holds the journal gate");
        }
        finally { block.Resume.TrySetResult(); }
        await scan.WaitAsync(token);

        watch.Emit("../private.txt", left, right);
        watch.Emit("foreign.txt", left, root.Id);
        watch.Emit("same.txt", left, left);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(Edges(Snapshot()) == 0 && Facts(Snapshot()).Length == 0,
            "invalid paths, unknown roots and duplicate workspace IDs cannot create host facts or grants");

        watch.Emit("src/first.cs", left, right);
        // No command, checkpoint or forced sync follows: the continuous timer must see this.
        TeamSnapshot first;
        while (true)
        {
            var capture = runtime.CaptureTeamWatch();
            first = capture.Snapshot.Teams.Single(t => t.Id == id);
            if (Facts(first).Length != 0) break;
            await capture.Changed.WaitAsync(token);
        }
        var firstFact = Facts(first).Single();
        checks.Check(Edges(first) == 1 && firstFact is { From: "host", To: "human", Refs: { Length: 3 } refs } &&
            refs[0] == "src/first.cs" && refs.Skip(1).ToHashSet().SetEquals([left, right]) &&
            !firstFact.Body.Contains(fixture.Root, StringComparison.Ordinal), "timed poll journals a scoped warning and introduces only the two owners");
        await checks.ThrowsAsync<ArgumentException>(() => runtime.ExecuteAsync(new("resolve_conflict", id, Id: firstFact.Id), left, token),
            "a model cannot dismiss a host conflict");
        await AwaitNotice(firstFact, left, right);
        await AwaitNotice(firstFact, right, left);
        await Send();
        await client.TeamAsync(new("wait", id, right), token);
        watch.Emit("src/second.cs", right, left);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        var second = Snapshot();
        checks.Check(Edges(second) == 1 && Facts(second).Length == 2,
            "unresolved repeated observations do not duplicate facts or parallel grants");
        var secondFact = Facts(second).Single(n => n.Id != firstFact.Id);
        await AwaitNotice(secondFact, left, right);
        await AwaitNotice(secondFact, right, left);
        await client.TeamAsync(new("resolve_conflict", id, Id: firstFact.Id), token);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(watch.Resolved.Contains("src/first.cs") && Edges(Snapshot()) == 1,
            "resolving one observation acknowledges the source but keeps the other path's authorization");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("resolve_conflict", id, Id: firstFact.Id), token),
            "a stale conflict ID cannot remove the next warning");
        await client.TeamAsync(new("resolve_conflict", id, Id: secondFact.Id), token);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(Edges(Snapshot()) == 0 && Facts(Snapshot()).Length == 0 && watch.Resolved.Contains("src/second.cs"),
            "last observation removes the temporary edge and clears the matching pending path");
        await checks.ThrowsAsync<UnauthorizedAccessException>(Send, "routing is denied immediately after resolution");

        watch.Emit("src/third.cs", left, right);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Equal(1, Edges(Snapshot()), "a subsequent edit can open a new scoped introduction");
        var thirdFact = Facts(Snapshot()).Single();
        await AwaitNotice(thirdFact, left, right);
        await AwaitNotice(thirdFact, right, left);
        checks.Equal(6, received.Count, "both recipients received distinct passive host notices for all three observations");
        var restricted = await client.TeamAsync(new("policy", id, left, Policy: new(Edges: AgentEdges.Operator)), token);
        checks.Equal(0, Edges(restricted.Teams.Single()), "policy revocation is atomic with the journaled policy change");
        watch.Emit("src/blocked.cs", left, right);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(Facts(Snapshot()).Length == 2 && Edges(Snapshot()) == 0,
            "warning still reaches the human when either endpoint disallows Introduction");
        await checks.ThrowsAsync<UnauthorizedAccessException>(Send, "a co-edit never widens the member's current policy");
        var deniedFact = Facts(Snapshot()).Single(n => n.Refs![0] == "src/blocked.cs");
        await client.TeamAsync(new("policy", id, left, Policy: new(Reset: true)), token);
        watch.Emit("src/restart.cs", left, right);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Equal(1, Edges(Snapshot()), "fresh evidence can introduce authorized members after human reset");
        var restartFact = Facts(Snapshot()).Single(n => n.Refs![0] == "src/restart.cs");
        await AwaitNotice(restartFact, left, right);
        await AwaitNotice(restartFact, right, left);
        var extra = (await client.TeamAsync(new("summon", id, root.Id,
            Tasks: [new("new fork", "third", "fork")]), token)).Teams.Single();
        var third = extra.Members.Single(m => m.Name == "third").Id;
        await client.TeamAsync(new("wait", id, third), token);
        checks.Check(watch.Roots.Count == 3 && watch.Roots.Values.Contains(third) && Edges(Snapshot()) == 1,
            "adding a fork preserves existing subscriptions and conflict state");
        await client.TeamAsync(new("connect", id, left, OtherId: third), token);
        watch.Emit("src/explicit.cs", left, third);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        var explicitFact = Facts(Snapshot()).Single(n => n.Refs![0] == "src/explicit.cs");
        await AwaitNotice(explicitFact, left, third);
        await AwaitNotice(explicitFact, third, left);
        await client.TeamAsync(new("resolve_conflict", id, Id: explicitFact.Id), token);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(Snapshot().Edges.Any(e => e.From == left && e.To == third && e.Kind == "introduction") && Edges(Snapshot()) == 1,
            "acknowledging a co-edit cannot remove a permanent human introduction");
        watch.Emit("src/introduced-later.cs", right, third);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        var temporary = Facts(Snapshot()).Single(n => n.Refs![0] == "src/introduced-later.cs");
        await AwaitNotice(temporary, right, third);
        await AwaitNotice(temporary, third, right);
        checks.Equal(2, Edges(Snapshot()), "a second pair has only its own temporary route");
        await client.TeamAsync(new("connect", id, right, OtherId: third, TimeoutSeconds: 120), token);
        await client.TeamAsync(new("connect", id, third, OtherId: right), token);
        await client.TeamAsync(new("resolve_conflict", id, Id: temporary.Id), token);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(Edges(Snapshot()) == 1 && Snapshot().Edges.Single(e => e.Kind == "introduction" &&
            (e.From == right || e.To == right)).Expires == null,
            "a deliberate introduction can be added and extended during a conflict and survives resolution");
        var inFlight = watch.PauseNext();
        var polling = runtime.SyncConflictWatchAsync(id);
        await inFlight.Started.Task.WaitAsync(token);
        try
        {
            watch.Emit("src/stale.cs", right, third);
            await client.TeamAsync(new("stop", id, third), token);
        }
        finally { inFlight.Resume.TrySetResult(); }
        await polling.WaitAsync(token);
        await runtime.SyncConflictWatchAsync(id).WaitAsync(token);
        checks.Check(!watch.Roots.Values.Contains(third) && Facts(Snapshot()).All(n => !n.Refs!.Contains(third)) && Edges(Snapshot()) == 1,
            "a terminal owner is unregistered and a stale in-flight poll cannot grant authority");
        await fixture.RestartAsync();
        await fixture.Runtime.Hub.Teams.SyncConflictWatchAsync(id).WaitAsync(token);
        var after = fixture.Runtime.Hub.Teams.List().Single(t => t.Id == id);
        checks.Check(watch.Disposed && Edges(after) == 0 && after.Bill.Conflicts == 7 && after.Inbox.Any(n => n.Delivery == "conflict_interrupted"),
            "shutdown disposes the watch; replay retains warnings but never resurrects temporary authority");
        var path = Directory.EnumerateFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl", SearchOption.AllDirectories).Single();
        var events = File.ReadLines(path).Select(line => JsonSerializer.Deserialize<TeamEvent>(line)!).ToArray();
        var delivered = events.Where(e => e.Kind == "delivered" && e.Notice is { From: "host", Delivery: "passive" })
            .Select(e => e.Notice!.DeliveryId).ToHashSet(StringComparer.Ordinal);
        checks.Check(received.Count == 12 && received.IsSubsetOf(delivered) &&
            !events.Any(e => e.Kind == "intent" && e.Notice?.Refs?.FirstOrDefault() == deniedFact.Id),
            "each kernel receipt has a matching delivery journal entry; restricted participants received no notification");
        checks.Check(events.Count(e => e.Kind == "workspace_conflict") == 7 && events.Count(e => e.Kind == "conflict_resolved") == 4 &&
            events.Any(e => e.Kind == "conflict_watch_degraded") && events.Any(e => e.Kind == "conflict_watch_reset") &&
            events.Any(e => e.Kind == "intent" && e.Notice is { From: "host", Delivery: "passive" } n && n.Refs?.FirstOrDefault() == firstFact.Id),
            "conflict facts, passive notifications, fallback, explicit resolution and restart are durable journal events");
    }

    private static async Task StoreWatchAsync(Checks checks, CancellationToken token)
    {
        using var source = WorkspaceBranch.OpenConflictWatch(TimeSpan.FromMilliseconds(1));
        if (source == null) return; // The optional provider is absent in shadow-only distributions.
        var root = Fixture.NewRoot("watch");
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
            source.Add(a, "left");
            source.Add(b, "right");
            checks.Equal(0, source.Poll(token).Pending.Length, "real Store watch establishes a baseline");
            File.WriteAllText(Path.Combine(a, "shared.txt"), "one");
            await Task.Delay(10, token);
            checks.Equal(0, source.Poll(token).Pending.Length, "a single edited workspace is not a conflict");
            File.WriteAllText(Path.Combine(b, "shared.txt"), "two");
            WorkspaceBranch.WatchPoll scan;
            do
            {
                await Task.Delay(10, token);
                scan = source.Poll(token);
            }
            while (scan.Pending.Length == 0);
            var observed = scan.Pending.Single();
            checks.Check(observed.RelativePath == "shared.txt" && observed.Members.ToHashSet().SetEquals(["left", "right"]) &&
                source.Poll(token).Pending.Length == 1, "real Store watch correlates edits across polls and retains unresolved paths");
            source.Resolve(observed.RelativePath);
            source.Remove(b);
            checks.Equal(0, source.Poll(token).Pending.Length, "real Store resolution clears accumulated state");
        }
        finally { Fixture.TryDelete(root); }
    }

    private sealed class ControlledWatch : WorkspaceBranch.IConflictWatch
    {
        public readonly ConcurrentDictionary<string, string> Roots = new();
        public readonly ConcurrentBag<string> Resolved = [];
        private readonly ConcurrentDictionary<string, WorkspaceBranch.PathConflict> _pending = new();
        private Pause? _pause;
        public int Polls;
        public bool Disposed;
        public sealed class Pause
        {
            public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public Pause PauseNext() => _pause = new();
        public void Emit(string path, params string[] members) => _pending[path] = new(path, members);
        public void Add(string root, string memberId) => Roots[root] = memberId;
        public void Remove(string root) => Roots.TryRemove(root, out _);
        public void Dispose() => Disposed = true;
        public void Resolve(string path)
        {
            Resolved.Add(path);
            _pending.TryRemove(path, out _);
        }
        public WorkspaceBranch.WatchPoll Poll(CancellationToken token)
        {
            if (Interlocked.Exchange(ref _pause, null) is { } pause)
            {
                pause.Started.TrySetResult();
                pause.Resume.Task.Wait(token);
            }
            return new(_pending.Values.ToArray(), ++Polls == 1 ? [new(Roots.Values.First(), false)] : []);
        }
    }
}
