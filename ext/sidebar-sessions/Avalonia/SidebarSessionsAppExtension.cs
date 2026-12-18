using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarSessions.Avalonia;

/// <summary>
/// 桌面端会话管理原生页扩展：以 Fluent 视图与渐进显露动效覆写同名 <c>sessions</c> 侧栏面板。
/// </summary>
public sealed class SidebarSessionsAppExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISessionHostService), typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var sessionHost = scope.Get<ISessionHostService>();
        var stateProvider = scope.Get<ISidebarSessionStateProvider>();

        scope.AddPage(new ExtensionPage(
            PageId: "sessions",
            Title: "会话",
            IconKey: "Chat",
            Create: () => new SidebarSessionsView(sessionHost, stateProvider),
            DefaultZone: SidebarZone.Left,
            Order: 5,
            ShortTitle: "会",
            TuiIcon: "☰"));
        return Task.CompletedTask;
    }
}
