using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class KernelApprovalLockTests
{
    public static async Task RunAsync(Checks checks)
    {
        static Capability Tool(KernelHost host)
        {
            var engine = new PureCSharpAgentEngine { Host = host };
            return KernelCapability.For(new(), host.Permissions, engine: () => engine);
        }

        static Task<PureToolResult> Tighten(Capability tool, ApprovalLevel level = ApprovalLevel.Human) =>
            tool.Execute(new("approval", CapabilityNames.Kernel, $$"""{"action":"tighten_approval","level":"{{level}}"}"""), default);

        var member = new AgentIdentity("member", "team") { OperatorChain = ["root"] };
        var locked = member with { Permissions = new() { Locks = new(AgentPolicyField.Approval) } };
        foreach (var level in Enum.GetValues<ApprovalLevel>())
        {
            var fixedHost = new KernelHost("test", Environment.CurrentDirectory)
            {
                Agent = locked with { Permissions = locked.Permissions with { Approval = level } },
                Permissions = new(level),
            };
            var result = await Tighten(Tool(fixedHost), level == ApprovalLevel.Human ? ApprovalLevel.Rules : ApprovalLevel.Human);
            checks.Check(!result.Success && result.Content.Contains("锁定") && fixedHost.Permissions.Level == level,
                $"kernel.tighten_approval 不得变动锁定的 {level} 档");
        }

        AgentIdentity? current = locked;
        var host = new KernelHost("test", Environment.CurrentDirectory) { Agent = member, ResolveAgent = () => current };
        var tool = Tool(host);
        checks.Check(!(await Tighten(tool)).Success && host.Permissions.Level == ApprovalLevel.Full,
            "实时审批锁优先于初始未锁身份");
        current = member with { Permissions = new() { Locks = new(AgentPolicyField.Tools) } };
        checks.Check((await Tighten(tool, ApprovalLevel.Rules)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "人类解除审批锁后可单向收紧，其他字段锁不干扰");
        checks.Check(!(await Tighten(tool, ApprovalLevel.Automatic)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "解锁不允许模型通过 tighten_approval 降低审批强度");
        current = locked;
        checks.Check(!(await Tighten(tool)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "同一工具实例重新上锁立即生效");
        current = null;
        checks.Check(!(await Tighten(tool)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "实时身份丢失时不回退初始未锁身份");
        current = member with { MemberId = "other" };
        checks.Check(!(await Tighten(tool)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "拒绝使用其他成员的审批权限");
        current = member with { TeamId = "other" };
        checks.Check(!(await Tighten(tool)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "拒绝将成员调换至另一团队来修改审批");
        current = member with { OperatorChain = [member.MemberId] };
        checks.Check(!(await Tighten(tool)).Success && host.Permissions.Level == ApprovalLevel.Rules,
            "操作者链自环时拒绝审批修改");
        var missing = new KernelHost("test", Environment.CurrentDirectory) { LabmenCapabilities = () => [] };
        checks.Check(!(await Tighten(Tool(missing))).Success && missing.Permissions.Level == ApprovalLevel.Full,
            "协作宿主缺失成员身份不能视作独立 SDK");
        var sdk = new KernelHost("sdk", Environment.CurrentDirectory);
        checks.Check((await Tighten(Tool(sdk))).Success && sdk.Permissions.Level == ApprovalLevel.Human,
            "独立 SDK 直接签发的未绑定审批控制器保留原单向收紧行为");
    }
}
