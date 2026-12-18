using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

public partial class MainWindow
{
    private const string LabmenCommandBarKey = "labmen:command-bar:v1";
    private RemoteTeamClient? _teams;
    private Task? _teamWatch;
    private TeamSnapshot[]? _teamSnapshots;
    private LabmenView? _labmen;
    private LabmenCommandBarSettings? _labmenCommandBar;
    private (string? Session, Task? Applied) _conversationHook;

    private LabmenCommandBarSettings LabmenCommandBar
    {
        get
        {
            if (_labmenCommandBar is not null) return _labmenCommandBar;
            var layout = Program.SelfTestMode && Program.SelfTestDataRoot is { } root
                ? new AppDataLayout(root)
                : _options.CreateAppDataLayout();
            var settings = LabmenCommandBarSettings.Parse(new DesktopMetadataStore(layout).GetPreference(LabmenCommandBarKey));
            settings.Changed += () =>
            {
                try { new DesktopMetadataStore(layout).SetPreference(LabmenCommandBarKey, settings.Serialize()); }
                catch (Exception error) { Trace.TraceWarning("Labmen command bar: " + error.Message); }
            };
            return _labmenCommandBar = settings;
        }
    }

    private void WireTeamInboxHandlers()
    {
        if (Overlays.Notifications is not { } notifications) return;
        notifications.TeamCommandHandler ??= async (command, token) =>
        {
            await SendTeamCommandAsync(command, token);
            var latest = await SendTeamCommandAsync(new("list"), token);
            AcceptTeams(latest.Teams);
            _labmen?.ReceiveSnapshot(latest.Teams);
        };
        notifications.TeamApprovalHandler ??= async (notice, allow, token) =>
        {
            await ApproveTeamNoticeAsync(notice, allow, token);
            var latest = await SendTeamCommandAsync(new("list"), token);
            AcceptTeams(latest.Teams);
            _labmen?.ReceiveSnapshot(latest.Teams);
        };
    }

    private async Task<TeamResult> SendTeamCommandAsync(TeamCommand command, CancellationToken token)
    {
        if (_host is not { HasLiveSession: true }) throw new InvalidOperationException("请先打开真实对话。");
        if (_teams is null || _teamWatch?.IsCompleted == true) StartLabmenClient();
        return await _teams!.TeamAsync(command, token);
    }

    private async Task ApproveTeamNoticeAsync(TeamNotice notice, bool approve, CancellationToken token)
    {
        if (_host is null) throw new InvalidOperationException("请先打开真实对话。");
        var result = await _host.Host.ApproveAsync(notice.From, notice.Id, approve ? "approve" : "deny", token);
        if (!result.Accepted) throw new InvalidOperationException(result.Message ?? "审批已失效，请刷新收件箱。");
        if (approve && !result.Approved) _vm?.Timeline.AddNotification(result.Message ?? "审批未能生效，操作未执行。");
    }

    private Task OpenSidebarInboxAsync()
    {
        if (CanOpenDockPage("notifications"))
        {
            OpenDockPage("notifications", DockZone.Right);
            Overlays.Notifications.Open();
        }
        return Task.CompletedTask;
    }

    // 一扇窗口只有一条团队连接。普通会话订阅（包括后台保留的订阅）只读，不充当对话挂钩。
    private void StartLabmenClient()
    {
        if (_closed || _host is not { HasLiveSession: true } host) return;
        WireTeamInboxHandlers();
        _teams ??= new RemoteTeamClient(new RemoteSessionOptions(host.Manager.Layout, "app")
        {
            ClientId = host.ClientId + "-labmen",
            StartHost = false,
        });
        if (_teamWatch is null || _teamWatch.IsCompleted)
            _teamWatch = WatchTeamsAsync(_teams, _bootstrapCts.Token);
    }

    private async Task WatchTeamsAsync(RemoteTeamClient client, CancellationToken token)
    {
        try
        {
            await foreach (var frame in client.WatchAsync(token).ConfigureAwait(false))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closed || token.IsCancellationRequested) return;
                    AcceptTeams(frame.Teams);
                    _labmen?.ReceiveSnapshot(frame.Teams);
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Labmen 订阅失败：" + error.Message);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed) _vm?.Timeline.AddNotification("协作收件箱订阅失败，请打开协作拓扑刷新：" + error.Message);
            });
        }
    }

    private void AcceptTeams(TeamSnapshot[] teams)
    {
        var id = CurrentSessionId;
        var wasLocal = SessionModelOnly(_teamSnapshots, id);
        _teamSnapshots = teams;
        if (wasLocal != SessionModelOnly(teams, id)) _vm?.Settings.SyncModelScope();
        WireTeamInboxHandlers();
        Overlays.Notifications.SyncTeamInbox(teams);
    }

    // 首包之前无法排除当前对话是团队成员；宁可只调整本次运行，也不把成员配置泄漏到全局。
    internal static bool SessionModelOnly(TeamSnapshot[]? teams, string? sessionId) =>
        teams is null || teams.Any(team => team.Members.Any(member => member.Id == sessionId));

    // 直接看拓扑或从收件箱通知启动时，不能先短暂挂载起始对话。仍可用「返回对话」打开它。
    internal static AppPage InitialSessionPage(AppOptions options) =>
        options.StartTopology || options.ActivationPayload is { } payload && SessionDeepLink.TryParseInbox(payload, out _, out _)
            ? AppPage.Topology : AppPage.Chat;

    internal static string? VisibleConversation(AppPage? page, bool visible, WindowState state, string? id) =>
        visible && state != WindowState.Minimized && page == AppPage.Chat ? id : null;

    // false 表示保持原挂钩（也可能从未挂过），不是向宿主发送 null。RemoteTeamClient
    // 已负责保存和重连恢复该窗口最后打开的对话；显式隐藏到托盘才撤钩，销毁则释放连接。
    internal static bool TryConversationHookUpdate(AppPage? page, bool visible, WindowState state, string? id, out string? target)
    {
        target = VisibleConversation(page, visible, state, id);
        return target is not null || !visible && state != WindowState.Minimized;
    }

    private string? LiveConversation => _host is { HasLiveSession: true } host && ReferenceEquals(_vm?.Session, host.Chat)
        ? host.Current.Session.Id : null;

    // 启动时预载的会话不代表用户打开过对话。只认本窗最近一次实际展示且已确认的挂钩；
    // 迟到的旧请求完成时也只重读当前意图，不将旧会话重新设为起源。
    internal static string? InteractiveOrigin(string? session, (string? Session, Task? Applied) hook) =>
        session == hook.Session && hook.Applied?.IsCompletedSuccessfully == true ? session : null;

    private async void SyncConversationHook()
    {
        if (_closed || _teams is not { } client) return;
        if (!TryConversationHookUpdate(_vm?.CurrentPage, IsVisible, WindowState, LiveConversation, out var id))
        {
            _labmen?.RefreshTeamActions();
            return;
        }
        try
        {
            var applied = client.SetConversationHookAsync(id, _bootstrapCts.Token);
            _conversationHook = (id, applied);
            if (!applied.IsCompleted) _labmen?.RefreshTeamActions();
            await applied;
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { Trace.TraceWarning("Labmen 对话挂钩更新失败：" + error.Message); }
        finally { if (!_closed) _labmen?.RefreshTeamActions(); }
    }

    private async Task StopLabmenClientAsync()
    {
        if (_teams is not { } client) return;
        _teams = null;
        try
        {
            await client.DisposeAsync();
            if (_teamWatch is not null) await _teamWatch;
        }
        catch (Exception error) { Trace.TraceWarning("Labmen 连接释放失败：" + error.Message); }
    }

    private LabmenView LabmenPage => _labmen ??= new(SendTeamCommandAsync, () => InteractiveOrigin(LiveConversation, _conversationHook), async id =>
    {
        if (id is null) { await Commands.NewChatAsync(); return; }
        if (id != CurrentSessionId) await SwitchSessionAsync(id);
        if (id == CurrentSessionId) await NavigateWorkspaceAsync(AppPage.Chat);
    }, () => NavigateWorkspaceAsync(AppPage.Chat), AcceptTeams, OpenSidebarInboxAsync, LabmenCommandBar);

    internal async Task OpenTeamInboxAsync(string teamId, string memberId)
    {
        await NavigateWorkspaceAsync(AppPage.Topology);
        if (_vm?.CurrentPage == AppPage.Topology) LabmenPage.FocusTeam(teamId, memberId, _teamSnapshots);
    }
}
