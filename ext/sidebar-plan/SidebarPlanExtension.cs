using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarPlan;

/// <summary>会话计划侧栏扩展（跨 FUI / App / 无头宿主共用）。</summary>
public sealed class SidebarPlanExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "plan",
            Title: "计划",
            BuildSnapshot: () => BuildSnapshot(provider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "≡",
                AppIconKey: "Checklist",
                ShortTitle: "计",
                DefaultZone: SidebarZone.Right,
                Order: 30,
                FullscreenCommand: "plan",
                Aliases: ["todo"])));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISidebarSessionStateProvider? provider)
    {
        var snap = provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
        var items = snap.PlanItems;
        var lines = new List<SidebarPanelLine>();
        var metrics = new List<ExtensionPanelMetric>();
        var actions = new List<ExtensionPanelAction>();

        if (items.Count == 0)
        {
            lines.Add(new("当前会话尚无计划", SidebarPanelTone.Quiet));
            lines.Add(new(""));
            lines.Add(new("在 /mode plan 或任务触发 update_plan 后显示。", SidebarPanelTone.Quiet, "mode"));
            metrics.Add(new("状态", "暂无计划"));
            return new ExtensionPanelSnapshot("计划", metrics, ["当前会话尚无计划"], actions, Badge: null, Lines: lines);
        }

        var completed = items.Count(i => i.State == SidebarPlanItemState.Completed);
        var inProgress = items.Count(i => i.State == SidebarPlanItemState.InProgress);
        metrics.Add(new("进度", $"{completed}/{items.Count}"));
        if (inProgress > 0) metrics.Add(new("进行中", inProgress.ToString()));

        foreach (var item in items)
        {
            var (glyph, tone) = item.State switch
            {
                SidebarPlanItemState.Completed => ("✓", SidebarPanelTone.Success),
                SidebarPlanItemState.InProgress => ("▸", SidebarPanelTone.Warning),
                _ => ("○", SidebarPanelTone.Plain),
            };
            lines.Add(new($"{glyph} {item.Number}. {item.Title}", tone, "plan"));
        }

        if (!string.IsNullOrWhiteSpace(snap.PlanNotes))
        {
            lines.Add(new(""));
            lines.Add(new("备注：" + snap.PlanNotes, SidebarPanelTone.Quiet, "plan"));
        }

        if (provider is not null)
            actions.Add(new("open", "打开完整计划", ct => provider.ExecuteActionAsync("plan", ct)));

        var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
        return new ExtensionPanelSnapshot("计划", metrics, rows, actions, Badge: $"{completed}/{items.Count}", Lines: lines);
    }
}
