using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Features.LocalReview;

/// <summary>本地审查的 Fumo/声明式侧栏部件（FUI/无头端展示历史与工作树概览，App 由 faces.app 富视图覆写）。</summary>
public sealed class LocalReviewExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var dataRoot = scope.Context.DataRoot;
        var provider = scope.Get<ISidebarSessionStateProvider>();

        scope.AddPanel(new ExtensionPanel(
            PanelId: "local-review",
            Title: "本地审查",
            BuildSnapshot: () =>
            {
                var historyRoot = Path.Combine(dataRoot, "local-review", "history");
                IReadOnlyList<LocalReviewExport.ReviewDocument> docs = Directory.Exists(historyRoot)
                    ? new LocalReviewHistory(historyRoot).ListRecent(15)
                    : [];
                var project = provider?.ReadSnapshot().ProjectPath ?? scope.Context.Project.Path;

                var lines = new List<SidebarPanelLine>();
                if (!string.IsNullOrWhiteSpace(project))
                    lines.Add(new($"项目  {Path.GetFileName(project.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}", SidebarPanelTone.Quiet));
                lines.Add(new($"历史记录  {docs.Count} 份", SidebarPanelTone.Accent));

                if (docs.Count == 0)
                {
                    lines.Add(new("暂无已保存的本地审查记录。", SidebarPanelTone.Quiet));
                    lines.Add(new("在桌面端“本地审查”面板可运行只读代码审查并保存历史。", SidebarPanelTone.Quiet));
                }
                else
                {
                    foreach (var doc in docs)
                    {
                        var head = doc.HeadCommit is { Length: >= 7 } h ? h[..7] : "unknown";
                        lines.Add(new($"  · {doc.Scope} [{head}]  发现 {doc.Findings.Count} 项 ({doc.Status})", SidebarPanelTone.Plain));
                    }
                }

                var metrics = new List<ExtensionPanelMetric>
                {
                    new("历史", docs.Count.ToString(CultureInfo.InvariantCulture)),
                };
                var badge = docs.Count > 0 ? docs.Count.ToString(CultureInfo.InvariantCulture) : null;
                var rows = lines.Select(l => l.Text).ToArray();
                return new ExtensionPanelSnapshot("本地审查", metrics, rows, [], Badge: badge, Lines: lines);
            },
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "✓",
                AppIconKey: "ShieldCheckmark",
                ShortTitle: "审",
                DefaultZone: SidebarZone.Right,
                Order: 70)));

        return Task.CompletedTask;
    }
}
