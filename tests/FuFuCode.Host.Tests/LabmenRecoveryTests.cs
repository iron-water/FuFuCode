using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenRecoveryTests
{
    public static async Task ReconcileAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        string id, child;
        long terminal;
        await using (var client = await fixture.ConnectAsync("journal-before-restart"))
        {
            var root = await fixture.CreateSessionAsync(client);
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "once-only"))).Teams.Single();
            id = team.Id;
            var done = (await client.TeamAsync(new("wait", id, TimeoutSeconds: 15))).Teams.Single();
            var member = done.Members.Single(m => m.OperatorId == root.Id);
            child = member.Id;
            terminal = member.SettledThrough;
            check.Check(terminal > 0 && done.RunsWithoutWindow, "headless member recorded its kernel watermark");
            var (session, pin) = await fixture.Runtime.Hub.AcquireAsync(child, default);
            using (pin)
            {
                var events = ((NativeCSharpChatSession)session.Session.Chat).KernelEvents.Read();
                var stale = member with { SettledThrough = 0, State = "suspended" };
                SessionOutcome? Outcome(params KernelEvent[] tail) => TeamRuntime.RecoverableOutcome(id, stale, [.. events, .. tail], []);
                check.Equal(SessionOutcome.Completed, Outcome(), "the terminal belongs to this member");
                check.Check(TeamRuntime.RecoverableOutcome(id, member, events, []) == null, "already projected settlement is not new");
                check.Check(Outcome(new KernelEvent("turn-started") { Sequence = terminal + 1 }) == null, "new unfinished turn wins");
                var after = new KernelEvent("inbound") { Sequence = terminal + 1, Inbound = new("new", "host", "work") };
                check.Check(Outcome(after) == null, "unconsumed work prevents folding an old completion");
                check.Equal(SessionOutcome.Completed, Outcome(after with { Inbound = after.Inbound! with { Delivery = InboundDelivery.Passive } }),
                    "passive reminders cannot trigger a second turn");
                check.Check(TeamRuntime.RecoverableOutcome(id, stale, events,
                    [new("late", "host", child, "work", "wake", DateTimeOffset.UtcNow)]) == null, "undelivered intent wins over old completion");
            }
        }

        var requests = fixture.Model.StreamingRequests;
        // Crash just after the receiver finished, before either the receipt or the team result was appended.
        await fixture.RestartAsync(() =>
        {
            var path = Directory.GetFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl", SearchOption.AllDirectories).Single();
            var lines = File.ReadAllLines(path);
            var through = Array.FindIndex(lines, line => JsonSerializer.Deserialize<TeamEvent>(line) is
                { Kind: "summon", Intents: [{ Delivery: "wake" }] });
            check.Check(through >= 0, "found initial wake intent");
            File.WriteAllText(path, string.Join('\n', lines.Take(through + 1)) + "\n");
        });
        await using var reopened = await fixture.ConnectAsync("journal-recovered");
        var recovered = (await reopened.TeamAsync(new("wait", id, TimeoutSeconds: 15))).Teams.Single();
        var final = recovered.Members.Single(m => m.Id == child);
        check.Check(final.State == "idle" && final.SettledThrough == terminal && final.Result?.Contains("Hello world") == true,
            "reconcile from kernel without re-running");
        check.Equal(1, recovered.Inbox.Count(n => n.From == child && n.Delivery == "result"), "one completion report");
        check.Equal(requests, fixture.Model.StreamingRequests, "reconciliation did not call the provider");
    }

    public static async Task ReplyDuringCommandAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync(TimeSpan.FromMilliseconds(250));
        string id, root;
        await using (var first = await fixture.ConnectAsync("start-team"))
        {
            root = (await first.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"))).Id;
            id = (await first.TeamAsync(new("summon", MemberId: root, Goal: "bring up team"))).Teams.Single().Id;
            await first.TeamAsync(new("wait", id, TimeoutSeconds: 15));
        }
        await fixture.RestartAsync();
        await using var client = await fixture.ConnectAsync("nonblocking-reply");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var release = Path.Combine(fixture.ProjectDirectory, "finish.command");
        var command = OperatingSystem.IsWindows()
            ? new { command = "Set-Content started.command ready; while (!(Test-Path finish.command)) { Start-Sleep -Milliseconds 50 }; Write-Output finished", shell = "pwsh" }
            : new { command = "touch started.command; while [ ! -f finish.command ]; do sleep 0.05; done; echo finished", shell = "sh" };
        fixture.Model.ToolCalls.Enqueue(("msg", """{"action":"ask","memberId":"human","body":"live-question","blocking":false}"""));
        fixture.Model.ToolCalls.Enqueue(("run_command", JsonSerializer.Serialize(command)));
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "ask then continue working"));
            while (!File.Exists(Path.Combine(fixture.ProjectDirectory, "started.command"))) await Task.Delay(25, limit.Token);
            var session = fixture.Runtime.Hub.FindLive(root)!;
            var native = (NativeCSharpChatSession)session.Session.Chat;
            check.Check(native.TerminalFacts.Unknown.Count != 0 && session.State.Busy, "dispatched external command still owns the turn");
            var question = (await client.TeamAsync(new("status", id))).Teams.Single().Inbox.Single(n => n.Delivery == "ask");
            await client.TeamAsync(new("reply", id, Body: "continue-approved", InReplyTo: question.DeliveryId));
            while (!native.KernelEvents.Read().Any(e => e.Inbound?.Body == "continue-approved")) await Task.Delay(25, limit.Token);
            while (session.State.Busy || session.State.BackgroundCommands.Count == 0) await Task.Delay(25, limit.Token);
            await Task.Delay(600, limit.Token);
            check.Check(session.Busy && ReferenceEquals(session, fixture.Runtime.Hub.FindLive(root)), "live background worker prevents idle eviction");
            check.Check(fixture.Model.Requests.Any(r => r.Contains("continue-approved", StringComparison.Ordinal)), "reply reached the active model");
        }
        finally { File.WriteAllText(release, "done"); }
        while (fixture.Runtime.Hub.FindLive(root) != null) await Task.Delay(25, limit.Token);
        var (reloaded, lease) = await fixture.Runtime.Hub.AcquireAsync(root, default);
        using (lease)
        {
            var events = ((NativeCSharpChatSession)reloaded.Session.Chat).KernelEvents.Read();
            check.Equal(1, events.Count(e => e.Kind == "resumed" && e.Inbound?.Body == "continue-approved"), "answer committed once");
            check.Check(events.Any(e => e is { Kind: "resumed", Call.Name: "run_command", Result.Success: true }), "background result survives idle eviction");
        }
    }
}
