using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App;

internal sealed partial class LabmenView
{
    private readonly Border _inspector = new() { IsVisible = false, Width = 328, ZIndex = 12 };
    private readonly TextBlock _inspectorSymbol = new() { FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _inspectorName = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _inspectorStateBadge = new();
    private readonly TextBlock _inspectorStateText = new() { FontSize = 12 };
    private readonly TextBlock _inspectorMeta = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _inspectorBody = new() { Spacing = 8 };
    private readonly Button _inspectorToggleSubteam;
    private readonly Border _inspectorInboxHint = new() { IsVisible = false };
    private readonly TextBlock _inspectorInboxHintText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button _publishButton;
    private readonly Button _summonConfirm;
    private readonly Button _emptySummonButton;
    private readonly Border _summonCard = new() { IsVisible = false, Width = 420, ZIndex = 15 };
    private readonly Border _statsCard = new() { IsVisible = false, MinWidth = 360, MaxWidth = 540, ZIndex = 15 };
    private readonly StackPanel _statsBody = new() { Spacing = 8 };
    private readonly Border _emptyState = new() { IsVisible = false, ZIndex = 5 };
    private readonly Border _legend = new() { IsVisible = false, ZIndex = 6 };
    private readonly StackPanel _legendRow = new() { Orientation = Orientation.Horizontal, Spacing = 12 };
    private readonly Button _restoreRibbon;

    private void InitializeOverlays()
    {
        // 成员信息块：点击某个 Labman 节点后浮出，不挤压主画布，底部避让右下角缩略图。
        _inspector.Classes.Add("labmenFloatingCard");
        _inspector.HorizontalAlignment = HorizontalAlignment.Right;
        _inspector.VerticalAlignment = VerticalAlignment.Top;
        _inspector.Margin = new Thickness(14, 14, 14, 118);
        AutomationProperties.SetAutomationId(_inspector, "LabmenInspector");

        _inspectorStateBadge.Classes.Add("labmenStateBadge");
        _inspectorStateBadge.Child = _inspectorStateText;
        _inspectorMeta.Classes.Add("caption");
        _inspectorMeta.Classes.Add("tabularNumeric");

        var closeInspector = IconCloseButton("labmen-inspector-close", "关闭成员信息", () => CloseInspector());
        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        AddAt(header, _inspectorSymbol, 0, 0);
        AddAt(header, _inspectorName, 0, 1);
        AddAt(header, _inspectorStateBadge, 0, 2);
        AddAt(header, closeInspector, 0, 3);

        _inspectorInboxHint.Classes.Add("card");
        _inspectorInboxHint.Padding = new Thickness(10, 8);
        _inspectorInboxHint.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppAccent"));
        _inspectorInboxHint.BorderThickness = new Thickness(1);
        var openInboxBtn = ButtonFor("打开侧栏收件箱", OpenInboxAsync);
        openInboxBtn.Classes.Add("subtle");
        openInboxBtn.Margin = default;
        openInboxBtn.HorizontalAlignment = HorizontalAlignment.Left;
        _inspectorInboxHint.Child = new StackPanel
        {
            Spacing = 4,
            Children = { _inspectorInboxHintText, openInboxBtn },
        };

        var composer = Editor(_text,
            CompactActionButton("发送", () => ActAsync("send"), "labmen-member-send"),
            CompactActionButton("插话", () => ActAsync("steer"), "labmen-member-steer"));
        _text.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
            {
                args.Handled = true;
                RunSafe(() => ActAsync("send"));
            }
        };

        var follow = CompactActionButton("跟随", () =>
        {
            CancelConfirmation();
            return _member is null ? Task.CompletedTask : _open(_member.Id);
        }, "labmen-member-follow");
        follow.Classes.Add("accent");
        ToolTip.SetTip(follow, "只打开所选成员的对话，不改变团队成员关系。");

        ToolTip.SetTip(_publishButton, "从所选 fork 工作区发起发布。");
        var stop = CompactActionButton("停止", () => ActAsync("stop"), "labmen-member-stop");

        var actionRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        actionRow.Children.Add(follow);
        actionRow.Children.Add(_publishButton);
        actionRow.Children.Add(_inspectorToggleSubteam);
        actionRow.Children.Add(stop);

        var footer = new StackPanel { Spacing = 8 };
        footer.Children.Add(Hairline());
        footer.Children.Add(composer);
        footer.Children.Add(actionRow);

        var scroll = new ScrollViewer
        {
            MaxHeight = 250,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel { Spacing = 8, Children = { _inspectorInboxHint, _inspectorBody } },
        };
        var inspectorLayout = new StackPanel { Spacing = 10 };
        inspectorLayout.Children.Add(header);
        inspectorLayout.Children.Add(_inspectorMeta);
        inspectorLayout.Children.Add(Hairline());
        inspectorLayout.Children.Add(scroll);
        inspectorLayout.Children.Add(footer);
        _inspector.Child = inspectorLayout;
        _inspector.PointerPressed += (_, e) => e.Handled = true;

        // 调集浮层：点击工具栏「调集」后展开，避免常驻一整行空输入框。
        _summonCard.Classes.Add("labmenFloatingCard");
        _summonCard.HorizontalAlignment = HorizontalAlignment.Left;
        _summonCard.VerticalAlignment = VerticalAlignment.Top;
        _summonCard.Margin = new Thickness(16, 12, 16, 16);
        AutomationProperties.SetAutomationId(_summonCard, "LabmenSummonCard");
        var summonHeader = new Grid { ColumnDefinitions = new("*,Auto") };
        AddAt(summonHeader, new TextBlock { Text = "调集新成员", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, 0, 0);
        AddAt(summonHeader, IconCloseButton("labmen-summon-close", "关闭调集框", () => _summonCard.IsVisible = false), 0, 1);
        _originLabel.FontSize = 12;
        _originLabel.Classes.Add("caption");
        _summonConfirm.Classes.Add("accent");
        _summonConfirm.HorizontalAlignment = HorizontalAlignment.Right;
        _goal.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None)
            {
                args.Handled = true;
                RunSafe(SummonAsync);
            }
        };
        _summonCard.Child = new StackPanel
        {
            Spacing = 10,
            Children = { summonHeader, _originLabel, _goal, _summonConfirm },
        };
        _summonCard.PointerPressed += (_, e) => e.Handled = true;

        // 统计/账单与验收条件浮层：点击工具栏「统计」后展开，不再在底部堆砌三行数字。
        _statsCard.Classes.Add("labmenFloatingCard");
        _statsCard.HorizontalAlignment = HorizontalAlignment.Center;
        _statsCard.VerticalAlignment = VerticalAlignment.Top;
        _statsCard.Margin = new Thickness(16, 12, 16, 16);
        AutomationProperties.SetAutomationId(_statsCard, "LabmenStatsCard");
        var statsHeader = new Grid { ColumnDefinitions = new("*,Auto") };
        AddAt(statsHeader, new TextBlock { Text = "团队统计与验收", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, 0, 0);
        AddAt(statsHeader, IconCloseButton("labmen-stats-close", "关闭统计", () => _statsCard.IsVisible = false), 0, 1);
        _statsCard.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                statsHeader,
                Hairline(),
                new ScrollViewer
                {
                    MaxHeight = 360,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = _statsBody,
                },
            },
        };
        _statsCard.PointerPressed += (_, e) => e.Handled = true;

        // 空状态
        _emptyState.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyState.VerticalAlignment = VerticalAlignment.Center;
        _emptyState.Classes.Add("labmenFloatingCard");
        _emptyState.Padding = new Thickness(28, 22);
        _emptySummonButton.Classes.Add("accent");
        _emptySummonButton.HorizontalAlignment = HorizontalAlignment.Center;
        var emptyIcon = LabmenToolbar.CreateIcon("Branch", 28);
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        emptyIcon.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension("AppTextDim"));
        var emptySub = new TextBlock
        {
            Text = "从顶部工具栏「调集」发起协作，或等待当前会话创建团队。",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300,
            TextAlignment = TextAlignment.Center,
        };
        emptySub.Classes.Add("caption");
        _emptyState.Child = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                emptyIcon,
                new TextBlock { Text = "暂无协作团队", FontSize = 14, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                emptySub,
                _emptySummonButton,
            },
        };

        // 边图例：仅当存在 wait 或 conflict 边时在左下角显示。
        _legend.Classes.Add("labmenFloatingCard");
        _legend.Padding = new Thickness(10, 6);
        _legend.Margin = new Thickness(14, 0, 0, 14);
        _legend.HorizontalAlignment = HorizontalAlignment.Left;
        _legend.VerticalAlignment = VerticalAlignment.Bottom;
        _legend.IsHitTestVisible = false;
        _legend.Child = _legendRow;

        // 确认卡悬浮居中于画布上方，避免顶开画布。
        _confirmation.HorizontalAlignment = HorizontalAlignment.Center;
        _confirmation.VerticalAlignment = VerticalAlignment.Top;
        _confirmation.Margin = new Thickness(16, 12, 16, 16);
        _confirmation.MaxWidth = 520;
        _confirmation.ZIndex = 20;
        _confirmation.PointerPressed += (_, e) => e.Handled = true;

        // 隐藏命令栏后的恢复入口。
        _restoreRibbon.Classes.Add("subtle");
        _restoreRibbon.HorizontalAlignment = HorizontalAlignment.Right;
        _restoreRibbon.VerticalAlignment = VerticalAlignment.Top;
        _restoreRibbon.Margin = new Thickness(0, 10, 12, 0);
        _restoreRibbon.ZIndex = 16;
        _restoreRibbon.IsVisible = false;
        AutomationProperties.SetAutomationId(_restoreRibbon, "LabmenRestoreToolbar");
        ToolTip.SetTip(_restoreRibbon, "恢复拓扑命令栏（Ctrl+F1）");
    }

    private void ToggleSummonPopover(bool? open = null)
    {
        var show = open ?? !_summonCard.IsVisible;
        if (show) _statsCard.IsVisible = false;
        _summonCard.IsVisible = show;
        if (show) _goal.Focus();
    }

    private void ToggleStatsPopover(bool? open = null)
    {
        var show = open ?? !_statsCard.IsVisible;
        if (show && _team is null) return;
        if (show)
        {
            _summonCard.IsVisible = false;
            RenderStats(_team);
        }
        _statsCard.IsVisible = show;
    }

    private void CloseInspector()
    {
        _inspector.IsVisible = false;
        if (_team is not null && _branches.TryGetValue(_team.Id, out var state))
            state.InspectorOpen = false;
    }

    private void RenderStats(TeamSnapshot? team)
    {
        _statsBody.Children.Clear();
        if (team is null) return;
        var b = team.Bill;

        void Section(string title, string value, bool selectable = false)
        {
            var label = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 12 };
            label.Classes.Add("caption");
            Control content = selectable
                ? new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12 }
                : new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            if (!selectable) content.Classes.Add("tabularNumeric");
            _statsBody.Children.Add(new StackPanel { Spacing = 2, Children = { label, content } });
        }

        Section("状态与存活", $"{TeamPresentation.State(team)} · {LifetimeSummary(team)}");
        Section("团队目标", $"{team.Goal}\nID：{team.Id}", selectable: true);
        var assessment = b.CompletionMet switch { true => " · 评估参考：满足", false => " · 评估参考：未满足", _ => "" };
        Section("验收与评估", $"验收条件：{(string.IsNullOrWhiteSpace(team.DoneWhen) ? "未指定" : team.DoneWhen)}{assessment}", selectable: true);
        _statsBody.Children.Add(Hairline());
        Section("结果", $"发布核验 {b.PublishChecks} · 已核验发布 {b.VerifiedPublications} · 发布 {b.Publications} · 导出 {b.Exports} · 发布失败 {b.PublicationFailures}");
        Section("速度", $"运行槽 {team.ActiveSlots} · 耗时 {b.WallSeconds:F1}s · 活跃 {b.ActiveSeconds:F1}s · 并行度 {b.EffectiveParallelism:F2}× · 关键路径 {b.CriticalSeconds:F1}s · 墙钟差 {b.LossSeconds:F1}s · 等待 {b.WaitSeconds:F1}s");
        Section("成本", $"{b.TokenDisplay} tokens" + (b.UnknownTokenMessages > 0 ? $" · 未报告 {b.UnknownTokenMessages} 条" : "") + $" · 消息 {b.Messages}" + (b.TokensPerPublication is { } per ? $" · 每次发布 {per:N0} tokens" : ""));
        Section("摩擦", $"失败 {b.Failures} · 取消 {b.Cancellations} · 冲突 {b.Conflicts} · 死锁 {b.Deadlocks}");
        Section("人工", $"等人 {b.HumanWaitSeconds:F1}s · 提问 {b.Questions} · 人工消息 {b.HumanMessages} · 收件 {b.InboxItems}");
    }

    private void RenderInspector(TeamMember? member)
    {
        _inspectorBody.Children.Clear();
        _inspectorInboxHint.IsVisible = false;
        _inspectorToggleSubteam.IsVisible = false;
        if (member is null || _team is null || _graph is null) return;

        var node = _graph.Nodes.FirstOrDefault(n => n.Member.Id == member.Id);
        var symbol = node?.Symbol ?? "○";
        _inspectorSymbol.Text = symbol;
        _inspectorSymbol.Foreground = StateBrush(member.State);
        _inspectorName.Text = member.Name;
        ToolTip.SetTip(_inspectorName, $"{member.Name} ({member.Id})");
        _inspectorStateText.Text = StateLabel(member.State);
        _inspectorStateBadge.Classes.Set("running", member.State == "running");
        _inspectorStateBadge.Classes.Set("failed", member.State == "failed");
        _inspectorStateBadge.Classes.Set("suspended", member.State == "suspended");

        var metaParts = new List<string> { $"活动：{TeamPresentation.Activity(member)}", member.Workspace, $"{member.TokenDisplay} tokens" };
        if (member.OperatorId is { } opId && _team.Members.FirstOrDefault(m => m.Id == opId) is { } op)
            metaParts.Add($"操作者 {op.Name}");
        _inspectorMeta.Text = string.Join("  ·  ", metaParts);

        var pendingCount = CountPendingForMember(_team, member.Id);
        if (pendingCount > 0)
        {
            _inspectorInboxHintText.Text = $"该成员有 {pendingCount} 条待处理收件（提问 / 审批 / 发布核验）。";
            _inspectorInboxHint.IsVisible = true;
        }

        if (node is { Column: > 0, Descendants: > 0 })
        {
            _inspectorToggleSubteam.Content = node.Collapsed ? $"展开子团队 ({node.Descendants})" : $"收起子团队 ({node.Descendants})";
            _inspectorToggleSubteam.IsVisible = true;
        }

        void AddField(string title, string value, string? resourceColor = null)
        {
            var caption = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 12 };
            caption.Classes.Add("caption");
            var text = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            if (resourceColor is not null)
                text.Bind(SelectableTextBlock.ForegroundProperty, new DynamicResourceExtension(resourceColor));
            _inspectorBody.Children.Add(new StackPanel { Spacing = 2, Children = { caption, text } });
        }

        if (_waitTexts.TryGetValue(member.Id, out var waitText) && !string.IsNullOrWhiteSpace(waitText))
            AddField("等待状态", waitText);
        if (node is { Descendants: > 0 })
            AddField("子团队", SubteamSummary(node), node.AttentionDescendants > 0 ? "AppCriticalForeground" : null);
        if (!string.IsNullOrWhiteSpace(member.OutputWarning))
            AddField("输出提示", member.OutputWarning, "AppCriticalForeground");
        AddField("目标", member.Goal);
        if (!string.IsNullOrWhiteSpace(member.BatchDoneWhen))
            AddField("本批验收", member.BatchDoneWhen);
        if (!string.IsNullOrWhiteSpace(member.Result))
            AddField("结果", member.Result);
    }

    private void UpdateLegend(TeamTopology graph)
    {
        _legendRow.Children.Clear();
        var hasWait = graph.Edges.Any(e => e.Kind == "wait");
        var hasConflict = graph.Edges.Any(e => e.Kind == "conflict");
        if (!hasWait && !hasConflict)
        {
            _legend.IsVisible = false;
            return;
        }
        if (hasWait) _legendRow.Children.Add(LegendItem("┄", WaitEdgeBrush, "等待"));
        if (hasConflict) _legendRow.Children.Add(LegendItem("━", ConflictEdgeBrush, "冲突"));
        _legend.IsVisible = true;
    }

    private static StackPanel LegendItem(string glyph, IBrush brush, string label)
    {
        var text = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        text.Classes.Add("caption");
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { new TextBlock { Text = glyph, Foreground = brush, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center }, text },
        };
    }

    private Button IconCloseButton(string automationId, string name, Action onClick)
    {
        var btn = new Button
        {
            Content = LabmenToolbar.CreateIcon("Dismiss", 11),
            Width = 24,
            Height = 24,
            MinWidth = 24,
            MinHeight = 24,
            Padding = default,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        btn.Classes.Add("subtle");
        btn.Click += (_, _) => onClick();
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, name);
        return btn;
    }

    private Button CompactActionButton(string label, Func<Task> command, string automationId)
    {
        var btn = ButtonFor(label, command);
        btn.Margin = default;
        btn.MinHeight = 28;
        btn.Padding = new Thickness(10, 4);
        AutomationProperties.SetAutomationId(btn, automationId);
        return btn;
    }

    private static Border Hairline()
    {
        var line = new Border { Height = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        line.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AppDividerSubtle"));
        return line;
    }

    private static string StateLabel(string state) => state switch
    {
        "running" => "运行中",
        "suspended" => "等待中",
        "idle" => "空闲",
        "failed" => "失败",
        "ended" => "已结束",
        "canceled" => "已取消",
        _ => state,
    };

    private static IBrush StateBrush(string state) => state switch
    {
        "running" => RunningStateBrush,
        "suspended" => WaitEdgeBrush,
        "failed" => ConflictEdgeBrush,
        _ => NeutralStateBrush,
    };
}
