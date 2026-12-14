using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Notifications;

/// <summary>通知中心停靠侧栏扩展：承载通知中心页并同步未读徽标与快捷键命令。</summary>
public sealed class NotificationsExtension : IExtension
{
    public IReadOnlyList<Type> Optional =>
    [
        typeof(INotificationHostService),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var notifications = scope.Get<INotificationHostService>();
        var dock = scope.Get<IWorkspaceDockService>();
        var actions = scope.Get<IAppActionHostService>();

        if (notifications is null)
            return Task.CompletedTask;

        void SyncBadge()
        {
            if (dock is null) return;
            var count = notifications.UnreadCount;
            var badge = count > 0 ? (count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture)) : null;
            Dispatcher.UIThread.Post(() => dock.SetBadge("notifications", badge));
        }

        notifications.Changed += SyncBadge;
        scope.OnDispose(() =>
        {
            notifications.Changed -= SyncBadge;
            notifications.SetVisibilityObserver(null);
        });

        if (dock is not null)
            notifications.SetVisibilityObserver(() => dock.IsPageOpen("notifications"));

        scope.AddPage(new ExtensionPage(
            PageId: "notifications",
            Title: "通知",
            IconKey: "Alert",
            Create: () => new NotificationDockPage(notifications),
            DefaultZone: SidebarZone.Right,
            Order: 80,
            ShortTitle: "通"));

        if (actions is not null && dock is not null)
        {
            var reg = actions.RegisterAction(
                id: "notifications",
                title: "通知中心",
                group: "工作区",
                shortcut: "",
                description: "打开或关闭通知中心侧栏页",
                execute: () =>
                {
                    if (dock.IsPageOpen("notifications")) dock.ClosePage("notifications");
                    else
                    {
                        dock.OpenPage("notifications", SidebarZone.Right);
                        notifications.MarkOpened();
                    }
                    return Task.CompletedTask;
                });
            scope.OnDispose(reg.Dispose);
        }

        SyncBadge();
        return Task.CompletedTask;
    }

    private sealed class NotificationDockPage(INotificationHostService host) : IWorkspacePage
    {
        private readonly Control _view = host.CreateView();
        public string PageId => "notifications";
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
