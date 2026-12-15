using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.FilePreview;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.WorkspaceFiles;

/// <summary>工作区文件扩展：提供项目目录树、全文搜索、只读多格式预览与 IFilePreviewService。</summary>
public sealed class WorkspaceFilesExtension : IExtension
{
    public IReadOnlyList<Type> Provides => [typeof(IFilePreviewService)];

    public IReadOnlyList<Type> Optional =>
    [
        typeof(IWorkspaceSessionBridge),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
        typeof(UiExtensionRegistry),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var bridge = scope.Get<IWorkspaceSessionBridge>();
        var dock = scope.Get<IWorkspaceDockService>();
        var actions = scope.Get<IAppActionHostService>();
        var uiRegistry = scope.Get<UiExtensionRegistry>();

        if (bridge is not null)
        {
            FilePreviewHostBridge.MarkdownViewFactory = bridge.CreateMarkdownView;
            FilePreviewHostBridge.ImageLightboxOpener = bridge.ShowImageLightbox;
            FilePreviewHostBridge.HostDiagramsAccessor ??= () => bridge.HostDiagrams;
            FilePreviewHostBridge.DiagramRenderer ??= bridge.RenderHostDiagramAsync;
        }
        if (uiRegistry is not null)
            FilePreviewHostBridge.UiRegistryAccessor ??= () => uiRegistry;

        FilesDockPage? activePage = null;
        var pageGate = new Lock();

        IWorkspacePage CreatePage()
        {
            var vm = new WorkspaceFilesViewModel(
                text => bridge?.CopyTextAsync(text) ?? Task.CompletedTask,
                uiRegistry);
            if (!string.IsNullOrWhiteSpace(bridge?.ProjectPath))
                vm.AttachProject(bridge.ProjectPath);
            var view = new WorkspaceFilesView { DataContext = vm };
            var page = new FilesDockPage(view, vm, bridge, p =>
            {
                lock (pageGate)
                {
                    if (ReferenceEquals(activePage, p)) activePage = null;
                }
            });
            lock (pageGate) activePage = page;
            return page;
        }

        scope.AddPage(new ExtensionPage(
            PageId: "files",
            Title: "文件",
            IconKey: "Folder",
            Create: CreatePage,
            DefaultZone: SidebarZone.Left,
            Order: 20,
            ShortTitle: "文"));

        scope.Provide<IFilePreviewService>(new FilesPreviewService(dock, () =>
        {
            lock (pageGate) return activePage;
        }));

        if (actions is not null && dock is not null)
        {
            var reg = actions.RegisterAction(
                id: "files",
                title: "文件",
                group: "工作区",
                shortcut: "",
                description: "打开或切换项目文件树与只读预览面板",
                execute: () =>
                {
                    if (dock.IsPageOpen("files")) dock.ClosePage("files");
                    else dock.OpenPage("files", SidebarZone.Left);
                    return Task.CompletedTask;
                });
            scope.OnDispose(reg.Dispose);
        }

        return Task.CompletedTask;
    }

    private sealed class FilesDockPage : IWorkspacePage
    {
        private readonly WorkspaceFilesView _view;
        private readonly WorkspaceFilesViewModel _vm;
        private readonly IWorkspaceSessionBridge? _bridge;
        private readonly Action<FilesDockPage> _onDispose;
        private bool _disposed;

        public FilesDockPage(
            WorkspaceFilesView view,
            WorkspaceFilesViewModel vm,
            IWorkspaceSessionBridge? bridge,
            Action<FilesDockPage> onDispose)
        {
            _view = view;
            _vm = vm;
            _bridge = bridge;
            _onDispose = onDispose;
            if (_bridge is not null)
                _bridge.ContextChanged += OnContextChanged;
        }

        public string PageId => "files";
        public Control View => _view;
        public WorkspaceFilesViewModel ViewModel => _vm;
        public bool IsVisible { get; private set; } = true;
        public event EventHandler? StateChanged { add { } remove { } }
        public void Show() => IsVisible = true;
        public void Hide() => IsVisible = false;

        public void SetProject(string? projectPath, bool useMock)
        {
            if (_disposed || string.IsNullOrWhiteSpace(projectPath)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) _vm.AttachProject(projectPath);
            });
        }

        private void OnContextChanged()
        {
            if (_disposed || _bridge is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && !string.IsNullOrWhiteSpace(_bridge.ProjectPath))
                    _vm.AttachProject(_bridge.ProjectPath);
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_bridge is not null)
                _bridge.ContextChanged -= OnContextChanged;
            _onDispose(this);
            _vm.Dispose();
        }
    }

    private sealed class FilesPreviewService(
        IWorkspaceDockService? dock,
        Func<FilesDockPage?> getPage) : IFilePreviewService
    {
        public bool OpenFilePreview(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            dock?.OpenPage("files", SidebarZone.Right);
            var page = getPage();
            if (page is null) return false;
            page.ViewModel.OpenFilePreview(filePath);
            return true;
        }
    }
}
