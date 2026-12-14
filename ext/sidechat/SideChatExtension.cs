using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SideChat;

/// <summary>侧聊扩展：将侧边临时会话承载为可停靠侧栏页。</summary>
public sealed class SideChatExtension : IExtension
{
    public IReadOnlyList<Type> Optional =>
    [
        typeof(ISideChatHostService),
        typeof(IWorkspaceDockService),
        typeof(IAppActionHostService),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var sideChat = scope.Get<ISideChatHostService>();
        var dock = scope.Get<IWorkspaceDockService>();
        var actions = scope.Get<IAppActionHostService>();

        if (sideChat is not null)
        {
            scope.AddPage(new ExtensionPage(
                PageId: "sidechat",
                Title: "侧聊",
                IconKey: "Chat",
                Create: () => new ControlWorkspacePage("sidechat", sideChat.CreateSideChatHost()),
                DefaultZone: SidebarZone.Right,
                Order: 50,
                ShortTitle: "聊"));

            if (actions is not null)
            {
                var reg = actions.RegisterAction(
                    id: "session.side",
                    title: "新建侧聊",
                    group: "会话",
                    shortcut: "",
                    description: "在右侧栏开启一条独立临时侧聊",
                    execute: async () =>
                    {
                        dock?.OpenPage("sidechat", SidebarZone.Right);
                        await sideChat.StartSideChatAsync();
                    });
                scope.OnDispose(reg.Dispose);
            }
        }

        return Task.CompletedTask;
    }
}
