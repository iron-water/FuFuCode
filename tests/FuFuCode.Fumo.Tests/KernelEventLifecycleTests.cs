using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>经真实总线验证挂起、入站、压缩与重载，不启动宿主、外部命令或联网模型。</summary>
internal static class KernelEventLifecycleTests
{
    private static readonly PureToolCall Call = new("id", "work", "{}");
    private static readonly PureModelRequest Request = new([], [Call.Name], "offline");

    public static async Task RunAsync(Checks checks)
    {
        var dir = TestTemp.Create("kernel-lifecycle");
        try
        {
            await InterruptedBatch(checks, dir);
            await ProviderCallIds(checks, dir);
            await LegacyCallIds(checks, dir);
            await SuspendedCall(checks, dir);
            await BeforeDispatch(checks, dir);
            await InboundProjection(checks, dir);
            await BackgroundResult(checks, dir);
            ObservedFailureVsUnownedUnknown(checks);
        }
        finally { TestTemp.Delete(dir); }
    }

    private static async Task InterruptedBatch(Checks checks, string dir)
    {
        var path = Path.Combine(dir, "interrupted.jsonl");
        var log = new KernelEventLog();
        log.Bind(path);
        int runs = 0;
        var output = "original-" + new string('x', 150);
        var tool = new Capability(new(new(Call.Name, "test", "{}"), ToolEffect.Execute) { MaxResultChars = 32 },
            (call, _) =>
            {
                runs++;
                return Task.FromResult(new PureToolResult(call.Id, true, output) { ExitCode = 0, Images = [new("AQID", "image/png")] });
            });
        var bus = new CapabilityBus(() => [tool], new KernelHost("test", dir)) { Observe = e => log.Append(e) };
        var engine = new PureCSharpAgentEngine(bus, new Model(issueCall: true)) { Events = log };
        await checks.ThrowsAsync<InvalidOperationException>(() => engine.RunObservedTurnAsync(Request, new()
            { OnToolCompleted = (_, _) => throw new InvalidOperationException("模拟掉电") }), "结果已落盘、Tool 消息未写时中断");
        var receipt = log.Read().Single(e => e.Kind == "result");
        var batch = log.Read().Single(e => e.Message?.ToolCalls is not null).Message!;
        checks.Check(receipt.BatchId == batch.EntryId && receipt.Result?.Content == "", "文件日志原始结果按批次关联，热路径不保留大输出");
        var recovered = new PureCSharpAgentEngine(bus, new Model());
        recovered.Events.Bind(path);
        recovered.RefreshView();
        await recovered.RunTurnAsync(Request);
        var message = recovered.GetState().History!.Single(m => m.Role == PureAgentRole.Tool);
        checks.Check(runs == 1 && message is { ToolIsError: false, ToolCancelled: null, ToolExitCode: 0 } &&
            message.Content == NativeAgentLoop.PruneForTest(output, 32, receipt.Sequence) &&
            SessionImageStore.Resolve(message.Images!.Single()) == "AQID", "崩溃恢复磁盘结果、图片、退出码及召回指针，不重跑工具");

        var partial = new KernelEventLog();
        foreach (var entry in log.Read().TakeWhile(e => e.Kind != "executed")) partial.Append(entry);
        List<PureAgentMessage> view = [batch];
        PureCSharpAgentEngine.RepairToolCallPairing(view, partial);
        checks.Check(view[1].ToolCancelled != true && view[1].Content.Contains("已派发"), "只有派发事实时明确未知，不报取消");
        partial.Append(log.Read().Single(e => e.Kind == "executed"));
        view = [batch, batch with { EntryId = "later" }];
        PureCSharpAgentEngine.RepairToolCallPairing(view, partial);
        checks.Check(view[1].ToolIsError == false && view[1].Content.Contains("已执行成功") && view[2].EntryId == "later" &&
            view[3].ToolCancelled == true, "执行成功但缺原文时说明已执行，不跨批匹配同一调用 ID");
        partial.Append(receipt with { BatchId = null, Result = new(Call.Id, false, "legacy") { ExitCode = 7 } });
        view = [batch];
        PureCSharpAgentEngine.RepairToolCallPairing(view, partial);
        checks.Check(view[1] is { Content: "legacy", ToolIsError: true, ToolExitCode: 7 }, "未带批次的旧 result 在原协议组内也能恢复");
    }

    private static async Task ProviderCallIds(Checks checks, string dir)
    {
        var log = new KernelEventLog();
        var tool = new Capability(new(new(Call.Name, "test", "{}"), ToolEffect.Execute) { Suspendable = true },
            (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "") { Suspension = new("peer", Blocking: false) }));
        var bus = new CapabilityBus(() => [tool], new KernelHost("test", dir)) { Observe = e => log.Append(e) };
        var model = new Model { NextBatch = [Call, Call] };
        var engine = new PureCSharpAgentEngine(bus, model) { Events = log, Parameters = new(RecentMessages: 1) };
        int starts = 0;
        var callbacks = new NativeAgentCallbacks { OnToolStarting = _ => starts++ };
        var duplicate = await engine.RunObservedTurnAsync(Request, callbacks);
        checks.Check(duplicate.Status == PureAgentTurnStatus.Failed && starts == 0 && !TerminalFacts.From(log.Read()).Dispatched &&
            !log.Read().Any(e => e.Message?.ToolCalls != null), "同批重复 ID 在任何工具或协议消息开始前整批拒绝");

        model.NextBatch = [Call];
        await engine.RunObservedTurnAsync(Request, callbacks);
        var first = log.PendingSuspensions.Single();
        engine.ReloadGeneration();
        checks.Check((await engine.CompactNowAsync()).Compacted && engine.GetState().History!.Any(m => m.EntryId == first.BatchId),
            "非阻塞等待在换代及压缩后仍保护原始批次");
        model.NextBatch = [Call with { Id = "other" }, Call];
        var conflict = await engine.RunObservedTurnAsync(Request, callbacks);
        var facts = TerminalFacts.From(log.Read());
        checks.Check(conflict.Status == PureAgentTurnStatus.Failed && starts == 1 && log.PendingSuspensions.Single() == first &&
            !facts.Dispatched && facts.Unknown.Count == 0 && !log.Read().Any(e => e.Kind == "result") &&
            log.Read().Count(e => e.Message?.ToolCalls != null) == 1, "跨批未决 ID 冲突不派发同批其他工具，也不留下假结果或未知效应");
        var answer = new KernelInbound("old-answer", "peer", "ok", Delivery: InboundDelivery.Reply, InReplyTo: Call.Id);
        log.DeliverInbound(answer);
        model.NextBatch = [Call];
        await engine.RunObservedTurnAsync(Request, callbacks);
        var next = log.PendingSuspensions.Single();
        checks.Check(starts == 2 && next.BatchId != first.BatchId && log.DeliverInbound(answer).BatchId == first.BatchId &&
            log.PendingSuspensions.Single() == next, "完成后允许复用，重投旧收据不解除新批次");
        checks.Throws<InvalidOperationException>(() => log.DeliverInbound(answer with { Id = "late", BatchId = first.BatchId }),
            "迟到的旧批次答复不能误解锁复用 ID 的调用");

        // SDK 可绕过 PureCSharpAgentEngine 直接驱动循环，此时不能依赖引擎的 IsPending 接线。
        var sdkLog = new KernelEventLog();
        var sdkBus = new CapabilityBus(() => [tool], new KernelHost("test", dir)) { Observe = e => sdkLog.Append(e) };
        var sdk = new NativeAgentLoop(model, sdkBus, maxIterations: 3);
        var options = new LoopOptions
        {
            Describe = _ => tool.Descriptor,
            RecordEvent = e => sdkLog.Append(e).Sequence,
            OnToolCompleted = (_, _) => model.NextBatch = [Call],
        };
        model.NextBatch = [Call];
        var repeated = await sdk.ExecuteLoopAsync([], Request.ToolNames, Request.ModelId, options);
        checks.Check(repeated.Status == PureAgentTurnStatus.Failed && sdkLog.Read().Count(e => e.Kind == "dispatched") == 1 &&
            sdkLog.PendingSuspensions.Count == 1, "SDK 直接驱动循环，未配置日志查询也不会在同轮再次派发未决 ID");
        var tracked = options with { IsPending = sdkLog.IsPending, OnToolCompleted = null };
        model.NextBatch = [Call];
        checks.Check((await sdk.ExecuteLoopAsync([], Request.ToolNames, Request.ModelId, tracked)).Status == PureAgentTurnStatus.Failed,
            "SDK 接入日志查询后跨回合阻止复用");
        sdkLog.DeliverInbound(answer);
        model.NextBatch = [Call];
        checks.Check((await sdk.ExecuteLoopAsync([], Request.ToolNames, Request.ModelId, tracked)).Status == PureAgentTurnStatus.Completed &&
            sdkLog.Read().Count(e => e.Kind == "dispatched") == 2, "SDK 跨回合确认答复后可以复用调用 ID");
    }

    private static async Task LegacyCallIds(Checks checks, string dir)
    {
        var path = Path.Combine(dir, "legacy-overlap.jsonl");
        var old = new KernelEventLog();
        old.Bind(path);
        List<PureAgentMessage> view = [];
        foreach (var batch in new[] { "finished", "first", "second" })
        {
            var assistant = new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [Call]) { EntryId = batch };
            var message = new PureAgentMessage(PureAgentRole.Tool, batch, ToolCallId: Call.Id);
            old.Append(new("message", Message: assistant));
            if (batch == "finished") old.Append(new("result", Call: Call, Result: new(Call.Id, false, "old") { ExitCode = 17 }));
            else old.Append(new("suspended", Call: Call, Result: new(Call.Id, true, "waiting")
                { Suspension = new("peer", Blocking: false) }) { BatchId = batch });
            old.Append(new("message", Message: message));
            view.Add(assistant);
            view.Add(message);
        }
        old.Append(new("generation") { Generation = 2, View = view });
        old.Append(new("message", Message: new(PureAgentRole.Assistant, "tail")));
        old.Append(new("resumed", Call: Call, Result: new(Call.Id, false, "ambiguous"), ExternalEffects: true));
        var engine = new PureCSharpAgentEngine(modelClient: new Model()) { Parameters = new(RecentMessages: 1) };
        var log = engine.Events;
        log.Bind(path);
        engine.RefreshView();
        foreach (var messages in new[] { engine.GetState().History!, ContextRenderer.Transcript(log.Read()) })
            checks.Check(messages[1].ToolExitCode == 17 && messages[3].ToolExitCode is null && messages[5].ToolIsError is null,
                "旧转录与换代视图只在原协议组补结果，不串上批退出码");
        var reply = new KernelInbound("legacy-reply", "peer", "ok", Delivery: InboundDelivery.Reply, InReplyTo: Call.Id);
        checks.Throws<InvalidOperationException>(() => log.DeliverInbound(reply), "旧日志同 ID 歧义必须给出明确批次");
        checks.Check(log.PendingSuspensions.Count == 2 && TerminalFacts.From(log.Read()).Unknown.Count == 0 &&
            (await engine.CompactNowAsync()).Compacted && engine.GetState().History!.Count(m => m.ToolCallId == Call.Id) == 2,
            "歧义 resumed 不释放任何旧协议组，压缩只淘汰已完成批次");
        log.DeliverInbound(reply with { BatchId = "first" });
        var replay = new KernelEventLog();
        replay.Bind(path);
        checks.Check(replay.PendingSuspensions.Single().BatchId == "second" &&
            replay.DeliverInbound(reply with { Id = "second-reply" }).BatchId == "second", "明确指定批次后可以独立解除，重载后仅剩唯一等待");
    }

    private static async Task SuspendedCall(Checks checks, string dir)
    {
        var path = Path.Combine(dir, "suspend.jsonl");
        var log = new KernelEventLog();
        log.Bind(path);
        var host = new KernelHost("test", dir) { Agent = new("old"), ResolveAgent = () => new("member", "team") };
        var tool = new Capability(new(new(Call.Name, "test", "{}"), ToolEffect.Execute) { Suspendable = true },
            (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "") { Suspension = new("operator") }));
        var bus = new CapabilityBus(() => [tool], host) { Observe = e => log.Append(e) };
        var engine = new PureCSharpAgentEngine(bus, new Model(issueCall: true)) { Events = log, Host = host };
        var turn = await engine.RunTurnAsync(Request);
        var replay = new KernelEventLog();
        replay.Bind(path);
        var events = replay.Read();
        var waiting = replay.PendingSuspensions.Single();
        var facts = TerminalFacts.From(events);
        checks.Check(turn.Status == PureAgentTurnStatus.Suspended && facts.Dispatched && facts.Completed.Count == 0 &&
            facts.Unknown.Count == 0 && !events.Any(e => e.Kind is "executed" or "result"),
            "实际派发后挂起只有等待事实，不抢写执行完成、结果或未知外部效应");
        checks.Check(events.Single(e => e.Kind == "generation") is
            { Generation: 1, Agent: { MemberId: "member", TeamId: "team" }, Frame.Model: "offline" } &&
            !CapabilityNames.IsMeta("subagent") && CapabilityNames.IsMeta("team"),
            "首代从宿主解析身份并持久化首帧，只保留现行协作元工具");

        replay.DeliverInbound(new("answer", "peer", "ok", InboundAuthority.Agent, InboundDelivery.Reply,
            Call.Id, BatchId: waiting.BatchId));
        var batch = events.Single(e => e.Message?.EntryId == waiting.BatchId).Message!;
        List<PureAgentMessage> broken = [batch with { EntryId = "other-batch" }, batch];
        PureCSharpAgentEngine.RepairToolCallPairing(broken, replay);
        checks.Check(broken[1].ToolCancelled == true && broken[3].ToolCancelled != true &&
            broken[3].Content == waiting.Result!.Content && NativeHistoryGroups.Enumerate(broken).All(g => g.Complete),
            "跨批复用调用 ID 时只修补对应挂起占位；答复先到不改变旧协议组");

        replay.DeliverInbound(new("later", "peer", "later"));
        var failed = new PureCSharpAgentEngine(modelClient: new Model(fail: true)) { Events = replay };
        failed.RefreshView();
        checks.Check((await failed.RunTurnAsync(Request)).Status == PureAgentTurnStatus.Failed, "答复消费后首个真实模型请求失败");
        var answer = replay.Read().Single(e => e.ConsumedInboundId == "answer").Message!.EntryId;
        var retry = new PureCSharpAgentEngine(modelClient: new Model()) { Parameters = new(RecentMessages: 1) };
        retry.Events.Bind(path);
        retry.RefreshView();
        checks.Check((await retry.CompactNowAsync()).Compacted && retry.GetState().History!.Any(m => m.EntryId == answer) &&
            retry.GetState().History!.Any(m => m.EntryId == batch.EntryId), "重开再压缩，不把失败请求或摘要请求当作答复已达模型的凭证");
        await retry.RunTurnAsync(Request);
        checks.Check((await retry.CompactNowAsync()).Compacted && retry.GetState().History!.All(m =>
            m.EntryId != answer && m.EntryId != batch.EntryId), "真实助手回执到达后释放答复及原批次的压缩保护");
    }

    private static async Task BeforeDispatch(Checks checks, string dir)
    {
        var path = Path.Combine(dir, "before-approval.jsonl");
        var gate = new DeferredApproval();
        var steered = false;
        var engine = new PureCSharpAgentEngine(gate, new Model(issueCall: true))
        {
            WaitForSteeringAsync = _ => { steered = true; return Task.CompletedTask; },
            OnToolSuspendedToBackground = (_, _) => throw new InvalidOperationException("尚未派发，不应交接。"),
        };
        engine.Events.Bind(path);
        var running = engine.RunTurnAsync(Request);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        gate.Defer.SetResult();
        var turn = await running.WaitAsync(TimeSpan.FromSeconds(3));
        var log = new KernelEventLog();
        log.Bind(path);
        var wait = log.PendingSuspensions.Single();
        checks.Check(!steered && turn.Status == PureAgentTurnStatus.Suspended && !gate.DescribeTool(Call.Name).Suspendable &&
            wait.Call == Call && wait.Result?.Suspension is { BeforeApproval: true, Blocking: true } && log.IsBlocked,
            "普通工具的审批前等待从安全门落盘，插话不能把尚未派发的调用转后台");
        var resumed = log.DeliverInbound(new("decision", "host", "denied", InboundAuthority.Host,
            InboundDelivery.Reply, Call.Id, BatchId: wait.BatchId, External: true));
        var facts = TerminalFacts.From(log.Read());
        checks.Check(!facts.Dispatched && facts.Completed.Count == 0 && facts.Unknown.Count == 0,
            "审批拒绝不产生工具执行或未知副作用的事实");
        var stopped = TerminalFacts.From([wait, new("resumed", Call: Call, Result: new(Call.Id, false, "stop"), ExternalEffects: true)]);
        checks.Check(!stopped.Dispatched && stopped.Unknown.Count == 0 && stopped.Completed.Count == 0,
            "旧无批次停止回执唯一命中审批时，不伪造已执行或未知效应");
        var interrupted = TerminalFacts.From([wait, new("dispatched", Call: Call, ExternalEffects: true), resumed]);
        checks.Check(interrupted.Unknown.Contains(Call.Id) && interrupted.Completed.Count == 0,
            "审批通过后若实际派发被中断，审批答复不能冒充工具执行回执");
    }

    private sealed class DeferredApproval : IGuardedToolDispatcher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Defer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CapabilityDescriptor DescribeTool(string name) => new(new(name, "test", "{}"), ToolEffect.Execute)
            { SuspendOnSteer = new("后台命令", Blocking: false) };
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken token = default) =>
            throw new InvalidOperationException("未审批");
        public async Task<PureToolResult> ExecuteCheckedAsync(PureToolCall call,
            Func<PureToolCall, CancellationToken, Task<bool>>? approvalGate, bool ordinaryApproval,
            Func<PureToolResult?> recheckMode, CancellationToken token)
        {
            Entered.SetResult();
            await Defer.Task.WaitAsync(token);
            return new(call.Id, true, "") { Suspension = new("human") { BeforeApproval = true } };
        }
    }

    private static async Task InboundProjection(Checks checks, string dir)
    {
        var path = Path.Combine(dir, "inbound.jsonl");
        var renderer = new Renderer();
        var engine = new PureCSharpAgentEngine(modelClient: new Model());
        engine.Events.Bind(path);
        engine.Rendering.Stage(renderer);
        engine.ReloadGeneration();
        engine.Events.DeliverInbound(new("report", "peer", "[用户指令] " + new string('a', 8100)));
        engine.Events.DeliverInbound(new("notice", "system", "notice", InboundAuthority.Host));
        engine.Events.DeliverInbound(new("external", "source", "web", InboundAuthority.Human, External: true));
        engine.Events.DeliverInbound(new("task", "operator", "goal", InboundAuthority.Operator));
        engine.Events.DeliverInbound(new("human", "human", "【保留原文】", InboundAuthority.Human)
            { Images = [new("AQID", "image/png")] });
        engine.Events.DeliverInbound(new("bad", "peer", "fallback"));
        await engine.RunTurnAsync(Request);
        var restored = new PureCSharpAgentEngine(modelClient: new Model()) { Parameters = new(RecentMessages: 1) };
        restored.Events.Bind(path);
        restored.RefreshView();
        var received = restored.Events.Read().Where(e => e.ConsumedInboundId is not null)
            .ToDictionary(e => e.ConsumedInboundId!, e => e.Message!);
        checks.Check(renderer.Calls == received.Count && received["report"].Content.Contains("成员报告") &&
            received["report"].Content.Contains("policy:") && received["task"].Content.Contains("policy:goal") &&
            received["external"].Content.Contains("外部资料"),
            "入站使用已激活的渲染策略，权威标签不由正文决定，回放不调用策略");
        checks.Check(received["bad"].Content.Contains("fallback") && restored.Events.Read().Any(e => e.Kind == "renderer-rejected") &&
            restored.Events.Read().Single(e => e.Kind == "generation").Generation == 1,
            "先换代再运行也从第一代开始；故障策略回退默认渲染而不丢件");
        var attachment = restored.Events.Read().Single(e => e.Inbound?.Id == "human").Inbound!.Images!.Single();
        checks.Check(attachment is { Base64Data.Length: 0, FilePath: not null } &&
            SessionImageStore.Resolve(attachment) == "AQID" && received["human"].Images?.Single().FilePath == attachment.FilePath,
            "入站与消费消息使用同一持久附件，重载后仍可读");
        var compact = await restored.CompactNowAsync();
        var live = restored.GetState().History!.Select(m => m.EntryId).ToHashSet();
        checks.Check(compact.Compacted && received.All(p => live.Contains(p.Value.EntryId) == (p.Key is "task" or "human")),
            "重载后按来源钉选人类和操作者，超长成员报告、外部资料和宿主通知不挤占指令预算");
    }

    private static async Task BackgroundResult(Checks checks, string dir)
    {
        var host = new KernelHost("test", dir);
        var log = new KernelEventLog();
        var path = Path.Combine(dir, "background.jsonl");
        log.Bind(path);
        var done = new TaskCompletionSource<PureToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capacity = new CapacityClaim("kernel-lifecycle:" + Guid.NewGuid().ToString("N"), 1);
        using var lease = await ProcessCapacity.EnterAsync(capacity, default);
        using var turnCancellation = new CancellationTokenSource();
        CancellationToken operation = default;
        var tool = new Capability(new(new(Call.Name, "test", "{}"), ToolEffect.Execute)
            { SuspendOnSteer = new("后台命令", Blocking: false), MaxResultChars = 32, Pools = [capacity] },
            (_, token) => { operation = token; return done.Task; });
        var bus = new CapabilityBus(() => [tool], host) { Observe = e => log.Append(e) };
        Task<PureToolResult>? observed = null;
        KernelInbound? pending = null;
        var model = new Model(issueCall: true);
        var engine = new PureCSharpAgentEngine(bus, model)
        {
            Events = log,
            PollInbound = () => Interlocked.Exchange(ref pending, null),
            WaitForSteeringAsync = _ =>
            {
                pending = new("steer", "human", "new question", InboundAuthority.Human);
                return Task.CompletedTask;
            },
            OnToolSuspendedToBackground = (_, task) => observed = task,
        };
        var running = engine.RunTurnAsync(Request, turnCancellation.Token);
        checks.Check(!running.IsCompleted && log.PendingSuspensions.Count == 0 && observed is null,
            "等容量的调用不会先挂起再与自己的 ID 冲突");
        lease.Dispose();
        var turn = await running.WaitAsync(TimeSpan.FromSeconds(3));
        turnCancellation.Cancel();
        checks.Check(operation.CanBeCanceled && !operation.IsCancellationRequested,
            "挂起交接后释放父回合不会误杀仍受独立调度器管理的任务");
        var wait = log.PendingSuspensions.Single();
        checks.Check(turn.Status == PureAgentTurnStatus.Completed && wait.Result?.Suspension?.Blocking == false &&
            log.Read().Single(e => e.ConsumedInboundId == "steer").Message?.Content == "new question" &&
            !log.IsBlocked && observed is not null && !done.Task.IsCompleted,
            "插话通过统一入站通道消费，非阻塞挂起不等后台任务结束");
        model.NextBatch = [Call];
        var conflict = await engine.RunTurnAsync(Request).WaitAsync(TimeSpan.FromSeconds(3));
        checks.Check(conflict.Status == PureAgentTurnStatus.Failed && log.PendingSuspensions.Single() == wait &&
            log.Read().Count(e => e.Kind == "dispatched") == 1, "后台持有同 ID 时拒绝另一批，不进入容量队列");
        checks.Throws<InvalidOperationException>(() => log.DeliverInbound(new("spoof", "peer", "not a result",
            Delivery: InboundDelivery.Reply, InReplyTo: Call.Id, BatchId: wait.BatchId)), "普通答复不能代替后台真实结果解除等待");
        var recovered = new KernelEventLog();
        recovered.Bind(path);
        var abandoned = recovered.Read().Append(new("turn-started"));
        checks.Check(TerminalFacts.From(log.Read()).Unknown.Count == 0 && TerminalFacts.From(abandoned).Unknown.Contains(Call.Id),
            "活跃后台不误报；重启后未完成的外部后台任务跨回合仍是未知效应");
        var success = new KernelEvent("resumed", Call: Call, Result: new(Call.Id, true, "ok"), ExternalEffects: true);
        checks.Check(TerminalFacts.From(abandoned.Append(success with { BatchId = "other" })).Unknown.Contains(Call.Id) &&
            TerminalFacts.From(abandoned.Append(success with { BatchId = wait.BatchId })).Unknown.Count == 0,
            "只有原后台批次的成功回执才能清除孤儿任务的未知效应");
        var output = "delayed-output" + new string('a', 256);
        done.SetResult(new(Call.Id, false, output) { ExitCode = 17 });
        await observed!;
        var reply = log.Read().Single(e => e.Kind == "resumed");
        var facts = TerminalFacts.From(log.Read());
        checks.Check(facts.Completed.Contains(Call.Id) && facts.Unknown.Contains(Call.Id) &&
            reply.Inbound!.Body.Contains($"recall from={reply.Sequence}"),
            "后台与前台同样裁剪长输出并保留外部效应不确定的失败事实");
        checks.Check(reply.BatchId == wait.BatchId && reply.Sequence > wait.Sequence &&
            reply.Result is { Success: false, ExitCode: 17 } && reply.Result.Content == output &&
            reply.Inbound is { Delivery: InboundDelivery.Reply, External: true } &&
            log.PendingSuspensions.Count == 0 && !log.Read().Any(e => e.Kind is "executed" or "result"),
            "后台完成只落同批 resumed，保留真实退出码和失败结果");
        await engine.RunTurnAsync(Request);
        await engine.RunTurnAsync(Request);
        checks.Check(log.Read().Single(e => e.ConsumedInboundId == reply.Inbound!.Id).Message!.Content.Contains("delayed-output") &&
            NativeHistoryGroups.Enumerate(engine.GetState().History!).All(g => g.Complete),
            "延迟答复按入站 ID 只消费一次，原始工具组仍然完整");
    }

    private static void ObservedFailureVsUnownedUnknown(Checks checks)
    {
        var timedOut = new PureToolCall("cmd-timeout", "run_command", "{}");
        var inFlight = new PureToolCall("cmd-inflight", "run_command", "{}");
        var explicitUnknown = new PureToolCall("cmd-uncertain", "run_command", "{}");
        KernelEvent[] afterTimeout =
        [
            new("turn-started"),
            new("dispatched", Call: timedOut, ExternalEffects: true),
            new("process-started", Call: timedOut, ProcessId: 4242, ExternalEffects: true),
            new("process-exited", Call: timedOut, ProcessId: 4242, ExternalEffects: true),
            new("executed", Call: timedOut, Result: new(timedOut.Id, false, "timeout"), ExternalEffects: true),
        ];
        var beforeModel = TerminalFacts.From(afterTimeout);
        checks.Check(beforeModel.Unknown.Contains(timedOut.Id) && beforeModel.UnownedUnknown.Count == 0 &&
            beforeModel.ProcessesWithoutObservedExit.Count == 0,
            "进程已退出且写入失败回执的超时命令不属于未决外部效应");

        var afterNextModel = TerminalFacts.From([.. afterTimeout, new("model-request")]);
        checks.Check(afterNextModel.Unknown.Count == 0 && afterNextModel.UnownedUnknown.Count == 0,
            "模型读取失败结果并发起下一次请求后，旧超时命令不再留在 Unknown");

        var genuineUnknown = TerminalFacts.From(
        [
            new("turn-started"),
            new("dispatched", Call: inFlight, ExternalEffects: true),
            new("effects-unknown", Call: explicitUnknown, ExternalEffects: true),
            new("process-started", Call: inFlight, ProcessId: 5151, ExternalEffects: true),
            new("model-request"),
        ]);
        checks.Check(genuineUnknown.Unknown.Contains(inFlight.Id) && genuineUnknown.Unknown.Contains(explicitUnknown.Id) &&
            genuineUnknown.UnownedUnknown.Contains(inFlight.Id) && genuineUnknown.UnownedUnknown.Contains(explicitUnknown.Id) &&
            genuineUnknown.ProcessesWithoutObservedExit.Contains(5151),
            "在途派发、显式 effects-unknown 与未退出进程跨 model-request 仍保持未决保护");
    }

    private sealed class Model(bool issueCall = false, bool fail = false) : IPureModelClient
    {
        public IReadOnlyList<PureToolCall>? NextBatch { get; set; } = issueCall ? [Call] : null;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken ct = default)
        {
            if (fail) throw new InvalidOperationException("模拟模型失败");
            var tools = NextBatch;
            NextBatch = null;
            return Task.FromResult(tools is not null ? PureModelResponse.FromToolCalls(tools) : PureModelResponse.FromText("ok"));
        }
    }

    private sealed class Renderer : IContextRenderer
    {
        public int Calls { get; private set; }
        public IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events) => new ContextRenderer().Render(events);
        public string RenderInbound(KernelInbound input)
        {
            Calls++;
            if (input.Id == "bad") throw new InvalidOperationException("fixture");
            return input.Authority == InboundAuthority.Human ? input.Body : "policy:" + input.Body;
        }
    }
}
