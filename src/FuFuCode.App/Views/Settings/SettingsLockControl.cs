using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>
/// 统一权限锁控件（支持三态：未锁 Free / 完全锁定 Locked / 范围锁 Bounded），
/// 供安全中心、高级、浏览器、扩展等设置页共用，底层读写直连 <see cref="IPermissionLocks"/>。
/// </summary>
internal static class SettingsLockControl
{
    public static Button Create(
        RegistryEntry entry,
        IPermissionLocks? locks,
        Func<JsonElement?>? readCurrentValue = null,
        Action<string>? onError = null,
        Action? onChanged = null,
        string? automationId = null)
    {
        var button = new Button
        {
            Padding = new Thickness(8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = locks is not null && entry.Lockable,
        };
        button.Classes.Add("subtle");
        if (!string.IsNullOrWhiteSpace(automationId))
            AutomationProperties.SetAutomationId(button, automationId);

        void Sync()
        {
            if (locks is null || !entry.Lockable)
            {
                button.Content = entry.Lockable ? "未就绪" : "只读";
                ToolTip.SetTip(button, entry.Lockable ? "权限锁存储不可用" : "只读条目不支持上锁");
                return;
            }
            var res = locks.Resolve(entry.Key);
            button.Content = res.State switch
            {
                PermissionLockState.Locked => "已锁",
                PermissionLockState.Bounded => "受限",
                _ => "未锁",
            };
            var tip = BuildTooltip(entry, res);
            ToolTip.SetTip(button, tip);
            AutomationProperties.SetName(button, $"{entry.Title} 权限锁（当前：{button.Content}）");
        }

        if (locks is not null && entry.Lockable)
        {
            button.Click += (_, _) => ShowFlyout(button, entry, locks, readCurrentValue, onError, () =>
            {
                Sync();
                onChanged?.Invoke();
            });
        }

        Sync();
        return button;
    }

    public static void Refresh(Button button, RegistryEntry entry, IPermissionLocks? locks)
    {
        if (locks is null || !entry.Lockable) return;
        var res = locks.Resolve(entry.Key);
        button.Content = res.State switch
        {
            PermissionLockState.Locked => "已锁",
            PermissionLockState.Bounded => "受限",
            _ => "未锁",
        };
        ToolTip.SetTip(button, BuildTooltip(entry, res));
    }

    private static string BuildTooltip(RegistryEntry entry, PermissionLockResolution res)
    {
        var stateText = res.State switch
        {
            PermissionLockState.Locked => "已完全锁定（模型不可修改，仅人类可解锁）",
            PermissionLockState.Bounded => $"范围受限（{(res.Bound is { } b ? PermissionLockBound.Format(b) : "自定义")}）",
            _ => "未锁定（模型可在规则边界内修改）",
        };
        var source = string.IsNullOrWhiteSpace(res.Layer) && string.IsNullOrWhiteSpace(res.SetBy)
            ? ""
            : $"\n来源：{res.Layer ?? "default"}/{res.SetBy ?? "human"}";
        return $"{entry.Key}\n{stateText}{source}\n点击可切换 Free / Locked / Bounded";
    }

    private static void ShowFlyout(
        Button anchor,
        RegistryEntry entry,
        IPermissionLocks locks,
        Func<JsonElement?>? readCurrentValue,
        Action<string>? onError,
        Action refreshAll)
    {
        var res = locks.Resolve(entry.Key);
        var panel = new StackPanel { Spacing = 8, MaxWidth = 320 };

        var header = new TextBlock
        {
            Text = $"{entry.Title} ({entry.Key})",
            TextWrapping = TextWrapping.Wrap,
        };
        header.Classes.Add("bodyStrong");
        panel.Children.Add(header);

        var detail = new TextBlock
        {
            Text = $"当前：{FormatStateText(res)}",
            TextWrapping = TextWrapping.Wrap,
        };
        detail.Classes.Add("caption");
        panel.Children.Add(detail);

        var errorText = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        errorText.Classes.Add("caption");

        var projectCheck = new CheckBox
        {
            Content = "写入当前项目锁（仅影响本项目 .fumo/locks.json）",
            IsChecked = string.Equals(res.Layer, "project", StringComparison.OrdinalIgnoreCase),
            IsVisible = locks is PermissionLockStore store && !string.IsNullOrWhiteSpace(store.ProjectFilePath),
        };
        panel.Children.Add(projectCheck);

        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedRight };

        void ApplyResult(PermissionLockResult result)
        {
            if (!result.Success)
            {
                errorText.Text = result.Message;
                errorText.IsVisible = true;
                onError?.Invoke(result.Message);
                return;
            }
            flyout.Hide();
            refreshAll();
        }

        var useProject = () => projectCheck.IsChecked == true;
        var currentVal = readCurrentValue?.Invoke();

        var freeBtn = new Button { Content = "未锁 (Free)", HorizontalAlignment = HorizontalAlignment.Stretch };
        freeBtn.Click += (_, _) =>
        {
            var targetProject = useProject();
            var r = targetProject ? locks.ClearProject(entry.Key) : locks.ClearHuman(entry.Key);
            if (!r.Success)
            {
                ApplyResult(r);
                return;
            }
            var after = locks.Resolve(entry.Key);
            if (!after.IsFree)
            {
                refreshAll();
                detail.Text = $"当前：{FormatStateText(after)}（已清除{(targetProject ? "项目" : "全局")}层锁，但上/下层锁仍生效）";
                errorText.Text = targetProject
                    ? "全局层锁仍生效；如需完全解锁，请取消勾选项目锁后再点「未锁」。"
                    : "项目或会话层锁仍生效。";
                errorText.IsVisible = true;
                return;
            }
            ApplyResult(r);
        };

        var lockBtn = new Button { Content = "完全锁定 (Locked)", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (res.IsLocked) lockBtn.Classes.Add("accent");
        lockBtn.Click += (_, _) =>
        {
            var spec = new LockSpec(PermissionLockState.Locked, CurrentValue: currentVal);
            ApplyResult(useProject() ? locks.SetProject(entry.Key, spec) : locks.SetHuman(entry.Key, spec));
        };

        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { freeBtn, lockBtn },
        });

        AddBoundedSection(panel, entry, res, useProject, currentVal, locks, ApplyResult, errorText);

        panel.Children.Add(errorText);
        flyout.ShowAt(anchor);
    }

    private static void AddBoundedSection(
        StackPanel panel,
        RegistryEntry entry,
        PermissionLockResolution res,
        Func<bool> useProject,
        JsonElement? currentVal,
        IPermissionLocks locks,
        Action<PermissionLockResult> applyResult,
        TextBlock errorText)
    {
        if (entry.Schema is not { ValueKind: JsonValueKind.Object } schema)
        {
            var noBound = new TextBlock { Text = "锁类型：仅开关锁（Free / Locked）", TextWrapping = TextWrapping.Wrap };
            noBound.Classes.Add("caption");
            panel.Children.Add(noBound);
            return;
        }

        // 1. 枚举型（enum）白名单勾选
        if (schema.TryGetProperty("enum", out var enumEl) && enumEl.ValueKind == JsonValueKind.Array)
        {
            var allowedSet = ReadEnumBoundSet(res.Bound);
            var options = enumEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
            if (options.Length < 2) return;

            var sectionTitle = new TextBlock { Text = "范围锁（勾选允许模型切换的值）：" };
            sectionTitle.Classes.Add("caption");
            panel.Children.Add(sectionTitle);

            var boxes = new List<(string Value, CheckBox Box)>();
            foreach (var opt in options)
            {
                var label = entry.Ui?.ChoiceItems?.FirstOrDefault(c => string.Equals(c.Value, opt, StringComparison.OrdinalIgnoreCase))?.Label
                            ?? opt;
                var box = new CheckBox
                {
                    Content = label,
                    IsChecked = allowedSet is null || allowedSet.Contains(opt),
                };
                boxes.Add((opt, box));
                panel.Children.Add(box);
            }

            var applyBtn = new Button { Content = "应用枚举范围锁", HorizontalAlignment = HorizontalAlignment.Left };
            applyBtn.Click += (_, _) =>
            {
                var selected = boxes.Where(x => x.Box.IsChecked == true).Select(x => x.Value).ToArray();
                if (selected.Length == 0)
                {
                    errorText.Text = "至少需保留 1 个允许值；若想完全禁止修改，请点「完全锁定」。";
                    errorText.IsVisible = true;
                    return;
                }
                var bound = JsonSerializer.SerializeToElement(new { @enum = selected });
                var safeCur = currentVal is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : currentVal;
                var spec = new LockSpec(PermissionLockState.Bounded, bound, CurrentValue: safeCur);
                applyResult(useProject() ? locks.SetProject(entry.Key, spec) : locks.SetHuman(entry.Key, spec));
            };
            panel.Children.Add(applyBtn);
            return;
        }

        // 2. 数值区间型（minimum / maximum）
        var kind = ReadSchemaPrimaryType(schema);
        if (kind is "integer" or "number")
        {
            var schemaMin = schema.TryGetProperty("minimum", out var mn) && mn.TryGetDouble(out var mnv) ? mnv : 0d;
            var schemaMax = schema.TryGetProperty("maximum", out var mx) && mx.TryGetDouble(out var mxv) ? mxv : 100000d;
            var curMin = res.Bound is { ValueKind: JsonValueKind.Object } rb && rb.TryGetProperty("minimum", out var rmn) && rmn.TryGetDouble(out var rmnv) ? rmnv : schemaMin;
            var curMax = res.Bound is { ValueKind: JsonValueKind.Object } rb2 && rb2.TryGetProperty("maximum", out var rmx) && rmx.TryGetDouble(out var rmxv) ? rmxv : schemaMax;

            var sectionTitle = new TextBlock { Text = "范围锁（允许模型修改的数值上下限）：" };
            sectionTitle.Classes.Add("caption");
            panel.Children.Add(sectionTitle);

            var minBox = new NumericUpDown
            {
                Minimum = (decimal)schemaMin,
                Maximum = (decimal)schemaMax,
                Value = (decimal)Math.Clamp(curMin, schemaMin, schemaMax),
                Width = 110,
                FormatString = kind == "integer" ? "0" : "0.##",
            };
            var maxBox = new NumericUpDown
            {
                Minimum = (decimal)schemaMin,
                Maximum = (decimal)schemaMax,
                Value = (decimal)Math.Clamp(curMax, schemaMin, schemaMax),
                Width = 110,
                FormatString = kind == "integer" ? "0" : "0.##",
            };
            panel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { minBox, new TextBlock { Text = "…", VerticalAlignment = VerticalAlignment.Center }, maxBox },
            });

            var applyBtn = new Button { Content = "应用区间范围锁", HorizontalAlignment = HorizontalAlignment.Left };
            applyBtn.Click += (_, _) =>
            {
                var lo = (double)(minBox.Value ?? (decimal)schemaMin);
                var hi = (double)(maxBox.Value ?? (decimal)schemaMax);
                if (lo > hi)
                {
                    errorText.Text = "最小值不能大于最大值。";
                    errorText.IsVisible = true;
                    return;
                }
                var bound = kind == "integer"
                    ? JsonSerializer.SerializeToElement(new { minimum = (long)Math.Round(lo), maximum = (long)Math.Round(hi) })
                    : JsonSerializer.SerializeToElement(new { minimum = lo, maximum = hi });
                var safeCur = currentVal is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : currentVal;
                var spec = new LockSpec(PermissionLockState.Bounded, bound, CurrentValue: safeCur);
                applyResult(useProject() ? locks.SetProject(entry.Key, spec) : locks.SetHuman(entry.Key, spec));
            };
            panel.Children.Add(applyBtn);
            return;
        }

        var onlyToggle = new TextBlock
        {
            Text = kind == "boolean"
                ? "锁类型：仅开关锁（布尔项无范围概念）"
                : "锁类型：仅开关锁（文本/列表项不支持数值或枚举范围锁）",
            TextWrapping = TextWrapping.Wrap,
        };
        onlyToggle.Classes.Add("caption");
        panel.Children.Add(onlyToggle);
    }

    private static HashSet<string>? ReadEnumBoundSet(JsonElement? bound)
    {
        if (bound is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("enum", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        return new HashSet<string>(
            arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string? ReadSchemaPrimaryType(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var t)) return null;
        if (t.ValueKind == JsonValueKind.String) return t.GetString();
        if (t.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in t.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() != "null")
                    return item.GetString();
            }
        }
        return null;
    }

    private static string FormatStateText(PermissionLockResolution res) => res.State switch
    {
        PermissionLockState.Locked => $"已完全锁定（{res.Layer ?? "global"}/{res.SetBy ?? "human"}）",
        PermissionLockState.Bounded => $"范围锁（{(res.Bound is { } b ? PermissionLockBound.Format(b) : "")} · {res.Layer ?? "global"}/{res.SetBy ?? "human"}）",
        _ => "未锁定",
    };
}
