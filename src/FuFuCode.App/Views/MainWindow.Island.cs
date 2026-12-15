using System;
using Avalonia.Interactivity;
using FuFuCode.App.Views;

namespace FuFuCode.App;

public partial class MainWindow
{
    private SessionIsland? _island;

    private void BuildSessionIsland() => (_island ??= new SessionIsland(this, IslandHost, IslandOverlay, IslandOverlayHost,
        CaptionBrandFallback, id => _actions.GetCommand(id), IslandState)).Build();

    private void RefreshIsland() => _island?.Refresh();

    private void IslandScrim_Click(object? sender, RoutedEventArgs e) => _island?.Collapse();

    /// <summary>会话岛的内容：从当前会话状态栏汇总。</summary>
    private SessionIslandState IslandState()
    {
        var vm = _vm;
        var running = vm?.StatusBar.IsRunning == true;
        var activity = vm?.StatusBar.ActivityText ?? "空闲";
        var title = vm?.Conversation.Title ?? Core.SessionTitles.NewSession;
        var outcome = vm?.StatusBar.OutcomeText;
        var failed = outcome?.Contains("失败") == true;
        var model = vm?.StatusBar.ModelText;
        var usage = vm?.StatusBar.UsageText;
        var hasQueue = vm?.StatusBar.HasQueue == true;
        return new(title, activity, running, failed, model, usage, hasQueue, vm?.StatusBar.QueueText, outcome,
            vm?.Conversation.ProjectName, Commands.BranchLabel.Replace("Git：", ""), Appearance.TurnStarted, vm?.CurrentBackendId, vm?.CurrentBackendName);
    }
}
