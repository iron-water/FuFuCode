using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Integration;

public sealed partial class AppExtensionHost
{
    // 扩展运行时按数据根共享，但面板、通知和动作属于创建它们的窗口。
    // Scope 随构建快照的 Task.Run 传播，不能用“最后打开的窗口”代替动作来源。
    internal sealed record WindowBindings(ISidebarSessionStateProvider Sidebar, IWorkspaceDockService Dock,
        IWorkspaceSessionBridge Session, INotificationHostService Notifications, ISideChatHostService SideChat,
        ISessionHostService SessionHost)
    {
        private static readonly AsyncLocal<WindowBindings?> Scope = new();
        internal static WindowBindings? Current => Scope.Value;
        internal IDisposable Enter()
        {
            var previous = Scope.Value;
            Scope.Value = this;
            return new DetachHandle(() => Scope.Value = previous);
        }
    }

    public IDisposable AttachSidebarStateProvider(ISidebarSessionStateProvider provider) => _sidebarState.Attach(provider);
    public IDisposable AttachWorkspaceDockService(IWorkspaceDockService service) => _dockService.Attach(service);
    public IDisposable AttachWorkspaceSessionBridge(IWorkspaceSessionBridge bridge) => _sessionBridge.Attach(bridge);
    public IDisposable AttachAppActionHostService(IAppActionHostService service) => _actionHost.Attach(service);
    public IDisposable AttachSideChatHostService(ISideChatHostService service) => _sideChatHost.Attach(service);
    public IDisposable AttachNotificationHostService(INotificationHostService service) => _notificationHost.Attach(service);
    public IDisposable AttachSessionHostService(ISessionHostService service) => _sessionHost.Attach(service);

    public ValueTask<string> ExecuteSidebarActionAsync(string actionId, CancellationToken ct = default) =>
        _sidebarState.ExecuteActionAsync(actionId, ct);

    private void SyncAppLocalSidebarPanels()
    {
        var list = new List<SidebarPanelDescriptor>();
        foreach (var (extId, page) in Pages.Entries)
        {
            var shortTitle = !string.IsNullOrWhiteSpace(page.ShortTitle)
                ? page.ShortTitle
                : page.Title.Length > 0 ? page.Title[..1] : page.PageId;
            list.Add(new SidebarPanelDescriptor(
                Id: page.PageId,
                Title: page.Title,
                ShortTitle: shortTitle,
                Icon: string.IsNullOrWhiteSpace(page.TuiIcon) ? "◫" : page.TuiIcon,
                AppIconKey: string.IsNullOrWhiteSpace(page.IconKey) ? "AppsList" : page.IconKey,
                DefaultZone: page.DefaultZone,
                Order: page.Order,
                Source: SidebarPanelSource.LocalExtension,
                ExtensionId: extId));
        }

        foreach (var (extId, panel) in Runtime.Panels.Entries)
        {
            if (!panel.IsSidebarPanel) continue;
            var descriptor = SidebarPanelDescriptor.FromExtensionPanel(extId, panel, SidebarPanelSource.LocalExtension);
            if (!list.Any(existing => string.Equals(existing.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(descriptor);
            }
        }

        Runtime.SidebarPanels.ReplaceLocalPanels(list);
    }

    private static SidebarPanelDescriptor ToSidebarDescriptor(HostSidebarPanelDescriptor remote)
    {
        return new SidebarPanelDescriptor(
            Id: remote.PanelId,
            Title: remote.Title,
            ShortTitle: string.IsNullOrWhiteSpace(remote.ShortTitle)
                ? (remote.Title.Length > 0 ? remote.Title[..1] : remote.PanelId)
                : remote.ShortTitle,
            Icon: string.IsNullOrWhiteSpace(remote.Icon) ? "◫" : remote.Icon,
            AppIconKey: string.IsNullOrWhiteSpace(remote.AppIconKey) ? "AppsList" : remote.AppIconKey,
            DefaultZone: remote.DefaultZone,
            Order: remote.Order,
            Source: SidebarPanelSource.HostExtension,
            ExtensionId: remote.ExtensionId,
            FullscreenCommand: remote.FullscreenCommand,
            Aliases: remote.Aliases ?? []);
    }

    private sealed class BrowserBridgeAttachmentAdapter(AppExtensionHost owner) : IBrowserBridgeAttachmentService
    {
        public IDisposable AttachBrowserBridge(BrowserUseBridge bridge) => owner.AttachBrowserBridge(bridge);
    }

    private sealed class SwitchableSidebarSessionStateProvider : ISidebarSessionStateProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ISidebarSessionStateProvider> _stack = [];

        public event Action? Changed;

        public IDisposable Attach(ISidebarSessionStateProvider provider)
        {
            void Forward() => Changed?.Invoke();
            provider.Changed += Forward;
            lock (_gate) _stack.Add(provider);
            Changed?.Invoke();
            return new DetachHandle(() =>
            {
                provider.Changed -= Forward;
                lock (_gate) _stack.Remove(provider);
                Changed?.Invoke();
            });
        }

        private ISidebarSessionStateProvider? Active()
        {
            lock (_gate)
            {
                if (WindowBindings.Current?.Sidebar is { } owner) return _stack.Contains(owner) ? owner : null;
                return _stack.Count > 0 ? _stack[^1] : null;
            }
        }

        public SidebarSessionSnapshot ReadSnapshot() => Active()?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;

        public ValueTask<string> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default) =>
            Active()?.ExecuteActionAsync(actionId, cancellationToken) ?? ValueTask.FromResult("侧栏所属窗口已关闭。");
    }

    private sealed class SwitchableWorkspaceDockService : IWorkspaceDockService
    {
        private readonly Lock _gate = new();
        private readonly List<IWorkspaceDockService> _stack = [];
        public IDisposable Attach(IWorkspaceDockService service)
        {
            lock (_gate) _stack.Add(service);
            return new DetachHandle(() => { lock (_gate) _stack.Remove(service); });
        }
        private IWorkspaceDockService? Active()
        {
            lock (_gate)
            {
                if (WindowBindings.Current?.Dock is { } owner) return _stack.Contains(owner) ? owner : null;
                return _stack.Count > 0 ? _stack[^1] : null;
            }
        }
        public void OpenPage(string pageId, SidebarZone? zone = null) => Active()?.OpenPage(pageId, zone);
        public void ClosePage(string pageId) => Active()?.ClosePage(pageId);
        public bool IsPageOpen(string pageId) => Active()?.IsPageOpen(pageId) == true;
        public void SetFullView(string pageId, bool full) => Active()?.SetFullView(pageId, full);
        public void SetBadge(string pageId, string? badge) => Active()?.SetBadge(pageId, badge);
        public void NotifyPagesChanged() => Active()?.NotifyPagesChanged();
    }

    private sealed class SwitchableWorkspaceSessionBridge : IWorkspaceSessionBridge
    {
        private readonly Lock _gate = new();
        private readonly List<IWorkspaceSessionBridge> _stack = [];

        public event Action? ContextChanged;
        public event Action? TurnSettled;

        public IDisposable Attach(IWorkspaceSessionBridge bridge)
        {
            void OnContext() => ContextChanged?.Invoke();
            void OnTurn() => TurnSettled?.Invoke();
            bridge.ContextChanged += OnContext;
            bridge.TurnSettled += OnTurn;
            lock (_gate) _stack.Add(bridge);
            ContextChanged?.Invoke();
            return new DetachHandle(() =>
            {
                bridge.ContextChanged -= OnContext;
                bridge.TurnSettled -= OnTurn;
                lock (_gate) _stack.Remove(bridge);
            });
        }

        private IWorkspaceSessionBridge? Active()
        {
            lock (_gate)
            {
                if (WindowBindings.Current?.Session is { } owner) return _stack.Contains(owner) ? owner : null;
                return _stack.Count > 0 ? _stack[^1] : null;
            }
        }

        public string? ProjectPath => Active()?.ProjectPath;
        public string? SessionId => Active()?.SessionId;
        public string? ProjectId => Active()?.ProjectId;
        public string? CurrentModel => Active()?.CurrentModel;
        public string? BackendName => Active()?.BackendName;
        public bool IsMock => Active()?.IsMock ?? true;
        public bool IsChatPage => Active()?.IsChatPage ?? false;
        public bool IsSettingsPage => Active()?.IsSettingsPage ?? false;

        public Task<ChangeRangeReport> QueryWorkspaceChangesAsync(CancellationToken ct = default) =>
            Active()?.QueryWorkspaceChangesAsync(ct) ?? Task.FromResult(new ChangeRangeReport("workspace", "", false, [], "context-unavailable"));
        public Task<ChangeRangeReport> QuerySessionWritesAsync(CancellationToken ct = default) =>
            Active()?.QuerySessionWritesAsync(ct) ?? Task.FromResult(new ChangeRangeReport("session-writes", "", false, [], "context-unavailable"));
        public Task<string> InsertChatReferenceAsync(string text, string? imagePath = null) =>
            Active()?.InsertChatReferenceAsync(text, imagePath) ?? Task.FromResult("主窗口不可用");
        public void NotifyTimeline(string message) => Active()?.NotifyTimeline(message);
        public Task<bool> ConfirmActionAsync(string title, string message, CancellationToken ct = default) =>
            Active()?.ConfirmActionAsync(title, message, ct) ?? Task.FromResult(false);
        public Task ShowReadOnlyFileAsync(string path, int line = 1) =>
            Active()?.ShowReadOnlyFileAsync(path, line) ?? Task.CompletedTask;
        public Task<string?> PickSavePathAsync(string title, string suggestedFileName, string? defaultExtension = null,
            string? fileTypeName = null, IReadOnlyList<string>? patterns = null) =>
            Active()?.PickSavePathAsync(title, suggestedFileName, defaultExtension, fileTypeName, patterns) ?? Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Active()?.CopyTextAsync(text) ?? Task.CompletedTask;
        public void OpenExternal(string pathOrUrl) => Active()?.OpenExternal(pathOrUrl);
        public bool IsExtensionAvailable(string extensionId) => Active()?.IsExtensionAvailable(extensionId) == true;
        public IReadOnlyList<HostDiagramRendererInfo> HostDiagrams => Active()?.HostDiagrams ?? [];
        public Task<HostDiagramRenderResult?> RenderHostDiagramAsync(HostDiagramRenderArgs args, CancellationToken ct = default) =>
            Active()?.RenderHostDiagramAsync(args, ct) ?? Task.FromResult<HostDiagramRenderResult?>(null);
        public Control CreateMarkdownView(string markdown, string? basePath = null) =>
            Active()?.CreateMarkdownView(markdown, basePath) ?? new TextBlock { Text = markdown };
        public void ShowImageLightbox(Control owner, Control? source, string filePath) =>
            Active()?.ShowImageLightbox(owner, source, filePath);
    }

    private sealed class SwitchableAppActionHostService : IAppActionHostService
    {
        private sealed record DeferredAction(
            string Id, string Title, string Group, string Shortcut, string Description,
            Func<Task> Execute, Func<string?>? DisabledReason, bool HideWhenUnavailable)
        {
            private readonly Dictionary<IAppActionHostService, IDisposable> _registrations = new(ReferenceEqualityComparer.Instance);
            public void Bind(IAppActionHostService service) => _registrations.Add(service,
                service.RegisterAction(Id, Title, Group, Shortcut, Description, Execute, DisabledReason, HideWhenUnavailable));
            public void Unbind(IAppActionHostService service)
            {
                if (_registrations.Remove(service, out var registration)) registration.Dispose();
            }
        }

        private readonly Lock _gate = new();
        private readonly List<IAppActionHostService> _stack = [];
        private readonly List<DeferredAction> _deferred = [];

        public IDisposable Attach(IAppActionHostService service)
        {
            lock (_gate)
            {
                _stack.Add(service);
                foreach (var entry in _deferred) entry.Bind(service);
            }
            return new DetachHandle(() =>
            {
                lock (_gate)
                {
                    _stack.Remove(service);
                    foreach (var entry in _deferred) entry.Unbind(service);
                }
            });
        }

        private IAppActionHostService? Active() { lock (_gate) return _stack.Count > 0 ? _stack[^1] : null; }

        public IDisposable RegisterAction(
            string id, string title, string group, string shortcut, string description,
            Func<Task> execute, Func<string?>? disabledReason = null, bool hideWhenUnavailable = false)
        {
            var entry = new DeferredAction(id, title, group, shortcut, description, execute, disabledReason, hideWhenUnavailable);
            lock (_gate)
            {
                _deferred.Add(entry);
                foreach (var service in _stack) entry.Bind(service);
            }
            return new DetachHandle(() =>
            {
                lock (_gate)
                {
                    _deferred.Remove(entry);
                    foreach (var service in _stack) entry.Unbind(service);
                }
            });
        }

        public void RefreshCapabilities()
        {
            lock (_gate) foreach (var service in _stack) service.RefreshCapabilities();
        }

        public bool TryRouteScopedNativeShortcut(
            string scope, uint virtualKey, KeyModifiers modifiers,
            IReadOnlyCollection<string> knownActionIds, Action<string> dispatch) =>
            Active()?.TryRouteScopedNativeShortcut(scope, virtualKey, modifiers, knownActionIds, dispatch) == true;
    }

    private sealed class SwitchableSideChatHostService : ISideChatHostService
    {
        private readonly Lock _gate = new();
        private readonly List<ISideChatHostService> _stack = [];
        public IDisposable Attach(ISideChatHostService service)
        {
            lock (_gate) _stack.Add(service);
            return new DetachHandle(() => { lock (_gate) _stack.Remove(service); });
        }
        private ISideChatHostService? Active()
        {
            lock (_gate)
            {
                if (WindowBindings.Current?.SideChat is { } owner) return _stack.Contains(owner) ? owner : null;
                return _stack.Count > 0 ? _stack[^1] : null;
            }
        }
        public Control CreateSideChatHost() => Active()?.CreateSideChatHost() ?? new Border();
        public Task StartSideChatAsync() => Active()?.StartSideChatAsync() ?? Task.CompletedTask;
    }

    private sealed class SwitchableNotificationHostService : INotificationHostService
    {
        private readonly Lock _gate = new();
        private readonly List<INotificationHostService> _stack = [];
        private Func<bool>? _visibilityObserver;

        public event Action? Changed;

        public IDisposable Attach(INotificationHostService service)
        {
            void Forward() => Changed?.Invoke();
            service.Changed += Forward;
            lock (_gate)
            {
                _stack.Add(service);
                if (_visibilityObserver is not null) service.SetVisibilityObserver(_visibilityObserver);
            }
            Changed?.Invoke();
            return new DetachHandle(() =>
            {
                service.Changed -= Forward;
                lock (_gate) _stack.Remove(service);
            });
        }

        private INotificationHostService? Active()
        {
            lock (_gate)
            {
                if (WindowBindings.Current?.Notifications is { } owner) return _stack.Contains(owner) ? owner : null;
                return _stack.Count > 0 ? _stack[^1] : null;
            }
        }
        public Control CreateView() => Active()?.CreateView() ?? new Border();
        public int UnreadCount => Active()?.UnreadCount ?? 0;
        public bool DeliversToPage => Active()?.DeliversToPage == true;
        public void MarkOpened() => Active()?.MarkOpened();
        public void SetVisibilityObserver(Func<bool>? isVisible)
        {
            lock (_gate)
            {
                _visibilityObserver = isVisible;
                foreach (var s in _stack) s.SetVisibilityObserver(isVisible);
            }
        }
    }

    private sealed class SwitchableSessionHostService : ISessionHostService
    {
        private readonly Lock _gate = new();
        private readonly List<ISessionHostService> _stack = [];

        public event Action? Changed;

        public IDisposable Attach(ISessionHostService service)
        {
            void Forward() => Changed?.Invoke();
            service.Changed += Forward;
            lock (_gate) _stack.Add(service);
            Changed?.Invoke();
            return new DetachHandle(() =>
            {
                service.Changed -= Forward;
                lock (_gate) _stack.Remove(service);
                Changed?.Invoke();
            });
        }

        private ISessionHostService? Active()
        {
            lock (_gate)
            {
                if (WindowBindings.Current?.SessionHost is { } owner) return _stack.Contains(owner) ? owner : null;
                return _stack.Count > 0 ? _stack[^1] : null;
            }
        }

        public SessionHostSnapshot ReadSnapshot() => Active()?.ReadSnapshot() ?? SessionHostSnapshot.Empty;

        public Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default) =>
            Active()?.NewSessionAsync(name, cancellationToken) ?? Task.FromResult<string?>(null);

        public Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Active()?.SwitchSessionAsync(sessionId, cancellationToken) ?? Task.CompletedTask;

        public Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default) =>
            Active()?.RenameSessionAsync(sessionId, newTitle, cancellationToken) ?? Task.CompletedTask;

        public Task ForkCurrentAsync(CancellationToken cancellationToken = default) =>
            Active()?.ForkCurrentAsync(cancellationToken) ?? Task.CompletedTask;

        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Active()?.DeleteSessionAsync(sessionId, cancellationToken) ?? Task.CompletedTask;
    }
}
