using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Interactivity;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Views;

namespace FuFuCode.App;

public partial class MainWindow
{
    private SessionIsland? _island;

    private void BuildSessionIsland() => (_island ??= new SessionIsland(
        this,
        IslandHost,
        IslandOverlay,
        IslandOverlayHost,
        CaptionBrandFallback,
        id => _actions.GetCommand(id),
        IslandState,
        IslandActionTiles,
        () => _extensionHost,
        () => Program.SelfTestDataRoot ?? _options.CreateAppDataLayout().Root,
        () => _host?.ProjectPath ?? _options.ProjectPath,
        () =>
        {
            if (CanOpenDockPage("context"))
                Dock.OpenDockPage("context", DockZone.Right);
            else
                _actions.GetCommand("commands")?.Execute(null);
        })).Build();

    private void RefreshIsland() => _island?.Refresh();

    private void IslandScrim_Click(object? sender, RoutedEventArgs e) => _island?.Collapse();

    private IReadOnlyList<SessionIslandTile> IslandActionTiles()
    {
        if (_customization is null || _actions is null) return [];
        var settings = _customization.Current;
        var tiles = new List<SessionIslandTile>();
        foreach (var action in _actions.Actions
            .OrderBy(a => settings.Actions.GetValueOrDefault(a.Id, WorkbenchActionDefaults.Placement(a.Id)).Order))
        {
            var placement = settings.Actions.GetValueOrDefault(action.Id, WorkbenchActionDefaults.Placement(action.Id));
            if (placement.Position != UiActionPosition.SessionIsland) continue;
            if (action.HideWhenUnavailable && action.DisabledReason?.Invoke() is not null) continue;
            tiles.Add(new SessionIslandTile(
                action.Id,
                action.Title,
                WorkbenchActionDefaults.Icon(action.Id),
                _actions.GetCommand(action.Id)));
        }
        return tiles;
    }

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
