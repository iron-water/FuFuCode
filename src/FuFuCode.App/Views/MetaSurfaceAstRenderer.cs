using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.App.Views;

/// <summary>
/// 共享 Fluent 元表面 AST 渲染器（供 <see cref="DeclarativeSidebarPanelView"/> 与 <see cref="SessionIsland"/> 复用，零裸色值硬编码）。
/// </summary>
internal static class MetaSurfaceAstRenderer
{
    public static string FormatScopeLabel(SurfaceScope scope) => scope switch
    {
        SurfaceScope.Project => "项目",
        SurfaceScope.Global => "全局",
        _ => "会话",
    };

    public static void Render(
        Control themeHost,
        StackPanel container,
        IReadOnlyList<MetaSurfaceNode> nodes,
        IReadOnlyList<MetaSurfaceMetric> metrics,
        IReadOnlyList<SidebarPanelLine> lines,
        IReadOnlyList<MetaSurfaceActionDef> actions,
        Func<string, string?, string[]?, Task> onAction,
        bool compact = false)
    {
        container.Children.Clear();

        if (nodes.Count > 0)
        {
            foreach (var node in nodes)
                container.Children.Add(RenderNode(themeHost, node, onAction, compact));
            return;
        }

        if (metrics.Count > 0)
            container.Children.Add(RenderMetrics(themeHost, metrics, compact));

        if (lines.Count > 0)
        {
            foreach (var line in lines)
                container.Children.Add(RenderTextLine(themeHost, line.Text, line.Tone, line.ActionId, onAction));
        }

        if (actions.Count > 0)
            container.Children.Add(RenderActions(actions, onAction, compact));
    }

    public static Control RenderNode(
        Control themeHost,
        MetaSurfaceNode node,
        Func<string, string?, string[]?, Task> onAction,
        bool compact = false)
    {
        var kind = (node.Kind ?? "text").Trim().ToLowerInvariant();
        return kind switch
        {
            "section" => RenderSection(themeHost, node, onAction, compact),
            "metrics" => RenderMetrics(themeHost, node.Items ?? [], compact),
            "kv" => RenderKv(themeHost, node.Items ?? []),
            "badge" => RenderBadge(themeHost, node.Text ?? node.Label ?? "", node.Tone),
            "progress" => RenderProgress(themeHost, node),
            "sparkline" => RenderSparkline(themeHost, node, compact),
            "table" => RenderTable(themeHost, node),
            "code" or "markdown" => RenderCode(themeHost, node.Text ?? ""),
            "button" => RenderButton(node.Label ?? node.Text ?? node.ActionId ?? "执行", node.ActionId, node.Disabled, onAction, compact),
            "actions" => RenderActions(node.Actions ?? [], onAction, compact),
            "toggle" => RenderToggle(node, onAction),
            "slider" => RenderSlider(themeHost, node, onAction),
            "input" => RenderInput(node, onAction, compact),
            "select" => RenderSelect(node, onAction),
            "divider" => new Border
            {
                Height = 1,
                Margin = new Thickness(0, 4),
                [!Border.BackgroundProperty] = new DynamicResourceExtension("AppBorderBrush"),
            },
            _ => RenderTextLine(themeHost, node.Text ?? node.Label ?? "", node.Tone, node.ActionId, onAction),
        };
    }

    private static Control RenderSection(
        Control themeHost,
        MetaSurfaceNode node,
        Func<string, string?, string[]?, Task> onAction,
        bool compact)
    {
        var stack = new StackPanel { Spacing = compact ? 4 : 6 };
        if (!string.IsNullOrWhiteSpace(node.Title))
        {
            var header = new TextBlock { Text = node.Title, TextWrapping = TextWrapping.Wrap };
            header.Classes.Add("bodyStrong");
            if (ToneBrush(themeHost, node.Tone) is { } brush) header.Foreground = brush;
            stack.Children.Add(header);
        }
        if (node.Children is { Length: > 0 } children)
        {
            foreach (var child in children)
                stack.Children.Add(RenderNode(themeHost, child, onAction, compact));
        }
        var card = new Border { Padding = new Thickness(compact ? 8 : 10, compact ? 6 : 8), Child = stack };
        card.Classes.Add("card");
        return card;
    }

    private static Control RenderMetrics(Control themeHost, IReadOnlyList<MetaSurfaceMetric> items, bool compact)
    {
        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
        };
        foreach (var item in items)
        {
            var lbl = new TextBlock { Text = item.Label, FontSize = 11 };
            lbl.Classes.Add("caption");
            var val = new TextBlock { Text = item.Value, FontSize = compact ? 12.5 : 13 };
            val.Classes.Add("bodyStrong");
            if (ToneBrush(themeHost, item.Tone) is { } brush) val.Foreground = brush;
            var cell = new Border
            {
                Padding = new Thickness(8, compact ? 4 : 5),
                Child = new StackPanel { Spacing = 1, Children = { lbl, val } },
            };
            cell.Classes.Add("card");
            wrap.Children.Add(cell);
        }
        return wrap;
    }

    private static Control RenderKv(Control themeHost, IReadOnlyList<MetaSurfaceMetric> items)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            RowSpacing = 4,
            ColumnSpacing = 10,
        };
        for (var i = 0; i < items.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = items[i].Label, VerticalAlignment = VerticalAlignment.Center };
            k.Classes.Add("caption");
            var v = new TextBlock { Text = items[i].Value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            if (ToneBrush(themeHost, items[i].Tone) is { } brush) v.Foreground = brush;
            Grid.SetRow(k, i);
            Grid.SetColumn(k, 0);
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
        }
        return grid;
    }

    private static Control RenderBadge(Control themeHost, string text, SidebarPanelTone tone)
    {
        var tb = new TextBlock { Text = text, FontSize = 11 };
        if (ToneBrush(themeHost, tone) is { } brush) tb.Foreground = brush;
        var pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2),
            Child = tb,
        };
        pill.Classes.Add("badge");
        return pill;
    }

    private static Control RenderProgress(Control themeHost, MetaSurfaceNode node)
    {
        var max = node.Max is > 0 ? node.Max.Value : 100d;
        var val = Math.Clamp(node.NumberValue ?? 0d, 0d, max);
        var pctText = !string.IsNullOrWhiteSpace(node.Text) ? node.Text : $"{Math.Round(val * 100d / max)}%";
        var lbl = new TextBlock { Text = node.Label ?? "", VerticalAlignment = VerticalAlignment.Center };
        lbl.Classes.Add("caption");
        var right = new TextBlock { Text = pctText, VerticalAlignment = VerticalAlignment.Center };
        right.Classes.Add("caption");
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        top.Children.Add(lbl);
        Grid.SetColumn(right, 1);
        top.Children.Add(right);
        var bar = new ProgressBar { Minimum = 0, Maximum = max, Value = val, Height = 6 };
        if (ToneBrush(themeHost, node.Tone) is { } brush) bar.Foreground = brush;
        return new StackPanel { Spacing = 4, Children = { top, bar } };
    }

    private static Control RenderSparkline(Control themeHost, MetaSurfaceNode node, bool compact)
    {
        var vals = node.Values ?? [];
        var min = vals.Length > 0 ? vals.Min() : 0d;
        var max = vals.Length > 0 ? vals.Max() : 1d;
        var span = Math.Max(0.0001, max - min);
        var maxHeight = compact ? 22d : 30d;

        var barGrid = new Grid
        {
            Height = maxHeight,
            ColumnSpacing = 2,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        var accent = ToneBrush(themeHost, node.Tone);
        for (var i = 0; i < vals.Length; i++)
        {
            barGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var ratio = vals.Length == 1 ? 0.65 : (vals[i] - min) / span;
            var h = Math.Max(3d, Math.Round(maxHeight * (0.15 + 0.85 * ratio)));
            var bar = new Border
            {
                Height = h,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            if (accent is not null) bar.Background = accent;
            else bar[!Border.BackgroundProperty] = new DynamicResourceExtension("AppTextSecondary");
            Grid.SetColumn(bar, i);
            barGrid.Children.Add(bar);
        }

        var unit = string.IsNullOrWhiteSpace(node.Unit) ? "" : " " + node.Unit;
        var latest = vals.Length > 0 ? $"{vals[^1]:0.##}{unit}" : "--";
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var lbl = new TextBlock { Text = node.Label ?? "趋势", VerticalAlignment = VerticalAlignment.Center };
        lbl.Classes.Add("caption");
        var stat = new TextBlock { Text = latest, VerticalAlignment = VerticalAlignment.Center };
        stat.Classes.Add("bodyStrong");
        header.Children.Add(lbl);
        Grid.SetColumn(stat, 1);
        header.Children.Add(stat);

        var card = new Border
        {
            Padding = new Thickness(8, 6),
            Child = new StackPanel { Spacing = 4, Children = { header, barGrid } },
        };
        card.Classes.Add("card");
        return card;
    }

    private static Control RenderTable(Control themeHost, MetaSurfaceNode node)
    {
        var cols = node.Columns ?? [];
        var rows = node.Rows ?? [];
        var colCount = Math.Max(cols.Length, rows.Length > 0 ? rows.Max(r => r.Length) : 0);
        if (colCount == 0) return new Border();

        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
        for (var c = 0; c < colCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var rowOffset = 0;
        if (cols.Length > 0)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < cols.Length; c++)
            {
                var h = new TextBlock { Text = cols[c], TextTrimming = TextTrimming.CharacterEllipsis };
                h.Classes.Add("caption");
                Grid.SetRow(h, 0);
                Grid.SetColumn(h, c);
                grid.Children.Add(h);
            }
            rowOffset = 1;
        }

        for (var r = 0; r < rows.Length; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = rows[r];
            for (var c = 0; c < row.Length; c++)
            {
                var cell = new TextBlock { Text = row[c], TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                Grid.SetRow(cell, r + rowOffset);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        var card = new Border { Padding = new Thickness(8, 6), Child = grid };
        card.Classes.Add("card");
        return card;
    }

    private static Control RenderCode(Control themeHost, string text)
    {
        var tb = new SelectableTextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        var card = new Border
        {
            Padding = new Thickness(8, 6),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("AppSubtleBackground"),
            CornerRadius = new CornerRadius(6),
            Child = tb,
        };
        return card;
    }

    private static Control RenderTextLine(Control themeHost, string text, SidebarPanelTone tone,
        string? actionId, Func<string, string?, string[]?, Task> onAction)
    {
        if (string.IsNullOrEmpty(text))
            return new Border { Height = 6 };
        if (!string.IsNullOrWhiteSpace(actionId))
        {
            var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            if (ToneBrush(themeHost, tone) is { } brush) tb.Foreground = brush;
            var btn = new Button
            {
                Content = tb,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(6, 4),
            };
            btn.Classes.Add("subtle");
            btn.Click += (_, _) => _ = onAction(actionId, null, null);
            return btn;
        }
        var label = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = tone == SidebarPanelTone.Quiet ? 12 : 13,
        };
        if (ToneBrush(themeHost, tone) is { } b) label.Foreground = b;
        return label;
    }

    private static Control RenderButton(string label, string? actionId, bool disabled,
        Func<string, string?, string[]?, Task> onAction, bool compact)
    {
        var btn = new Button
        {
            Content = label,
            IsEnabled = !disabled && !string.IsNullOrWhiteSpace(actionId),
            Padding = new Thickness(compact ? 8 : 10, compact ? 3 : 5),
        };
        btn.Classes.Add("subtle");
        if (!string.IsNullOrWhiteSpace(actionId))
            btn.Click += (_, _) => _ = onAction(actionId, null, null);
        return btn;
    }

    private static Control RenderActions(IReadOnlyList<MetaSurfaceActionDef> actions,
        Func<string, string?, string[]?, Task> onAction, bool compact)
    {
        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
        };
        foreach (var act in actions)
            wrap.Children.Add(RenderButton(act.Label, act.Id, act.Disabled, onAction, compact));
        return wrap;
    }

    private static Control RenderToggle(MetaSurfaceNode node, Func<string, string?, string[]?, Task> onAction)
    {
        var sw = new ToggleSwitch
        {
            Content = node.Label ?? node.Title ?? "",
            IsChecked = node.Checked == true,
            IsEnabled = !node.Disabled && !string.IsNullOrWhiteSpace(node.ActionId),
        };
        if (!string.IsNullOrWhiteSpace(node.ActionId))
        {
            var actId = node.ActionId;
            sw.IsCheckedChanged += (_, _) => _ = onAction(actId, sw.IsChecked == true ? "true" : "false", null);
        }
        return sw;
    }

    private static Control RenderSlider(Control themeHost, MetaSurfaceNode node, Func<string, string?, string[]?, Task> onAction)
    {
        var min = node.Min ?? 0d;
        var max = node.Max ?? 100d;
        var step = node.Step is > 0 ? node.Step.Value : 1d;
        var value = Math.Clamp(node.NumberValue ?? min, min, max);
        var readOut = new TextBlock { Text = value.ToString("0.##"), VerticalAlignment = VerticalAlignment.Center };
        readOut.Classes.Add("bodyStrong");
        var lbl = new TextBlock { Text = node.Label ?? "", VerticalAlignment = VerticalAlignment.Center };
        lbl.Classes.Add("caption");
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        header.Children.Add(lbl);
        Grid.SetColumn(readOut, 1);
        header.Children.Add(readOut);

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = step,
            IsSnapToTickEnabled = step > 0,
            Value = value,
            IsEnabled = !node.Disabled,
        };
        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty)
                readOut.Text = slider.Value.ToString("0.##");
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(slider);
        if (!string.IsNullOrWhiteSpace(node.ActionId))
        {
            var actId = node.ActionId;
            var apply = new Button { Content = "应用", Padding = new Thickness(8, 2), IsEnabled = !node.Disabled };
            apply.Classes.Add("subtle");
            apply.Click += (_, _) => _ = onAction(actId, slider.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), null);
            Grid.SetColumn(apply, 1);
            row.Children.Add(apply);
        }
        return new StackPanel { Spacing = 2, Children = { header, row } };
    }

    private static Control RenderInput(MetaSurfaceNode node, Func<string, string?, string[]?, Task> onAction, bool compact)
    {
        var box = new TextBox
        {
            Text = node.Value ?? "",
            PlaceholderText = node.Placeholder ?? "输入内容…",
            IsEnabled = !node.Disabled,
        };
        var send = new Button
        {
            Content = node.SubmitLabel ?? "发送",
            IsEnabled = !node.Disabled && !string.IsNullOrWhiteSpace(node.ActionId),
            Padding = new Thickness(compact ? 8 : 10, 4),
        };
        send.Classes.Add("subtle");
        if (!string.IsNullOrWhiteSpace(node.ActionId))
        {
            var actId = node.ActionId;
            send.Click += (_, _) => _ = onAction(actId, box.Text ?? "", null);
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Avalonia.Input.Key.Enter)
                {
                    e.Handled = true;
                    _ = onAction(actId, box.Text ?? "", null);
                }
            };
        }
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(box);
        Grid.SetColumn(send, 1);
        row.Children.Add(send);
        if (string.IsNullOrWhiteSpace(node.Label)) return row;
        var lbl = new TextBlock { Text = node.Label };
        lbl.Classes.Add("caption");
        return new StackPanel { Spacing = 4, Children = { lbl, row } };
    }

    private static Control RenderSelect(MetaSurfaceNode node, Func<string, string?, string[]?, Task> onAction)
    {
        var options = node.Options ?? [];
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = !node.Disabled && options.Length > 0,
            ItemsSource = options.Select(o => o.Label).ToArray(),
        };
        var currentIdx = Array.FindIndex(options, o => string.Equals(o.Value, node.Value, StringComparison.OrdinalIgnoreCase));
        if (currentIdx >= 0) combo.SelectedIndex = currentIdx;
        if (!string.IsNullOrWhiteSpace(node.ActionId))
        {
            var actId = node.ActionId;
            combo.SelectionChanged += (_, _) =>
            {
                var idx = combo.SelectedIndex;
                if (idx >= 0 && idx < options.Length)
                    _ = onAction(actId, options[idx].Value, null);
            };
        }
        if (string.IsNullOrWhiteSpace(node.Label)) return combo;
        var lbl = new TextBlock { Text = node.Label };
        lbl.Classes.Add("caption");
        return new StackPanel { Spacing = 4, Children = { lbl, combo } };
    }

    public static IBrush? ToneBrush(Control themeHost, SidebarPanelTone tone)
    {
        var key = tone switch
        {
            SidebarPanelTone.Accent => "AppAccentText",
            SidebarPanelTone.Quiet => "AppTextSecondary",
            SidebarPanelTone.Success => "AppSuccessForeground",
            SidebarPanelTone.Warning => "SystemFillColorAttentionBrush",
            SidebarPanelTone.Error => "AppCriticalForeground",
            _ => null,
        };
        if (key is null) return null;
        return themeHost.TryFindResource(key, themeHost.ActualThemeVariant, out var value) ? value as IBrush : null;
    }
}
