using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace FuFuCode.App;

internal enum LabmenCommandBarPlacement { Top, Bottom }

/// <summary>拓扑命令栏的停靠位置与显隐状态，沿用旧 Graph 命令栏偏好格式。</summary>
internal sealed class LabmenCommandBarSettings
{
    private LabmenCommandBarPlacement _placement;
    private bool _hidden;

    public event Action? Changed;

    public LabmenCommandBarPlacement Placement
    {
        get => _placement;
        set
        {
            if (_placement == value) return;
            _placement = value;
            Changed?.Invoke();
        }
    }

    public bool IsHidden
    {
        get => _hidden;
        set
        {
            if (_hidden == value) return;
            _hidden = value;
            Changed?.Invoke();
        }
    }

    public string Serialize() =>
        (Placement == LabmenCommandBarPlacement.Bottom ? "bottom" : "top") + (IsHidden ? "-hidden" : "");

    public static LabmenCommandBarSettings Parse(string? value) => new()
    {
        _placement = value?.StartsWith("bottom", StringComparison.Ordinal) == true
            ? LabmenCommandBarPlacement.Bottom
            : LabmenCommandBarPlacement.Top,
        _hidden = value?.EndsWith("-hidden", StringComparison.Ordinal) == true,
    };
}

internal sealed record LabmenCommand(
    string Id,
    string Icon,
    string Label,
    Action Execute,
    Func<bool>? CanExecute = null,
    string? Tooltip = null);

/// <summary>
/// 参照旧 Graph Office 功能区的统一命令栏：按职能分组，底部带组标题，组间发丝竖线。
/// 宽度不足时按优先级从低到高自动折叠为单个下拉按钮；团队选择组最后收缩宽度。
/// </summary>
internal sealed class LabmenToolbar : Border
{
    protected override Type StyleKeyOverride => typeof(Border);

    private sealed record Group(string Id, Border Root, Control Expanded, Button Collapsed, TextBlock Caption, int Priority);
    private sealed record BindingEntry(LabmenCommand Command, Button Button, MenuItem? MenuItem);

    private readonly List<Group> _groups = new();
    private readonly Dictionary<string, BindingEntry> _commands = new(StringComparer.Ordinal);
    private readonly Border _teamGroup;
    private readonly Button _options;
    private readonly TextBlock _zoom;
    private readonly TextBlock _inboxLabel;
    private readonly LabmenCommandBarSettings _settings;
    private bool _arranging;

    internal LabmenToolbar(
        Control teamPicker,
        TextBlock statusLine,
        LabmenCommandBarSettings settings,
        LabmenCommand summon,
        LabmenCommand lifetime,
        LabmenCommand attach,
        LabmenCommand delete,
        LabmenCommand openInbox,
        LabmenCommand backToChat,
        LabmenCommand newChat,
        LabmenCommand zoomOut,
        LabmenCommand zoomIn,
        LabmenCommand fit,
        LabmenCommand refresh,
        LabmenCommand stats,
        LabmenCommand expandAll,
        LabmenCommand collapseAll)
    {
        _settings = settings;
        Classes.Add("labmenRibbon");
        AutomationProperties.SetAutomationId(this, "LabmenToolbar");

        var groups = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // 团队：当前团队选择与一行核心摘要。永不折叠，宽度紧张时最后压缩。
        statusLine.Classes.Add("caption");
        statusLine.Classes.Add("tabularNumeric");
        statusLine.MaxLines = 1;
        statusLine.TextTrimming = TextTrimming.CharacterEllipsis;
        statusLine.VerticalAlignment = VerticalAlignment.Center;
        var teamStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
        teamStack.Children.Add(teamPicker);
        teamStack.Children.Add(statusLine);
        _teamGroup = GroupFrame("LabmenGroupTeam", "团队", teamStack, out _);
        _teamGroup.MaxWidth = 340;
        groups.Children.Add(_teamGroup);

        // 协作：调集成员与团队级操作（存活策略 / 接入 / 删除整队）。
        var summonBtn = Large(summon);
        var lifetimeBtn = Large(lifetime);
        var attachBtn = Small(attach, label: true);
        var deleteBtn = Small(delete, label: true);
        AddGroup(groups, "LabmenGroupCollaborate", "协作", "Add", priority: 4,
            Row(summonBtn, lifetimeBtn, Rows(attachBtn, deleteBtn)),
            (summon, summonBtn), (lifetime, lifetimeBtn), (attach, attachBtn), (delete, deleteBtn));

        // 导航：侧栏收件箱与对话切换。
        var inboxBtn = Large(openInbox);
        _inboxLabel = ((StackPanel)inboxBtn.Content!).Children.OfType<TextBlock>().Single();
        var backBtn = Small(backToChat, label: true);
        var newBtn = Small(newChat, label: true);
        AddGroup(groups, "LabmenGroupNavigate", "导航", "Chat", priority: 3,
            Row(inboxBtn, Rows(backBtn, newBtn)),
            (openInbox, inboxBtn), (backToChat, backBtn), (newChat, newBtn));

        // 视图：缩放、适应画布、刷新与团队统计/账单浮层。
        _zoom = new TextBlock { Text = "100%" };
        _zoom.Classes.Add("labmenReadout");
        AutomationProperties.SetAutomationId(_zoom, "LabmenZoomLevel");
        var zoomOutBtn = Small(zoomOut, label: false);
        var zoomInBtn = Small(zoomIn, label: false);
        var fitBtn = Small(fit, label: true);
        var refreshBtn = Small(refresh, label: true);
        var statsBtn = Large(stats);
        AddGroup(groups, "LabmenGroupView", "视图", "ZoomIn", priority: 2,
            Row(Rows(Row(zoomOutBtn, _zoom, zoomInBtn), Row(fitBtn, refreshBtn)), statsBtn),
            (zoomOut, zoomOutBtn), (zoomIn, zoomInBtn), (fit, fitBtn), (refresh, refreshBtn), (stats, statsBtn));

        // 层级：一键展开或收起全部子团队（窄窗最先折叠）。
        var expandBtn = Small(expandAll, label: true);
        var collapseBtn = Small(collapseAll, label: true);
        AddGroup(groups, "LabmenGroupHierarchy", "层级", "Branch", priority: 1,
            Rows(expandBtn, collapseBtn),
            (expandAll, expandBtn), (collapseAll, collapseBtn));

        _options = new Button
        {
            Content = CreateIcon("More", 16),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Flyout = OptionsMenu(settings),
        };
        _options.Classes.Add("subtle");
        _options.Classes.Add("labmenSmallCommand");
        AutomationProperties.SetAutomationId(_options, "LabmenCommandBarOptions");
        AutomationProperties.SetName(_options, "命令栏选项");
        ToolTip.SetTip(_options, "命令栏位置与显隐（Ctrl+F1）");

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        layout.Children.Add(groups);
        Grid.SetColumn(_options, 1);
        layout.Children.Add(_options);
        Child = layout;

        SizeChanged += (_, _) => ArrangeForWidth(Bounds.Width);
        AttachedToVisualTree += (_, _) =>
        {
            _settings.Changed -= SyncPlacementClass;
            _settings.Changed += SyncPlacementClass;
            SyncPlacementClass();
            RefreshCommandStates();
            ArrangeForWidth(Bounds.Width);
        };
        DetachedFromVisualTree += (_, _) => _settings.Changed -= SyncPlacementClass;
        _settings.Changed += SyncPlacementClass;
        SyncPlacementClass();
    }

    internal static PathIcon CreateIcon(string key, double size = 16)
    {
        var icon = new PathIcon { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        icon.Bind(PathIcon.DataProperty, new DynamicResourceExtension("Icon." + key));
        return icon;
    }

    internal void SetZoom(double scale) =>
        _zoom.Text = Math.Round(scale * 100).ToString(CultureInfo.InvariantCulture) + "%";

    internal void SetInboxPendingCount(int pending)
    {
        _inboxLabel.Text = pending > 0 ? $"收件箱 · {(pending > 99 ? "99+" : pending.ToString(CultureInfo.InvariantCulture))}" : "收件箱";
        var tip = pending > 0 ? $"打开侧栏收件箱与通知（{pending} 项待处理）" : "打开侧栏收件箱与通知";
        SetCommandToolTip("LabmenOpenInbox", tip);
    }

    internal void SetCommandToolTip(string commandId, string? tooltip)
    {
        if (!_commands.TryGetValue(commandId, out var entry)) return;
        ToolTip.SetTip(entry.Button, tooltip ?? entry.Command.Label);
    }

    internal void RefreshCommandStates()
    {
        foreach (var entry in _commands.Values)
        {
            var enabled = entry.Command.CanExecute?.Invoke() ?? true;
            entry.Button.IsEnabled = enabled;
            if (entry.MenuItem is not null) entry.MenuItem.IsEnabled = enabled;
        }
    }

    internal bool IsGroupCollapsed(string groupId) =>
        _groups.FirstOrDefault(g => g.Id == groupId) is { } group && group.Collapsed.IsVisible;

    private void SyncPlacementClass() =>
        Classes.Set("bottom", _settings.Placement == LabmenCommandBarPlacement.Bottom);

    private static MenuFlyout OptionsMenu(LabmenCommandBarSettings settings)
    {
        var menu = new MenuFlyout();
        MenuItem Placement(string title, LabmenCommandBarPlacement placement, string id)
        {
            var item = new MenuItem { Header = title, ToggleType = MenuItemToggleType.Radio, GroupName = "LabmenCommandBarPlacement" };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += (_, _) => { settings.Placement = placement; settings.IsHidden = false; };
            return item;
        }

        var top = Placement("位于顶部", LabmenCommandBarPlacement.Top, "LabmenCommandBarTop");
        var bottom = Placement("位于底部", LabmenCommandBarPlacement.Bottom, "LabmenCommandBarBottom");
        var hide = new MenuItem
        {
            Header = "隐藏命令栏",
            Icon = CreateIcon("Dismiss", 12),
            InputGesture = new KeyGesture(Key.F1, KeyModifiers.Control),
        };
        AutomationProperties.SetAutomationId(hide, "LabmenCommandBarHide");
        hide.Click += (_, _) => settings.IsHidden = true;
        menu.Opening += (_, _) =>
        {
            top.IsChecked = settings.Placement == LabmenCommandBarPlacement.Top;
            bottom.IsChecked = settings.Placement == LabmenCommandBarPlacement.Bottom;
        };
        menu.Items.Add(top);
        menu.Items.Add(bottom);
        menu.Items.Add(new Separator());
        menu.Items.Add(hide);
        return menu;
    }

    private static Border GroupFrame(string id, string title, Control content, out TextBlock caption)
    {
        caption = new TextBlock { Text = title, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        caption.Classes.Add("labmenRibbonCaption");
        var body = new Grid { RowDefinitions = new RowDefinitions("52,16") };
        body.Children.Add(content);
        Grid.SetRow(caption, 1);
        body.Children.Add(caption);
        var frame = new Border { Child = body };
        frame.Classes.Add("labmenRibbonGroup");
        AutomationProperties.SetAutomationId(frame, id);
        return frame;
    }

    private void AddGroup(
        Panel host,
        string id,
        string title,
        string icon,
        int priority,
        Control expanded,
        params (LabmenCommand Command, Button Button)[] items)
    {
        var menu = new MenuFlyout();
        foreach (var (command, button) in items)
        {
            var menuItem = new MenuItem
            {
                Header = command.Label,
                Icon = CreateIcon(command.Icon, 16),
            };
            AutomationProperties.SetAutomationId(menuItem, command.Id + "Menu");
            menuItem.Click += (_, _) => command.Execute();
            menu.Items.Add(menuItem);
            _commands[command.Id] = new(command, button, menuItem);
        }

        var collapsed = Large(new LabmenCommand(id + "Collapsed", icon, title, () => { }));
        collapsed.Flyout = menu;
        collapsed.IsVisible = false;
        expanded.VerticalAlignment = VerticalAlignment.Center;
        var slot = new Panel();
        slot.Children.Add(expanded);
        slot.Children.Add(collapsed);
        var frame = GroupFrame(id, title, slot, out var caption);
        host.Children.Add(frame);
        _groups.Add(new(id, frame, expanded, collapsed, caption, priority));
    }

    private static Button Large(LabmenCommand command)
    {
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        var icon = CreateIcon(command.Icon, 20);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(icon);
        stack.Children.Add(new TextBlock { Text = command.Label, HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button { Content = stack };
        button.Classes.Add("subtle");
        button.Classes.Add("labmenLargeCommand");
        button.Click += (_, _) => command.Execute();
        AutomationProperties.SetAutomationId(button, command.Id);
        AutomationProperties.SetName(button, command.Label);
        ToolTip.SetTip(button, command.Tooltip ?? command.Label);
        return button;
    }

    private static Button Small(LabmenCommand command, bool label)
    {
        Control content;
        if (label)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(CreateIcon(command.Icon, 16));
            row.Children.Add(new TextBlock { Text = command.Label, VerticalAlignment = VerticalAlignment.Center });
            content = row;
        }
        else
        {
            content = CreateIcon(command.Icon, 16);
        }

        var button = new Button { Content = content };
        button.Classes.Add("subtle");
        button.Classes.Add("labmenSmallCommand");
        if (!label) button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.Click += (_, _) => command.Execute();
        AutomationProperties.SetAutomationId(button, command.Id);
        AutomationProperties.SetName(button, command.Label);
        ToolTip.SetTip(button, command.Tooltip ?? command.Label);
        return button;
    }

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }

    private static StackPanel Rows(params Control[] rows)
    {
        var stack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        foreach (var row in rows) stack.Children.Add(row);
        return stack;
    }

    /// <summary>按优先级从低到高折叠分组，直到适应可用宽度；团队选择组最后压缩宽度。</summary>
    internal void ArrangeForWidth(double width)
    {
        if (_arranging || width < 1 || double.IsNaN(width) || double.IsInfinity(width)) return;
        _arranging = true;
        try
        {
            var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);
            static double MeasureWidth(Control control, Size limit)
            {
                control.InvalidateMeasure();
                control.Measure(limit);
                return control.DesiredSize.Width;
            }
            static void Collapse(Group group, bool collapsed)
            {
                group.Expanded.IsVisible = !collapsed;
                group.Collapsed.IsVisible = collapsed;
                group.Caption.IsVisible = !collapsed;
            }

            var available = Math.Max(0, width - Padding.Left - Padding.Right - MeasureWidth(_options, infinite));
            _teamGroup.MaxWidth = 340;
            var teamWidth = Math.Min(MeasureWidth(_teamGroup, infinite), 340);
            foreach (var group in _groups) Collapse(group, false);
            var used = teamWidth + _groups.Sum(g => MeasureWidth(g.Root, infinite));
            foreach (var group in _groups.OrderBy(g => g.Priority))
            {
                if (used <= available) break;
                var before = MeasureWidth(group.Root, infinite);
                Collapse(group, true);
                used -= before - MeasureWidth(group.Root, infinite);
            }
            if (used > available) _teamGroup.MaxWidth = Math.Max(140, teamWidth - (used - available));
        }
        finally { _arranging = false; }
    }
}
