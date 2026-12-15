using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using FuFuCode.App.Features.BrowserExperience;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.FilePreview;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Infrastructure.Browser;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.DesktopBrowser;

/// <summary>
/// 内置浏览器桌面扩展（当前后端为 Windows WebView2）。
/// 暂不在 Linux / macOS 提供启用，未来接入跨平台 WebView 后端后可直接在此放开。
/// </summary>
public sealed class DesktopBrowserExtension : IExtension
{
    private const string BrowserUsePluginId = "agent.browser-use";

    public IReadOnlyList<Type> Provides => OperatingSystem.IsWindows() ? [typeof(IBrowserHostService)] : [];

    public IReadOnlyList<Type> Optional =>
    [
        typeof(IExtensionHostEnvironment),
        typeof(IWorkspaceSessionBridge),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
        typeof(BrowserSettingsHost),
        typeof(IBrowserBridgeAttachmentService),
        typeof(UiExtensionRegistry),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return Task.CompletedTask;

        var env = scope.Get<IExtensionHostEnvironment>() ?? ExtensionHostEnvironment.Current;
        var bridge = scope.Get<IWorkspaceSessionBridge>();
        var dock = scope.Get<IWorkspaceDockService>();
        var actions = scope.Get<IAppActionHostService>();
        var settingsHost = scope.Get<BrowserSettingsHost>();
        var bridgeAttach = scope.Get<IBrowserBridgeAttachmentService>();
        var uiRegistry = scope.Get<UiExtensionRegistry>();

        var liveViews = new List<BrowserView>();
        var viewGate = new Lock();
        BrowserView? actionTargetOverride = null;
        BrowserBookmarkStore? bookmarks = null;
        BrowserHistoryStore? history = null;
        BrowserDownloadHistory? downloads = null;

        string ResolveDataRoot() => env.IsSelfTestMode
            ? env.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata")
            : env.DataRoot;

        void EnsureStores()
        {
            var root = ResolveDataRoot();
            bookmarks ??= BrowserBookmarkStore.ForRoot(root);
            history ??= BrowserHistoryStore.ForRoot(root);
            if (downloads is not null) return;
            try { downloads = new BrowserDownloadHistory(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                bridge?.NotifyTimeline("下载历史不可用：" + error.Message);
            }
        }

        bool IsBrowserUseEnabled() =>
            bridge?.IsExtensionAvailable(BrowserUsePluginId) == true;

        Task<bool> ApproveAgentActionAsync(BrowserApprovalRequest request, CancellationToken ct)
        {
            if (bridge is null) return Task.FromResult(false);
            var message = $"{request.Action} → {request.Host}\n{request.Address}\n\n允许本次操作？";
            return bridge.ConfirmActionAsync("智能体浏览器动作确认", message, WebView2BrowserUseBridge.ApprovalTimeout, ct);
        }

        void ApplySettingsToView(BrowserView view, BrowserSettings raw)
        {
            var agentAllowed = IsBrowserUseEnabled();
            var normalized = raw.Normalize();
            var effective = agentAllowed ? normalized : normalized with { BrowserUseEnabled = false };
            view.ViewModel.ApplyShowFullUrl(effective.ShowFullUrl);
            view.ApplyAgentControl(effective, settingsHost?.Store, settingsHost?.ViewModel);
            view.SetAgentApprovalHandler(agentAllowed ? ApproveAgentActionAsync : null);
        }

        void OnSettingsChanged(BrowserSettings next)
        {
            BrowserView[] snapshot;
            lock (viewGate) snapshot = [.. liveViews];
            if (snapshot.Length == 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var view in snapshot)
                    ApplySettingsToView(view, next);
            });
        }

        if (settingsHost is not null)
        {
            settingsHost.ViewModel.Changed += OnSettingsChanged;
            scope.OnDispose(() => settingsHost.ViewModel.Changed -= OnSettingsChanged);
        }

        BrowserView? ResolvePrimaryView()
        {
            lock (viewGate)
            {
                return liveViews.FirstOrDefault(v => v.IsEffectivelyVisible) ?? liveViews.FirstOrDefault();
            }
        }

        var browserActionIds = BrowserSurfaceActions.Catalog.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);

        BrowserView CreateBrowserView()
        {
            EnsureStores();
            var view = new BrowserView(bookmarks, history, downloads);
            view.NativeShortcutHandler = (virtualKey, modifiers) =>
            {
                if (actions is null) return false;
                return actions.TryRouteScopedNativeShortcut("Browser", virtualKey, modifiers, browserActionIds, actionId =>
                {
                    var prior = actionTargetOverride;
                    actionTargetOverride = view;
                    try { BrowserSurfaceActions.TryExecute(view, actionId); }
                    finally { actionTargetOverride = prior; }
                });
            };
            view.ChatReferenceRequested += (_, reference) =>
            {
                if (bridge is not null)
                    _ = bridge.InsertChatReferenceAsync(reference.Text, reference.ImagePath);
            };
            view.ViewModel.FullViewChanged += (_, full) => dock?.SetFullView("browser", full);
            var currentSettings = settingsHost?.ViewModel.CurrentSettings ?? BrowserSettings.Default;
            ApplySettingsToView(view, currentSettings);
            lock (viewGate) liveViews.Add(view);
            return view;
        }

        void UnregisterView(BrowserView view)
        {
            lock (viewGate) liveViews.Remove(view);
        }

        scope.AddPage(new ExtensionPage(
            PageId: "browser",
            Title: "浏览器",
            IconKey: "Globe",
            Create: () => new BrowserDockPage(CreateBrowserView(), UnregisterView),
            DefaultZone: SidebarZone.Right,
            Order: 40,
            ShortTitle: "网"));

        // 暴露 IBrowserHostService 供宿主链接点击与产物预览调用。
        scope.Provide<IBrowserHostService>(new DesktopBrowserHostService(dock, ResolvePrimaryView));

        // 挂载 WebView2BrowserUseBridge 供 agent.browser-use 扩展使用。
        if (bridgeAttach is not null)
        {
            var webViewBridge = new WebView2BrowserUseBridge(ResolvePrimaryView, () =>
            {
                var settings = settingsHost?.Store?.Current ?? BrowserSettings.Default;
                return new BrowserSettingsGate(IsBrowserUseEnabled() && settings.BrowserUseEnabled, settings.EnableFullCdpAccess);
            })
            {
                ApprovalHandler = ApproveAgentActionAsync,
            };
            var attached = bridgeAttach.AttachBrowserBridge(webViewBridge);
            scope.OnDispose(attached.Dispose);
        }

        // 注册 HTML 文件预览器到 UiExtensionRegistry（供文件扩展预览 .html/.htm）。
        if (uiRegistry is not null)
        {
            var htmlPreviewReg = uiRegistry.AddFilePreview(new HtmlBrowserPreviewPlugin(CreateBrowserView, UnregisterView));
            scope.OnDispose(htmlPreviewReg.Dispose);
        }

        // 注册浏览器命令面板动作。
        if (actions is not null)
        {
            foreach (var entry in BrowserSurfaceActions.Catalog)
            {
                var actionId = entry.Id;
                var reg = actions.RegisterAction(
                    id: actionId,
                    title: entry.Title,
                    group: "浏览器",
                    shortcut: entry.DefaultGesture,
                    description: entry.Description,
                    execute: () =>
                    {
                        var target = actionTargetOverride ?? ResolvePrimaryView();
                        BrowserSurfaceActions.TryExecute(target, actionId);
                        return Task.CompletedTask;
                    },
                    disabledReason: () => BrowserSurfaceActions.GetDisabledReason(actionTargetOverride ?? ResolvePrimaryView(), actionId));
                scope.OnDispose(reg.Dispose);
            }
        }

        return Task.CompletedTask;
    }

    private sealed class BrowserDockPage(BrowserView view, Action<BrowserView> onDispose) : IWorkspacePage
    {
        private bool _disposed;
        public string PageId => "browser";
        public Control View => view;
        public bool IsVisible { get; private set; } = true;
        public event EventHandler? StateChanged { add { } remove { } }
        public void Show() => IsVisible = true;
        public void Hide() => IsVisible = false;
        public void SetProject(string? projectPath, bool useMock) { }
        public void SetOccluded(bool occluded) => view.SetOccluded(occluded);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            onDispose(view);
            view.Dispose();
        }
    }

    private sealed class DesktopBrowserHostService(
        IWorkspaceDockService? dock,
        Func<BrowserView?> resolveView) : IBrowserHostService
    {
        public bool IsSupported => OperatingSystem.IsWindows();

        public bool OpenUrl(string url)
        {
            if (!IsSupported || string.IsNullOrWhiteSpace(url)) return false;
            try
            {
                dock?.OpenPage("browser", SidebarZone.Right);
                var view = resolveView();
                if (view is null) return false;
                view.ViewModel.AddressText = url;
                if (view.ViewModel.NavigateCommand.CanExecute(null))
                    view.ViewModel.NavigateCommand.Execute(null);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool TryPreviewFile(string path)
        {
            if (!IsSupported || string.IsNullOrWhiteSpace(path)) return false;
            var view = resolveView();
            if (view is null) return false;
            view.ViewModel.PreviewFile(path);
            return true;
        }
    }

    private sealed class HtmlBrowserPreviewPlugin(
        Func<BrowserView> createView,
        Action<BrowserView> releaseView) : IFilePreviewPlugin
    {
        private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase) { "html", "htm" };

        public FilePreviewPluginDescriptor Descriptor { get; } = new(
            Id: "browser.html-preview",
            DisplayName: "HTML 内置浏览器预览",
            MediaKind: FilePreviewPluginMediaKind.Document,
            Extensions: HtmlExtensions,
            IsInstalled: true,
            IsEnabled: true);

        public FilePreviewKind Kind => FilePreviewKind.Text;

        public bool CanHandle(FilePreviewRequest request) =>
            OperatingSystem.IsWindows() &&
            HtmlExtensions.Contains(Path.GetExtension(request.Path).TrimStart('.'));

        public bool CanPreview(FilePreviewRequest request) => CanHandle(request);

        public Task<FilePreviewResult> LoadAsync(FilePreviewRequest request, CancellationToken cancellationToken)
        {
            var fullPath = request.FullPath;
            if (!File.Exists(fullPath))
                return Task.FromResult(FilePreviewResult.Failure(fullPath, "文件不存在。"));
            return Task.FromResult(new FilePreviewResult(
                Kind: FilePreviewKind.Text,
                Path: fullPath,
                Size: new FileInfo(fullPath).Length,
                Format: "HTML",
                Encoding: "UTF-8",
                IsTruncated: false,
                Error: null));
        }

        public Control CreateView(FilePreviewResult result)
        {
            var view = createView();
            view.Name = BrowserView.PreviewControlName;
            view.DetachedFromVisualTree += (_, _) =>
            {
                releaseView(view);
                view.Dispose();
            };
            view.ViewModel.PreviewFile(result.Path);
            return view;
        }

        public void Dispose() { }
    }
}
