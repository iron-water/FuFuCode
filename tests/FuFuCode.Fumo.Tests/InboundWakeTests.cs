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

        // SafePoint=true delivers Passive and Followup at the next mid-turn safe point without waking idle Passive or spawning ghost follow-up turns.
        var spModel = new PausedModel();
        var spEngine = new PureCSharpAgentEngine(modelClient: spModel);
        using (var spSession = new NativeCSharpChatSession(spEngine, sessionId: "inbound-safepoint", modelId: "mock"))
        {
            var idleSafePassive = new KernelInbound("sp-idle", "child", "quiet-while-idle", InboundAuthority.Agent, InboundDelivery.Passive) { SafePoint = true };
            checks.Check(!spSession.ReceiveInbound(idleSafePassive) && !spSession.TryStartInbound(),
                "SafePoint passive never wakes an idle session");

            var spWake = new KernelInbound("sp-wake", "operator", "start-sp-turn", InboundAuthority.Operator, InboundDelivery.Wake);
            checks.Check(spSession.ReceiveInbound(spWake) && spSession.TryStartInbound(), "idle wake starts turn");
            await spModel.Started.Task.WaitAsync(timeout.Token);
            try
            {
                checks.Check(
                    !spSession.ReceiveInbound(new("sp-busy-passive", "child", "mid-turn-passive", InboundAuthority.Agent, InboundDelivery.Passive) { SafePoint = true }) &&
                    !spSession.ReceiveInbound(new("sp-busy-followup", "child", "mid-turn-followup", InboundAuthority.Agent, InboundDelivery.Followup) { SafePoint = true }),
                    "SafePoint passive and followup enqueue into active turn without requesting a second slot");
            }
            finally { spModel.Release.TrySetResult(); }
            while (spModel.Requests.Count < 2 || spSession.Activity != SessionActivity.Idle)
                await Task.Delay(5, timeout.Token);
            var spRequests = spModel.Requests.ToArray();
            var spEvents = spSession.KernelEvents.Read();
            checks.Check(spRequests.Length == 2 &&
                spRequests[0].Contains("quiet-while-idle") && spRequests[0].Contains("start-sp-turn") &&
                !spRequests[0].Contains("mid-turn-passive") && !spRequests[0].Contains("mid-turn-followup") &&
                spRequests[1].Contains("mid-turn-passive") && spRequests[1].Contains("mid-turn-followup") &&
                spEvents.Count(e => e.Kind == "turn-started") == 1,
                "SafePoint messages are consumed inside the active turn with zero ghost follow-up turns");
        }

        // Suspended terminal outcome + blocked SendAsync/SteerAsync rejection + tightened ApprovalLevel restore clamp
        var temp = TestTemp.Create("inbound-blocked-clamp");
        try
        {
            var suspendModel = new SuspendOnceModel();
            var suspendHost = new KernelHost("host", temp);
            var pauseCap = new Capability(
                CapabilityDescriptor.Meta(new("pause", "pause", "{\"type\":\"object\"}"), ToolEffect.Session) with { Suspendable = true },
                (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "waiting") { Suspension = new("operator", true) }));
            KernelEventLog? suspendLog = null;
            var suspendBus = new CapabilityBus(() => [pauseCap], suspendHost) { Observe = e => suspendLog?.Append(e) };
            var suspendEngine = new PureCSharpAgentEngine(suspendBus, suspendModel) { Host = suspendHost, Bus = suspendBus };
            suspendLog = suspendEngine.Events;
            var blockedPath = Path.Combine(temp, "blocked.jsonl");
            using var blockedSession = new NativeCSharpChatSession(suspendEngine, sessionId: "blocked-s", modelId: "mock",
                persistFilePath: blockedPath);
            var settledTcs = new TaskCompletionSource<SessionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sawDroppedUser = false;
            blockedSession.Event += (_, e) =>
            {
                if (e is SessionEvent.MessageFinished { FinalMessage: { Role: MessageRole.User } m } &&
                    m.Blocks.OfType<TextBlock>().Any(b => b.Text.Contains("should-not-send")))
                    sawDroppedUser = true;
                if (e is SessionEvent.TurnSettled s) settledTcs.TrySetResult(s.Outcome);
            };
            await blockedSession.SendAsync("trigger-wait", timeout.Token);
            var outcome = await settledTcs.Task.WaitAsync(timeout.Token);
            checks.Equal(SessionOutcome.Suspended, outcome, "blocking tool yields SessionOutcome.Suspended instead of Completed");
            checks.Equal(SessionOutcome.Suspended, blockedSession.LastOutcome, "LastOutcome stays Suspended");
            checks.Throws<InvalidOperationException>(() => blockedSession.SendAsync("should-not-send").GetAwaiter().GetResult(),
                "blocked session refuses new SendAsync cleanly instead of dropping prompt");
            checks.Throws<InvalidOperationException>(() => blockedSession.SteerAsync("should-not-send").GetAwaiter().GetResult(),
                "blocked session refuses SteerAsync cleanly");
            checks.Check(!sawDroppedUser, "refused blocked prompt never enters timeline");
            await blockedSession.SendAsync("/reload", timeout.Token);
            while (blockedSession.Activity != SessionActivity.Idle) await Task.Delay(5, timeout.Token);
            checks.Check(suspendEngine.Events.CurrentGeneration > 1, "control command /reload still works while suspended");

            var clampedPath = Path.Combine(temp, "clamped.jsonl");
            var preloadLog = new KernelEventLog();
            preloadLog.Bind(clampedPath);
            preloadLog.Append(new("selection") { Selection = new("mock", "off", "full", ApprovalLevel.Full) });
            var tightHost = new KernelHost("host", temp) { Permissions = new KernelPermissions(ApprovalLevel.Rules) };
            var tightEngine = new PureCSharpAgentEngine(modelClient: suspendModel) { Host = tightHost };
            using var restored = new NativeCSharpChatSession(tightEngine, sessionId: "clamped-s", modelId: "mock",
                persistFilePath: clampedPath);
            checks.Equal("rules", restored.ExecutionMode, "persisted full mode clamps cleanly to host Rules floor on restore");
            checks.Throws<UnauthorizedAccessException>(() => restored.SetExecutionModeAsync("full").GetAwaiter().GetResult(),
                "explicit SetExecutionModeAsync still blocks loosening past host minimum");
            checks.Check(restored.TightenApproval(ApprovalLevel.Human) && restored.ExecutionMode == "manual",
                "TightenApproval synchronizes ExecutionMode");
        }
        finally { TestTemp.Delete(temp); }
    }

    private sealed class SuspendOnceModel : IPureModelClient
    {
        private int _count;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _count) == 1)
                return Task.FromResult(PureModelResponse.FromToolCalls([new("wait_1", "pause", "{}")]));
            return Task.FromResult(PureModelResponse.FromText("ok"));
        }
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
