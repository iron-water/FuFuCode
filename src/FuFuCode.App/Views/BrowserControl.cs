using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Features.ExternalBrowser;
using FuFuCode.App.Features.Plugins;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Views;

/// <summary>
/// 跨平台浏览器设置与外部浏览器控制桥（Chrome/Edge 扩展 + FumoHost 网关）同步。
/// 内置 WebView2 浏览器已彻底抽离至桌面浏览器扩展；本类零 WebView2 依赖。
/// </summary>
internal sealed class BrowserControl(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;
    private readonly SemaphoreSlim _externalBrowserLifecycle = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private string _externalBrowserExtensionPath = string.Empty;

    internal BrowserSettingsHost SettingsHost { get; private set; } = null!;
    internal BrowserSettingsViewModel BrowserSettingsForTesting => SettingsHost.ViewModel;

    private bool IsBrowserUsePluginEnabled => !_disposed &&
        _shell.ExtensionHostState?.IsExtensionAvailable(PluginAccess.BrowserUsePluginId) == true;

    internal string BrowserSettingsRoot() => Program.SelfTestMode
        ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata")
        : _shell.Options.CreateAppDataLayout().Root;

    internal void InitializeBrowserSettings(BrowserSettingsHost? sharedHost = null)
    {
        SettingsHost = sharedHost ?? new BrowserSettingsHost(BrowserSettingsRoot());
        SettingsHost.ViewModel.Changed -= OnBrowserSettingsChanged;
        SettingsHost.ViewModel.Changed += OnBrowserSettingsChanged;
        _shell.SettingsPage.AttachBrowserSettings(SettingsHost.ViewModel);
        _ = ApplyExternalBrowserSettingsAsync();
    }

    internal void OnBrowserPluginStateChanged()
    {
        if (_disposed || SettingsHost is null) return;
        _ = ApplyExternalBrowserSettingsAsync();
    }

    private void OnBrowserSettingsChanged(BrowserSettings settings)
    {
        if (_shell.IsClosed || _disposed) return;
        _ = ApplyExternalBrowserSettingsAsync();
    }

    /// <summary>外部浏览器网关由 FumoHost 单端口统一托管，桌面端只同步凭证并查询宿主状态。</summary>
    private async Task ApplyExternalBrowserSettingsAsync()
    {
        await _externalBrowserLifecycle.WaitAsync();
        try
        {
            var settings = SettingsHost.Store?.Current ?? BrowserSettings.Default;
            if (!IsBrowserUsePluginEnabled || !settings.ExternalBrowserEnabled)
            {
                ReportExternalBrowserOnUi("未启动", 0, false, string.Empty, null);
                return;
            }
            EnsureExternalBrowserIdentity();
            settings = SettingsHost.Store?.Current ?? settings;

            var remoteHost = _shell.Host?.Host ?? new RemoteHostClient(
                new RemoteSessionOptions(new AppDataLayout(BrowserSettingsRoot()), "app")
                {
                    StartHost = false,
                });

            HostBrowserRelayStatus? hostStatus = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                hostStatus = await remoteHost.BrowserRelayStatusAsync(timeout.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error)
            {
                ReportExternalBrowserOnUi("宿主未连接：" + error.GetBaseException().Message, 0, false, string.Empty, null);
                return;
            }

            if (_disposed) return;
            if (hostStatus is not { Running: true })
            {
                var err = hostStatus?.LastError;
                ReportExternalBrowserOnUi(string.IsNullOrWhiteSpace(err) ? "未启动" : err, 0, false, string.Empty, null);
                return;
            }

            _externalBrowserExtensionPath = ExternalBrowserExtensionInstaller.Ensure(
                BrowserSettingsRoot(), hostStatus.Port, settings.ExternalBrowserPin);

            var primary = hostStatus.Browsers.FirstOrDefault();
            var bridgeStatus = new ExternalBrowserBridgeStatus(
                hostStatus.Running,
                hostStatus.Port,
                hostStatus.Connected,
                primary?.LastSeenUtc,
                hostStatus.LastError)
            {
                ClientId = primary?.BrowserId,
                BrowserName = primary?.BrowserName,
                BrowserVersion = primary?.BrowserVersion,
                ActiveUrl = primary?.ActiveUrl,
                TabCount = primary?.TabCount ?? 0,
                Capabilities = primary?.Capabilities ?? Array.Empty<string>(),
                HandshakeComplete = hostStatus.HandshakeComplete,
            };
            var connText = hostStatus.Browsers.Count > 1
                ? $"已连 {hostStatus.Browsers.Count} 个浏览器"
                : hostStatus.HandshakeComplete
                    ? "扩展已就绪"
                    : hostStatus.Connected
                        ? "扩展已连接"
                        : "等待扩展连接";
            ReportExternalBrowserOnUi(
                $"运行中 · 端口 {hostStatus.Port} · {connText}",
                hostStatus.Port,
                hostStatus.Connected,
                _externalBrowserExtensionPath,
                bridgeStatus);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _shell.ViewModel?.Timeline.AddNotification("外部浏览器设置同步失败：" + error.Message);
            ReportExternalBrowserOnUi("同步失败：" + error.Message, 0, false, string.Empty, null);
        }
        finally { _externalBrowserLifecycle.Release(); }
    }

    private void EnsureExternalBrowserIdentity()
    {
        if (SettingsHost.Store is not { } store) return;
        var current = store.Current;
        var pin = current.ExternalBrowserPin;
        if (pin.Length != 4) pin = Random.Shared.Next(0, 10000).ToString("D4");
        var token = current.ExternalBrowserToken;
        if (string.IsNullOrWhiteSpace(token)) token = Guid.NewGuid().ToString("N");
        if (pin != current.ExternalBrowserPin || token != current.ExternalBrowserToken)
            store.Save(current with { ExternalBrowserPin = pin, ExternalBrowserToken = token });
    }

    private void ReportExternalBrowserOnUi(string text, int port, bool connected, string extPath,
        ExternalBrowserBridgeStatus? status)
    {
        void Apply()
        {
            if (_disposed) return;
            SettingsHost.ViewModel.ReportExternalBrowser(text, port, connected, extPath, status);
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    internal async Task DisposeBrowserControlAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        if (SettingsHost is not null) SettingsHost.ViewModel.Changed -= OnBrowserSettingsChanged;
        await _externalBrowserLifecycle.WaitAsync();
        _externalBrowserLifecycle.Release();
    }
}
