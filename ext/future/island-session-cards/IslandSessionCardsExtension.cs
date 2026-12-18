using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.IslandSessionCards;

/// <summary>
/// 封存备用：原灵动岛内置静态卡片（「上下文概览卡」与「Labmen 协作拓扑卡」），
/// 3.0 起让位于仅默认启用的 <c>island.token-meter</c> 与模型驱动动态表面。
/// </summary>
public sealed class IslandSessionCardsExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();

        scope.AddIslandWidget(new ExtensionIslandWidget(
            WidgetId: "context-overview",
            Title: "上下文与会话",
            Create: () => BuildContextCard(provider),
            Order: 20));

        scope.AddIslandWidget(new ExtensionIslandWidget(
            WidgetId: "topology-shortcut",
            Title: "Labmen 协作拓扑",
            Create: () => BuildTopologyCard(provider),
            Order: 30));

        return Task.CompletedTask;
    }

    private static Control BuildContextCard(ISidebarSessionStateProvider? provider)
    {
        var titleText = new TextBlock { Text = "上下文与会话", FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var metaText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        metaText.Classes.Add("meta");
        void Sync()
        {
            var s = provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
            var dir = string.IsNullOrWhiteSpace(s.ProjectPath) ? "" : Path.GetFileName(s.ProjectPath.TrimEnd('\\', '/'));
            titleText.Text = string.IsNullOrEmpty(dir) ? "上下文与会话" : $"{dir} · 上下文";
            var usage = string.IsNullOrWhiteSpace(s.Usage?.Summary) ? "当前上下文：等待统计" : s.Usage.Summary;
            var branch = string.IsNullOrWhiteSpace(s.BranchName) || s.BranchName == "未查询" ? "" : $" · {s.BranchName}";
            metaText.Text = $"{usage}{branch}";
        }
        Sync();
        var openBtn = new Button { Content = "详情", Padding = new Thickness(8, 4), VerticalAlignment = VerticalAlignment.Top, FocusAdorner = null };
        openBtn.Classes.Add("subtle");
        openBtn.Click += (_, _) => _ = provider?.ExecuteActionAsync("open-context");

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        body.Children.Add(new StackPanel { Spacing = 3, Children = { titleText, metaText } });
        Grid.SetColumn(openBtn, 1);
        body.Children.Add(openBtn);
        var card = new Border { Tag = "上下文", Child = body };
        card.Classes.Add("islandWidget");
        if (provider is not null)
        {
            void OnChanged() => Dispatcher.UIThread.Post(Sync, DispatcherPriority.Background);
            card.AttachedToVisualTree += (_, _) => { provider.Changed += OnChanged; Sync(); };
            card.DetachedFromVisualTree += (_, _) => provider.Changed -= OnChanged;
        }
        return card;
    }

    private static Control BuildTopologyCard(ISidebarSessionStateProvider? provider)
    {
        var label = new TextBlock { Text = "Labmen 协作拓扑", FontSize = 14, VerticalAlignment = VerticalAlignment.Top };
        label.Classes.Add("meta");
        var btn = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        btn.Click += (_, _) => _ = provider?.ExecuteActionAsync("open-topology");
        var card = new Border { Height = 64, Tag = "Labmen", Child = btn };
        card.Classes.Add("islandWidget");
        return card;
    }
}
