using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 储存 / 性能与内存 / 性能监控 / 通知 / 后台与托盘。
/// 与「外观」示范页一致：行与分组经 <see cref="SettingsLayout"/> 构建，不再手写 XAML settingsRow。
/// 数据来自 <see cref="SettingsPageViewModel"/>。
/// </summary>
public sealed class SettingsSystemView : UserControl
{
    public SettingsSystemView()
    {
        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(BuildStorage());
        body.Children.Add(BuildPerformanceMemory());
        body.Children.Add(BuildPerformanceMonitor());
        body.Children.Add(BuildNotifications());
        body.Children.Add(BuildBackground());
        Content = body;
    }

    private static Control BuildStorage()
    {
        var content = new ContentControl();
        content.Bind(ContentControl.ContentProperty, new Binding("StorageContent"));
        content.Bind(IsVisibleProperty, new Binding("ShowStorage"));
        return content;
    }

    private static Control BuildPerformanceMemory()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowPerformanceMemory"));
        section.Children.Add(SettingsLayout.GroupHeader("内存优化", first: true));

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var low = new Button { Content = "低内存预设" };
        low.Bind(Button.CommandProperty, new Binding("ApplyLowMemoryPresetCommand"));
        var high = new Button { Content = "恢复高性能" };
        high.Bind(Button.CommandProperty, new Binding("ApplyHighPerformancePresetCommand"));
        presets.Children.Add(low);
        presets.Children.Add(high);

        // 说明位是动态状态文本：先用占位文本造行，再取回说明块绑定刷新。
        var presetRow = SettingsLayout.Row("预设", " ", presets, "Settings");
        var presetDesc = presetRow.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));
        presetDesc.Bind(TextBlock.TextProperty, new Binding("PerformanceStateText"));

        section.Children.Add(SettingsLayout.Group(
            SettingsLayout.ToggleRow("软件渲染", null, TwoWayToggle("SoftwareRendering"), "Settings"),
            SettingsLayout.ToggleRow("关闭视觉特效", null, TwoWayToggle("DisableVisualEffects"), "Settings"),
            SettingsLayout.ToggleRow("减少终端回滚", null, TwoWayToggle("ReduceTerminalScrollback"), "Settings"),
            SettingsLayout.ToggleRow("浏览器后台降内存", null, TwoWayToggle("ReduceBackgroundBrowserMemory"), "Settings"),
            presetRow));
        return section;
    }

    private static Control BuildPerformanceMonitor()
    {
        var section = new StackPanel { Spacing = 8 };
        section.Bind(IsVisibleProperty, new Binding("ShowPerformance"));

        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        hint.Classes.Add("caption");
        hint.Bind(TextBlock.TextProperty, new Binding("PerformanceHintText"));
        hint.Bind(IsVisibleProperty, new Binding("ShowPerformanceHint"));

        var plugin = new ContentControl();
        plugin.Bind(ContentControl.ContentProperty, new Binding("PerformanceContent"));
        plugin.Bind(IsVisibleProperty, new Binding("PerformancePluginAvailable"));

        section.Children.Add(hint);
        section.Children.Add(plugin);
        return section;
    }

    private Control BuildNotifications()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowNotifications"));
        section.Children.Add(SettingsLayout.GroupHeader("提醒方式", first: true));

        var completion = new ComboBox { MinWidth = 200, VerticalAlignment = VerticalAlignment.Center };
        completion.Items.Add("不提醒");
        completion.Items.Add("失焦时");
        completion.Items.Add("总是");
        completion.Bind(ComboBox.SelectedIndexProperty,
            new Binding("NotificationPreferences.SelectedCompletionPolicyIndex") { Mode = BindingMode.TwoWay });
        completion.Bind(IsEnabledProperty, new Binding("HasNotificationPreferences"));

        var approvals = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        approvals.Bind(ToggleSwitch.IsCheckedProperty,
            new Binding("NotificationPreferences.NotifyApprovals") { Mode = BindingMode.TwoWay });
        approvals.Bind(IsEnabledProperty, new Binding("HasNotificationPreferences"));

        section.Children.Add(SettingsLayout.Group(
            SettingsLayout.Row("完成与失败提醒", null, completion, "Info"),
            SettingsLayout.ToggleRow("权限与问题提醒", null, approvals, "ShieldCheckmark")));

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 0, 0) };
        status.Classes.Add("meta");
        status.Bind(TextBlock.TextProperty, new Binding("NotificationPreferences.SaveStatusText"));
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 2, 0, 0) };
        error.Classes.Add("meta");
        error.Bind(TextBlock.TextProperty, new Binding("NotificationPreferences.SaveError"));
        error.Bind(IsVisibleProperty, new Binding("NotificationPreferences.HasSaveError"));
        error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
        section.Children.Add(status);
        section.Children.Add(error);

        section.Children.Add(SettingsLayout.GroupHeader("通知渠道"));
        var channels = SettingsLayout.ChevronRow("应用内 / 通知页 / Windows 系统通知", null,
            () => (DataContext as SettingsPageViewModel)?.OpenNotificationChannelsCommand.Execute(null), "Alert");
        AutomationProperties.SetName(channels, "打开通知渠道设置");
        section.Children.Add(SettingsLayout.Group(channels));
        return section;
    }

    private static Control BuildBackground()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowBackground"));
        section.Children.Add(SettingsLayout.GroupHeader("关闭窗口时", first: true));

        var closeToTray = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        closeToTray.Bind(ToggleSwitch.IsCheckedProperty, new Binding("CloseToTray") { Mode = BindingMode.TwoWay });
        AutomationProperties.SetName(closeToTray, "关闭窗口时最小化到托盘");

        section.Children.Add(SettingsLayout.Group(
            SettingsLayout.ToggleRow("关闭窗口时最小化到托盘", null, closeToTray, "WindowNew")));

        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 0, 0) };
        error.Classes.Add("meta");
        error.Bind(TextBlock.TextProperty, new Binding("BackgroundSaveError"));
        error.Bind(IsVisibleProperty, new Binding("HasBackgroundSaveError"));
        error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
        section.Children.Add(error);
        return section;
    }

    private static ToggleSwitch TwoWayToggle(string property)
    {
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        toggle.Bind(ToggleSwitch.IsCheckedProperty, new Binding(property) { Mode = BindingMode.TwoWay });
        return toggle;
    }
}
