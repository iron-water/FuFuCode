using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarAgents;

/// <summary>子代理监控侧栏扩展（跨端共用）。</summary>
public sealed class SidebarAgentsExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "agents",
            Title: "代理",
            BuildSnapshot: () => BuildSnapshot(provider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "◆",
                AppIconKey: "Sparkle",
                ShortTitle: "代",
                DefaultZone: SidebarZone.Right,
                Order: 40,
                FullscreenCommand: "agents",
                Aliases: ["subagents"])));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISidebarSessionStateProvider? provider)
    {
        var snap = provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
        var jobs = snap.AgentJobs;
        var lines = new List<SidebarPanelLine>();
        var metrics = new List<ExtensionPanelMetric>();
        var actions = new List<ExtensionPanelAction>();

        if (jobs.Count == 0)
        {
            lines.Add(new("尚无子代理活动", SidebarPanelTone.Quiet, "agents"));
            lines.Add(new(""));
            lines.Add(new("主代理派生子任务后将在此实时更新。", SidebarPanelTone.Quiet));
            metrics.Add(new("运行中", "0"));
            return new ExtensionPanelSnapshot("代理", metrics, ["尚无子代理活动"], actions, Badge: null, Lines: lines);
        }

        var running = jobs.Count(j => j.State == SidebarAgentState.Running);
        metrics.Add(new("运行中", running.ToString(CultureInfo.InvariantCulture)));
        metrics.Add(new("总计", jobs.Count.ToString(CultureInfo.InvariantCulture)));
        lines.Add(new($"运行 {running} · 共 {jobs.Count}", SidebarPanelTone.Header, "agents"));
        lines.Add(new(""));

        foreach (var job in jobs.Take(20))
        {
            var statusLabel = job.State switch
            {
                SidebarAgentState.Running => "运行中",
                SidebarAgentState.Completed => "完成",
                SidebarAgentState.Failed => "失败",
                SidebarAgentState.Cancelled => "取消",
                SidebarAgentState.Truncated => "截断",
                _ => "未知",
            };
            var tone = job.State == SidebarAgentState.Running ? SidebarPanelTone.Warning
                : job.State == SidebarAgentState.Failed ? SidebarPanelTone.Error : SidebarPanelTone.Plain;
            var action = "job:" + job.JobId;
            lines.Add(new($"◆ {job.Agent} [{statusLabel}]", tone, action));
            if (!string.IsNullOrWhiteSpace(job.LastDetail))
                lines.Add(new("  " + job.LastDetail.Replace('\r', ' ').Replace('\n', ' ').Trim(), SidebarPanelTone.Quiet, action));
        }

        if (provider is not null)
            actions.Add(new("open", "查看全部作业", ct => provider.ExecuteActionAsync("agents", ct)));

        var badge = running > 0 ? running.ToString(CultureInfo.InvariantCulture) : null;
        var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
        return new ExtensionPanelSnapshot("代理", metrics, rows, actions, Badge: badge, Lines: lines);
    }
}
