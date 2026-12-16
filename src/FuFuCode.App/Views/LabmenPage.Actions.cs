using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

internal sealed partial class LabmenView
{
    private readonly Border _confirmation = new() { IsVisible = false };
    private sealed record PendingAction(TeamCommand Command, TeamSnapshot Target, string? Selection, string? Origin);
    private PendingAction? _pending;

    // 这里只过滤快照中已知的不可能情形；同项目、空闲、权限和工作区约束始终由宿主在提交时核对。
    private static string? AttachProblem(TeamSnapshot[] teams, string? origin, TeamMember? owner)
    {
        if (string.IsNullOrWhiteSpace(origin)) return "请先打开同项目的普通对话。";
        if (teams.Any(t => t.Members.Any(m => m.Id == origin))) return "当前对话已在团队中，不能重复接入。";
        if (owner is null) return "请先选中要担任操作者的成员。";
        if (owner.ForkKey is not null || owner.Workspace == "fork" || owner.State == "ended" || owner.OperatorId is not null && owner.State == "canceled" || owner.Policy?.AllowAttach == false)
            return "该成员当前不能接入对话，请选择其他操作者。";
        return null;
    }

    private bool CanAttach() => _team is not null && AttachProblem(_snapshots, _origin(), _member) is null;
    private bool CanDelete() => _team is not null;

    private void RefreshTeamActions()
    {
        var reason = AttachProblem(_snapshots, _origin(), _member);
        _toolbar.SetCommandToolTip("LabmenAttach", reason ?? $"把当前普通对话接入为团队成员，由「{_member?.Name}」操作。不会打开其他对话。");
        _toolbar.SetCommandToolTip("LabmenDelete", "删除整个团队而非选中的单个成员。下一步会要求确认。");
        _toolbar.RefreshCommandStates();
        if (_pending is { } pending && !Matches(pending, _snapshots)) CancelConfirmation();
    }

    private Task PrepareAttach()
    {
        var origin = _origin();
        var reason = AttachProblem(_snapshots, origin, _member);
        if (reason is not null || _member is null || _team is null)
        {
            _status.Text = reason ?? "请选择一个团队。";
            return Task.CompletedTask;
        }
        var command = new TeamCommand("attach", _team.Id, MemberId: origin, OtherId: _member.Id);
        return Review(new(command, _team, _member.Id, origin), "确认接入",
            $"将当前普通对话 {origin} 接入为成员，操作者为「{Short(_member.Name)}」({_member.Id})。接入会改变对话的团队归属与权限，不是跟随或切换对话。仅限同项目、空闲且允许接入的对话。");
    }

    private Task PrepareDelete()
    {
        if (_team is null) return Task.CompletedTask;
        return Review(new(new("delete", _team.Id), _team, _member?.Id, _origin()), "确认删除整队",
            $"将永久删除团队日志及调集生成的成员会话（团队共 {_team.Members.Length} 位成员）。原对话与接入的会话保留。请先完成或停止成员，处理待答、审批和发布；此操作无法撤销。");
    }

    private static string Short(string value) => value.Length > 48 ? value[..48].ReplaceLineEndings(" ") + "…" : value.ReplaceLineEndings(" ");

    private Task Review(PendingAction pending, string confirmText, string message)
    {
        if (_busy) { _status.Text = "正在同步，请稍后重试。"; return Task.CompletedTask; }
        _summonCard.IsVisible = false;
        _statsCard.IsVisible = false;
        _pending = pending;
        var cancel = ButtonFor("取消", () => { CancelConfirmation(); return Task.CompletedTask; });
        var confirm = ButtonFor(confirmText, () => ConfirmAsync(pending));
        AutomationProperties.SetAutomationId(confirm, "labmen-confirm-" + pending.Command.Action);
        var tone = pending.Command.Action == "delete" ? "AppCriticalForeground" : "AppAccentText";
        confirm.Bind(Button.ForegroundProperty, new DynamicResourceExtension(tone));

        var name = $"团队 {pending.Target.Id} · {Short(pending.Target.Goal)}";
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new ScrollViewer { MaxHeight = 160, Content = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap } });
        body.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, Children = { cancel, confirm } });
        var card = new Border { Child = body, BorderThickness = new Thickness(1) };
        card.Classes.Add("labmenFloatingCard");
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(tone));
        _confirmation.Child = card;
        _confirmation.IsVisible = true;
        return Task.CompletedTask;
    }

    private bool Matches(PendingAction pending, TeamSnapshot[] teams)
    {
        if (_team?.Id != pending.Target.Id || _member?.Id != pending.Selection || _origin() != pending.Origin) return false;
        var team = teams.FirstOrDefault(t => t.Id == pending.Target.Id);
        if (team is null || team.Goal != pending.Target.Goal) return false;
        if (pending.Command.Action == "delete")
            return team.Members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal).SetEquals(pending.Target.Members.Select(m => m.Id));
        var owner = team.Members.FirstOrDefault(m => m.Id == pending.Selection);
        var original = pending.Target.Members.FirstOrDefault(m => m.Id == pending.Selection);
        return owner is not null && original is not null && owner.Name == original.Name && owner.Workspace == original.Workspace &&
            AttachProblem(teams, pending.Origin, owner) is null;
    }

    private Task ConfirmAsync(PendingAction pending)
    {
        // 旧按钮、推送重排、换队/换对话和双击都不能让此前的确认授权落到另一个目标。
        if (!ReferenceEquals(_pending, pending)) return Task.CompletedTask;
        CancelConfirmation();
        if (!Matches(pending, _deferred ?? _snapshots))
        {
            _status.Text = "团队或当前对话已变化，请重新选择并确认。";
            return Task.CompletedTask;
        }
        return ExecuteAsync(pending.Command, () =>
        {
            if (pending.Command.Action != "attach" || _requestedTeam is not null || _team?.Id != pending.Target.Id) return;
            _requestedTeam = pending.Target.Id;
            _requestedMember = pending.Origin;
            _requestedOpenInspector = true;
        });
    }

    private void CancelConfirmation()
    {
        _pending = null;
        _confirmation.IsVisible = false;
        _confirmation.Child = null;
    }
}
