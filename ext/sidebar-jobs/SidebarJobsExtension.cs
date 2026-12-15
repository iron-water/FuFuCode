using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarJobs;

/// <summary>只读展示当前会话的后台命令；jobs 保留为跨端面板和动作 ID。</summary>
public sealed class SidebarJobsExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "jobs",
            Title: "后台命令",
            BuildSnapshot: () => BuildSnapshot(provider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "▸",
                AppIconKey: "Play",
                ShortTitle: "命",
                DefaultZone: SidebarZone.Right,
                Order: 50,
                FullscreenCommand: "jobs")));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISidebarSessionStateProvider? provider)
    {
        var commands = (provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty).BackgroundCommands;
        var count = commands.Count.ToString(CultureInfo.InvariantCulture);
        var lines = new List<SidebarPanelLine>();
        if (commands.Count == 0)
            lines.Add(new("暂无运行中的后台命令", SidebarPanelTone.Quiet));
        else
        {
            lines.Add(new($"运行中 {count}", SidebarPanelTone.Header, "jobs"));
            foreach (var command in commands)
                lines.Add(new($"▸ $ {command.Command}", SidebarPanelTone.Info, "jobs"));
        }

        return new ExtensionPanelSnapshot("后台命令", [new("运行中", count)], lines.Select(l => l.Text).ToArray(),
            provider is null ? [] : [new("jobs", "查看后台命令", ct => provider.ExecuteActionAsync("jobs", ct))],
            Badge: commands.Count == 0 ? null : count, Lines: lines);
    }
}
