using System;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App;

public partial class MainWindow
{
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved)
        {
            return;
        }

        // 托盘与设置草稿确认对所有独立窗口一致。
        if (Tray.ShouldHideToTray(e.CloseReason))
        {
            e.Cancel = true;
            Tray.HideToTray();
            return;
        }

        e.Cancel = true;
        if (_closingInProgress) return;
        _closingInProgress = true;
        var leaveConfirmed = Tray.ExitRequested;
        if (!leaveConfirmed)
        {
            try { leaveConfirmed = await ConfirmLeaveSettingsAsync(); }
            catch (Exception error)
            {
                // 确认流程本身失败时按“允许关闭”处理，不能让窗口永远卡在 Closing。
                System.Diagnostics.Trace.TraceError("ConfirmLeaveSettings failed: {0}", error);
                leaveConfirmed = true;
            }
        }
        if (!leaveConfirmed)
        {
            _closingInProgress = false;
            return;
        }
        var stopOnExit = false;
        if (!Program.SelfTestMode && AnyWindowSessionRunning())
        {
            var decision = await Views.ExitWhileRunningPrompt.ResolveAsync(_host?.Manager.Settings ?? EffectiveSettingsStore, this);
            if (decision is null)
            {
                _closingInProgress = false;
                return;
            }
            stopOnExit = decision.Value;
        }
        _closed = true;
        try
        {
            if (_extensionHost is { } extHostForUnhook)
            {
                extHostForUnhook.StateChanged -= PluginPages.OnExtensionRuntimeChanged;
                extHostForUnhook.Ui.Changed -= PluginPages.OnUiExtensionsChanged;
            }
            await Browser.DisposeBrowserControlAsync();
            PluginPages.DisposeBridges();
            await SideChat.CloseSideChatAsync();
            _bootstrapCts.Cancel();
            await StopLabmenClientAsync();
            await StopSurfaceClientAsync();

            _dialogHost?.Detach();
            Drafts.Debounce?.Stop();
            Dock.SaveWorkspaceDimensions();
            FloatingDock.DisposeFloatingDocks();
            _pluginPageHost?.Dispose();
            if (_extensionHost is { } extHostToRelease)
            {
                _extensionHost = null;
                await extHostToRelease.ReleaseAsync();
            }
            _workbenchPages.Dispose();
            _actions.Changed -= Shortcuts.OnShortcutCapabilitiesChanged;
            Shortcuts.Manager.Changed -= Shortcuts.UpdateShortcutLabels;
            _storageManager.Dispose();
            Overlays.Palette.Dispose();
            Infrastructure.NoticeHub.Shared.CornerRequested -= Overlays.ShowCornerNotice;
            Overlays.Notifications.Dispose();
            if (_workspaceSession is not null) _workspaceSession.Event -= OnWorkspaceSessionEvent;
            _vm?.Input.Dispose();
            if (DataContext is MainViewModel vm && _host is not null)
            {
                _host.SaveDraft(vm.Input.ComposePrompt());
            }

            // 释放主 VM：解除草稿防抖、扩展接线、定制/全局处理器与时间线的会话订阅
            // （_vm 可能不是 DataContext 绑定的实例，须单独释放）。
            Drafts.DetachDraftPersistence();
            Appearance.DetachCustomizationSession();
            if (_vm is not null && _globalVmPropertyChanged is not null) _vm.PropertyChanged -= _globalVmPropertyChanged;
            _globalVmPropertyChanged = null;
            if (_resyncWiredChat is not null && _resyncHandler is not null)
                _resyncWiredChat.Resynced -= _resyncHandler;
            _resyncWiredChat = null;
            _resyncHandler = null;
            _extensionUiWiring?.Dispose();
            _extensionUiWiring = null;
            _extensionUiWiredSession = null;
            try { _vm?.Timeline.Dispose(); }
            catch
            {
                // 关闭路径尽力而为；异常不阻止退出。
            }

            // 仅按退出策略显式选择“停止任务”时中止运行中回合；否则只退订，回合在 FumoHost 中继续。
            var releasingHosts = _backgroundHosts.ToList();
            if (_host is not null) releasingHosts.Add(_host);
            var distinctHosts = releasingHosts.Distinct().ToList();
            if (stopOnExit)
            {
                foreach (var releasing in distinctHosts)
                {
                    try { await releasing.StopRunningSessionsAsync(CancellationToken.None); }
                    catch (Exception error) { System.Diagnostics.Trace.TraceWarning("停止后台会话失败：" + error.Message); }
                }
            }
            foreach (var releasing in distinctHosts)
            {
                try { await releasing.DisposeAsync(); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError("Session host release: {0}", error); }
            }
            _backgroundHosts.Clear();
        }
        catch (Exception error)
        {
            // 任一清理步骤失败都不能把窗口留在“已标记关闭但未关闭”的不可用状态。
            System.Diagnostics.Trace.TraceError("Window shutdown failed: {0}", error);
        }
        finally
        {
            _closeApproved = true;
            Close();
        }
    }

    private bool AnyWindowSessionRunning()
    {
        if (_host is { AnySessionRunning: true }) return true;
        if (SideChat.Session is { Remote.State.Busy: true }) return true;
        return _backgroundHosts.Any(h => h.AnySessionRunning);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Integration.SessionChangeBus.Changed -= OnSessionMetadataChanged;
        if (_host is { } host)
            Integration.SessionWindowRegistry.TryUnregisterOwner(host.Current.Session.Id, this);
        _bootstrapCts.Dispose();
        if (Tray.BackgroundStore is not null)
        {
            Tray.BackgroundStore.Changed -= Tray.OnBackgroundSettingsChanged;
            Tray.BackgroundStore = null;
        }
        Tray.TrayRegistration?.Dispose();
        Tray.TrayRegistration = null;
    }
}
