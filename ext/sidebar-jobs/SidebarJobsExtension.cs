using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarJobs;

/// <summary>后台命令与后台作业侧栏扩展（跨端共用）。</summary>
public sealed class SidebarJobsExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "jobs",
            Title: "作业",
            BuildSnapshot: () => BuildSnapshot(provider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "▸",
                AppIconKey: "Play",
                ShortTitle: "作",
                DefaultZone: SidebarZone.Right,
                Order: 50,
                FullscreenCommand: "jobs")));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISidebarSessionStateProvider? provider)
    {
        var snap = provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
        var jobs = snap.AgentJobs;
        var bgCmds = snap.BackgroundCommands;
        var lines = new List<SidebarPanelLine>();
        var metrics = new List<ExtensionPanelMetric>();
        var actions = new List<ExtensionPanelAction>();

        if (jobs.Count == 0 && bgCmds.Count == 0)
        {
            lines.Add(new("尚无后台作业记录", SidebarPanelTone.Quiet, "jobs"));
            metrics.Add(new("作业数", "0"));
            return new ExtensionPanelSnapshot("作业", metrics, ["尚无后台作业记录"], actions, Badge: null, Lines: lines);
        }

        var running = jobs.Count(j => j.State == SidebarAgentState.Running) + bgCmds.Count;
        var failed = jobs.Count(j => j.State == SidebarAgentState.Failed);
        var done = jobs.Count(j => j.State == SidebarAgentState.Completed);
        metrics.Add(new("运行", running.ToString(CultureInfo.InvariantCulture)));
        metrics.Add(new("完成", done.ToString(CultureInfo.InvariantCulture)));
        metrics.Add(new("失败", failed.ToString(CultureInfo.InvariantCulture)));

        lines.Add(new($"运行 {running} · 完成 {done} · 失败 {failed}", SidebarPanelTone.Header, "jobs"));
        lines.Add(new(""));

        foreach (var bg in bgCmds)
            lines.Add(new($"▸ 后台 $ {bg.Command}", SidebarPanelTone.Warning, "bg"));

        foreach (var job in jobs.Take(20))
        {
            var tone = job.State == SidebarAgentState.Running ? SidebarPanelTone.Warning
                : job.State == SidebarAgentState.Failed ? SidebarPanelTone.Error : SidebarPanelTone.Success;
            var action = "job:" + job.JobId;
            lines.Add(new($"▸ {job.JobId} ({job.Agent})", tone, action));
            lines.Add(new($"  工具 {job.ToolCompleted}/{job.ToolStarted} · 事件 {job.EventCount}", SidebarPanelTone.Quiet, action));
        }

        if (provider is not null)
            actions.Add(new("open", "打开作业中心", ct => provider.ExecuteActionAsync("jobs", ct)));

        var total = jobs.Count + bgCmds.Count;
        var badge = total > 0 ? total.ToString(CultureInfo.InvariantCulture) : null;
        var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
        return new ExtensionPanelSnapshot("作业", metrics, rows, actions, Badge: badge, Lines: lines);
    }
}
