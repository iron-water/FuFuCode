using System;
using System.Linq;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Views;

/// <summary>回合结束后的收尾：首轮自动命名会话、定时任务回合结算。</summary>
internal sealed class TurnCompletion(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal string? ActiveScheduledId { get; set; }
    internal async void OnCustomizedTurnSettled(MainViewModel vm)
    {
        if (_shell.IsClosed || !ReferenceEquals(_shell.ViewModel, vm)) return;
        if (ActiveScheduledId is { } id)
        {
            ActiveScheduledId = null;
            try { _shell.Schedules.ActiveScheduleStore?.Update(id, t => t with { State = vm.Session.LastOutcome?.ToString().ToLowerInvariant() ?? "unknown" }); }
            catch (Exception error) { vm.Timeline.AddNotification("计划任务终态保存失败：" + error.Message); }
        }
        if (_shell.Customization is null || !_shell.Customization.Current.AutoReadReplies || vm.Session.LastOutcome != SessionOutcome.Completed) return;
        // 门禁：服务只由已启用的语音朗读扩展提供，未启用时静默跳过。
        if (_shell.ActiveSpeech is not { } speech) return;
        try { await speech.SpeakAsync(Views.MessageActionsView.MessageText(vm.Timeline.Entries.OfType<AssistantMessageViewModel>().LastOrDefault())); }
        catch (Exception error) { vm.Timeline.AddNotification("朗读失败：" + error.Message); }
    }

    /// <summary>
    /// 首轮对话结束后的自动取名：
    /// 用户亲手改过名字则永不覆盖；只尝试一次；宿主取名不可用或失败时退回机械截取首条 prompt。
    /// </summary>
    internal async Task NameSessionAfterFirstTurnAsync(MainViewModel vm)
    {
        if (_shell.Host is not { } host || _shell.IsClosed || !ReferenceEquals(_shell.ViewModel, vm)) return;
        var ct = _shell.BootstrapCts.Token;
        if (ct.IsCancellationRequested) return;
        var metadata = host.Manager.Metadata;
        var id = host.Current.Session.Id;
        var naming = SessionNamingState.Load(metadata, id);
        if (naming.NameUserSet || naming.NameAutoAttempted) return;
        var first = SessionTitles.FirstUserText(host.CurrentTranscript());
        if (string.IsNullOrWhiteSpace(first)) return;
        SessionNamingState.Save(metadata, id, naming with { NameAutoAttempted = true });
        string? name = null;
        if (_shell.Customization?.Current.SessionNaming != "mechanical" &&
            host.Chat is FuFuCode.Core.Hosting.RemoteChatSession { Backend: BackendId.NativeCSharp } remoteChat)
        {
            try
            {
                var reply = await remoteChat.GenerateTitleAsync(first, string.Empty, null, ct);
                name = SessionTitles.SanitizeGenerated(reply);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { name = null; }
        }

        name ??= SessionTitles.Mechanical(first);
        // 等待时窗口、宿主或会话都可能已切换，先确认生命周期再访问元数据。
        if (ct.IsCancellationRequested || _shell.IsClosed || !ReferenceEquals(_shell.Host, host) ||
            !ReferenceEquals(_shell.ViewModel, vm) || host.Current.Session.Id != id) return;
        if (SessionNamingState.Load(metadata, id).NameUserSet) return;

        try
        {
            await host.Current.Remote.RenameAsync(name, userSet: false, ct);
            if (ct.IsCancellationRequested || _shell.IsClosed || !ReferenceEquals(_shell.Host, host)) return;
            vm.Conversation.CurrentName = name;
            SessionChangeBus.Publish(null);
        }
        catch (Exception error)
        {
            // 取名只是显示优化，失败不打扰用户；下一次回合不会再重试。
            _ = error;
        }
    }
}
