using System.Collections.Concurrent;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class InboundWakeTests
{
    public static async Task RunAsync(Checks checks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var model = new PausedModel();
        var engine = new PureCSharpAgentEngine(modelClient: model);
        using var session = new NativeCSharpChatSession(engine, sessionId: "inbound-wake", modelId: "mock");
        var passive = new KernelInbound("p", "board", "board-note", Delivery: InboundDelivery.Passive);
        checks.Check(!session.ReceiveInbound(passive) && !session.ReceiveInbound(passive with { Delivery = InboundDelivery.Wake })
            && !session.TryStartInbound(), "passive stays passive on duplicate ID");
        var first = new KernelInbound("a", "operator", "initial-job", InboundAuthority.Operator, InboundDelivery.Wake);
        checks.Check(session.ReceiveInbound(first) && session.TryStartInbound(), "idle inbound requests one admission");
        await model.Started.Task.WaitAsync(timeout.Token);
        try
        {
            checks.Check(!session.ReceiveInbound(new("b", "peer", "steer-item")) &&
                !session.ReceiveInbound(new("c", "peer", "follow-item", Delivery: InboundDelivery.Followup)),
                "busy messages share the active slot");
        }
        finally { model.Release.TrySetResult(); }
        while (model.Requests.Count < 3 || session.Activity != SessionActivity.Idle)
            await Task.Delay(5, timeout.Token);
        var requests = model.Requests.ToArray();
        checks.Check(requests.Length == 3 && requests[0].Contains("board-note") && requests[0].Contains("initial-job") &&
            !requests[0].Contains("steer-item") && requests[1].Contains("steer-item") && !requests[1].Contains("follow-item") &&
            requests[2].Contains("follow-item"), "steer continues the turn, followup starts the next");
        checks.Check(!session.ReceiveInbound(first) && !session.TryStartInbound(), "consumed delivery cannot start a second turn");
        var events = session.KernelEvents.Read();
        checks.Check(events.Count(e => e.Kind == "turn-started") == 2 && events.Count(e => e.Inbound != null) == 4 &&
            events.Count(e => e.ConsumedInboundId != null) == 4 && !events.Any(e => e.Message is { Role: PureAgentRole.User, Content: "" }),
            "no synthetic empty user messages or duplicate inbound consumption");
    }

    private sealed class PausedModel : IPureModelClient
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<string> Requests = new();
        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(string.Join('\n', request.Messages.Select(m => m.Content)));
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return PureModelResponse.FromText("done");
        }
    }
}
