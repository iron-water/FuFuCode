using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;

namespace FuFuCode.App;

public partial class MainWindow
{
    private void OnWindowActivatedSyncExternal(object? sender, EventArgs e)
    {
        if (_closed || _switching || _restarting || _host is not { HasLiveSession: true } || _vm is null)
            return;
        _host.NotifyFocused();
        if (_extensionHost is { } extHost)
            _ = extHost.SyncWithHostAsync(startHost: false);
        RefreshConversationName();
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Core.Diagnostics.StartupProbe.Mark("window.loaded", "first layout pass done");
        ApplyMicaOverrides();
        // 发布渠道构建：启动后台检查 GitHub 新版本，有更新弹提示窗口（自身延迟，不阻塞启动）。
        if (_host is null) _ = Updates.CheckForUpdatesOnStartupAsync();
        if (_options.Mode == AppSessionMode.Real)
        {
            if (_host is { } sharedHost)
            {
                try
                {
                    Integration.SessionWindowRegistry.RegisterOwner(sharedHost.Current.Session.Id, sharedHost, this);
                    _dialogHost = Approvals.CreateDialogHost(sharedHost.ProjectPath);
                    await AttachRealSessionLoadedAsync();
                    Startup.HideStartupOverlay();
                    ScrollToEnd();
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { Startup.ShowStartup("打开会话视图失败：" + error.GetBaseException().Message, inProgress: false); }
                return;
            }
            // 显式恢复按会话索引定位项目，不能误用「最近项目」。
            if (_options.ProjectPath is null && _options.SessionId is { Length: > 0 } id)
            {
                var metadata = new DesktopMetadataStore(_options.CreateAppDataLayout());
                if (metadata.TryGetSession(id) is not { } record)
                {
                    Startup.ShowStartup("未找到指定对话：" + id, inProgress: false);
                    StartupOpenOtherButton.IsVisible = true;
                    return;
                }
                _options = _options with { ProjectPath = metadata.GetProject(record.ProjectId).Path };
            }
            // 无显式项目时回退到最近一个仍存在的项目。
            if (_options.ProjectPath is null)
            {
                var metadata = new DesktopMetadataStore(_options.CreateAppDataLayout());
                var recent = ProjectPreferences.LoadRecent(metadata)
                    .Where(path => !ScratchWorkspace.Matches(_options.CreateAppDataLayout(), path))
                    .ToArray();
                var resolved = ProjectPreferences.ResolveStartupProject(
                    _options.ProjectPath, recent, Directory.Exists);
                if (resolved is not null)
                {
                    _options = _options with { ProjectPath = resolved };
                }
                else
                {
                    Startup.ShowProjectPicker(recent.Where(Directory.Exists).Take(5).ToArray());
                    return;
                }
            }

            await BootstrapRealAsync();
            return;
        }

        if (DataContext is MainViewModel vm)
        {
            await vm.InitializeCommand.ExecuteAsync(null);
        }

        ScrollToEnd();
    }

    /// <summary>
    /// 真实组合根：连接 FumoHost、恢复（或新建）持久会话、回放历史，然后才接收新工作
    /// （计划 §7.2）。失败时保留遮罩并给出可操作诊断，不静默退回 mock。
    /// </summary>
    private async Task BootstrapRealAsync()
    {
        try
        {
            StartupRetryButton.IsVisible = false;
            Startup.ShowStartup("正在启动会话…", inProgress: true);
            Core.Diagnostics.StartupProbe.Mark("session.open.begin", "RealSessionHost.OpenAsync");
            var host = await ProjectTrustFlow.RunAsync(
                () => OpenHostForTesting is { } testOpen
                    ? testOpen(_bootstrapCts.Token)
                    : Task.Run(() => RealSessionHost.OpenAsync(_options, _bootstrapCts.Token), _bootstrapCts.Token),
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));
            Core.Diagnostics.StartupProbe.Mark("session.open.end", "RealSessionHost.OpenAsync returned");
            if (_closed)
            {
                await host.DisposeAsync();
                return;
            }

            _host = host;
            Integration.SessionWindowRegistry.RegisterOwner(host.Current.Session.Id, host, this);
            _dialogHost = Approvals.CreateDialogHost(host.ProjectPath);
            await AttachRealSessionLoadedAsync();
            ProjectPreferences.RecordOpened(host.Manager.Metadata, host.ProjectPath);
            Startup.HideStartupOverlay();
            StartupPickProject.IsVisible = false;
            ScrollToEnd();
            Core.Diagnostics.StartupProbe.Mark("session.ready", "startup overlay hidden, timeline scrolled");
            // 系统通知激活：会话和窗口级订阅就绪后再定位收件箱或处理审批请求。
            if (Program.StartupActivationPayload is { } startPayload)
            {
                Program.StartupActivationPayload = null;
                _ = Approvals.HandleActivationPayloadAsync(startPayload);
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口在启动期间被关闭，属正常路径。
        }
        catch (ProjectTrustDeclinedException)
        {
            // 用户放弃信任决定：不启动会话，保留遮罩并给出重试入口。
            Startup.ShowStartup("未作出信任决定，会话未启动。", inProgress: false);
            StartupRetryButton.IsVisible = true;
            StartupOpenOtherButton.IsVisible = true;
        }
        catch (Exception ex)
        {
            // 启动失败记入诊断摘要的 LastStartupFailure。
            _lastStartupFailure = ex.GetBaseException().Message;
            Startup.ShowStartup("启动失败：" + _lastStartupFailure, inProgress: false);
            StartupRetryButton.IsVisible = true;
            StartupOpenOtherButton.IsVisible = true;
        }
    }

    /// <summary>项目信任询问：模态对话框返回决定；点 X 放弃（null）。</summary>
    private Task<ProjectTrustDecision?> AskTrustAsync(ProjectTrustStatus status) =>
        AskTrustForTesting?.Invoke(status) ?? AskTrustDialogAsync(status);

    private async Task<ProjectTrustDecision?> AskTrustDialogAsync(ProjectTrustStatus status)
    {
        var dialog = new ProjectTrustDialog(status);
        return await FuFuCode.App.Views.SkinDialog.ShowAsync<ProjectTrustDecision?>(dialog, this);
    }

    /// <summary>
    /// 参考 UniGetUI Styles.WindowsMica.axaml 的做法：只有当窗口激活且 ActualTransparencyLevel 为 Mica/Acrylic
    /// 时才覆盖页面/侧栏背景为透明层让材质透出；窗口失焦或回退（含无头渲染）时恢复 Win11 中性实色。
    /// </summary>
    private void ApplyMicaOverrides()
    {
        var canShowMica = IsActive &&
            (ActualTransparencyLevel == WindowTransparencyLevel.Mica ||
             ActualTransparencyLevel == WindowTransparencyLevel.AcrylicBlur);
        if (!canShowMica)
        {
            if (_micaOverrides is not null)
            {
                Resources.MergedDictionaries.Remove(_micaOverrides);
                _micaOverrides = null;
            }
            return;
        }

        if (_micaOverrides is not null) return;

        var dict = (ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://FuFuCode.App/Styles/MicaOverrides.axaml"));
        Resources.MergedDictionaries.Add(dict);
        _micaOverrides = dict;
    }
}
