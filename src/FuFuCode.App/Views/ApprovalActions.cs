using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;

namespace FuFuCode.App.Views;

/// <summary>审批弹窗宿主与外部激活（通知按钮）带来的审批处理。</summary>
internal sealed class ApprovalActions(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    /// <summary>审批弹窗宿主：记住项目文件夹，“始终允许”规则按项目隔离。</summary>
    internal ExtensionUiDialogHost CreateDialogHost(string projectPath)
    {
        var host = new ExtensionUiDialogHost(_shell.Window) { ProjectPath = projectPath };
        host.AlwaysAllow = request => ApprovalPolicy.IsAlwaysAllowed(request, host.ProjectPath);
        return host;
    }

    /// <summary>
    /// 第二个实例转发来的激活负载：系统通知按钮点按后，由已运行实例完成应答。
    /// 来自激活事件的是后台线程调用，必须切回 UI 线程。
    /// </summary>
    internal void OnExternalActivation()
    {
        if (Dispatcher.UIThread.CheckAccess()) DrainActivationInbox();
        else Dispatcher.UIThread.Post(DrainActivationInbox);
    }

    private async void DrainActivationInbox()
    {
        if (_shell.IsClosed) return;
        foreach (var payload in ActivationInbox.Drain()) await HandleActivationPayloadAsync(payload);
    }

    /// <summary>单实例转发和启动链接共用路由。团队通知只定位收件箱，不切换到成员所在项目。</summary>
    internal async Task HandleActivationPayloadAsync(string payload)
    {
        if (_shell.IsClosed) return;
        try
        {
            if (ApprovalLink.TryParse(payload, out var action)) await HandleApprovalActionAsync(action);
            else if (SessionDeepLink.TryParseInbox(payload, out var team, out var member))
            {
                await _shell.OpenTeamInboxAsync(team, member);
                if (_shell.CanOpenDockPage("notifications"))
                {
                    _shell.OpenDockPage("notifications", DockZone.Right);
                    _shell.Notifications.Open();
                }
            }
            else if (payload == "new-session") await _shell.Actions.ExecuteAsync("session.new");
            else if (payload.StartsWith("resume:", StringComparison.Ordinal) && Guid.TryParse(payload[7..], out _))
            {
                var target = payload[7..];
                if (_shell.CurrentSessionId != target) await _shell.SwitchSessionAsync(target);
                if (_shell.CurrentSessionId == target) await _shell.NavigateWorkspaceAsync(ViewModels.AppPage.Chat);
            }
        }
        catch (Exception error)
        {
            if (!_shell.IsClosed) _shell.ViewModel?.Timeline.AddNotification("打开激活目标失败：" + error.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 处理一次通知按钮的决定：先落到目标会话，再按请求 Id 应答当前挂起的原始请求。
    /// 请求已过期（超时/已应答/会话已换）时什么也不做——绝不凭链接内容伪造一次审批。
    /// </summary>
    internal async Task<bool> HandleApprovalActionAsync(ApprovalAction action)
    {
        if (_shell.IsClosed) return false;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => HandleApprovalActionAsync(action));
        }
        _shell.Tray.ShowFromTray();

        // 目标项目与当前不同：先按项目的信任流程切换；切换失败就保持现状，不越权处理。
        if (!string.IsNullOrWhiteSpace(action.ProjectPath) &&
            (_shell.Host is null || !RealSessionHost.PathEquals(_shell.Host.ProjectPath, action.ProjectPath)))
        {
            try { await _shell.SwitchProjectAsync(action.ProjectPath); }
            catch (Exception) { return false; }
        }
        if (_shell.Host is { } host && !string.Equals(host.Current.Session.Id, action.SessionId, StringComparison.Ordinal))
        {
            await _shell.SwitchSessionAsync(action.SessionId);
        }

        if (_shell.DialogHost is { } main && await main.RespondByIdAsync(action.RequestId, action.Decision)) return true;
        if (_shell.SideChat.DialogHost is { } side && await side.RespondByIdAsync(action.RequestId, action.Decision)) return true;
        return false;
    }
}
