using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.GraphPanels;

/// <summary>Graph 模式专属 4 个停靠侧栏页扩展（属性 / 邮件 / 历史 / Graph）。</summary>
public sealed class GraphPanelsExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(IGraphPanelsHostService)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var graph = scope.Get<IGraphPanelsHostService>();
        if (graph is null) return Task.CompletedTask;

        var order = 90;
        foreach (var panel in graph.Panels)
        {
            var panelId = panel.PageId;
            scope.AddPage(new ExtensionPage(
                PageId: panelId,
                Title: panel.Title,
                IconKey: panel.IconKey,
                Create: () => new ControlWorkspacePage(panelId, graph.CreatePanelSlot(panelId)),
                DefaultZone: panel.DefaultZone,
                Order: order++,
                ModeRestrictedToGraph: true));
        }

        return Task.CompletedTask;
    }
}
