using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 模型与思考及其子页（提供商列表 / 添加提供商 / 提供商设置）。
/// 与「外观」示范页一致：行与分组经 <see cref="SettingsLayout"/> 构建，开关/下拉/文本控件保留既有绑定。
/// 数据来自 <see cref="SettingsPageViewModel"/>。
/// </summary>
public sealed class SettingsModelsView : UserControl
{
    private SettingsPageViewModel? _model;

    private readonly StackPanel _presetHost = new();
    private readonly StackPanel _providerHost = new();
    private readonly TextBox _endpointKeyBox = new() { PasswordChar = '●', PlaceholderText = "API Key" };

    public SettingsModelsView()
    {
        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(BuildModelsHome());
        body.Children.Add(BuildPresetPicker());
        body.Children.Add(BuildProviderList());
        body.Children.Add(BuildProviderEditor());
        Content = body;

        _endpointKeyBox.TextChanged += (_, _) =>
            _model?.SetEndpointKeyDraftPresence(!string.IsNullOrEmpty(_endpointKeyBox.Text));

        DataContextChanged += (_, _) => AttachViewModel();
    }

    private void AttachViewModel()
    {
        if (ReferenceEquals(_model, DataContext)) return;
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.DraftsDiscarded -= OnDraftsDiscarded;
            _model.FilteredPresets.CollectionChanged -= OnListChanged;
            _model.FilteredEndpointProviders.CollectionChanged -= OnListChanged;
        }
        _model = DataContext as SettingsPageViewModel;
        _endpointKeyBox.Text = string.Empty;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelChanged;
            _model.DraftsDiscarded += OnDraftsDiscarded;
            _model.FilteredPresets.CollectionChanged += OnListChanged;
            _model.FilteredEndpointProviders.CollectionChanged += OnListChanged;
        }
        RebuildLists();
    }

    private void OnListChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        RebuildLists();

    private void OnDraftsDiscarded(object? sender, EventArgs args) => _endpointKeyBox.Text = string.Empty;

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SettingsPageViewModel.HasFilteredPresets)
            or nameof(SettingsPageViewModel.HasFilteredEndpointProviders)
            or nameof(SettingsPageViewModel.HasEndpointProviders)
            or nameof(SettingsPageViewModel.ShowNoProviderMatch))
        {
            RebuildLists();
        }
    }

    private void RebuildLists()
    {
        if (_model is not { } vm) return;
        RebuildPresets(vm);
        RebuildProviders(vm);
    }

    // ─────────────────────────── 首页：模型 / 提供商 / 思考等级 ───────────────────────────

    private Control BuildModelsHome()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowModels"));
        section.Children.Add(SettingsLayout.GroupHeader("模型", first: true));

        // 模型行：刷新 + 模型下拉
        var refresh = new Button { VerticalAlignment = VerticalAlignment.Center };
        refresh.Classes.Add("iconButton");
        var refreshIcon = new PathIcon { Width = 16, Height = 16 };
        IconResources.Apply(refreshIcon, "Icon.ArrowClockwise");
        refresh.Content = refreshIcon;
        refresh.Bind(Button.CommandProperty, new Binding("RefreshModelsCommand"));
        refresh.Bind(IsVisibleProperty, new Binding("!IsMock"));

        var modelCombo = new ComboBox { Width = 260, VerticalAlignment = VerticalAlignment.Center };
        modelCombo.Bind(ItemsControl.ItemsSourceProperty, new Binding("ModelChoices"));
        modelCombo.Bind(SelectingItemsControl.SelectedItemProperty, new Binding("SelectedModel") { Mode = BindingMode.TwoWay });
        modelCombo.Bind(IsEnabledProperty, new Binding("CanChangeModel"));
        modelCombo.ItemTemplate = new FuncDataTemplate<SettingsPageViewModel.ModelChoice>((choice, _) =>
        {
            var label = new TextBlock();
            label.Bind(TextBlock.TextProperty, new Binding(nameof(SettingsPageViewModel.ModelChoice.Label)));
            return label;
        });
        var modelControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        modelControls.Children.Add(refresh);
        modelControls.Children.Add(modelCombo);

        var modelRow = SettingsLayout.Row("模型", " ", modelControls, "Sparkle");
        DescriptionOf(modelRow).Bind(TextBlock.TextProperty, new Binding("CurrentModelText"));
        modelRow.Bind(IsVisibleProperty, new Binding("ShowModelRow"));

        // 提供商入口行
        var providerRow = SettingsLayout.ChevronRow("提供商", " ",
            () => (DataContext as SettingsPageViewModel)?.OpenProviderListCommand.Execute(null), "Globe");
        DescriptionOf(providerRow).Bind(TextBlock.TextProperty, new Binding("ProviderSummary"));

        // 思考等级行（不支持的档位逐项禁用：ComboBox.Styles 模板级覆盖，规范 §10.8 允许）
        var thinkingCombo = new ComboBox { Width = 140, VerticalAlignment = VerticalAlignment.Center };
        thinkingCombo.Bind(ItemsControl.ItemsSourceProperty, new Binding("ThinkingChoices"));
        thinkingCombo.Bind(SelectingItemsControl.SelectedItemProperty, new Binding("SelectedThinking") { Mode = BindingMode.TwoWay });
        thinkingCombo.Bind(IsEnabledProperty, new Binding("CanChangeModel"));
        thinkingCombo.Styles.Add(new Style(x => x.OfType<ComboBoxItem>())
        {
            Setters = { new Setter(IsEnabledProperty, new Binding(nameof(SettingsPageViewModel.ThinkingChoice.IsSupported))) }
        });
        thinkingCombo.ItemTemplate = new FuncDataTemplate<SettingsPageViewModel.ThinkingChoice>((choice, _) =>
        {
            var label = new TextBlock();
            label.Bind(TextBlock.TextProperty, new Binding(nameof(SettingsPageViewModel.ThinkingChoice.Label)));
            return label;
        });
        var thinkingRow = SettingsLayout.Row("思考等级", null, thinkingCombo, "Brain");
        thinkingRow.Bind(IsVisibleProperty, new Binding("ShowThinkingRow"));

        section.Children.Add(SettingsLayout.Group(modelRow, providerRow, thinkingRow));

        // 状态区：应用进度 / 状态文字 / 错误 / 提示
        var applying = new ProgressBar { IsIndeterminate = true, Height = 3 };
        applying.Bind(IsVisibleProperty, new Binding("IsModelApplying"));
        var stateText = MetaText("ModelsStateText");
        var errorText = MetaText("ModelsError");
        errorText.Bind(IsVisibleProperty, new Binding("HasModelsError"));
        errorText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
        var infoText = MetaText("ModelsInfo");
        infoText.Bind(IsVisibleProperty, new Binding("HasModelsInfo"));
        var statusBlock = new StackPanel { Spacing = 6, Margin = new Thickness(2, 8, 0, 0) };
        statusBlock.Children.Add(applying);
        statusBlock.Children.Add(stateText);
        statusBlock.Children.Add(errorText);
        statusBlock.Children.Add(infoText);
        section.Children.Add(statusBlock);

        // 可用模型面板（仅真实会话）
        var availableHeader = SettingsLayout.GroupHeader("可用模型");
        availableHeader.Bind(IsVisibleProperty, new Binding("!IsMock"));
        section.Children.Add(availableHeader);

        var modelRows = new ItemsControl();
        modelRows.Bind(ItemsControl.ItemsSourceProperty, new Binding("ModelRows"));
        modelRows.ItemTemplate = new FuncDataTemplate<string>((value, _) =>
        {
            var text = new TextBlock { Text = value ?? string.Empty };
            text.Classes.Add("meta");
            text.Classes.Add("mono");
            return text;
        });
        var empty = new TextBlock { Text = "暂无可用模型" };
        empty.Classes.Add("meta");
        empty.Bind(IsVisibleProperty, new Binding("!HasModelRows"));
        empty.Bind(IsEnabledProperty, new Binding("!HasModelsError"));
        var availableBody = new StackPanel { Spacing = 4 };
        availableBody.Children.Add(modelRows);
        availableBody.Children.Add(empty);
        var availableCard = new Border { Child = availableBody };
        availableCard.Classes.Add("settingsPanel");
        availableCard.Bind(IsVisibleProperty, new Binding("!IsMock"));
        section.Children.Add(availableCard);

        return section;
    }

    // ─────────────────────────── 添加提供商（预设选择） ───────────────────────────

    private Control BuildPresetPicker()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowPresetPicker"));
        section.Children.Add(SettingsLayout.GroupHeader("添加提供商", first: true));

        var search = new TextBox { PlaceholderText = "搜索提供商…", Margin = new Thickness(0, 0, 0, 8) };
        search.Classes.Add("searchInput");
        search.Bind(TextBox.TextProperty, new Binding("PresetFilter") { Mode = BindingMode.TwoWay });
        section.Children.Add(search);

        section.Children.Add(_presetHost);
        section.Children.Add(BackActions());
        return section;
    }

    private void RebuildPresets(SettingsPageViewModel vm)
    {
        var rows = new List<Control>();
        foreach (var preset in vm.FilteredPresets)
        {
            var captured = preset;
            rows.Add(SettingsLayout.ChevronRow(captured.Name, null,
                () => vm.ChoosePresetCommand.Execute(captured), "Globe"));
        }
        if (rows.Count == 0) rows.Add(SettingsLayout.Row("没有匹配的提供商", null, null));
        _presetHost.Children.Clear();
        _presetHost.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    // ─────────────────────────── 提供商列表（第二层） ───────────────────────────

    private Control BuildProviderList()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowProviderList"));
        section.Children.Add(SettingsLayout.GroupHeader("提供商", first: true));

        var search = new TextBox { PlaceholderText = "搜索提供商或 Base URL…", Margin = new Thickness(0, 0, 0, 8) };
        search.Classes.Add("searchInput");
        search.Bind(TextBox.TextProperty, new Binding("ProviderFilter") { Mode = BindingMode.TwoWay });
        search.Bind(IsVisibleProperty, new Binding("HasEndpointProviders"));
        section.Children.Add(search);

        section.Children.Add(_providerHost);
        return section;
    }

    private void RebuildProviders(SettingsPageViewModel vm)
    {
        var rows = new List<Control>();
        foreach (var provider in vm.FilteredEndpointProviders) rows.Add(BuildProviderRow(vm, provider));
        if (!vm.HasEndpointProviders) rows.Add(SettingsLayout.Row("未配置提供商", null, null));
        else if (vm.ShowNoProviderMatch) rows.Add(SettingsLayout.Row("没有匹配的提供商", null, null));

        var add = new Button { Content = "添加提供商", VerticalAlignment = VerticalAlignment.Center };
        add.Classes.Add("accent");
        add.Bind(Button.CommandProperty, new Binding("BeginAddProviderCommand"));
        rows.Add(SettingsLayout.Row("添加提供商", null, add, "Sparkle"));

        _providerHost.Children.Clear();
        _providerHost.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    private Border BuildProviderRow(SettingsPageViewModel vm, EndpointProviderItem item)
    {
        var icon = new PathIcon { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(icon, "Icon.Globe");

        var title = new TextBlock { Text = item.DisplayName };
        title.Classes.Add("settingsRowTitle");
        var desc = new TextBlock { Text = item.BaseUrl, TextWrapping = TextWrapping.Wrap };
        desc.Classes.Add("settingsRowDesc");
        var count = new TextBlock { Text = item.SelectedCountText };
        count.Classes.Add("meta");
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        text.Children.Add(title);
        text.Children.Add(desc);
        text.Children.Add(count);

        var remove = new Button { Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Center };
        remove.Classes.Add("iconButton");
        AutomationProperties.SetName(remove, "删除提供商");
        var dismiss = new PathIcon { Width = 12, Height = 12 };
        IconResources.Apply(dismiss, "Icon.Dismiss");
        remove.Content = dismiss;
        remove.Click += (_, _) => vm.RemoveProviderCommand.Execute(item);

        var chevron = new PathIcon { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(chevron, "Icon.ChevronRight");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(text, 1);
        Grid.SetColumn(remove, 2);
        Grid.SetColumn(chevron, 3);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(remove);
        grid.Children.Add(chevron);

        var row = new Border { Child = grid };
        row.Classes.Add("settingsRow");
        row.Classes.Add("clickable");
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            if (e.Source is Button || (e.Source is Visual visual && visual.GetVisualAncestors().Any(a => a is Button))) return;
            vm.EditProviderCommand.Execute(item);
        };
        return row;
    }

    // ─────────────────────────── 提供商设置（第三层） ───────────────────────────

    private Control BuildProviderEditor()
    {
        var section = new StackPanel { Spacing = 0 };
        section.Bind(IsVisibleProperty, new Binding("ShowProviderEditor"));
        section.Children.Add(SettingsLayout.GroupHeader("提供商设置", first: true));

        // 名称 / Base URL
        var name = new TextBox { PlaceholderText = "magpie" };
        name.Bind(TextBox.TextProperty, new Binding("EndpointProviderName") { Mode = BindingMode.TwoWay });
        var url = new TextBox { PlaceholderText = "http://127.0.0.1:3425/v1" };
        url.Bind(TextBox.TextProperty, new Binding("EndpointBaseUrl") { Mode = BindingMode.TwoWay });
        url.Bind(IsEnabledProperty, new Binding("IsBaseUrlEditable"));
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        var nameField = Field("名称", name);
        var urlField = Field("Base URL", url);
        Grid.SetColumn(nameField, 0);
        Grid.SetColumn(urlField, 1);
        fields.Children.Add(nameField);
        fields.Children.Add(urlField);

        // 协议
        var api = new ComboBox { MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
        api.Bind(ItemsControl.ItemsSourceProperty, new Binding("EndpointApiOptions"));
        api.Bind(SelectingItemsControl.SelectedIndexProperty, new Binding("EndpointApiIndex") { Mode = BindingMode.TwoWay });
        AutomationProperties.SetAutomationId(api, "endpoint-api");
        var apiField = Field("协议", api);

        // 密钥来源
        var keyMode = new ComboBox { MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
        keyMode.Items.Add("输入 API Key（Windows 凭据管理器）");
        keyMode.Items.Add("环境变量");
        keyMode.Bind(SelectingItemsControl.SelectedIndexProperty, new Binding("EndpointKeyModeIndex") { Mode = BindingMode.TwoWay });
        var targetNote = MetaText("EndpointKeyTargetText");
        targetNote.TextWrapping = TextWrapping.Wrap;
        var keyPanel = new StackPanel { Spacing = 4 };
        keyPanel.Bind(IsVisibleProperty, new Binding("EndpointKeyModeIsKey"));
        keyPanel.Children.Add(_endpointKeyBox);
        keyPanel.Children.Add(targetNote);

        var env = new TextBox { PlaceholderText = "MAGPIE_API_KEY" };
        env.Bind(TextBox.TextProperty, new Binding("EndpointEnvName") { Mode = BindingMode.TwoWay });
        var envNote = MetaText("EndpointKeyTargetText");
        envNote.TextWrapping = TextWrapping.Wrap;
        var envPanel = new StackPanel { Spacing = 4 };
        envPanel.Bind(IsVisibleProperty, new Binding("!EndpointKeyModeIsKey"));
        envPanel.Children.Add(env);
        envPanel.Children.Add(envNote);

        var keyField = new StackPanel { Spacing = 4 };
        keyField.Children.Add(Label("密钥来源"));
        keyField.Children.Add(keyMode);
        keyField.Children.Add(keyPanel);
        keyField.Children.Add(envPanel);

        var settingsBody = new StackPanel { Spacing = 10 };
        settingsBody.Children.Add(fields);
        settingsBody.Children.Add(apiField);
        settingsBody.Children.Add(keyField);
        var settingsCard = new Border { Child = settingsBody };
        settingsCard.Classes.Add("settingsPanel");
        section.Children.Add(settingsCard);

        // ── 模型 ──
        section.Children.Add(SettingsLayout.GroupHeader("模型"));

        var refresh = new Button { Content = "刷新" };
        refresh.Classes.Add("subtle");
        refresh.Bind(Button.CommandProperty, new Binding("LoadEndpointModelsCommand"));
        refresh.Bind(IsEnabledProperty, new Binding("!IsLoadingEndpointModels"));
        var selectAll = new Button { Content = "全选" };
        selectAll.Classes.Add("subtle");
        selectAll.Bind(Button.CommandProperty, new Binding("SelectAllEndpointModelsCommand"));
        selectAll.Bind(IsEnabledProperty, new Binding("HasAvailableEndpointModels"));
        var clearAll = new Button { Content = "全不选" };
        clearAll.Classes.Add("subtle");
        clearAll.Bind(Button.CommandProperty, new Binding("ClearEndpointModelsCommand"));
        clearAll.Bind(IsEnabledProperty, new Binding("HasAvailableEndpointModels"));
        var selectedCount = MetaText("EndpointSelectedCountText");
        selectedCount.VerticalAlignment = VerticalAlignment.Center;
        var loading = new TextBlock { Text = "正在获取模型…", VerticalAlignment = VerticalAlignment.Center };
        loading.Classes.Add("meta");
        loading.Bind(IsVisibleProperty, new Binding("IsLoadingEndpointModels"));
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        tools.Children.Add(refresh);
        tools.Children.Add(selectAll);
        tools.Children.Add(clearAll);
        tools.Children.Add(selectedCount);
        tools.Children.Add(loading);

        var options = new ItemsControl();
        options.Bind(ItemsControl.ItemsSourceProperty, new Binding("AvailableEndpointModels"));
        options.ItemTemplate = new FuncDataTemplate<EndpointModelOption>((option, _) =>
        {
            var box = new CheckBox { Margin = new Thickness(10, 1) };
            if (option is not null)
            {
                box.Content = option.DisplayName;
                AutomationProperties.SetHelpText(box, option.Id);
            }
            box.Bind(CheckBox.IsCheckedProperty, new Binding(nameof(EndpointModelOption.IsSelected)) { Mode = BindingMode.TwoWay });
            return box;
        });
        var scroll = new ScrollViewer { Content = options };
        var well = new Border { Child = scroll, BorderThickness = new Thickness(1), MaxHeight = 320 };
        well.Classes.Add("innerWell");
        well.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppDividerSubtle"));
        well.Bind(Border.CornerRadiusProperty, new DynamicResourceExtension("ControlCornerRadius"));
        well.Bind(IsVisibleProperty, new Binding("HasAvailableEndpointModels"));

        var modelId = new TextBox { PlaceholderText = "provider/model" };
        modelId.Bind(TextBox.TextProperty, new Binding("EndpointModelId") { Mode = BindingMode.TwoWay });
        modelId.Bind(IsVisibleProperty, new Binding("!HasAvailableEndpointModels"));

        var modelsError = MetaText("EndpointModelsError");
        modelsError.TextWrapping = TextWrapping.Wrap;
        modelsError.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
        modelsError.Bind(IsVisibleProperty,
            new Binding("EndpointModelsError") { Converter = ObjectConverters.IsNotNull });

        var modelsBody = new StackPanel { Spacing = 8 };
        modelsBody.Children.Add(tools);
        modelsBody.Children.Add(well);
        modelsBody.Children.Add(modelId);
        modelsBody.Children.Add(modelsError);
        var modelsCard = new Border { Child = modelsBody };
        modelsCard.Classes.Add("settingsPanel");
        section.Children.Add(modelsCard);

        // ── 保存 / 返回 / 结果 ──
        var save = new Button { Content = "保存" };
        save.Classes.Add("accent");
        save.Click += OnSaveEndpointClick;
        var back = new Button { Content = "返回" };
        back.Classes.Add("subtle");
        back.Bind(Button.CommandProperty, new Binding("CancelEditProviderCommand"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(2, 10, 0, 0) };
        actions.Children.Add(save);
        actions.Children.Add(back);
        section.Children.Add(actions);

        var endpointError = MetaText("EndpointError");
        endpointError.TextWrapping = TextWrapping.Wrap;
        endpointError.Margin = new Thickness(2, 6, 0, 0);
        endpointError.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
        endpointError.Bind(IsVisibleProperty, new Binding("HasEndpointError"));
        section.Children.Add(endpointError);

        var endpointInfo = MetaText("EndpointInfo");
        endpointInfo.TextWrapping = TextWrapping.Wrap;
        endpointInfo.Margin = new Thickness(2, 6, 0, 0);
        endpointInfo.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppSuccessForeground"));
        endpointInfo.Bind(IsVisibleProperty, new Binding("HasEndpointInfo"));
        section.Children.Add(endpointInfo);

        return section;
    }

    private async void OnSaveEndpointClick(object? sender, RoutedEventArgs e)
    {
        if (_model is not { } vm) return;
        var key = _endpointKeyBox.Text;
        _endpointKeyBox.Text = string.Empty;
        await vm.SaveEndpointAsync(key);
    }

    // ─────────────────────────── 共享小构件 ───────────────────────────

    private static StackPanel BackActions()
    {
        var back = new Button { Content = "返回" };
        back.Classes.Add("subtle");
        back.Bind(Button.CommandProperty, new Binding("CancelEditProviderCommand"));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(2, 10, 0, 0) };
        row.Children.Add(back);
        return row;
    }

    private static StackPanel Field(string label, Control control)
    {
        var field = new StackPanel { Spacing = 4 };
        field.Children.Add(Label(label));
        field.Children.Add(control);
        return field;
    }

    private static TextBlock Label(string text)
    {
        var block = new TextBlock { Text = text };
        block.Classes.Add("settingsRowDesc");
        return block;
    }

    private static TextBlock MetaText(string property)
    {
        var block = new TextBlock();
        block.Classes.Add("meta");
        block.Bind(TextBlock.TextProperty, new Binding(property));
        return block;
    }

    private static TextBlock DescriptionOf(Border row) =>
        row.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));
}
