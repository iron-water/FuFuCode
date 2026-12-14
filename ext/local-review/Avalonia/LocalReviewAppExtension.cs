using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Features.LocalReview;

namespace FuFuCode.App.Features.LocalReview;

/// <summary>本地审查桌面富视图扩展：将 LocalReviewPageView 注册为可停靠侧栏页。</summary>
public sealed class LocalReviewAppExtension : IExtension
{
    public IReadOnlyList<Type> Optional =>
    [
        typeof(IExtensionHostEnvironment),
        typeof(IWorkspaceSessionBridge),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var env = scope.Get<IExtensionHostEnvironment>() ?? ExtensionHostEnvironment.Current;
        var bridge = scope.Get<IWorkspaceSessionBridge>();
        var dock = scope.Get<IWorkspaceDockService>();
        var actions = scope.Get<IAppActionHostService>();

        scope.AddPage(new ExtensionPage(
            PageId: "local-review",
            Title: "本地审查",
            IconKey: "ShieldCheckmark",
            Create: () => CreatePage(env, bridge),
            DefaultZone: SidebarZone.Right,
            Order: 70,
            ShortTitle: "审"));

        if (actions is not null && dock is not null)
        {
            var actionReg = actions.RegisterAction(
                id: "local-review",
                title: "本地审查",
                group: "工作区",
                shortcut: "",
                description: "打开或切换本地 Git 代码审查面板",
                execute: () =>
                {
                    if (dock.IsPageOpen("local-review")) dock.ClosePage("local-review");
                    else dock.OpenPage("local-review", SidebarZone.Right);
                    return Task.CompletedTask;
                });
            scope.OnDispose(actionReg.Dispose);
        }

        return Task.CompletedTask;
    }

    private static IWorkspacePage CreatePage(IExtensionHostEnvironment env, IWorkspaceSessionBridge? bridge)
    {
        var dataRoot = env.SelfTestDataRoot ?? env.DataRoot;
        var root = Path.Combine(dataRoot, "local-review");
        var executor = bridge is null || bridge.IsMock
            ? null
            : new DesktopReviewExecutor(env, bridge, root);
        var host = bridge is null ? null : new ReviewHost(bridge);
        var vm = new LocalReviewViewModel(root, executor, host)
        {
            ProjectPath = bridge?.ProjectPath ?? Environment.CurrentDirectory,
        };
        var view = new LocalReviewPageView();
        view.Attach(vm);
        return new LocalReviewDockPage(view, vm, bridge);
    }

    private sealed class LocalReviewDockPage : IWorkspacePage
    {
        private readonly LocalReviewPageView _view;
        private readonly LocalReviewViewModel _vm;
        private readonly IWorkspaceSessionBridge? _bridge;
        private bool _disposed;

        public LocalReviewDockPage(LocalReviewPageView view, LocalReviewViewModel vm, IWorkspaceSessionBridge? bridge)
        {
            _view = view;
            _vm = vm;
            _bridge = bridge;
            if (_bridge is not null)
                _bridge.ContextChanged += OnContextChanged;
        }

        public string PageId => "local-review";
        public Control View => _view;
        public bool IsVisible { get; private set; } = true;
        public event EventHandler? StateChanged { add { } remove { } }
        public void Show() => IsVisible = true;
        public void Hide() => IsVisible = false;

        public void SetProject(string? projectPath, bool useMock)
        {
            if (_disposed || string.IsNullOrWhiteSpace(projectPath)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _vm.ProjectPath = projectPath;
                _vm.RefreshExecutorContext();
            });
        }

        private void OnContextChanged()
        {
            if (_disposed || _bridge is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                if (!string.IsNullOrWhiteSpace(_bridge.ProjectPath))
                    _vm.ProjectPath = _bridge.ProjectPath;
                _vm.RefreshExecutorContext();
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_bridge is not null)
                _bridge.ContextChanged -= OnContextChanged;
            _view.Detach();
        }
    }

    private sealed class DesktopReviewExecutor(
        IExtensionHostEnvironment env,
        IWorkspaceSessionBridge bridge,
        string root) : ILocalReviewExecutor
    {
        public string Model => !string.IsNullOrWhiteSpace(bridge.BackendName)
            ? bridge.BackendName + " · " + (bridge.CurrentModel ?? "尚未选择模型")
            : "尚未选择模型";

        public async Task<LocalReviewRunResult> ReviewAsync(
            LocalReviewScopeResolution scope, CancellationToken cancellationToken = default)
        {
            var model = bridge.CurrentModel;
            var projectPath = bridge.ProjectPath;
            var projectId = bridge.ProjectId;
            if (bridge.IsMock || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(projectId))
                return Failure(scope, "请先连接真实会话并选择模型；审查不会自动选择模型。");
            if (!string.Equals(AppDataLayout.NormalizeProjectPath(scope.ProjectPath), projectPath, StringComparison.OrdinalIgnoreCase))
                return Failure(scope, "审查目录与当前项目不同，请先打开该项目。");

            var layout = new AppDataLayout(env.SelfTestDataRoot ?? env.DataRoot);
            var owner = new FumoReviewExecutionOwner(layout, projectPath, env.StartHostForTesting);
            var executor = new LocalReviewHarnessExecutor(root, projectId, model, owner: owner);
            return await executor.ReviewAsync(scope, cancellationToken).ConfigureAwait(false);
        }

        private LocalReviewRunResult Failure(LocalReviewScopeResolution scope, string error) =>
            new(scope, null, LocalReviewRunStatus.Failed, [], [], Model, null, error, false, DateTimeOffset.UtcNow);
    }

    private sealed class ReviewHost(IWorkspaceSessionBridge bridge) : ILocalReviewHostRequests
    {
        public void OpenWorktree(string path) => bridge.OpenExternal(path);
        public void JumpToLocation(string path, int line) =>
            Dispatcher.UIThread.Post(() => _ = bridge.ShowReadOnlyFileAsync(path, line));
        public Task<string?> PickExportPathAsync(string name) =>
            bridge.PickSavePathAsync("导出本地审查", name);
        public Task CopyToClipboardAsync(string text) => bridge.CopyTextAsync(text);
    }
}
