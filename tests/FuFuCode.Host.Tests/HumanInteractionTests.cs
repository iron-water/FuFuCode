using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class HumanInteractionTests
{
    private const string Question = """{"title":"choice","questions":[{"question":"pick-a-plan","options":["red","blue"]}]}""";

    public static async Task RunAsync()
    {
        var checks = new Checks();
        await DialogAsync(checks);
        await ApprovalAsync(checks);
        await OperatorAsync(checks);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!done()) await Task.Delay(10, testDeadline.Token);
    }

    private static async Task DialogAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = await fixture.ConnectAsync("human-window");
        var root = await fixture.CreateSessionAsync(owner);
        await owner.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(root.Id));
        var live = fixture.Runtime.Hub.FindLive(root.Id)!;
        var native = (NativeCSharpChatSession)live.Session.Chat;
        var log = (KernelEventLog)native.KernelEvents;
        var confirmation = native.ConfirmExternalActionAsync("confirm", "confirm", "test", "{}");
        var request = native.PendingExtensionUiRequests.Single();
        checks.Check(request.Timeout == Timeout.InfiniteTimeSpan && !confirmation.IsCompleted,
            "approval waits without manufacturing a decision or arming a timer");
        await native.RespondToExtensionUiAsync(request, PiExtensionUiResponse.WithValue("unrecognized"));
        checks.Check(!await confirmation, "an arbitrary value is not an approval");
        using (var stop = new CancellationTokenSource())
        {
            var cancelled = native.ConfirmExternalActionAsync("confirm", "confirm", "test", "{}", stop.Token);
            stop.Cancel();
            checks.Check(!await cancelled && native.PendingExtensionUiRequests.Count == 0,
                "caller cancellation still closes the waiter and denies the operation");
        }

        fixture.Model.ToolCalls.Enqueue(("ask_user", Question));
        await owner.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root.Id, "ask me"));
        await UntilAsync(() => live.PendingInteractionSnapshot().Dialogs.Count == 1);
        var prompt = live.PendingInteractionSnapshot().Dialogs.Single();
        checks.Check(!log.IsBlocked && prompt.Target == "human-window" && prompt.Timeout == Timeout.InfiniteTimeSpan,
            "interactive ask_user still targets the initiating window without a deadline");
        await owner.RequestAsync(HostProtocol.Ops.RespondDialog, new HostDialogArgs(root.Id, prompt.DialogId,
            PiExtensionUiResponseKind.Value, """{"answers":[{"questionId":"q1","selected":["blue"]}]}"""));
        await UntilAsync(() => !live.State.Busy);
        checks.Check(fixture.Model.Requests.Last().Contains("answered", StringComparison.Ordinal), "live structured answer reaches model");

        fixture.Model.ToolCalls.Enqueue(("ask_user", Question));
        await owner.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root.Id, "ask again"));
        await UntilAsync(() => live.PendingInteractionSnapshot().Dialogs.Count == 1);
        var oldId = live.PendingInteractionSnapshot().Dialogs.Single().DialogId;
        await owner.DisposeAsync();
        await UntilAsync(() => !live.State.Busy && log.IsBlocked);
        var pending = log.PendingSuspensions.Single();
        var ticket = fixture.Runtime.Hub.Teams.List().Single();
        checks.Check(pending.Result?.Suspension is { WaitingFor: "human", Blocking: true } &&
            ticket.Inbox.Any(n => n.Id == pending.Call?.Id && n.To == "human" && n.Delivery == "ask"),
            "last-window disconnect releases the turn into a correlated inbox wait");
        await using var other = await fixture.ConnectAsync("inbox");
        await checks.ThrowsAsync<HostRequestException>(() => other.RequestAsync(HostProtocol.Ops.RespondDialog,
            new HostDialogArgs(root.Id, oldId, PiExtensionUiResponseKind.Value, "stale")), "old dialog generation cannot win after handoff");
        await other.TeamAsync(new("reply", ticket.Id, root.Id, Body: "answer-from-inbox", InReplyTo: pending.Call!.Id));
        await UntilAsync(() => !log.IsBlocked && !live.State.Busy && live.PendingInteractionSnapshot().Dialogs.Count == 0 &&
            fixture.Model.Requests.Last().Contains("answer-from-inbox", StringComparison.Ordinal));
        checks.Check(log.Read().Count(e => e.Kind == "resumed" && e.BatchId == pending.BatchId) == 1,
            "one inbox reply resumes the original batch once");

        fixture.Model.ToolCalls.Enqueue(("ask_user", Question));
        await other.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root.Id, "stop while pending"));
        await UntilAsync(() => !live.State.Busy && log.IsBlocked && live.PendingInteractionSnapshot().Dialogs.Count == 1);
        var stopped = log.PendingSuspensions.Single().Call!.Id;
        var count = fixture.Model.StreamingRequests;
        await other.RequestAsync(HostProtocol.Ops.Stop, new HostSessionArgs(root.Id));
        checks.Check(!log.IsBlocked && live.PendingInteractionSnapshot().Dialogs.Count == 0 &&
            !fixture.Runtime.Hub.Teams.List().Single().Inbox.Any(n => n.Id == stopped) &&
            fixture.Model.StreamingRequests == count, "explicit stop clears K1 and inbox without manufacturing a response");
        await checks.ThrowsAsync<HostRequestException>(() => other.TeamAsync(new("reply", ticket.Id, root.Id,
            Body: "late", InReplyTo: stopped)), "late inbox reply cannot wake a stopped interaction");
    }

    private static async Task ApprovalAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        var file = Path.Combine(fixture.ProjectDirectory, "only-once.txt");
        string id, approvalId;
        await using (var client = await fixture.ConnectAsync("headless"))
        {
            id = (await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "manual"))).Id;
            fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = file, content = "once" })));
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(id, "hold until approved"));
            var live = fixture.Runtime.Hub.FindLive(id)!;
            await UntilAsync(() => !live.State.Busy && fixture.Runtime.Hub.Teams.List().Any(t => t.Inbox.Any(n => n.Delivery == "approval")));
            var team = fixture.Runtime.Hub.Teams.List().Single();
            approvalId = team.Inbox.Single(n => n.Delivery == "approval").Id;
            checks.Check(!File.Exists(file) && live.PendingInteractionSnapshot().Approvals.Single().ApprovalId == approvalId,
                "no subscriber: durable approval appears in inbox without running the tool");
            await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("reply", team.Id, id, Body: "approve", InReplyTo: approvalId)),
                "an ordinary reply is not a grant");
        }
        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("reopened");
        await reopened.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(id));
        var restored = fixture.Runtime.Hub.FindLive(id)!;
        var log = (KernelEventLog)((NativeCSharpChatSession)restored.Session.Chat).KernelEvents;
        checks.Check(log.IsBlocked && !File.Exists(file) && restored.PendingInteractionSnapshot().Approvals.Single().ApprovalId == approvalId,
            "loading a suspended approval neither grants it nor replays a tool");
        var args = new HostApproveArgs(id, approvalId, "approve");
        var closed = await reopened.RequestAsync<HostApprovalClosed>(HostProtocol.Ops.Approve, args);
        await UntilAsync(() => !log.IsBlocked && !restored.State.Busy);
        checks.Check(closed is { Accepted: true, Approved: true } && File.ReadAllText(file) == "once" &&
            log.Read().Count(e => e.Kind == "dispatched" && e.Call?.Name == "write_file") == 1,
            "explicit approval makes the first and only guarded dispatch");
        await checks.ThrowsAsync<HostRequestException>(() => reopened.RequestAsync(HostProtocol.Ops.Approve, args),
            "duplicate decision cannot dispatch again");

        await reopened.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(id));
        fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = file, content = "denied" })));
        await reopened.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(id, "do not allow"));
        await UntilAsync(() => !restored.State.Busy && log.IsBlocked);
        var deny = restored.PendingInteractionSnapshot().Approvals.Single();
        var rejected = await reopened.RequestAsync<HostApprovalClosed>(HostProtocol.Ops.Approve,
            new HostApproveArgs(id, deny.ApprovalId, "deny"));
        await UntilAsync(() => !log.IsBlocked && !restored.State.Busy);
        checks.Check(rejected is { Accepted: true, Approved: false } && File.ReadAllText(file) == "once",
            "explicit denial terminates the wait without dispatching");

        fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = file, content = "again" })));
        await reopened.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(id, "ask again"));
        await UntilAsync(() => !restored.State.Busy && log.IsBlocked);
        var next = restored.PendingInteractionSnapshot().Approvals.Single();
        log.Append(new("effects-unknown", Call: new("uncertain", "external", "{}"), ExternalEffects: true));
        var blocked = await reopened.RequestAsync<HostApprovalClosed>(HostProtocol.Ops.Approve,
            new HostApproveArgs(id, next.ApprovalId, "approve"));
        checks.Check(!blocked.Approved && File.ReadAllText(file) == "once" && !restored.State.Busy,
            "unknown effects block both dispatch and automatic continuation");
    }

    private static async Task OperatorAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("operator");
        var root = await fixture.CreateSessionAsync(client);
        fixture.Model.ToolCalls.Enqueue(("ask_user", Question));
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id,
            Tasks: [new("ask operator", Workspace: "shared_ro")]))).Teams.Single();
        var child = team.Members.Single(m => m.OperatorId == root.Id);
        await UntilAsync(() => fixture.Runtime.Hub.Teams.List().Single().Inbox.Any(n => n.Delivery == "ask"));
        var question = fixture.Runtime.Hub.Teams.List().Single().Inbox.Single(n => n.Delivery == "ask");
        checks.Check(question.From == child.Id && question.To == root.Id && question.Body.Contains("pick-a-plan", StringComparison.Ordinal),
            "child without escalation asks its operator, not a human or another member");
        await fixture.Runtime.Hub.Teams.ExecuteAsync(new("reply", team.Id, child.Id, Body: "operator-answer", InReplyTo: question.Id),
            root.Id, CancellationToken.None);
        await UntilAsync(() => fixture.Model.Requests.Any(r => r.Contains("operator-answer", StringComparison.Ordinal)));
    }
}
