using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App;

public partial class MainWindow
{
    private void AttachSession(IChatSession session, ConversationHeaderViewModel? conversation = null,
        IPromptSteering? steering = null, AppPage initialPage = AppPage.Chat)
    {
        // 同一会话对象重复挂接（mock 初始化、重启失败回切等）只需切回页面并刷新对话标题，不重建 VM：
        // 重建会再挂一份事件/输入订阅，导致重复回放与重复处理（内存与行为双膨胀）。
        if (_vm is { } existing && ReferenceEquals(existing.Session, session))
        {
            existing.CurrentPage = initialPage;
            if (conversation is not null) existing.Conversation.CurrentName = conversation.CurrentName;
            return;
        }

        Core.Diagnostics.StartupProbe.Mark("attach.vm.begin", "MainViewModel construction");
        var vm = new MainViewModel(
            session,
            new AvaloniaClipboardService(),
            new DispatcherRefreshScheduler(TimeSpan.FromMilliseconds(33)),
            conversation);
        Core.Diagnostics.StartupProbe.Mark("attach.vm.ctor", "MainViewModel constructed");
        // Set before binding PageHost; session rebuild must not briefly mount a different page.
        vm.CurrentPage = initialPage;
        // P2-17：steer 旁路——真实会话由 AttachRealSession 显式注入；mock 会话自身实现 IPromptSteering。
        vm.Input.Steering = steering ?? session as IPromptSteering;
        if (_vm is not null)
        {
            _vm.Timeline.ScrollToEndRequested -= OnScrollToEndRequested;
            _vm.PropertyChanged -= OnVmPropertyChanged;
            if (_globalVmPropertyChanged is not null) _vm.PropertyChanged -= _globalVmPropertyChanged;
            // 旧 VM 的会话/输入订阅：先解除再释放，避免旧会话继续驱动已废弃的 VM。
            if (_resyncWiredChat is not null && _resyncHandler is not null)
                _resyncWiredChat.Resynced -= _resyncHandler;
            _resyncWiredChat = null;
            _resyncHandler = null;
            _extensionUiWiring?.Dispose();
            _extensionUiWiring = null;
            _extensionUiWiredSession = null;
            Appearance.DetachCustomizationSession();
            Drafts.DetachDraftPersistence();
            _vm.Input.Dispose();
            _vm.Timeline.Dispose();
        }

        _vm = vm;
        // 发送交互：乐观气泡与等待提示只依赖 UI 事件，所有后端表现一致。
        vm.Input.SubmissionStarted += vm.Timeline.BeginSubmission;
        vm.Input.SubmissionFailed += vm.Timeline.FailSubmission;
        vm.NavigateRequested = NavigateWorkspaceAsync;
        vm.Timeline.ScrollToEndRequested += OnScrollToEndRequested;
        vm.PropertyChanged += OnVmPropertyChanged;
        if (session is Mock.MockChatSession)
        {
            vm.Commands.Detach();
        }
        Core.Diagnostics.StartupProbe.Mark("attach.settings", "settings context begin");
        AttachSettingsContext(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.settings.done", "settings context ready");
        WireSettingsReturn(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.settings-return", "settings return wiring");
        DataContext = vm;
        Core.Diagnostics.StartupProbe.Mark("attach.datacontext", "window DataContext set");
        Core.Diagnostics.StartupProbe.Mark("attach.workspace.begin", "workspace context");
        AttachWorkspaceContext(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.workspace.done", "workspace context ready");
        Overlays.AttachGlobalContext(vm);
        Core.Diagnostics.StartupProbe.Mark("attach.global.done", "global context ready");
        // 设置页只在显示时绑定：它不在可视树里时绑定整套设置 VM 约耗 0.2 秒，且启动从不落在设置页。
        // 换 VM 时先解除旧绑定，避免隐藏的设置页继续持有上一个会话的设置。
        BindSettingsPage(showing: vm.CurrentPage == AppPage.Settings);
        Core.Diagnostics.StartupProbe.Mark("attach.settings-page", "settings page bound");
        UpdatePageHost();
        Core.Diagnostics.StartupProbe.Mark("attach.page-host.update", "page host content swapped");
        _actions.RefreshCapabilities();
        if (_customization is not null) Appearance.BuildActionSurfaces(_customization.Current);
        Core.Diagnostics.StartupProbe.Mark("attach.page-host", "page host updated");

        // 每个新 VM 只允许一条提交接线；旧 VM 的订阅随其输入对象一起丢弃。
        vm.Input.SubmissionStarting += Overlays.Notifications.BeginSubmission;
        vm.Input.SubmissionRejected += Overlays.Notifications.CancelSubmission;
    }

    /// <summary>设置页上下文（W2）：真实模式用 host.Manager.Settings（单一存储，宿主启动时读取）；
    /// mock 用 App.SettingsStore（它此后仅供启动读主题，不再写真实会话设置）。</summary>
    private void AttachSettingsContext(MainViewModel vm)
    {
        // 无头自测必须读写隔离数据根，不能碰用户真实的 settings.json。
        _settingsStore ??= Program.SelfTestMode && Program.SelfTestDataRoot is { } selfTestRoot
            ? SelfTestSettingsStore(selfTestRoot)
            : App.SettingsStore;
        var host = _host;
        var projectManager = host?.Manager;
        var layout = projectManager?.Layout;
        // 捕获本次绑定的会话；切页之后尚未完成的模型请求不能作用到另一条对话。
        var bound = host is { HasLiveSession: true } ? host.Current : null;
        var context = new SettingsPageViewModel.Context(
            Store: projectManager?.Settings ?? _settingsStore,
            IsMock: _options.Mode == AppSessionMode.Mock,
            CurrentModel: () => bound?.Chat.CurrentModel,
            CurrentThinkingLevel: () => bound?.Remote.State.ThinkingLevel,
            SessionModelOnly: () => bound is not null && SessionModelOnly(_teamSnapshots, bound.Session.Id),
            QueryModels: bound is null
                ? null
                : cancellationToken => bound.Coordinator.QueryAvailableModelsAsync(cancellationToken),
            IsTurnActive: () => vm.Input.IsTurnActive,
            SetModel: bound is null
                ? null
                : async (provider, modelId, ct) =>
                {
                    var response = await bound.Coordinator.SetModelAsync(provider, modelId, ct);
                    if (response.Success) Integration.SessionChangeBus.Publish(null);
                    return response;
                },
            SetThinkingLevel: bound is null
                ? null
                : (level, ct) => bound.Coordinator.SetThinkingLevelAsync(level, ct),
            QueryThinkingLevels: bound is null
                ? null
                : ct => bound.Coordinator.QueryThinkingLevelsAsync(ct),
            QueryState: bound is null
                ? null
                : ct => bound.Coordinator.QueryStateAsync(ct),
            RestartSession: () =>
            {
                // 设置页发起的重启：成功后把已存 SelectedModel 应用到新会话（ApplySavedModelIfIdle）。
                _settingsApplyModelAfterRestart = true;
                return RestartSessionAsync(CancellationToken.None);
            },
            SaveCredential: (envName, key) =>
                new FuFuCode.Core.WindowsPasswordVaultCredentialResolver().Save(envName, key),
            // 与 Core 统一凭据解析：凭据管理器 → 进程环境变量 → 本机回环 Magpie 本地 key（远端绝不回退）。
            ResolveCredential: envName =>
                (projectManager?.Credentials ?? new FuFuCode.Core.LocalMagpieCredentialResolver(
                    layout ?? (Program.SelfTestMode && Program.SelfTestDataRoot is { } stRoot
                        ? new FuFuCode.Core.AppDataLayout(stRoot)
                        : _options.CreateAppDataLayout()))).ResolveAsync(envName),
            ModelApplied: model => vm.StatusBar.SetModelOverride(model),
            AgentDirectory: layout?.AgentDirectory,
            DataRoot: layout?.Root ?? (Program.SelfTestMode ? Program.SelfTestDataRoot : null),
            LogsDirectory: layout?.LogsDirectory,
            ApprovalText: () => host is null ? null : host.Current.Coordinator.ApprovalAvailability.ToString(),
            ApprovalDiagnostic: () => host?.Current.Coordinator.ApprovalDiagnostic,
            LastStartupFailure: () => _lastStartupFailure,
            ProjectPath: () => host?.ProjectPath ?? _options.ProjectPath ?? "(未选择项目)",
            OpenFolder: OpenFolderAsync,
            CopyText: text => Clipboard is { } clipboard
                ? Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text)
                : Task.CompletedTask,
            UsesEndpointModelIds: bound?.Session.Backend == BackendId.NativeCSharp);
        vm.Settings.ExtensionRuntimeAccessor = () => _extensionHost?.Runtime;
        vm.Settings.Attach(context);
        // 后台常驻跟随真实设置存储（host.Manager.Settings）；设置页保存后立即生效。
        Tray.AttachBackgroundMode(context.Store);
        if (_settingsApplyModelAfterRestart)
        {
            // 设置页「立即重启」成功后的同进程应用（重启失败/未走到 attach 时下一周期再判）。
            _settingsApplyModelAfterRestart = false;
            vm.Settings.ApplySavedModelIfIdle();
        }
    }

    // ── M3.1 项目选择与运行中切换 ──

    /// <summary>运行中切换项目（先开后放：新项目打开成功才释放旧 host，失败/放弃旧会话原样保留）。</summary>
    private async Task SwitchProjectAsync(string path, string? sessionId = null)
    {
        if (_switching || _restarting || _closed) return;
        if (_host is null) return;

        if (RealSessionHost.PathEquals(_host.ProjectPath, path))
        {
            return;
        }

        _switching = true;
        try
        {
            if (!await ConfirmLeaveSettingsAsync()) return;
            if (DataContext is MainViewModel pre)
            {
                _host.SaveDraft(pre.Input.ComposePrompt());
            }

            // 旧 vm 的防抖 Tick 可能在 Dispose/打开的 await 间隙触发并写入新 host——先停掉。
            Drafts.Debounce?.Stop();
            Startup.ShowStartup("正在打开项目…", inProgress: true);
            var newOptions = _options with { ProjectPath = path, SessionId = sessionId, NewSession = false };
            var next = await ProjectTrustFlow.RunAsync(
                () => Task.Run(() => RealSessionHost.OpenAsync(newOptions, _bootstrapCts.Token), _bootstrapCts.Token),
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(newOptions, status, decision));
            if (_closed)
            {
                await next.DisposeAsync();
                return;
            }

            _dialogHost?.Detach();
            var previous = _host;
            var previousSessionId = previous.Current.Session.Id;
            _options = newOptions;
            await SideChat.CloseSideChatAsync();
            // 旧项目宿主保留在后台，其他窗口继续持有各自的引用。
            Integration.SessionWindowRegistry.TryUnregisterOwner(previousSessionId, this);
            _host = next;
            Integration.SessionWindowRegistry.RegisterOwner(next.Current.Session.Id, next, this);
            _dialogHost = Approvals.CreateDialogHost(next.ProjectPath);
            _backgroundHosts.Add(previous);
            await AttachRealSessionLoadedAsync();
            ProjectPreferences.RecordOpened(_host.Manager.Metadata, _host.ProjectPath);
            Startup.HideStartupOverlay();
            StartupPickProject.IsVisible = false;
            ScrollToEnd();
            Integration.SessionChangeBus.Publish(this);
        }
        catch (ProjectTrustDeclinedException)
        {
            Startup.HideStartupOverlay();
            (DataContext as MainViewModel)?.Timeline.AddNotification(
                "未切换项目：未作出信任决定，已保留当前会话。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Startup.HideStartupOverlay();
            (DataContext as MainViewModel)?.Timeline.AddNotification(
                $"未切换项目：{ex.GetBaseException().Message}");
        }
        finally
        {
            _switching = false;
        }
    }

    /// <summary>“打开其他文件夹…”：系统文件夹选择器 → 与最近项目同一切换路径。</summary>
    private async Task OpenProjectAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "打开项目文件夹",
            AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path is not null)
        {
            await SwitchProjectAsync(path);
        }
    }

    /// <summary>自测入口：与侧栏项目 Flyout“最近项目”同一路径。</summary>
    internal Task SwitchProjectForTestingAsync(string path) => SwitchProjectAsync(path);

    /// <summary>自测观察口：启动解析/项目切换后的生效选项。</summary>
    internal AppOptions OptionsForTesting => _options;

    /// <summary>按宿主当前会话重建视图模型：历史回放、草稿恢复、审批弹窗与通知接线。</summary>
    private void AttachRealSession(bool preservePage = false, bool deferHistory = false)
    {
        // 会话成功打开/重启/切换后，此前的启动失败记录已过时。
        _lastStartupFailure = null;
        var host = _host!;
        // Read the current page at attachment time, so navigation during maintenance wins.
        var page = preservePage ? _vm?.CurrentPage ?? AppPage.Chat : InitialSessionPage(_options);
        var current = host.Current.Session;
        StartLabmenClient();
        StartSurfaceClient();
        var header = new ConversationHeaderViewModel(current.Id, current.Name, host.ProjectPath, RenameSessionAsync);
        AttachSession(host.Chat, header, new RealPromptSteering(host), page);
        // 启动落点只用一次；跟随成员或新建窗口不应继承。激活请求仍由 BootstrapRealAsync 定位。
        if (_options.StartTopology || _options.ActivationPayload is not null)
            _options = _options with { StartTopology = false, ActivationPayload = null };
        Core.Diagnostics.StartupProbe.Mark("session.viewmodel", "main view model attached");
        var vm = (MainViewModel)DataContext!;
        if (deferHistory) vm.Timeline.BeginHistoryLoad();
        else vm.Timeline.LoadLiveHistory(host.CurrentTranscriptSnapshot());
        Core.Diagnostics.StartupProbe.Mark("session.history", "timeline history replayed");
        if (host.Diagnostic is { } diagnostic)
        {
            vm.Timeline.AddNotification(diagnostic);
        }

        if (host.Chat.LastOutcome == SessionOutcome.Interrupted)
        {
            vm.Timeline.AddNotification("上次运行被中断（进程退出或已停止）；不会自动重发，可继续提出新要求。");
        }

        // 草稿按会话隔离恢复（M4；desktop.db drafts 表）。
        vm.Input.DraftText = host.LoadDraft() ?? string.Empty;
        // 每个窗口拥有自己的输入视图；已提交内容由共享会话同步。
        Drafts.WireDraftPersistence(vm);

        _dialogHost!.Attach(host.Chat);
        if (!ReferenceEquals(_resyncWiredChat, host.Current.Chat))
        {
            if (_resyncWiredChat is not null && _resyncHandler is not null)
                _resyncWiredChat.Resynced -= _resyncHandler;
            var chatRef = host.Current.Chat;
            var hostRef = host;
            var vmRef = vm;
            _resyncHandler = _ => Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !ReferenceEquals(_host, hostRef) || !ReferenceEquals(_vm, vmRef)) return;
                vmRef.Timeline.LoadLiveHistory(hostRef.CurrentTranscriptSnapshot());
                RefreshConversationName();
            });
            chatRef.Resynced += _resyncHandler;
            _resyncWiredChat = chatRef;
        }
        if (!ReferenceEquals(_extensionUiWiredSession, host.Chat))
        {
            // 换会话/重建：先解除旧接线，避免旧时间线与输入框继续接收扩展事件。
            _extensionUiWiring?.Dispose();
            _extensionUiWiring = SessionUiWiring.AttachExtensionUi(host.Chat, vm.Timeline, vm.Input, vm.StatusBar,
                title => Title = $"FuFuCode — {title}");
            _extensionUiWiredSession = host.Chat;
        }

        vm.Commands.Attach(new CommandCatalog(host.Current.Coordinator), FillCommand);
        Core.Diagnostics.StartupProbe.Mark("session.attach.end", "dialogs and commands wired");
    }

    /// <summary>
    /// 安全重启当前会话（H3）：同一 session id 关旧开新，历史恢复、草稿保留、
    /// 扩展目录与 UI/审批/扩展请求接线整体重建。守卫（回合中/待决请求）在 VM 层完成；
    /// 失败记录 LastStartupFailure，旧进程已释放时启动遮罩会显示错误。
    /// </summary>
    private async Task RestartSessionAsync(CancellationToken cancellationToken)
    {
        var testOp = RestartOperationForTesting;
        if (_restarting || _closed || (_host is null && testOp is null))
        {
            return;
        }

        _restarting = true;
        // 重启前把输入框草稿显式落盘：AttachRealSession 恢复草稿读的是持久层，
        // 600ms 防抖可能尚未触发（H3 复审 #2）。
        if (DataContext is MainViewModel preVm && _host is { HasLiveSession: true } liveHost)
        {
            liveHost.SaveDraft(preVm.Input.ComposePrompt());
        }
        // 重启的独占条件由共享会话池检查，不能顺带关闭其他窗口。
        try
        {
            Startup.ShowStartup("正在安全重启会话…", inProgress: true);
            await ProjectTrustFlow.RunAsync(
                async () =>
                {
                    if (testOp is not null)
                    {
                        await testOp(cancellationToken);
                    }
                    else
                    {
                        await _host!.RestartCurrentAsync(_bootstrapCts.Token);
                    }

                    return true;
                },
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));

            if (_closed)
            {
                return;
            }

            if (_host is not null)
            {
                await AttachRealSessionLoadedAsync();
            }

            Startup.HideStartupOverlay();
            ScrollToEnd();
            Startup.StartupRetry = null;
        }
        catch (ProjectTrustDeclinedException)
        {
            // 旧进程已释放、会话实际未恢复：遮罩保持可见并给重试，不得谎称“已保留当前会话”。
            Startup.ShowStartup("未作出信任决定，会话未恢复。", inProgress: false);
            StartupRetryButton.IsVisible = true;
            Startup.StartupRetry = RetryRestartAsync;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 旧进程已释放：保留遮罩 + 重试按钮（RetryRestartAsync 不再重复释放）。
            _lastStartupFailure = ex.GetBaseException().Message;
            Startup.ShowStartup("重启失败：" + _lastStartupFailure, inProgress: false);
            StartupRetryButton.IsVisible = true;
            Startup.StartupRetry = RetryRestartAsync;
            if (DataContext is MainViewModel vm)
            {
                vm.Timeline.AddNotification($"重启会话失败：{_lastStartupFailure}");
            }
        }
        finally
        {
            _restarting = false;
        }
    }

    private Task RetryRestartAsync() => RestartSessionAsync(CancellationToken.None);

    /// <summary>自测入口：安全重启会话。</summary>
    internal Task RestartSessionForTestingAsync() => RestartSessionAsync(CancellationToken.None);

    /// <summary>切换（或新建）会话：先落当前草稿，换会话后整体重建视图模型。</summary>
    private async Task SwitchSessionAsync(string? sessionId)
    {
        if (_switching || _restarting || _host is null || _closed)
        {
            return;
        }

        // Ctrl+K 和团队跟随可命中其他项目，按目标项目重新走信任流程，不能沿用原目录。
        if (sessionId is not null)
        {
            try
            {
                var target = _host.Manager.Metadata.GetSession(sessionId);
                if (target.ProjectId != _host.Current.Session.ProjectId)
                {
                    await SwitchProjectAsync(_host.Manager.Metadata.GetProject(target.ProjectId).Path, sessionId);
                    return;
                }
            }
            catch (Exception error)
            {
                _vm?.Timeline.AddNotification("无法定位目标对话：" + error.GetBaseException().Message);
                return;
            }
        }
        var previousSessionId = _host.Current.Session.Id;

        _switching = true;
        NavigationProgress.IsVisible = true;
        try
        {
            if (!await ConfirmLeaveSettingsAsync()) return;
            if (DataContext is MainViewModel previous)
            {
                _host.SaveDraft(previous.Input.ComposePrompt());
            }

            // 同上：先停防抖，避免旧 vm 的 Tick 在切换间隙把旧草稿写进新会话。
            Drafts.Debounce?.Stop();
            // 保留原工作台，用顶栏加载线反馈，并先让出一帧，不能隐藏动画后同步解析历史。
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await ProjectTrustFlow.RunAsync<bool>(
                async () =>
                {
                    if (sessionId is null)
                    {
                        await _host!.NewSessionAsync(cancellationToken: _bootstrapCts.Token);
                    }
                    else
                    {
                        await _host!.SwitchToAsync(sessionId, _bootstrapCts.Token);
                    }

                    return true;
                },
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));

            // 只更新本窗口的发现索引，其他窗口与旧回合均不受影响。
            Integration.SessionWindowRegistry.TryUnregisterOwner(previousSessionId, this);
            Integration.SessionWindowRegistry.RegisterOwner(_host.Current.Session.Id, _host, this);
            await AttachRealSessionLoadedAsync();
            Startup.HideStartupOverlay();
            ScrollToEnd();
            Integration.SessionChangeBus.Publish(this);
        }
        catch (ProjectTrustDeclinedException)
        {
            // 信任决定被放弃：旧会话保持可用（RealSessionHost 先开后放），仅提示。
            Startup.HideStartupOverlay();
            if (DataContext is MainViewModel declined)
            {
                declined.Timeline.AddNotification("未作出信任决定，已保留当前会话。");
            }
        }
        catch (Exception ex)
        {
            // 切换失败：旧会话保持可用（RealSessionHost 先开后放），如实报告。
            Startup.HideStartupOverlay();
            if (DataContext is MainViewModel vm)
            {
                vm.Timeline.AddNotification($"切换会话失败：{ex.GetBaseException().Message}");
            }
        }
        finally
        {
            _switching = false;
            NavigationProgress.IsVisible = _navigationPending || _switching;
        }
    }

    private async Task RenameSessionAsync(string name)
    {
        if (_host is null)
        {
            return;
        }

        try
        {
            var targetHost = _host;
            var targetSession = targetHost.Current;
            var id = targetSession.Session.Id;
            await targetSession.RenameAsync(name);
            if (_vm?.Conversation is { } header && header.Id == id)
            {
                header.CurrentName = name;
                RefreshIsland();
            }
            Integration.SessionChangeBus.Publish(this);
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.Timeline.AddNotification($"重命名失败：{ex.GetBaseException().Message}");
            }
        }
    }
}
