using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Notifications;

/// <summary>收件箱与通知共用一个宿主视图、未读计数、可见性观察器和插件开关。</summary>
public sealed class NotificationsExtension : IExtension
{
    private const string Page = "notifications";

    public IReadOnlyList<Type> Optional =>
    [
        typeof(INotificationHostService),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var notifications = scope.Get<INotificationHostService>();
        if (notifications is null) return Task.CompletedTask;

        scope.AddPage(new ExtensionPage(
            PageId: Page,
            Title: "收件箱与通知",
            IconKey: "Alert",
            Create: () => new NotificationDockPage(notifications),
            DefaultZone: SidebarZone.Right,
            Order: 80,
            ShortTitle: "通"));

        var dock = scope.Get<IWorkspaceDockService>();
        if (dock is null) return Task.CompletedTask;

        void SyncBadge()
        {
            var count = notifications.UnreadCount;
            dock.SetBadge(Page, count > 0 ? (count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture)) : null);
        }

        notifications.Changed += SyncBadge;
        scope.OnDispose(() =>
        {
            notifications.Changed -= SyncBadge;
            notifications.SetVisibilityObserver(null);
            dock.SetBadge(Page, null);
        });
        notifications.SetVisibilityObserver(() => dock.IsPageOpen(Page));
        SyncBadge();

        if (scope.Get<IAppActionHostService>() is { } actions)
        {
            Task OpenAsync()
            {
                if (!dock.IsPageOpen(Page)) dock.OpenPage(Page, SidebarZone.Right);
                notifications.MarkOpened();
                return Task.CompletedTask;
            }

            // 保留原 notifications 开关；从收件箱入口跳转时不反向关闭已打开的面板。
            scope.OnDispose(actions.RegisterAction(Page, "收件箱与通知", "工作区", "", "打开或关闭收件箱与通知", () =>
            {
                if (!dock.IsPageOpen(Page)) return OpenAsync();
                dock.ClosePage(Page);
                return Task.CompletedTask;
            }).Dispose);
            scope.OnDispose(actions.RegisterAction("inbox", "打开收件箱", "工作区", "", "查看收件箱与通知", OpenAsync).Dispose);
        }
        return Task.CompletedTask;
    }

    private sealed class NotificationDockPage(INotificationHostService host) : IWorkspacePage
    {
        private readonly Control _view = host.CreateView();
        public string PageId => Page;
        public Control View => _view;
        public bool IsVisible { get; private set; } = true;
        public event EventHandler? StateChanged { add { } remove { } }
        public void Show()
        {
            IsVisible = true;
            host.MarkOpened();
        }
        public void Hide() => IsVisible = false;
        public void SetProject(string? projectPath, bool useMock) { }
        public void Dispose() { }
    }
}
