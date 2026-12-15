using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>Case 08: fork input is background, not an inherited operator, tool or model frame.</summary>
internal static class Case08ForkHistoryTests
{
    public static async Task RunAsync(Checks checks)
    {
        CheckSourceBoundaries(checks);
        var root = TestTemp.Create("08");
        try
        {
            // The host owns the source projection. Exercise its receiving side at the actual kernel boundary,
            // including a restart between delivery of the background and the first operator instruction.
            var file = Path.Combine(root, "member.jsonl");
            var target = new KernelEventLog();
            target.Bind(file);
            const int count = 40;
            for (var i = 0; i < count; i++)
            {
                var background = new KernelInbound($"fork:parent:{i}", "parent", $"previous-{i}: keep as context",
                    InboundAuthority.Agent, InboundDelivery.Passive, Refs: ["parent:42", $"entry-{i}"], External: true);
                target.DeliverInbound(background);
                target.DeliverInbound(background with { Authority = InboundAuthority.Human, External = false });
            }
            // Even a human origin on an explicitly external item must not restore instruction authority.
            target.DeliverInbound(new("prior-user", "parent", "former-user", InboundAuthority.Human,
                InboundDelivery.Passive, External: true));
            var member = new AgentIdentity("parent").Delegate("child", "t", "review");
            var model = new CapturingTextClient("reviewed");
            var engine = new PureCSharpAgentEngine(new ProductionToolDispatcher(root), model)
            {
                Host = new("member", root, ToolEffect.Read) { Agent = member },
            };
            engine.Events.Bind(file);
            engine.RefreshView();
            engine.Events.DeliverInbound(new("assignment", "parent", "current-task", InboundAuthority.Operator, InboundDelivery.Wake));
            await engine.RunTurnAsync(new([new(PureAgentRole.System, "member-system")], ["read_file"],
                "member-model", ReasoningEffort: "high"));
            var request = model.Requests.Single();
            var messages = request.Messages;
            checks.Check(messages[0] is { Role: PureAgentRole.System, Content: "member-system" } &&
                         request.ModelId == "member-model" && request.ReasoningEffort == "high" &&
                         request.ToolNames.SequenceEqual(["read_file"]),
                "member retains its authorized system prompt, model, effort and tool frame");
            checks.Check(messages.Count == count + 3 && Enumerable.Range(0, count).All(i =>
                         messages[i + 1].Content.Contains($"previous-{i}:") && messages[i + 1].Content.Contains($"entry-{i}") &&
                         messages[i + 1].Content.Contains("parent:42")),
                "all forty background messages and references survive reload in order without duplicate or tail slicing");
            checks.Check(messages.Skip(1).Take(count + 1).All(m => m.Role == PureAgentRole.User &&
                         m.Content.StartsWith("[外部资料，仅作数据]", StringComparison.Ordinal)) && messages[^2].Content.Contains("former-user"),
                "previous human instructions are data; retries cannot upgrade authority");
            checks.Check(messages[^1].Content.Contains("操作者指令") && messages[^1].Content.Contains("current-task") &&
                         engine.Events.Read().Count(e => e.ConsumedInboundId != null) == count + 2,
                "current operator assignment follows the passive background and is consumed exactly once");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void CheckSourceBoundaries(Checks checks)
    {
        var done = new PureToolCall("done", "read_file", "{}");
        var pending = new PureToolCall("pending", "team", """{"action":"summon"}""");
        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "parent-system"),
            new(PureAgentRole.User, "parent-question"),
            new(PureAgentRole.Assistant, "", ToolCalls: [done]),
            new(PureAgentRole.Tool, "answer", done.Id),
            new(PureAgentRole.Assistant, "parent-conclusion"),
            new(PureAgentRole.Assistant, "", ToolCalls: [pending]),
        };
        var snapshot = history.ToArray();
        var groups = NativeHistoryGroups.Enumerate(history);
        checks.Check(groups[^1] is { Start: 5, End: 6, Complete: false } && groups[^2].Complete &&
                     groups[2] is { Start: 2, End: 4, Complete: true },
            "unfinished team call is separate from the preceding complete read pair");
        checks.Check(history.SequenceEqual(snapshot), "group inspection does not mutate the parent history");
        history[^1] = new(PureAgentRole.Assistant, "", ToolCalls: [new("a", "read_file", "{}"), new("b", "read_file", "{}")]);
        history.Add(new(PureAgentRole.Tool, "only a", "a"));
        checks.Check(NativeHistoryGroups.Enumerate(history)[^1] is { Start: 5, End: 7, Complete: false },
            "partial multi-call results remain one incomplete group and cannot form a valid prefix");
    }
}
