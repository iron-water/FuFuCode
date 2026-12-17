using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 关于：版本与目录、软件更新。
/// 与「外观」示范页一致：分组经 <see cref="SettingsLayout.Group"/>、行经标准 settingsRow 外形构建，
/// 不再写 XAML settingsRow 模板。数据来自 <see cref="SettingsPageViewModel"/>。
/// </summary>
public sealed class SettingsAboutView : UserControl
{
    private readonly StackPanel _aboutActions;

    public SettingsAboutView()
    {
        // ── 中断或回滚提示（非行式提示卡） ──
        var warnIcon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(warnIcon, "Icon.Warning");
        warnIcon.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension("AppWarningForeground"));
        var noticeText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        noticeText.Classes.Add("caption");
        noticeText.Bind(TextBlock.TextProperty, new Binding("UpdateInterruptedNotice"));
        var dismiss = new Button { Content = "知道了", VerticalAlignment = VerticalAlignment.Center };
        dismiss.Classes.Add("subtle");
        dismiss.Bind(Button.CommandProperty, new Binding("DismissInterruptedNoticeCommand"));
        var noticeGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        noticeGrid.Children.Add(warnIcon);
        Grid.SetColumn(noticeText, 1);
        noticeGrid.Children.Add(noticeText);
        Grid.SetColumn(dismiss, 2);
        noticeGrid.Children.Add(dismiss);
        var banner = new Border { Child = noticeGrid, Margin = new Thickness(0, 0, 0, 12) };
        banner.Classes.Add("settingsPanel");
        banner.Classes.Add("subtle");
        banner.Bind(IsVisibleProperty, new Binding("HasInterruptedNotice"));

        // ── 版本与目录 ──
        _aboutActions = BuildActions();
        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(banner);
        body.Children.Add(SettingsLayout.GroupHeader("版本与目录", first: true));
        body.Children.Add(SettingsLayout.Group(BuildBrandRow(), CardRow(BuildPaths()), CardRow(_aboutActions)));
        body.Children.Add(SettingsLayout.GroupHeader("软件更新"));
        body.Children.Add(SettingsLayout.Group(BuildUpdatesRow()));
        Content = body;
    }

    internal void SetNarrowRows(bool narrow) =>
        _aboutActions.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;

    private static Border CardRow(Control content)
    {
        var row = new Border { Child = content };
        row.Classes.Add("settingsRow");
        return row;
    }

    private static Border BuildBrandRow()
    {
        var icon = new Image { Width = 44, Height = 44 };
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://FuFuCode.App/Assets/Brand/icon-256.png"));
            icon.Source = new Bitmap(stream);
        }
        catch (Exception)
        {
            // 品牌资源缺失时不阻断关于页；图标位留空。
        }

        var name = new TextBlock { Text = "FuFuCode" };
        name.Classes.Add("settingsRowTitle");
        var version = new TextBlock();
        version.Classes.Add("settingsRowDesc");
        version.Bind(TextBlock.TextProperty, new Binding("AppVersion") { StringFormat = "版本 {0}" });
        version.Bind(AutomationProperties.HelpTextProperty, new Binding("AppVersionTooltip"));
        var title = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(name);
        title.Children.Add(version);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        header.Children.Add(icon);
        header.Children.Add(title);

        var versionRows = new ItemsControl();
        versionRows.Bind(ItemsControl.ItemsSourceProperty, new Binding("VersionRows"));
        versionRows.ItemTemplate = new FuncDataTemplate<KeyValueRow>((row, _) =>
        {
            var key = new TextBlock { Margin = new Thickness(0, 1) };
            key.Classes.Add("meta");
            key.Bind(TextBlock.TextProperty, new Binding(nameof(KeyValueRow.Key)));
            var value = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1) };
            value.Classes.Add("meta");
            value.Bind(TextBlock.TextProperty, new Binding(nameof(KeyValueRow.Value)));
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*") };
            Grid.SetColumn(value, 1);
            line.Children.Add(key);
            line.Children.Add(value);
            return line;
        });

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(header);
        stack.Children.Add(versionRows);
        return CardRow(stack);
    }

    private StackPanel BuildPaths()
    {
        var paths = new StackPanel { Spacing = 6 };

        var workspace = new TextBlock { TextWrapping = TextWrapping.Wrap };
        workspace.Classes.Add("meta");
        workspace.Bind(TextBlock.TextProperty, new Binding("WorkspaceStatus"));
        var workspaceSettings = new Button { Content = "设置", VerticalAlignment = VerticalAlignment.Center };
        workspaceSettings.Classes.Add("subtle");
        workspaceSettings.Click += OnWorkspaceSettingsClick;
        paths.Children.Add(PathRow("工作区", workspace, workspaceSettings));

        paths.Children.Add(PathRow("数据目录", MonoText("DataRootText"), FolderButton("DataRootText")));
        paths.Children.Add(PathRow("代理配置目录", MonoText("AgentDirectoryText"), FolderButton("AgentDirectoryText")));
        paths.Children.Add(PathRow("日志目录", MonoText("LogsDirectoryText"), FolderButton("LogsDirectoryText")));
        return paths;
    }

    private static Grid PathRow(string label, Control value, Button button)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*,Auto"), ColumnSpacing = 8 };
        grid.Classes.Add("settingsPathRow");
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        caption.Classes.Add("meta");
        Grid.SetColumn(caption, 0);
        grid.Children.Add(caption);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);
        return grid;
    }

    private static TextBlock MonoText(string property)
    {
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        text.Classes.Add("caption");
        text.Classes.Add("mono");
        text.Bind(TextBlock.TextProperty, new Binding(property));
        text.Bind(AutomationProperties.HelpTextProperty, new Binding(property));
        return text;
    }

    private static Button FolderButton(string property)
    {
        var button = new Button { Content = "打开", VerticalAlignment = VerticalAlignment.Center };
        button.Classes.Add("subtle");
        button.Bind(Button.CommandProperty, new Binding("OpenFolderCommand"));
        button.Bind(Button.CommandParameterProperty, new Binding(property));
        button.Bind(IsEnabledProperty, new Binding("CanOpenFolders"));
        return button;
    }

    private StackPanel BuildActions()
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        var copy = new Button();
        copy.Classes.Add("subtle");
        copy.Bind(Button.CommandProperty, new Binding("CopyDiagnosticsCommand"));
        copy.Content = IconLabel("Icon.Copy", "复制诊断摘要");

        var export = new Button();
        export.Classes.Add("subtle");
        export.Click += OnExportDiagnosticsClick;
        export.Content = IconLabel("Icon.Share", "导出完整诊断包");

        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        status.Classes.Add("meta");
        status.Bind(TextBlock.TextProperty, new Binding("CopyStatus"));
        status.Bind(IsVisibleProperty, new Binding("HasCopyStatus"));
        status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppSuccessForeground"));

        actions.Children.Add(copy);
        actions.Children.Add(export);
        actions.Children.Add(status);
        return actions;
    }

    private static StackPanel IconLabel(string iconKey, string text)
    {
        var icon = new PathIcon { Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(icon, iconKey);
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        host.Children.Add(icon);
        host.Children.Add(label);
        return host;
    }

    private static Border BuildUpdatesRow()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            RowSpacing = 8,
        };

        var title = new TextBlock { Text = "构建与更新" };
        title.Classes.Add("settingsRowTitle");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        status.Classes.Add("settingsRowDesc");
        status.Bind(TextBlock.TextProperty, new Binding("UpdateStatusText"));
        var channel = DimMeta();
        channel.Bind(TextBlock.TextProperty, new Binding("UpdateChannelText"));
        var build = DimMeta();
        build.Bind(TextBlock.TextProperty, new Binding("CurrentBuildText") { StringFormat = "当前构建：{0}" });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(status);
        text.Children.Add(channel);
        text.Children.Add(build);

        var primary = new Button { VerticalAlignment = VerticalAlignment.Center };
        primary.Classes.Add("accent");
        primary.Bind(ContentControl.ContentProperty, new Binding("UpdateActionText"));
        primary.Bind(Button.CommandProperty, new Binding("CheckAndUpgradeCommand"));
        primary.Bind(IsEnabledProperty, new Binding("!IsCheckingUpdate"));
        AutomationProperties.SetName(primary, "部署或更新");

        // 有新版本时的发布说明卡 + 下载/安装按钮
        var manifestVersion = new TextBlock { FontWeight = FontWeight.SemiBold };
        manifestVersion.Bind(TextBlock.TextProperty, new Binding("UpdateManifest.Version") { StringFormat = "新版本 v{0}" });
        var notes = new TextBlock { TextWrapping = TextWrapping.Wrap };
        notes.Classes.Add("caption");
        notes.Bind(TextBlock.TextProperty, new Binding("UpdateManifest.ReleaseNotes"));
        var policy = DimMeta();
        policy.Bind(TextBlock.TextProperty, new Binding("UpdateManifest.PolicyNotice"));
        var manifestText = new StackPanel { Spacing = 4 };
        manifestText.Children.Add(manifestVersion);
        manifestText.Children.Add(notes);
        manifestText.Children.Add(policy);
        var manifestCard = new Border { Child = manifestText };
        manifestCard.Classes.Add("settingsPanel");
        manifestCard.Classes.Add("subtle");

        var download = new Button { Content = "下载更新" };
        download.Classes.Add("subtle");
        download.Bind(Button.CommandProperty, new Binding("DownloadUpdateCommand"));
        download.Bind(IsVisibleProperty, new Binding("!IsDownloadingUpdate"));
        download.Bind(IsEnabledProperty, new Binding("!CanApplyUpdate"));
        var cancel = new Button { Content = "取消下载" };
        cancel.Classes.Add("subtle");
        cancel.Bind(Button.CommandProperty, new Binding("CancelDownloadCommand"));
        cancel.Bind(IsVisibleProperty, new Binding("IsDownloadingUpdate"));
        var apply = new Button { Content = "立即安装并重启" };
        apply.Classes.Add("subtle");
        apply.Bind(Button.CommandProperty, new Binding("ApplyUpdateCommand"));
        apply.Bind(IsVisibleProperty, new Binding("CanApplyUpdate"));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(download);
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);

        var updateArea = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        updateArea.Bind(IsVisibleProperty, new Binding("HasUpdateAvailable"));
        updateArea.Children.Add(manifestCard);
        updateArea.Children.Add(buttons);
        Grid.SetRow(updateArea, 1);
        Grid.SetColumnSpan(updateArea, 2);

        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6 };
        progressBar.Bind(RangeBase.ValueProperty, new Binding("UpdateProgressPercent"));
        var progressText = new TextBlock();
        progressText.Classes.Add("caption");
        progressText.Bind(TextBlock.TextProperty, new Binding("UpdateProgressText"));
        var progressArea = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        progressArea.Bind(IsVisibleProperty, new Binding("IsDownloadingUpdate"));
        progressArea.Children.Add(progressBar);
        progressArea.Children.Add(progressText);
        Grid.SetRow(progressArea, 2);
        Grid.SetColumnSpan(progressArea, 2);

        Grid.SetRow(text, 0);
        Grid.SetColumn(text, 0);
        Grid.SetRow(primary, 0);
        Grid.SetColumn(primary, 1);
        grid.Children.Add(text);
        grid.Children.Add(primary);
        grid.Children.Add(updateArea);
        grid.Children.Add(progressArea);
        return CardRow(grid);
    }

    private static TextBlock DimMeta()
    {
        var block = new TextBlock();
        block.Classes.Add("meta");
        block.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppTextDim"));
        return block;
    }

    private async void OnWorkspaceSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsPageViewModel { DataRoot: { } root } vm &&
            TopLevel.GetTopLevel(this) is Window window)
        {
            await WorkspaceSetupDialog.Show(window, new(root));
            vm.RefreshWorkspaceStatus();
        }
    }

    private async void OnExportDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window)
            await window.ExecuteWorkbenchActionAsync("diagnostics.export");
    }
}
