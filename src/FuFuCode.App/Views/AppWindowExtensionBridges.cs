using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Views;

/// <summary>
/// 将当前主窗口能力通过纯契约接口挂载到进程级 <see cref="AppExtensionHost"/>，
/// 窗口关闭时整体自动解绑，使所有侧栏扩展（files / changes / browser / local-review / sidechat / notifications / sidebar.*）
/// 均以零宿主耦合方式运行。
/// </summary>
internal sealed class AppWindowExtensionBridges : IDisposable
{
    private readonly IMainWindowShell _shell;
    private readonly List<IDisposable> _attachments = [];
    private readonly Dictionary<string, string?> _badges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _badgeGate = new();
    private bool _disposed;

    internal AppExtensionHost.WindowBindings Bindings { get; }
    private readonly WindowSidebarStateProvider _sidebarState;
    private readonly WindowWorkspaceSessionBridge _sessionBridge;
    private readonly WindowNotificationHostService _notificationHost;
    private readonly WindowSessionHostService _sessionHost;

    public AppWindowExtensionBridges(IMainWindowShell shell)
    {
        _shell = shell;
        _sidebarState = new WindowSidebarStateProvider(shell);
        _sessionBridge = new WindowWorkspaceSessionBridge(shell);
        _notificationHost = new WindowNotificationHostService(shell, this);
        _sessionHost = new WindowSessionHostService(shell);
        Bindings = new(_sidebarState, new WindowWorkspaceDockService(this), _sessionBridge,
            _notificationHost, new WindowSideChatHostService(shell), _sessionHost);
    }

    public void AttachTo(AppExtensionHost host)
    {
        Detach();
        _sidebarState.RaiseChanged();
        _sessionHost.RaiseChanged();
        _attachments.Add(host.AttachSidebarStateProvider(_sidebarState));
        _attachments.Add(host.AttachWorkspaceDockService(Bindings.Dock));
        _attachments.Add(host.AttachWorkspaceSessionBridge(_sessionBridge));
        _attachments.Add(host.AttachAppActionHostService(new WindowAppActionHostService(_shell, Bindings)));
        _attachments.Add(host.AttachSideChatHostService(Bindings.SideChat));
        _attachments.Add(host.AttachNotificationHostService(_notificationHost));
        _attachments.Add(host.AttachSessionHostService(_sessionHost));
    }

    public void NotifyContextChanged()
    {
        if (_disposed) return;
        using var scope = Bindings.Enter();
        _sessionBridge.RaiseContextChanged();
        _sidebarState.RaiseChanged();
        _sessionHost.RaiseChanged();
    }

    public void NotifyTurnSettled()
    {
        if (_disposed) return;
        using var scope = Bindings.Enter();
        _sessionBridge.RaiseTurnSettled();
        _sidebarState.RaiseChanged(settled: true);
        _sessionHost.RaiseChanged();
    }

    public void NotifyNotificationsChanged()
    {
        if (_disposed) return;
        using var scope = Bindings.Enter();
        _notificationHost.RaiseChanged();
    }

    public string? GetBadge(string pageId)
    {
        lock (_badgeGate)
            return _badges.TryGetValue(pageId, out var badge) ? badge : null;
    }

    private void SetBadgeCore(string pageId, string? badge)
    {
        lock (_badgeGate)
        {
            if (string.IsNullOrWhiteSpace(badge)) _badges.Remove(pageId);
            else _badges[pageId] = badge;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_shell.IsClosed) return;
            foreach (var dock in _shell.FloatingDock.AllDockHosts())
            {
                dock.BadgeText = GetBadge;
                dock.RefreshBadges();
            }
        });
    }

    public void Detach()
    {
        for (var i = _attachments.Count - 1; i >= 0; i--)
        {
            try { _attachments[i].Dispose(); }
            catch { }
        }
        _attachments.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sidebarState.Dispose();
        Detach();
    }

    private static DockZone ToDockZone(SidebarZone zone) => zone switch
    {
        SidebarZone.Left => DockZone.Left,
        SidebarZone.Bottom => DockZone.Bottom,
        _ => DockZone.Right,
    };

    private sealed class WindowWorkspaceDockService(AppWindowExtensionBridges owner) : IWorkspaceDockService
    {
        public void OpenPage(string pageId, SidebarZone? zone = null)
        {
            var target = zone is { } z ? ToDockZone(z) : ToDockZone(owner._shell.WorkbenchPages.TryGetDefaultZone(pageId));
            if (Dispatcher.UIThread.CheckAccess()) owner._shell.OpenDockPage(pageId, target);
            else Dispatcher.UIThread.Post(() => owner._shell.OpenDockPage(pageId, target));
        }

        public void ClosePage(string pageId)
        {
            if (Dispatcher.UIThread.CheckAccess()) owner._shell.CloseDockPage(pageId);
            else Dispatcher.UIThread.Post(() => owner._shell.CloseDockPage(pageId));
        }

        public bool IsPageOpen(string pageId)
        {
            var layout = owner._shell.DockLayout;
            if (layout.FindFloating(pageId) is { Hidden: false } floating && floating.Selected == pageId)
                return true;
            return layout.Find(pageId) is { } zone && !layout.Hidden[zone] &&
                layout.Selected[zone] == pageId && owner._shell.ViewModel?.IsSettingsPage != true;
        }

        public void SetFullView(string pageId, bool full)
        {
            if (Dispatcher.UIThread.CheckAccess()) owner._shell.SetFullView(pageId, full);
            else Dispatcher.UIThread.Post(() => owner._shell.SetFullView(pageId, full));
        }

        public void SetBadge(string pageId, string? badge) => owner.SetBadgeCore(pageId, badge);

        public void NotifyPagesChanged()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (owner._shell.IsClosed) return;
                owner._shell.RenderDockPages();
                owner._shell.Customization?.NotifyPagesChanged();
            });
        }
    }

    private sealed class WindowWorkspaceSessionBridge(IMainWindowShell shell) : IWorkspaceSessionBridge
    {
        public event Action? ContextChanged;
        public event Action? TurnSettled;

        public void RaiseContextChanged() => ContextChanged?.Invoke();
        public void RaiseTurnSettled() => TurnSettled?.Invoke();

        public string? ProjectPath => shell.Host?.ProjectPath ?? shell.Options.ProjectPath ?? Environment.CurrentDirectory;
        public string? SessionId => shell.Host?.Current.Session.Id;
        public string? ProjectId => shell.Host?.Current.Session.ProjectId;
        public string? CurrentModel => shell.Host?.Chat.CurrentModel;
        public string? BackendName => shell.Host?.Chat is IBackendChatSession b ? b.BackendName : null;
        public bool IsMock => shell.Host is null && shell.Options.Mode == AppSessionMode.Mock;
        public bool IsChatPage => shell.ViewModel?.IsChatPage == true;
        public bool IsSettingsPage => shell.ViewModel?.IsSettingsPage == true;

        public Task<ChangeRangeReport> QueryWorkspaceChangesAsync(CancellationToken ct = default)
        {
            var path = ProjectPath ?? Environment.CurrentDirectory;
            return ChangeRangeQuery.WorkspaceAsync(path, ct);
        }

        public Task<ChangeRangeReport> QuerySessionWritesAsync(CancellationToken ct = default)
        {
            var path = ProjectPath ?? Environment.CurrentDirectory;
            if (shell.Host is not { } host)
                return ChangeRangeQuery.SessionWritesAsync(path, [], [], ct);
            var snap = host.Current.Coordinator.Snapshot;
            return ChangeRangeQuery.SessionWritesAsync(path, snap.Messages, snap.Tools, ct);
        }

        public async Task<string> InsertChatReferenceAsync(string text, string? imagePath = null)
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (shell.ViewModel is not { IsChatPage: true } target)
                    return "网页引用已复制；请先打开目标主聊天会话，再生成引用。";
                var imageMarkdown = string.Empty;
                if (!string.IsNullOrWhiteSpace(imagePath))
                {
                    try { target.Input.AddAttachment(await AttachedFile.LoadAsync(imagePath)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        target.Timeline.AddNotification("标注截图附加失败：" + error.Message);
                    }
                    imageMarkdown = "\n\n![网页标注](" + imagePath.Replace("\\", "/") + ")";
                }
                var applied = target.Input.ApplyExternalText(text + imageMarkdown);
                var message = applied
                    ? "网页内容已插入当前主聊天草稿，尚未发送。"
                    : "当前主聊天已有草稿；网页内容已保存为待恢复文本，未覆盖草稿。";
                target.Timeline.AddNotification(message);
                shell.ChatPage.Input.Focus();
                return message;
            });
        }

        public void NotifyTimeline(string message) =>
            Dispatcher.UIThread.Post(() => shell.ViewModel?.Timeline.AddNotification(message));

        public async Task<bool> ConfirmActionAsync(string title, string message, CancellationToken ct = default)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, shell.BootstrapCts.Token);
            var token = lifetime.Token;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ExtensionUiDialogWindow? window = null;
            using var reg = token.Register(() =>
            {
                completion.TrySetResult(false);
                Dispatcher.UIThread.Post(() => window?.Close());
            });
            Dispatcher.UIThread.Post(() =>
            {
                if (shell.IsClosed || token.IsCancellationRequested) { completion.TrySetResult(false); return; }
                try
                {
                    var payload = System.Text.Json.JsonSerializer.SerializeToElement(new { title, message });
                    var uiRequest = new ExtensionUiRequest(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "confirm",
                        payload, DateTimeOffset.UtcNow, Timeout.InfiniteTimeSpan);
                    window = new ExtensionUiDialogWindow(uiRequest, (_, response) =>
                    {
                        completion.TrySetResult(!token.IsCancellationRequested && response.Confirmed == true);
                        return Task.CompletedTask;
                    });
                    window.Closed += (_, _) => completion.TrySetResult(false);
                    if (shell.Window.IsVisible) window.Show(shell.Window); else window.Show();
                }
                catch (Exception error)
                {
                    shell.ViewModel?.Timeline.AddNotification("确认卡片打开失败：" + error.Message);
                    completion.TrySetResult(false);
                }
            });
            return await completion.Task.ConfigureAwait(false);
        }

        public async Task ShowReadOnlyFileAsync(string path, int line = 1)
        {
            try
            {
                var content = await Task.Run(() =>
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (stream.Length > GitDiffSnapshot.MaximumFileBytes) throw new IOException("文件过大，请使用外部编辑器");
                    var bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                    return System.Text.Encoding.UTF8.GetString(bytes);
                }).ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    if (shell.IsClosed) return;
                    var text = new TextBox
                    {
                        Text = content,
                        IsReadOnly = true,
                        AcceptsReturn = true,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        [!TextBox.FontFamilyProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppMonoFont"),
                    };
                    var start = 0;
                    for (var i = 1; i < line; i++) { var next = content.IndexOf('\n', start); if (next < 0) break; start = next + 1; }
                    var end = content.IndexOf('\n', start);
                    text.CaretIndex = start;
                    text.SelectionStart = start;
                    text.SelectionEnd = end < 0 ? content.Length : end;
                    var viewer = new Window
                    {
                        Title = Path.GetFileName(path) + ":" + line + " · 只读定位",
                        Width = 850,
                        Height = 650,
                        Content = text,
                    };
                    viewer.Opened += (_, _) => text.Focus();
                    viewer.Show(shell.Window);
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                await Dispatcher.UIThread.InvokeAsync(() => shell.ShowTextAsync("无法打开文件", error.Message));
            }
        }

        public async Task<string?> PickSavePathAsync(string title, string suggestedFileName, string? defaultExtension = null,
            string? fileTypeName = null, IReadOnlyList<string>? patterns = null)
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (!shell.Window.StorageProvider.CanSave) return null;
                var options = new FilePickerSaveOptions
                {
                    Title = title,
                    SuggestedFileName = suggestedFileName,
                    DefaultExtension = defaultExtension,
                };
                if (!string.IsNullOrWhiteSpace(fileTypeName) && patterns is { Count: > 0 })
                    options.FileTypeChoices = [new FilePickerFileType(fileTypeName) { Patterns = patterns }];
                var file = await shell.Window.StorageProvider.SaveFilePickerAsync(options);
                return file?.TryGetLocalPath();
            });
        }

        public async Task CopyTextAsync(string text)
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (shell.Window.Clipboard is null) throw new InvalidOperationException("剪贴板不可用");
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(shell.Window.Clipboard, text);
            });
        }

        public void OpenExternal(string pathOrUrl) => MainWindow.OpenExternal(pathOrUrl);

        public bool IsExtensionAvailable(string extensionId) =>
            shell.ExtensionHostState?.IsExtensionAvailable(extensionId) == true;

        public IReadOnlyList<HostDiagramRendererInfo> HostDiagrams =>
            shell.ExtensionHostState?.HostDiagrams ?? [];

        public async Task<HostDiagramRenderResult?> RenderHostDiagramAsync(HostDiagramRenderArgs args, CancellationToken ct = default)
        {
            if (shell.ExtensionHostState is not { } ext) return null;
            return await ext.HostClient.RenderDiagramAsync(args, ct).ConfigureAwait(false);
        }

        public Control CreateMarkdownView(string markdown, string? basePath = null) =>
            new RichMarkdownView { Markdown = markdown, ImageBasePath = basePath };

        public void ShowImageLightbox(Control owner, Control? source, string filePath)
        {
            if (source is Features.FilePreview.ImagePreviewCanvas canvas)
                ImageLightbox.Show(owner, canvas, filePath);
        }
    }

    private sealed class WindowAppActionHostService(IMainWindowShell shell, AppExtensionHost.WindowBindings bindings) : IAppActionHostService
    {
        public IDisposable RegisterAction(
            string id, string title, string group, string shortcut, string description,
            Func<Task> execute, Func<string?>? disabledReason = null, bool hideWhenUnavailable = false)
        {
            void Apply()
            {
                if (shell.IsClosed) return;
                async Task Execute()
                {
                    using var scope = bindings.Enter();
                    await execute();
                }
                string? Reason()
                {
                    using var scope = bindings.Enter();
                    return disabledReason?.Invoke();
                }
                shell.Register(id, title, group, shortcut, description, Execute, disabledReason is null ? null : Reason, hideWhenUnavailable);
            }
            if (Dispatcher.UIThread.CheckAccess()) Apply();
            else Dispatcher.UIThread.Post(Apply);

            return new ActionHandle(() =>
            {
                void Remove()
                {
                    if (!shell.IsClosed) shell.Actions.Unregister(id);
                }
                if (Dispatcher.UIThread.CheckAccess()) Remove();
                else Dispatcher.UIThread.Post(Remove);
            });
        }

        public void RefreshCapabilities() =>
            Dispatcher.UIThread.Post(() => { if (!shell.IsClosed) shell.Actions.RefreshCapabilities(); });

        public bool TryRouteScopedNativeShortcut(
            string scope, uint virtualKey, KeyModifiers modifiers,
            IReadOnlyCollection<string> knownActionIds, Action<string> dispatch) =>
            shell.Shortcuts.TryRouteScopedNativeShortcut(scope, virtualKey, modifiers, knownActionIds, dispatch);

        private sealed class ActionHandle(Action dispose) : IDisposable
        {
            private Action? _dispose = dispose;
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }

    private sealed class WindowSideChatHostService(IMainWindowShell shell) : ISideChatHostService
    {
        public Control CreateSideChatHost() => shell.SideChat.CreateSideChatHost();
        public Task StartSideChatAsync() => shell.SideChat.StartSideChatAsync();
    }

    private sealed class WindowNotificationHostService(IMainWindowShell shell, AppWindowExtensionBridges owner) : INotificationHostService
    {
        public event Action? Changed;
        public void RaiseChanged() => Changed?.Invoke();
        public Control CreateView() => shell.NotificationsView;
        public int UnreadCount => shell.NoticeDelivery.ViewModel?.DeliversToPage == true ? shell.Notifications.UnreadCount : 0;
        public bool DeliversToPage => shell.NoticeDelivery.ViewModel?.DeliversToPage == true;
        public void MarkOpened() => Dispatcher.UIThread.Post(() => shell.Notifications.Open());
        public void SetVisibilityObserver(Func<bool>? isVisible) => shell.NoticeDelivery.PageVisibilityObserver = isVisible is null ? null : () =>
        {
            using var scope = owner.Bindings.Enter();
            return isVisible();
        };
    }

    private sealed class WindowSessionHostService(IMainWindowShell shell) : ISessionHostService
    {
        public event Action? Changed;

        public void RaiseChanged() => Changed?.Invoke();

        public SessionHostSnapshot ReadSnapshot()
        {
            if (shell.Host is not { HasLiveSession: true } host)
                return SessionHostSnapshot.Empty;

            var current = host.Current.Session;
            var project = host.Manager.Metadata.GetProject(current.ProjectId);
            var cards = SessionAttentionCatalog.Load(host.Manager.Layout, host.Manager.Metadata, project.Id, current.Id, project.Id);
            var ordered = SessionAttentionCatalog.OrderForAttention(
                cards.Where(c => (c.Resumable || string.Equals(c.Record.Id, current.Id, StringComparison.Ordinal)) &&
                                 SessionAttention.IsOwnProject(c.Record, project)),
                current.Id);
            var runningIds = new HashSet<string>(StringComparer.Ordinal);
            if (host.Current.Remote.State.Busy || shell.ViewModel?.Input.IsTurnActive == true)
                runningIds.Add(current.Id);
            foreach (var bg in shell.BackgroundHosts)
            {
                if (bg.HasLiveSession && bg.Current.Remote.State.Busy)
                    runningIds.Add(bg.Current.Session.Id);
            }
            var entries = ordered.Select(c => new SessionListEntry(
                c.Record.Id,
                SessionTitles.Display(c.Record),
                c.Project.Path,
                c.Record.LastOpened,
                string.Equals(c.Record.Id, current.Id, StringComparison.Ordinal),
                c.Resumable,
                c.Summary.Count,
                c.Summary.Preview,
                c.Record.ParentSessionId,
                runningIds.Contains(c.Record.Id))).ToArray();
            return new SessionHostSnapshot(project.Path, current.Id, entries);
        }

        public async Task<string?> NewSessionAsync(string? name = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Dispatcher.UIThread.InvokeAsync(() => shell.SwitchSessionAsync(null));
            Changed?.Invoke();
            return shell.Host?.Current.Session.Id;
        }

        public async Task SwitchSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            if (string.Equals(shell.Host?.Current.Session.Id, sessionId, StringComparison.Ordinal))
                return;
            await Dispatcher.UIThread.InvokeAsync(() => shell.SwitchSessionAsync(sessionId));
            Changed?.Invoke();
        }

        public async Task RenameSessionAsync(string sessionId, string newTitle, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            var trimmed = newTitle?.Trim() ?? string.Empty;
            if (trimmed.Length == 0) throw new ArgumentException("会话名称不能为空。", nameof(newTitle));

            if (shell.Host is not { HasLiveSession: true } host)
                throw new InvalidOperationException("当前无活跃会话。");

            if (string.Equals(host.Current.Session.Id, sessionId, StringComparison.Ordinal))
            {
                await Dispatcher.UIThread.InvokeAsync(() => shell.RenameSessionAsync(trimmed));
            }
            else
            {
                await host.Host.RenameSessionAsync(sessionId, trimmed, userSet: true, cancellationToken).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => Integration.SessionChangeBus.Publish(this));
            }
            Changed?.Invoke();
        }

        public async Task ForkCurrentAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Dispatcher.UIThread.InvokeAsync(() => shell.Actions.ExecuteAsync("session.fork"));
            if (!result.Executed)
                throw new InvalidOperationException(result.Reason ?? "当前会话无法分叉。");
            Changed?.Invoke();
        }

        public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            if (shell.Host is not { HasLiveSession: true } host)
                throw new InvalidOperationException("当前无活跃会话。");
            if (string.Equals(host.Current.Session.Id, sessionId, StringComparison.Ordinal))
                throw new InvalidOperationException("不能删除当前正在进行的会话；请先新建或切换到其他会话。");

            await host.ReleaseRetainedAsync(sessionId).ConfigureAwait(false);
            SessionDeletion.Delete(host.Manager.Layout, host.Manager.Metadata, host.ProjectPath, sessionId);
            Dispatcher.UIThread.Post(() => Integration.SessionChangeBus.Publish(this));
            Changed?.Invoke();
        }
    }
}
