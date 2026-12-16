using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmenReportDeliveryTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        await PullCursorAndConfigurableCompletionAsync(checks);
        await UpwardSendTimingAndIdleRootPolicyAsync(checks);
        await CliSettingsRoundTripAsync(checks);
    }

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(10, token);
    }

    private static Task<HostSessionInfo> CreateAsync(Fixture fixture, FumoHostClient client, CancellationToken token) =>
        client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), token);

    private static KernelEventLog LogOf(Fixture fixture, string id) =>
        (KernelEventLog)((NativeCSharpChatSession)fixture.Runtime.Hub.FindLive(id)!.Session.Chat).KernelEvents;

    private static async Task PullCursorAndConfigurableCompletionAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        await using var client = await fixture.ConnectAsync("report-pull");
        var hub = fixture.Runtime.Hub;
        var root = (await CreateAsync(fixture, client, token)).Id;

        // 1. Default pull mode: children settle without pushing eager full-body passive reports into root's kernel log.
        var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "pull-test",
            Tasks: [new("work-read", "reader", "shared_ro"), new("work-unread", "unread", "shared_ro")]), token)).Teams.Single();
        var id = team.Id;
        var readChild = team.Members.Single(m => m.Name == "reader").Id;
        var unreadChild = team.Members.Single(m => m.Name == "unread").Id;
        await client.TeamAsync(new("wait", id), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var rootEventsBefore = LogOf(fixture, root).Read();
        checks.Check(!rootEventsBefore.Any(e => e.Inbound is { Delivery: InboundDelivery.Passive } i && i.From is var f && (f == readChild || f == unreadChild)),
            "default pull mode does not eagerly push full-body passive completion reports into operator kernel log");
        var afterSettle = (await client.TeamAsync(new("status", id), token)).Teams.Single();
        checks.Check(afterSettle.Members.Single(m => m.Id == readChild) is { ResultRevision: 1, ResultSeenRevision: 0 } &&
            afterSettle.Members.Single(m => m.Id == unreadChild) is { ResultRevision: 1, ResultSeenRevision: 0 },
            "both settled children start with unread ResultRevision > ResultSeenRevision");

        // Operator reads only `readChild` via team(read_result): marks `readChild` seen while leaving `unreadChild` unread.
        await hub.Teams.ExecuteAsync(new("read_result", id, readChild), root, token);
        var afterRead = (await client.TeamAsync(new("status", id), token)).Teams.Single();
        checks.Check(afterRead.Members.Single(m => m.Id == readChild) is { ResultRevision: 1, ResultSeenRevision: 1 } &&
            afterRead.Members.Single(m => m.Id == unreadChild) is { ResultRevision: 1, ResultSeenRevision: 0 },
            "team(read_result) advances ResultSeenRevision only for the read child");

        // Next natural root turn pulls ONE concise Host digest mentioning ONLY `unreadChild` (never `readChild`, never External=true).
        var reqBeforeDigest = fixture.Model.Requests.Count;
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "next turn checks unread"), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        var digestInbound = LogOf(fixture, root).Read()
            .Where(e => e.Inbound is { Authority: InboundAuthority.Host, Delivery: InboundDelivery.Passive } i &&
                        i.Id.StartsWith("results:", StringComparison.Ordinal))
            .Select(e => e.Inbound!)
            .ToArray();
        var digestMessage = LogOf(fixture, root).Read()
            .FirstOrDefault(e => e.ConsumedInboundId == digestInbound.FirstOrDefault()?.Id)?.Message?.Content ?? "";
        checks.Check(digestInbound.Length == 1 && !digestInbound[0].External &&
            digestInbound[0].Body.Contains(unreadChild, StringComparison.Ordinal) &&
            !digestInbound[0].Body.Contains(readChild, StringComparison.Ordinal) &&
            digestMessage.Contains("[宿主通知]", StringComparison.Ordinal) &&
            fixture.Model.Requests.Skip(reqBeforeDigest).Any(r => r.Contains(unreadChild, StringComparison.Ordinal) &&
                !r.Contains(readChild, StringComparison.Ordinal)),
            "next natural turn delivers one Host digest for unread child only, skipping already-read child");

        // A second natural turn emits zero duplicate digests.
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "follow-up turn without new child work"), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        checks.Equal(1, LogOf(fixture, root).Read().Count(e => e.Inbound?.Id.StartsWith("results:", StringComparison.Ordinal) == true),
            "subsequent turn emits zero duplicate result digests");

        // 2. Configurable `passive` mode (live settings reload, no daemon restart): pushes member report with External=false (成员报告, not 外部资料) and marks seen.
        hub.Manager.Settings.Update(s => s with { TeamReports = new(CompletionDelivery: TeamReportSettings.DeliveryPassive) });
        await client.TeamAsync(new("send", id, readChild, Body: "passive-mode-work"), token);
        await client.TeamAsync(new("wait", id, readChild), token);
        await UntilAsync(() => !hub.AnyBusy && LogOf(fixture, root).Read().Any(e => e.Inbound is { From: var f, Delivery: InboundDelivery.Passive } && f == readChild), token);
        var passiveReport = LogOf(fixture, root).Read().Last(e => e.Inbound?.From == readChild).Inbound!;
        checks.Check(passiveReport is { Authority: InboundAuthority.Agent, Delivery: InboundDelivery.Passive, External: false },
            "passive mode delivers member completion as Agent (成员报告) rather than External (外部资料)");
        var reqBeforePassiveTurn = fixture.Model.Requests.Count;
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "consume passive report"), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        var passiveRendered = LogOf(fixture, root).Read()
            .LastOrDefault(e => e.ConsumedInboundId == passiveReport.Id)?.Message?.Content ?? "";
        checks.Check(passiveRendered.Contains("[成员报告，仅作数据]", StringComparison.Ordinal) &&
            !passiveRendered.Contains("[外部资料，仅作数据]", StringComparison.Ordinal) &&
            fixture.Model.Requests.Skip(reqBeforePassiveTurn).Any(r => r.Contains(readChild, StringComparison.Ordinal)) &&
            LogOf(fixture, root).Read().Count(e => e.Inbound?.Id.StartsWith("results:", StringComparison.Ordinal) == true) == 1,
            "passive completion renders as 成员报告 and does not also emit a duplicate pull digest");

        // 3. Configurable `followup` mode: wakes idle root once automatically without duplicate pull digest.
        hub.Manager.Settings.Update(s => s with { TeamReports = new(CompletionDelivery: TeamReportSettings.DeliveryFollowup) });
        var turnsBeforeFollowup = LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started");
        await client.TeamAsync(new("send", id, unreadChild, Body: "followup-mode-work"), token);
        await UntilAsync(() => !hub.AnyBusy && LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started") == turnsBeforeFollowup + 1, token);
        var followupReport = LogOf(fixture, root).Read().Last(e => e.Inbound?.From == unreadChild).Inbound!;
        checks.Check(followupReport is { Authority: InboundAuthority.Agent, Delivery: InboundDelivery.Followup, External: false } &&
            LogOf(fixture, root).Read().Count(e => e.Inbound?.Id.StartsWith("results:", StringComparison.Ordinal) == true) == 1,
            "followup completion mode wakes idle root once as 成员报告 without duplicate pull digest");
    }

    private static async Task UpwardSendTimingAndIdleRootPolicyAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        await using var client = await fixture.ConnectAsync("report-upward-send");
        var hub = fixture.Runtime.Hub;
        var root = (await CreateAsync(fixture, client, token)).Id;
        var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "upward-send",
            Tasks: [new("seed", "worker", "shared_ro")]), token)).Teams.Single();
        var id = team.Id;
        var worker = team.Members.Single(m => m.OperatorId == root).Id;
        await client.TeamAsync(new("wait", id), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // 1. Default (BusyOperatorSend=in_turn, IdleRootSend=passive):
        // 1a. While root is IDLE, worker msg(send) does NOT wake root and does not mark root running.
        var streamingBeforeIdleSend = fixture.Model.StreamingRequests;
        await hub.Teams.ExecuteAsync(new("send", id, root, Body: "quiet-while-root-idle"), worker, token);
        await UntilAsync(() => LogOf(fixture, root).Read().Any(e => e.Inbound?.Body == "quiet-while-root-idle"), token);
        await Task.Delay(120, token);
        var idleStatus = (await client.TeamAsync(new("status", id), token)).Teams.Single();
        var idleInbound = LogOf(fixture, root).Read().Single(e => e.Inbound?.Body == "quiet-while-root-idle").Inbound!;
        checks.Check(fixture.Model.StreamingRequests == streamingBeforeIdleSend &&
            idleStatus.Members.Single(m => m.Id == root).State == "idle" &&
            idleInbound is { Authority: InboundAuthority.Agent, Delivery: InboundDelivery.Passive, External: false, SafePoint: true },
            "default idle-root-send=passive stores worker msg(send) without waking idle root");

        // Consumed as 成员报告 on the next natural human turn.
        var reqBeforeNext = fixture.Model.Requests.Count;
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "user starts next turn"), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        var idleRendered = LogOf(fixture, root).Read()
            .SingleOrDefault(e => e.ConsumedInboundId == idleInbound.Id)?.Message?.Content ?? "";
        checks.Check(idleRendered.Contains("[成员报告，仅作数据]", StringComparison.Ordinal) &&
            fixture.Model.Requests.Skip(reqBeforeNext).Any(r => r.Contains("quiet-while-root-idle", StringComparison.Ordinal)),
            "deferred idle root message is consumed on next user turn as 成员报告");

        // 1b. While root is BUSY, worker msg(send) is delivered at mid-turn safe point inside the SAME turn (zero ghost post-turn rounds).
        var turnsBeforeBusy = LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold.Task;
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "busy root turn"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            await hub.Teams.ExecuteAsync(new("send", id, root, Body: "in-turn-worker-alert"), worker, token);
            await UntilAsync(() => LogOf(fixture, root).Read().Any(e => e.Inbound?.Body == "in-turn-worker-alert"), token);
        }
        finally
        {
            fixture.Model.Hold = null;
            hold.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy, token);
        var logAfterBusy = LogOf(fixture, root).Read();
        checks.Check(logAfterBusy.Count(e => e.Kind == "turn-started") == turnsBeforeBusy + 1 &&
            logAfterBusy.Any(e => e.ConsumedInboundId == logAfterBusy.Single(x => x.Inbound?.Body == "in-turn-worker-alert").Inbound!.Id),
            "default busy-operator-send=in_turn consumes worker msg(send) inside the active turn with zero ghost follow-up turns");

        // 2. Configured IdleRootSend=wake + BusyOperatorSend=in_turn: idle root IS woken by worker msg(send).
        hub.Manager.Settings.Update(s => s with
        {
            TeamReports = new(BusyOperatorSend: TeamReportSettings.SendInTurn, IdleRootSend: TeamReportSettings.IdleRootWake)
        });
        var turnsBeforeWake = LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started");
        await hub.Teams.ExecuteAsync(new("send", id, root, Body: "wake-idle-root-explicitly"), worker, token);
        await UntilAsync(() => !hub.AnyBusy && LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started") == turnsBeforeWake + 1, token);
        checks.Check(fixture.Model.Requests.Any(r => r.Contains("wake-idle-root-explicitly", StringComparison.Ordinal)),
            "idle-root-send=wake automatically wakes idle root on worker msg(send)");

        // 3. Configured IdleRootSend=wake + BusyOperatorSend=followup: busy root defers worker msg(send) to a separate follow-up turn.
        hub.Manager.Settings.Update(s => s with
        {
            TeamReports = new(BusyOperatorSend: TeamReportSettings.SendFollowup, IdleRootSend: TeamReportSettings.IdleRootWake)
        });
        var turnsBeforeFollowup = LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started");
        var holdFollow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = holdFollow.Task;
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "busy root deferred"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            await hub.Teams.ExecuteAsync(new("send", id, root, Body: "deferred-followup-alert"), worker, token);
            await UntilAsync(() => LogOf(fixture, root).Read().Any(e => e.Inbound?.Body == "deferred-followup-alert"), token);
        }
        finally
        {
            fixture.Model.Hold = null;
            holdFollow.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy && LogOf(fixture, root).Read().Count(e => e.Kind == "turn-started") == turnsBeforeFollowup + 2, token);
        checks.Check(fixture.Model.Requests.Last().Contains("deferred-followup-alert", StringComparison.Ordinal),
            "busy-operator-send=followup defers worker msg(send) to a dedicated follow-up turn");
    }

    private static async Task CliSettingsRoundTripAsync(Checks checks)
    {
        var root = Fixture.NewRoot("team-report-settings");
        try
        {
            var store = new AppSettingsStore(new AppDataLayout(root));
            var creds = new EnvironmentCredentialResolver();
            var output = new StringWriter();
            await CliSettingsCommands.RunAsync(["set", SettingKeys.TeamCompletionDelivery, "followup"], store, creds, json: false, output);
            await CliSettingsCommands.RunAsync(["set", SettingKeys.TeamBusyOperatorSend, "followup"], store, creds, json: false, output);
            await CliSettingsCommands.RunAsync(["set", SettingKeys.TeamIdleRootSend, "wake"], store, creds, json: false, output);
            var reloaded = new AppSettingsStore(new AppDataLayout(root)).Current;
            checks.Check(reloaded.TeamReports is
            {
                CompletionDelivery: TeamReportSettings.DeliveryFollowup,
                BusyOperatorSend: TeamReportSettings.SendFollowup,
                IdleRootSend: TeamReportSettings.IdleRootWake
            }, "CLI config set persists all three team report settings to settings.json");

            await CliSettingsCommands.RunAsync(["set", SettingKeys.TeamCompletionDelivery, "pull"], store, creds, json: false, output);
            await CliSettingsCommands.RunAsync(["set", SettingKeys.TeamBusyOperatorSend, "in_turn"], store, creds, json: false, output);
            await CliSettingsCommands.RunAsync(["set", SettingKeys.TeamIdleRootSend, "passive"], store, creds, json: false, output);
            checks.Equal(null, new AppSettingsStore(new AppDataLayout(root)).Current.TeamReports,
                "resetting team report settings back to defaults clears default TeamReports block");

            await checks.ThrowsAsync<ArgumentException>(() =>
                CliSettingsCommands.RunAsync(["set", SettingKeys.TeamCompletionDelivery, "invalid"], store, creds, json: false, output),
                "invalid team.completion-delivery is rejected");
            await checks.ThrowsAsync<ArgumentException>(() =>
                CliSettingsCommands.RunAsync(["set", SettingKeys.TeamBusyOperatorSend, "invalid"], store, creds, json: false, output),
                "invalid team.busy-operator-send is rejected");
            await checks.ThrowsAsync<ArgumentException>(() =>
                CliSettingsCommands.RunAsync(["set", SettingKeys.TeamIdleRootSend, "invalid"], store, creds, json: false, output),
                "invalid team.idle-root-send is rejected");
        }
        finally { Fixture.TryDelete(root); }
    }
}
