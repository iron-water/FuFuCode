using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class LabmenIdentityTests
{
    public static void Run(Checks checks, string root)
    {
        var home = Path.Combine(root, "labmen");
        var dir = Directory.CreateDirectory(Path.Combine(home, ".fumo", "agents"));
        File.WriteAllText(Path.Combine(dir.FullName, "review.md"), """
            ---
            edges: [Operator, Peer]
            grants: [Publish, Introduce, DynamicTools]
            effects: [Read, Session]
            approvalLevel: Rules
            maxConcurrency: 4
            allowAttach: false
            ---
            Review changes
            """);
        var registry = AgentRegistry.Discover(home, Path.Combine(home, "empty"));
        checks.Check(registry.TryGet("review", out var role), "Labmen 角色从项目模板加载");
        var parent = new AgentIdentity("root")
        {
            Permissions = new()
            {
                Dispatch = new() { MaxDepth = 1, MaxConcurrency = 2 },
                Transferable = AgentGrants.All & ~AgentGrants.Publish,
                Locked = AgentGrants.Introduce,
            },
        };
        var member = parent.Delegate("child", "team1", role.Name, role.Permissions);
        var limits = member.Permissions.Dispatch;
        checks.Check(member.OperatorChain.SequenceEqual(["root"]) && member.Permissions.Edges == AgentEdges.Operator &&
            member.Permissions.Grants == (AgentGrants.Introduce | AgentGrants.DynamicTools) &&
            member.Permissions.Approval == ApprovalLevel.Rules && !limits.AllowAttach && limits.MaxConcurrency == 2 &&
            limits.AllowedEffects == (ToolEffect.Read | ToolEffect.Session), "模板与操作者权限求交，禁止不可传递授权及同侪边");
        checks.Throws<UnauthorizedAccessException>(() => member.Delegate("next", "team2", "review"), "嵌套深度逐层扣减");
        checks.Throws<UnauthorizedAccessException>(() => parent.Delegate("next", "team1", "review", new() { Grants = AgentGrants.None }),
            "模板不能收紧锁定授权");
        var denied = new DispatchPolicy { AllowedModels = ["fast-*"] }.Intersect(new() { AllowedModels = ["slow-*"] });
        checks.Check(!denied.Enabled, "模型白名单无交集时禁止派发");
        var policy = new DispatchPolicy { AllowAttach = false };
        checks.Check(!policy.Intersect(new()).AllowAttach && !DispatchPolicy.Default.Intersect(policy).AllowAttach,
            "接入许可双向取交集");

        static Capability Tool(string name) => new(CapabilityDescriptor.Meta(new(name, "test", "{}"), ToolEffect.Session),
            (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "ok")));
        var host = new KernelHost("host", home) { Agent = member, LabmenCapabilities = () => [Tool("team"), Tool("msg"), Tool("board")] };
        checks.Check(host.GetLabmenCapabilities().Count(c => c.Descriptor.Origin == "labmen") == 3, "宿主为成员注入协作能力");
        checks.Throws<UnauthorizedAccessException>(() => (host with { Agent = parent }).GetLabmenCapabilities().ToArray(),
            "普通会话不能取得成员工具");
        checks.Throws<InvalidOperationException>(() => (host with { LabmenCapabilities = () => [Tool("kernel")] }).GetLabmenCapabilities().ToArray(),
            "协作通道不能覆盖内核工具");
        var log = Path.Combine(home, "identity.jsonl");
        var engine = new PureCSharpAgentEngine { Host = host };
        engine.Events.Bind(log);
        engine.ReloadGeneration();
        engine.ReloadGeneration();
        var reopened = new KernelEventLog();
        reopened.Bind(log);
        var generations = reopened.Read().Where(e => e.Kind == "generation").ToArray();
        checks.Check(generations.Length == 2 && generations.All(e => e.Agent is { MemberId: "child", TeamId: "team1", Template: "review",
            Permissions.Dispatch.AllowAttach: false }), "换代后从磁盘回放同一身份及授权快照");
    }
}
