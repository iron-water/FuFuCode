using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 网络与端点：代理与自定义端点。
/// 与「外观」示范页一致：所有行经 <see cref="SettingsLayout"/> 构建，不再手写 settingsRow 结构。
/// 数据来自 <see cref="SettingsPageViewModel"/>。
/// </summary>
public sealed class SettingsNetworkView : UserControl
{
    private SettingsPageViewModel? _model;
    private bool _syncing;

    private readonly Border _restartBanner;
    private readonly TextBlock _restartText;
    private readonly Button _restartButton;

    private readonly Border _proxyRow;
    private readonly TextBlock _proxySummary;
    private readonly TextBox _proxyInput;

    private readonly Border _endpointRow;
    private readonly TextBlock _endpointSummary;
    private readonly Button _removeEndpoint;

    private readonly TextBlock _proxyError;
    private readonly TextBlock _networkState;
    private readonly ProgressBar _saving;

    public SettingsNetworkView()
    {
        // ── 待重启提示横幅（errorCard info，非行式提示卡） ──
        _restartText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _restartText.Classes.Add("body");
        _restartButton = new Button { Content = "立即重启", VerticalAlignment = VerticalAlignment.Center };
        _restartButton.Classes.Add("accent");
        AutomationProperties.SetAutomationId(_restartButton, "network-restart-now");
        _restartButton.Click += (_, _) => { if (!_syncing) _model?.RestartNowCommand.Execute(null); };
        var infoIcon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(infoIcon, "Icon.Info");
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        bannerGrid.Children.Add(infoIcon);
        Grid.SetColumn(_restartText, 1);
        bannerGrid.Children.Add(_restartText);
        Grid.SetColumn(_restartButton, 2);
        bannerGrid.Children.Add(_restartButton);
        _restartBanner = new Border { Child = bannerGrid, Margin = new Thickness(0, 8, 0, 0), IsVisible = false };
        _restartBanner.Classes.Add("errorCard");
        _restartBanner.Classes.Add("info");

        // ── 代理行 ──
        _proxyInput = new TextBox { MinWidth = 200, PlaceholderText = "http://host:port", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(_proxyInput, "network-proxy-input");
        _proxyInput.TextChanged += (_, _) =>
        {
            if (!_syncing && _model is not null) _model.ProxyInput = _proxyInput.Text;
        };
        var saveProxy = new Button { Content = "保存", VerticalAlignment = VerticalAlignment.Center };
        saveProxy.Classes.Add("subtle");
        AutomationProperties.SetAutomationId(saveProxy, "network-proxy-save");
        saveProxy.Click += (_, _) => { if (!_syncing) _model?.SaveProxyCommand.Execute(null); };
        var clearProxy = new Button { Content = "清除", VerticalAlignment = VerticalAlignment.Center };
        clearProxy.Classes.Add("subtle");
        AutomationProperties.SetAutomationId(clearProxy, "network-proxy-clear");
        clearProxy.Click += (_, _) => { if (!_syncing) _model?.ClearProxyCommand.Execute(null); };
        var proxyControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        proxyControls.Children.Add(_proxyInput);
        proxyControls.Children.Add(saveProxy);
        proxyControls.Children.Add(clearProxy);
        // 说明位是动态摘要：先用占位文本造行，再取回说明块绑定刷新。
        _proxyRow = SettingsLayout.Row("代理", " ", proxyControls, "Globe");
        _proxySummary = DescriptionOf(_proxyRow);

        // ── 自定义端点行 ──
        _removeEndpoint = new Button { Content = "移除端点", VerticalAlignment = VerticalAlignment.Center };
        _removeEndpoint.Classes.Add("subtle");
        AutomationProperties.SetAutomationId(_removeEndpoint, "network-endpoint-remove");
        _removeEndpoint.Click += (_, _) => { if (!_syncing) _model?.RemoveEndpointCommand.Execute(null); };
        var openEndpoint = new Button { Content = "配置…", VerticalAlignment = VerticalAlignment.Center };
        openEndpoint.Classes.Add("subtle");
        AutomationProperties.SetAutomationId(openEndpoint, "network-endpoint-configure");
        openEndpoint.Click += (_, _) => { if (!_syncing) _model?.OpenEndpointProvidersCommand.Execute(null); };
        var endpointControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        endpointControls.Children.Add(_removeEndpoint);
        endpointControls.Children.Add(openEndpoint);
        _endpointRow = SettingsLayout.Row("自定义端点", " ", endpointControls, "Key");
        _endpointSummary = DescriptionOf(_endpointRow);

        // ── 页脚状态 ──
        _proxyError = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(2, 8, 0, 0) };
        _proxyError.Classes.Add("meta");
        _proxyError.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppCriticalForeground"));
        _networkState = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 0, 0) };
        _networkState.Classes.Add("meta");
        _saving = new ProgressBar { IsIndeterminate = true, Height = 3, IsVisible = false };

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(_restartBanner);
        body.Children.Add(SettingsLayout.GroupHeader("连接", first: true));
        body.Children.Add(SettingsLayout.Group(_proxyRow, _endpointRow));
        body.Children.Add(_proxyError);
        body.Children.Add(_networkState);
        body.Children.Add(_saving);
        Content = body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as SettingsPageViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Sync();
        };
    }

    private static TextBlock DescriptionOf(Border row) =>
        row.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SettingsPageViewModel.RestartNoticeText)
            or nameof(SettingsPageViewModel.HasRestartNotice)
            or nameof(SettingsPageViewModel.IsMock)
            or nameof(SettingsPageViewModel.ShowProxyRow)
            or nameof(SettingsPageViewModel.ProxySummary)
            or nameof(SettingsPageViewModel.ProxyInput)
            or nameof(SettingsPageViewModel.ShowEndpointRow)
            or nameof(SettingsPageViewModel.EndpointSummary)
            or nameof(SettingsPageViewModel.HasEndpoint)
            or nameof(SettingsPageViewModel.ProxyError)
            or nameof(SettingsPageViewModel.HasProxyError)
            or nameof(SettingsPageViewModel.NetworkStateText)
            or nameof(SettingsPageViewModel.IsEndpointSaving))
        {
            Sync();
        }
    }

    private void Sync()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            var m = _model;

            _restartText.Text = m.RestartNoticeText ?? string.Empty;
            _restartBanner.IsVisible = m.HasRestartNotice;
            _restartButton.IsEnabled = !m.IsMock;

            _proxyRow.IsVisible = m.ShowProxyRow;
            _proxySummary.Text = m.ProxySummary;
            var proxy = m.ProxyInput ?? string.Empty;
            if (!_proxyInput.IsFocused && !string.Equals(_proxyInput.Text ?? string.Empty, proxy, System.StringComparison.Ordinal))
                _proxyInput.Text = proxy;

            _endpointRow.IsVisible = m.ShowEndpointRow;
            _endpointSummary.Text = m.EndpointSummary;
            _removeEndpoint.IsVisible = m.HasEndpoint;

            _proxyError.Text = m.ProxyError ?? string.Empty;
            _proxyError.IsVisible = m.HasProxyError;
            _networkState.Text = m.NetworkStateText ?? string.Empty;
            _networkState.IsVisible = !string.IsNullOrEmpty(m.NetworkStateText);
            _saving.IsVisible = m.IsEndpointSaving;
        }
        finally { _syncing = false; }
    }
}
