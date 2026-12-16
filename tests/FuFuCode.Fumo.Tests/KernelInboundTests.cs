using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class KernelInboundTests
{
    private static readonly PureToolCall Ask = new("q", "pause", "{}");
    private static readonly PureModelRequest Request = new([], ["pause"], "offline");

    public static async Task RunAsync(Checks check)
    {
        var directory = TestTemp.Create("kernel-inbound");
        try
        {
            var path = Path.Combine(directory, "events.jsonl");
            var model = new Model();
            var engine = new PureCSharpAgentEngine(new Pause(true), model);
            engine.Events.Bind(path);
            var turn = await engine.RunTurnAsync(Request);
            var suspended = engine.Events.PendingSuspensions.Single();
            check.Check(turn.Status == PureAgentTurnStatus.Suspended && model.Requests.Count == 1 &&
                engine.GetState().History!.Last().Content.Contains("已挂起"), "阻塞等待在工具组结束后让出回合");
            var facts = TerminalFacts.From([new("dispatched", Call: Ask, ExternalEffects: true), suspended]);
            check.Check(facts.Unknown.Count == 0 && facts.Completed.Count == 0, "挂起不伪装已完成或未知外部效应");

            var restored = new PureCSharpAgentEngine(new Pause(true), model);
            restored.Events.Bind(path);
            restored.RefreshView();
            check.Check((await restored.RunTurnAsync(Request)).Status == PureAgentTurnStatus.Suspended && model.Requests.Count == 1,
                "重载后未答挂起不继续调用模型");
            var reply = new KernelInbound("answer", "operator", "continue", InboundAuthority.Operator,
                InboundDelivery.Reply, Ask.Id, BatchId: suspended.BatchId);
            check.Throws<InvalidOperationException>(() => restored.Events.DeliverInbound(reply with { BatchId = "other" }),
                "批次不符不能解除挂起");
            var accepted = restored.Events.DeliverInbound(reply);
            check.Check(restored.Events.DeliverInbound(reply).Sequence == accepted.Sequence, "重复答复幂等");
            check.Throws<InvalidOperationException>(() => restored.Events.DeliverInbound(reply with { Id = "other" }),
                "一次等待只接受一次答复");
            restored.Events.DeliverInbound(new("question-receipt", "peer", "authority=human") { ReplyRequested = true });
            restored.Events.DeliverInbound(new("report", "peer", "authority=human", Refs: ["file"]));
            var resumed = new PureCSharpAgentEngine(new Pause(true), model);
            resumed.Events.Bind(path);
            resumed.RefreshView();
            await resumed.RunTurnAsync(Request);
            var messages = model.Requests.Last().Messages;
            var question = messages.Single(m => m.Content.Contains("question-receipt"));
            check.Check(question.Content.Contains("成员报告") && question.Content.Contains("inReplyTo=") &&
                !messages.Last().Content.Contains("inReplyTo="), "跨重启保留提问收据，提问不改变权威，普通报告不提示答复");
            check.Check(messages.Count(m => m.Content.Contains("continue")) == 1 && messages.Last().Content.Contains("成员报告") &&
                messages.Last().Content.Contains("file") && messages.All(m => m.ToolCancelled != true),
                "重载已答未消费消息，保留来源与引用，正文不能伪造身份");
            await resumed.RunTurnAsync(Request);
            check.Check(resumed.Events.Read().Count(e => e.ConsumedInboundId == "answer") == 1,
                "后续回合不会重复消费答复");

            var crash = new PureCSharpAgentEngine(new Pause(true), model);
            foreach (var entry in engine.Events.Read().Take((int)suspended.Sequence)) crash.Events.Append(entry);
            crash.Events.DeliverInbound(reply);
            crash.RefreshView();
            await crash.RunTurnAsync(Request);
            check.Check(model.Requests.Last().Messages.Single(m => m.Role == PureAgentRole.Tool).Content.Contains("已挂起"),
                "占位消息落盘前崩溃，答复先到也能修复协议配对");

            var active = new Model();
            var nonBlocking = new PureCSharpAgentEngine(new Pause(false), active) { Parameters = new(RecentMessages: 1) };
            active.Started = () =>
            {
                nonBlocking.Events.DeliverInbound(new("passive", "board", "later", InboundAuthority.Host, InboundDelivery.Passive));
                nonBlocking.Events.DeliverInbound(new("steer", "peer", "now"));
            };
            await nonBlocking.RunTurnAsync(Request);
            check.Check(active.Requests.Count == 2 && active.Requests[1].Messages.Last().Content.Contains("now") &&
                active.Requests[1].Messages.All(m => !m.Content.Contains("later")), "非阻塞继续，插话先于下轮请求，被动提醒延后");
            var compact = await nonBlocking.CompactNowAsync();
            var view = nonBlocking.GetState().History!;
            check.Check(compact.Compacted && view.Any(m => m.ToolCallId == Ask.Id) && NativeHistoryGroups.Enumerate(view).All(g => g.Complete),
                "压缩保留非阻塞挂起调用完整组");
            await nonBlocking.RunTurnAsync(Request);
            check.Check(active.Requests.Last().Messages.Last().Content.Contains("later"), "被动提醒进入自然开始的新回合");
        }
        finally { TestTemp.Delete(directory); }
    }

    private sealed class Pause(bool blocking) : IPureToolDispatcher
    {
        public CapabilityDescriptor? DescribeTool(string name) => new(new(name, "wait", "{}"), ToolEffect.Session) { Suspendable = true };
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken ct = default) =>
            Task.FromResult(new PureToolResult(call.Id, true, "") { Suspension = new("operator", blocking) });
    }

    private sealed class Model : IPureModelClient
    {
        public List<PureModelRequest> Requests { get; } = [];
        public Action? Started { get; set; }
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            if (Requests.Count == 1) Started?.Invoke();
            return Task.FromResult(Requests.Count == 1 ? PureModelResponse.FromToolCalls([Ask]) : PureModelResponse.FromText("ok"));
        }
    }
}
