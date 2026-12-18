using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.AntiFuFu;

/// <summary>
/// AntifuFu 逆向调度工作台扩展入口。
/// 本机存在完整工作台与 MCP 脚本时自动拉起 Python stdio 服务并按 tools/list 动态登记工具；
/// 未部署工作台或 Python 不可用时优雅降级为待命态（0 工具、不阻断宿主启动），在状态面板如实给出指引。
/// </summary>
public sealed class AntiFuFuExtension : IExtension
{
    public async Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var bridge = new AntiFuFuMcpClientBridge();
        scope.Add(bridge);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scope.Stopping);
        var probe = AntiFuFuAssets.Probe();
        if (probe.McpAvailable)
        {
            await bridge.StartAsync(linked.Token).ConfigureAwait(false);
        }

        scope.AddTools(bridge);
        scope.AddPromptSection(() =>
            bridge.IsRunning && bridge.ToolCount > 0 && AntiFuFuAssets.IsPersonaAvailable
                ? AntiFuFuAssets.SystemPromptFragment
                : null);

        scope.AddPanel(new ExtensionPanel(
            PanelId: "antifufu",
            Title: "AntifuFu 逆向",
            BuildSnapshot: () => BuildSnapshot(bridge),
            Sidebar: new SidebarPanelOptions(ShowInSidebar: false, Order: 95)));
    }

    private static ExtensionPanelSnapshot BuildSnapshot(AntiFuFuMcpClientBridge bridge)
    {
        var probe = AntiFuFuAssets.Probe();
        var state = bridge.IsRunning
            ? "运行中"
            : !probe.McpAvailable
                ? "待命（未部署工作台）"
                : string.IsNullOrWhiteSpace(bridge.LastError)
                    ? "已就绪（未启动）"
                    : "启动降级";

        var metrics = new List<ExtensionPanelMetric>
        {
            new("状态", state),
            new("工具数", bridge.ToolCount.ToString(CultureInfo.InvariantCulture)),
            new("工作台目录", probe.Root),
        };
        if (!string.IsNullOrWhiteSpace(bridge.ServerInfo))
            metrics.Add(new("MCP 服务", bridge.ServerInfo!));
        if (bridge.ProcessId is { } pid)
            metrics.Add(new("进程 PID", pid.ToString(CultureInfo.InvariantCulture)));

        var rows = new List<string>
        {
            probe.McpAvailable
                ? $"MCP 脚本：{probe.McpServerPath}"
                : $"未部署工作台（请设 {AntiFuFuAssets.RootEnvironmentVariable}，当前检查路径：{probe.Root}）",
            AntiFuFuAssets.IsPersonaAvailable
                ? $"设计原则已内嵌（{AntiFuFuAssets.PersonaSource}）"
                : $"设计原则缺失：{AntiFuFuAssets.PersonaSource}",
        };
        if (!string.IsNullOrWhiteSpace(bridge.LastError))
            rows.Add("最近诊断：" + bridge.LastError);

        var actions = new List<ExtensionPanelAction>
        {
            new("reconnect", "重新探测并连接", async ct =>
            {
                await bridge.StopAsync().ConfigureAwait(false);
                await bridge.StartAsync(ct).ConfigureAwait(false);
                return bridge.IsRunning
                    ? $"已重连：{bridge.ToolCount} 个 af_* 工具就绪。"
                    : $"重连未就绪：{bridge.LastError ?? "请检查 ANTIFUFU_HOME 与 Python"}";
            })
        };

        return new ExtensionPanelSnapshot(
            "AntifuFu 逆向工作台",
            metrics,
            rows,
            actions,
            Badge: bridge.IsRunning ? bridge.ToolCount.ToString(CultureInfo.InvariantCulture) : null);
    }
}
