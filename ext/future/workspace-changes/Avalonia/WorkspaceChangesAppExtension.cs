using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.WorkspaceChanges;

/// <summary>工作区变更的桌面富视图扩展：覆写无头声明式变更面板，提供分组变更树、逐行语法高亮 Diff 与 IChangesViewerService。</summary>
public sealed class WorkspaceChangesAppExtension : IExtension
{
    public IReadOnlyList<Type> Provides => [typeof(IChangesViewerService)];

    public IReadOnlyList<Type> Optional =>
    [
        typeof(IWorkspaceSessionBridge),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
        typeof(IFilePreviewService),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var bridge = scope.Get<IWorkspaceSessionBridge>();
        var dock = scope.Get<IWorkspaceDockService>();
        var actions = scope.Get<IAppActionHostService>();

        ChangesDockPage? activePage = null;
        var pageGate = new Lock();

        void OpenFile(string fullPath)
        {
            var preview = scope.Get<IFilePreviewService>();
            if (preview is not null && preview.OpenFilePreview(fullPath)) return;
            if (bridge is not null) _ = bridge.ShowReadOnlyFileAsync(fullPath);
        }

        IWorkspacePage CreatePage()
        {
            var vm = new WorkspaceChangesViewModel(text => bridge?.CopyTextAsync(text) ?? Task.CompletedTask);
            var view = new WorkspaceChangesView { DataContext = vm };
            view.OpenFileRequested += OpenFile;
            var page = new ChangesDockPage(view, vm, bridge, p =>
            {
                lock (pageGate)
                {
                    if (ReferenceEquals(activePage, p)) activePage = null;
                }
            });
            page.SyncFromBridge();
            lock (pageGate) activePage = page;
            return page;
        }

        scope.AddPage(new ExtensionPage(
            PageId: "changes",
            Title: "变更",
            IconKey: "Branch",
            Create: CreatePage,
            DefaultZone: SidebarZone.Right,
            Order: 60,
            ShortTitle: "变",
            TuiIcon: "⌗"));

        scope.Provide<IChangesViewerService>(new ChangesViewerService(dock, () =>
        {
            lock (pageGate) return activePage;
        }));

        if (actions is not null && dock is not null)
        {
            var reg = actions.RegisterAction(
                id: "changes",
                title: "变更",
                group: "工作区",
                shortcut: "",
                description: "打开或切换工作区 Git 变更与 Diff 面板",
                execute: () =>
                {
                    if (dock.IsPageOpen("changes")) dock.ClosePage("changes");
                    else dock.OpenPage("changes", SidebarZone.Right);
                    return Task.CompletedTask;
                });
            scope.OnDispose(reg.Dispose);
        }

        return Task.CompletedTask;
    }

    private sealed class ChangesDockPage : IWorkspacePage
    {
        private readonly WorkspaceChangesView _view;
        private readonly WorkspaceChangesViewModel _vm;
        private readonly IWorkspaceSessionBridge? _bridge;
        private readonly Action<ChangesDockPage> _onDispose;
        private bool _disposed;

        public ChangesDockPage(
            WorkspaceChangesView view,
            WorkspaceChangesViewModel vm,
            IWorkspaceSessionBridge? bridge,
            Action<ChangesDockPage> onDispose)
        {
            _view = view;
            _vm = vm;
            _bridge = bridge;
            _onDispose = onDispose;
            if (_bridge is not null)
            {
                _bridge.ContextChanged += OnContextChanged;
                _bridge.TurnSettled += OnTurnSettled;
            }
        }

        public string PageId => "changes";
        public Control View => _view;
        public WorkspaceChangesViewModel ViewModel => _vm;
        public bool IsVisible { get; private set; } = true;
        public event EventHandler? StateChanged { add { } remove { } }
        public void Show() => IsVisible = true;
        public void Hide() => IsVisible = false;

        public void SetProject(string? projectPath, bool useMock)
        {
            if (_disposed) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                if (useMock && !string.IsNullOrWhiteSpace(projectPath))
                {
                    _vm.AttachMock(projectPath);
                    _ = _vm.RefreshChangesAsync();
                }
                else
                {
                    SyncFromBridge();
                }
            });
        }

        public void SyncFromBridge()
        {
            if (_disposed || _bridge is null || string.IsNullOrWhiteSpace(_bridge.ProjectPath)) return;
            if (_bridge.IsMock)
            {
                _vm.AttachMock(_bridge.ProjectPath);
            }
            else
            {
                _vm.AttachContext(_bridge.ProjectPath, _bridge.SessionId,
                    _bridge.QueryWorkspaceChangesAsync, _bridge.QuerySessionWritesAsync);
            }
            _ = _vm.RefreshChangesAsync();
        }

        private void OnContextChanged()
        {
            if (_disposed) return;
            Dispatcher.UIThread.Post(SyncFromBridge);
        }

        private void OnTurnSettled()
        {
            if (_disposed) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) _ = _vm.RefreshChangesAsync();
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_bridge is not null)
            {
                _bridge.ContextChanged -= OnContextChanged;
                _bridge.TurnSettled -= OnTurnSettled;
            }
            _onDispose(this);
            _vm.Dispose();
        }
    }

    private sealed class ChangesViewerService(
        IWorkspaceDockService? dock,
        Func<ChangesDockPage?> getPage) : IChangesViewerService
    {
        public async Task ShowTurnChangesAsync(string? filePath)
        {
            dock?.OpenPage("changes", SidebarZone.Right);
            var page = getPage();
            if (page is null) return;
            await page.ViewModel.SelectPathAsync(filePath);
        }
    }
}
