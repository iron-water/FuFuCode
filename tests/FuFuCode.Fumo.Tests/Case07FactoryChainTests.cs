using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>Case 07: dispatcher chain, parallel member turns, scoped K1/K2 delivery and durable continuation.</summary>
internal static class Case07FactoryChainTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("07");
        try
        {
            var builtin = new ProductionToolDispatcher(root);
            await using var mcp = McpManager.Create([]);
            IPureToolDispatcher capabilities = new McpGatewayDispatcher(
                new SkillAwareDispatcher(builtin, SkillRegistry.Discover(root, root)), mcp);
            var engine = new PureCSharpAgentEngine(capabilities, new FixedTextClient("offline"))
            {
                Primitives = builtin,
                Mode = PermissionMode.Plan,
            };
            checks.Check(builtin.Mode == PermissionMode.Plan, "Plan mode propagates to builtin dispatcher");
            var plan = await capabilities.DispatchAsync(new PureToolCall("plan", "update_plan",
                "{\"steps\":[{\"title\":\"factory-chain-proof\",\"status\":\"in_progress\"}]}"));
            checks.Check(plan.Success, "plan update through dispatcher");
            checks.Check(engine.CurrentPlanSnippet?.Contains("factory-chain-proof") == true, "plan snippet propagation");
            var blocked = await capabilities.DispatchAsync(new PureToolCall("write", "write_file", "{}"));
            checks.Check(!blocked.Success && blocked.Content.Contains("Plan"), "Plan blocks mutation before argument validation");

            var parent = new AgentIdentity("operator");
            checks.Check(parent.Permissions.Dispatch is { MaxConcurrency: null, MaxDepth: null, MaxBatchSize: null },
                "default dispatch policy imposes no concurrency, depth, or batch size limits");
            CheckNestedDelegation(checks, root, parent);
            await CheckParallelMembersAsync(checks, root, parent);
            await CheckIdleReportAsync(checks, root, parent);
        }
        finally { TestTemp.Delete(root); }
    }

    private static void CheckNestedDelegation(Checks checks, string root, AgentIdentity parent)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, ".fumo", "agents"));
        File.WriteAllText(Path.Combine(dir.FullName, "lead.md"), """
            ---
            tools: [read_file, team]
            effects: [Read, Session]
            maxConcurrency: 1
            workspace: shared_ro
            ---
            Organize research
            """);
        var registry = AgentRegistry.Discover(root, Path.Combine(root, "empty-home"));
        checks.Check(registry.TryGet("lead", out var template), "read-only lead template discovered");
        var lead = parent.Delegate("lead", "t", template.Name, template.Permissions);
        var child = lead.Delegate("child", "t", registry.Default.Name, registry.Default.Permissions);
        var nested = child.Delegate("nested", "t", "default");
        checks.Check(nested.OperatorChain.SequenceEqual(["child", "lead", "operator"]) &&
                     nested.Permissions.Dispatch.MaxConcurrency == 1 &&
                     nested.Permissions.Dispatch.AllowedEffects == (ToolEffect.Read | ToolEffect.Session),
            "nested delegation preserves the actual parent chain and cannot restore write access or raise concurrency");
        checks.Throws<InvalidOperationException>(() => nested.Delegate("lead", "t", "default"),
            "a descendant cannot delegate back to an ancestor");
    }

    private static async Task CheckIdleReportAsync(Checks checks, string root, AgentIdentity parent)
    {
        const string prompt = "真实用户请求：检查候选项";
        var model = new CapturingTextClient("report received");
        var engine = new PureCSharpAgentEngine(new ProductionToolDispatcher(root), model)
        {
            Host = new("chat", root) { Agent = parent },
        };
        engine.RestoreHistory([new(PureAgentRole.User, prompt), new(PureAgentRole.Assistant, "assigned")]);
        await using var session = new NativeCSharpChatSession(engine, parent.MemberId, "offline", workspaceRoot: root);
        var settled = new TaskCompletionSource<SessionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Event += (_, e) => { if (e is SessionEvent.TurnSettled result) settled.TrySetResult(result.Outcome); };
        var report = new KernelInbound("report", "worker", "finding-42", InboundAuthority.Agent, InboundDelivery.Wake);
        checks.Check(session.ReceiveInbound(report) && session.TryStartInbound(),
            "host can wake the idle operator with a member report");
        checks.Check(await settled.Task.WaitAsync(TimeSpan.FromSeconds(5)) == SessionOutcome.Completed &&
                     model.Requests.Single().Messages.Any(m => m.Content.Contains("finding-42")) &&
                     !session.ReceiveInbound(report), "member report reaches the operator exactly once");
        checks.Equal(prompt, session.LastUserPrompt, "restart never resends a member report as the user's instruction");
    }

    private static async Task CheckParallelMembersAsync(Checks checks, string root, AgentIdentity parent)
    {
        // Model and host transport are fixtures. Each member has a real engine, capability bus and durable log.
        // Reuse one call ID across sessions deliberately: each pending call and reply must be scoped to its own log.
        const int count = 12;
        var entered = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new PureModelRequest([], ["msg"], "offline");
        var ask = new PureToolCall("question", "msg", """{"action":"ask","memberId":"operator","body":"continue?"}""");
        var msg = new Capability(CapabilityDescriptor.Meta(new("msg", "ask", "{}"), ToolEffect.Session) with { Suspendable = true },
            async (call, ct) =>
            {
                if (Interlocked.Increment(ref entered) == count) ready.TrySetResult();
                await ready.Task.WaitAsync(ct);
                return new PureToolResult(call.Id, true, "waiting") { Suspension = new("operator") };
            });
        var members = Enumerable.Range(0, count).Select(i => parent.Delegate($"worker-{i}", "t", "default")).ToArray();
        PureCSharpAgentEngine Open(AgentIdentity member, IPureModelClient model)
        {
            var host = new KernelHost("member", root) { Agent = member, LabmenCapabilities = () => [msg] };
            var log = new KernelEventLog();
            log.Bind(Path.Combine(root, member.MemberId + ".jsonl"));
            var bus = new CapabilityBus(host.GetLabmenCapabilities, host) { Observe = e => log.Append(e) };
            var engine = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
            engine.RefreshView();
            return engine;
        }

        var turns = await Task.WhenAll(members.Select(async member =>
        {
            var engine = Open(member, new FixedToolCallClient(ask));
            engine.Events.DeliverInbound(new("assignment", "operator", member.MemberId, InboundAuthority.Operator,
                InboundDelivery.Wake, Refs: ["src/Api.cs:42"]));
            return await engine.RunTurnAsync(request, timeout.Token);
        }));
        checks.Check(entered == count && turns.All(turn => turn.Status == PureAgentTurnStatus.Suspended),
            "twelve same-model member turns overlap and all yield on K1 without waiting for replies");

        var capture = new CapturingTextClient("finished");
        var resumed = Open(members[0], capture);
        var pending = resumed.Events.PendingSuspensions.Single();
        var reply = new KernelInbound("answer", "operator", "continue-worker-0", InboundAuthority.Operator,
            InboundDelivery.Reply, ask.Id, BatchId: pending.BatchId);
        resumed.Events.DeliverInbound(reply);
        var result = await resumed.RunTurnAsync(request, timeout.Token);
        var messages = capture.Requests.Single().Messages;
        checks.Check(result.Status == PureAgentTurnStatus.Completed && !resumed.Events.IsBlocked &&
                     messages.Any(m => m.Content.Contains("worker-0") && m.Content.Contains("src/Api.cs:42")) &&
                     messages.Single(m => m.Role == PureAgentRole.Tool).ToolCallId == ask.Id &&
                     messages[^1].Content.Contains("continue-worker-0"),
            "member reopens with the original assignment, refs, paired tool group and its own answer");
        var sibling = Open(members[1], new FixedTextClient("unused"));
        checks.Check(sibling.Events.IsBlocked && sibling.Events.PendingSuspensions.Single().Call?.Id == ask.Id &&
                     !sibling.Events.Read().Any(e => e.Inbound?.Id == reply.Id),
            "a reply does not resume a sibling that reused the same tool call ID");

        var followup = Open(members[0], capture);
        followup.Events.DeliverInbound(reply);
        followup.Events.DeliverInbound(new("followup", "operator", "second-turn", InboundAuthority.Operator, InboundDelivery.Followup));
        await followup.RunTurnAsync(request, timeout.Token);
        var next = capture.Requests.Last().Messages;
        checks.Check(next.Any(m => m.Role == PureAgentRole.Assistant && m.Content == "finished") &&
                     next.Count(m => m.Content.Contains("continue-worker-0")) == 1 && next[^1].Content.Contains("second-turn"),
            "followup preserves prior output across restart and does not redeliver a duplicate reply");
    }
}
