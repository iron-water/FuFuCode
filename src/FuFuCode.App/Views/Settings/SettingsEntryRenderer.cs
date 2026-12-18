using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>单条设置项的值读写适配器（联接 <see cref="RegistryEntry"/> 与各端宿主 ViewModel / Store）。</summary>
internal sealed record SettingEntryBinding(
    RegistryEntry Entry,
    Func<object?> ReadValue,
    Action<object?> WriteValue,
    IPermissionLocks? Locks = null,
    string? ControlAutomationId = null,
    string? LockAutomationId = null,
    Func<bool>? IsEnabled = null,
    Action<string>? OnError = null,
    Action? AfterChange = null,
    string? ExtraDescription = null);

/// <summary>
/// Schema 驱动的通用设置行渲染器：由 <see cref="CapabilityRegistry"/> 自动派生控件形态（Toggle / Choice / Number / Text / ReadOnly）
/// 及权限三件套（三态锁控件、门控/风险提示、搜索关键字）。
/// 严禁内联样式或硬编码 Hex，完全复用 <see cref="SettingsLayout"/> Token。
/// </summary>
internal static class SettingsEntryRenderer
{
    public sealed class RenderedRow
    {
        public required Control Row { get; init; }
        public required Action Refresh { get; init; }
    }

    public static RenderedRow Render(SettingEntryBinding binding)
    {
        var entry = binding.Entry;
        var editorKind = CapabilityRegistry.InferEditor(entry);
        var refreshing = false;

        Button? lockBtn = entry.Lockable && binding.Locks is not null
            ? SettingsLockControl.Create(
                entry,
                binding.Locks,
                () => SerializeCurrent(binding.ReadValue()),
                binding.OnError,
                () => { binding.AfterChange?.Invoke(); },
                binding.LockAutomationId)
            : null;

        Control editorControl;
        Action syncEditor;

        switch (editorKind)
        {
            case "toggle":
            {
                var toggle = new ToggleSwitch
                {
                    OnContent = "",
                    OffContent = "",
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(toggle, binding.ControlAutomationId);
                toggle.IsCheckedChanged += (_, _) =>
                {
                    if (refreshing) return;
                    refreshing = true;
                    try
                    {
                        binding.WriteValue(toggle.IsChecked == true);
                        binding.AfterChange?.Invoke();
                    }
                    finally { refreshing = false; }
                };
                syncEditor = () =>
                {
                    refreshing = true;
                    try
                    {
                        toggle.IsEnabled = binding.IsEnabled?.Invoke() ?? true;
                        toggle.IsChecked = CoerceBool(binding.ReadValue());
                    }
                    finally { refreshing = false; }
                };
                editorControl = toggle;
                break;
            }
            case "choice":
            {
                var items = ResolveChoices(entry);
                var combo = new ComboBox
                {
                    ItemsSource = items.Select(c => c.Label).ToArray(),
                    MinWidth = 170,
                    MaxWidth = 260,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(combo, binding.ControlAutomationId);
                combo.SelectionChanged += (_, _) =>
                {
                    if (refreshing || combo.SelectedIndex < 0 || combo.SelectedIndex >= items.Length) return;
                    refreshing = true;
                    try
                    {
                        binding.WriteValue(items[combo.SelectedIndex].Value);
                        binding.AfterChange?.Invoke();
                    }
                    finally { refreshing = false; }
                };
                syncEditor = () =>
                {
                    refreshing = true;
                    try
                    {
                        combo.IsEnabled = binding.IsEnabled?.Invoke() ?? true;
                        var current = FormatScalar(binding.ReadValue());
                        var idx = Array.FindIndex(items, c => string.Equals(c.Value, current, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0 && combo.SelectedIndex != idx) combo.SelectedIndex = idx;
                    }
                    finally { refreshing = false; }
                };
                editorControl = combo;
                break;
            }
            case "number" when !IsNullableSchema(entry.Schema):
            {
                var (min, max, step, isInt) = ReadNumberBounds(entry.Schema);
                var box = new NumericUpDown
                {
                    Minimum = (decimal)min,
                    Maximum = (decimal)max,
                    Increment = (decimal)step,
                    FormatString = isInt ? "0" : "0.##",
                    Width = 130,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(box, binding.ControlAutomationId);
                box.ValueChanged += (_, _) =>
                {
                    if (refreshing || box.Value is not { } v) return;
                    refreshing = true;
                    try
                    {
                        var val = Math.Clamp((double)v, min, max);
                        binding.WriteValue(isInt ? (int)Math.Round(val) : val);
                        binding.AfterChange?.Invoke();
                    }
                    finally { refreshing = false; }
                };
                syncEditor = () =>
                {
                    refreshing = true;
                    try
                    {
                        box.IsEnabled = binding.IsEnabled?.Invoke() ?? true;
                        if (TryCoerceDouble(binding.ReadValue(), out var d))
                        {
                            var clamped = (decimal)Math.Clamp(d, min, max);
                            if (box.Value != clamped) box.Value = clamped;
                        }
                    }
                    finally { refreshing = false; }
                };
                editorControl = box;
                break;
            }
            case "number" when IsNullableSchema(entry.Schema):
            {
                var (min, max, _, isInt) = ReadNumberBounds(entry.Schema);
                var box = new TextBox
                {
                    Width = 140,
                    VerticalAlignment = VerticalAlignment.Center,
                    PlaceholderText = "不限（留空=null）",
                };
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(box, binding.ControlAutomationId);
                void CommitNullable()
                {
                    if (refreshing) return;
                    refreshing = true;
                    try
                    {
                        var text = (box.Text ?? "").Trim();
                        if (text.Length == 0 || text.Equals("null", StringComparison.OrdinalIgnoreCase))
                        {
                            binding.WriteValue(null);
                            binding.AfterChange?.Invoke();
                            return;
                        }
                        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                        {
                            var clamped = Math.Clamp(parsed, min, max);
                            binding.WriteValue(isInt ? (int)Math.Round(clamped) : clamped);
                            binding.AfterChange?.Invoke();
                        }
                        else
                        {
                            binding.OnError?.Invoke($"{entry.Title} 需要输入有效数字或留空表示不限。");
                        }
                    }
                    finally { refreshing = false; }
                }
                box.LostFocus += (_, _) => CommitNullable();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitNullable(); e.Handled = true; } };
                syncEditor = () =>
                {
                    refreshing = true;
                    try
                    {
                        box.IsEnabled = binding.IsEnabled?.Invoke() ?? true;
                        if (!box.IsFocused)
                        {
                            var raw = binding.ReadValue();
                            var text = raw is null ? "" : FormatScalar(raw);
                            if (!string.Equals(box.Text, text, StringComparison.Ordinal)) box.Text = text;
                        }
                    }
                    finally { refreshing = false; }
                };
                editorControl = box;
                break;
            }
            case "list":
            {
                var box = new TextBox
                {
                    Width = 240,
                    MaxWidth = 320,
                    VerticalAlignment = VerticalAlignment.Center,
                    PlaceholderText = entry.AllowedText ?? "逗号或分号分隔",
                };
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(box, binding.ControlAutomationId);
                void CommitList()
                {
                    if (refreshing) return;
                    refreshing = true;
                    try
                    {
                        var raw = (box.Text ?? "").Trim();
                        var items = raw.Length == 0 || raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                            ? Array.Empty<string>()
                            : raw.Split([',', ';', '，', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();
                        binding.WriteValue(items);
                        binding.AfterChange?.Invoke();
                    }
                    finally { refreshing = false; }
                }
                box.LostFocus += (_, _) => CommitList();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitList(); e.Handled = true; } };
                syncEditor = () =>
                {
                    refreshing = true;
                    try
                    {
                        box.IsEnabled = binding.IsEnabled?.Invoke() ?? true;
                        if (!box.IsFocused)
                        {
                            var text = FormatScalar(binding.ReadValue());
                            if (!string.Equals(box.Text, text, StringComparison.Ordinal)) box.Text = text;
                        }
                    }
                    finally { refreshing = false; }
                };
                editorControl = box;
                break;
            }
            case "readonly":
            {
                var tb = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                tb.Classes.Add("settingsRowDesc");
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(tb, binding.ControlAutomationId);
                syncEditor = () => tb.Text = FormatScalar(binding.ReadValue());
                editorControl = tb;
                break;
            }
            default:
            {
                var box = new TextBox
                {
                    Width = 220,
                    MaxWidth = 300,
                    VerticalAlignment = VerticalAlignment.Center,
                    PlaceholderText = entry.AllowedText ?? "",
                };
                if (editorKind == "secret") box.PasswordChar = '•';
                if (!string.IsNullOrWhiteSpace(binding.ControlAutomationId))
                    AutomationProperties.SetAutomationId(box, binding.ControlAutomationId);
                void Commit()
                {
                    if (refreshing) return;
                    refreshing = true;
                    try
                    {
                        binding.WriteValue(box.Text ?? "");
                        binding.AfterChange?.Invoke();
                    }
                    finally { refreshing = false; }
                }
                box.LostFocus += (_, _) => Commit();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
                syncEditor = () =>
                {
                    refreshing = true;
                    try
                    {
                        box.IsEnabled = binding.IsEnabled?.Invoke() ?? true;
                        if (!box.IsFocused)
                        {
                            var text = FormatScalar(binding.ReadValue());
                            if (!string.Equals(box.Text, text, StringComparison.Ordinal)) box.Text = text;
                        }
                    }
                    finally { refreshing = false; }
                };
                editorControl = box;
                break;
            }
        }

        Control rightControl = lockBtn is null
            ? editorControl
            : new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { editorControl, lockBtn },
            };

        var subtitle = BuildDescription(entry, binding.ExtraDescription);
        var row = editorKind == "toggle" && editorControl is ToggleSwitch ts && lockBtn is null
            ? SettingsLayout.ToggleRow(entry.Title, subtitle, ts, entry.Ui?.Icon)
            : SettingsLayout.Row(entry.Title, subtitle, rightControl, entry.Ui?.Icon);

        var terms = BuildSearchTerms(entry);
        if (!string.IsNullOrWhiteSpace(terms))
            SettingsLayout.SetSearchTerms(row, terms);

        void RefreshAll()
        {
            syncEditor();
            if (lockBtn is not null)
                SettingsLockControl.Refresh(lockBtn, entry, binding.Locks);
        }

        RefreshAll();
        return new RenderedRow { Row = row, Refresh = RefreshAll };
    }

    public static ChoiceItemSpec[] ResolveChoices(RegistryEntry entry)
    {
        if (entry.Ui?.ChoiceItems is { Count: > 0 } custom)
            return custom.ToArray();
        if (entry.Schema is { ValueKind: JsonValueKind.Object } schema &&
            schema.TryGetProperty("enum", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            return arr.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => new ChoiceItemSpec(e.GetString()!, e.GetString()!))
                .ToArray();
        }
        return [];
    }

    private static string? BuildDescription(RegistryEntry entry, string? extra)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(entry.Description))
            parts.Add(entry.Description);
        if (!string.IsNullOrWhiteSpace(extra))
            parts.Add(extra);

        if (entry.ModelExposed || entry.Lockable)
        {
            var adv = entry.Advisory switch
            {
                PolicyAdvisory.ExplicitInstructionOnly => "仅按人类明确指示改",
                PolicyAdvisory.AskHuman => "改动前建议问人类",
                PolicyAdvisory.Risky => "改动需谨慎",
                _ => "模型可自由读写（未锁时）",
            };
            var applyText = entry.Apply switch
            {
                ApplyMode.NextTurn => "下轮生效",
                ApplyMode.Generation => "下一会话生效",
                ApplyMode.Restart => "重启生效",
                _ => "立即生效",
            };
            var supportsRange = SupportsRangeLock(entry.Schema);
            var lockKind = entry.Lockable ? (supportsRange ? "开关锁+范围锁" : "仅开关锁") : "不可锁";
            parts.Add($"{(entry.ModelExposed ? "对模型开放" : "仅人类")} · {lockKind} · {adv} · {applyText}");
        }
        else if (entry.Apply != ApplyMode.Live)
        {
            parts.Add(entry.Apply switch
            {
                ApplyMode.NextTurn => "下轮生效",
                ApplyMode.Generation => "新终端/下一会话生效",
                ApplyMode.Restart => "需重启生效",
                _ => "",
            });
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static string BuildSearchTerms(RegistryEntry entry)
    {
        var tokens = new List<string> { entry.Key, entry.Title };
        if (!string.IsNullOrWhiteSpace(entry.Description)) tokens.Add(entry.Description);
        if (!string.IsNullOrWhiteSpace(entry.Ui?.SearchTerms)) tokens.Add(entry.Ui!.SearchTerms!);
        foreach (var alias in entry.Aliases) tokens.Add(alias);
        if (entry.Ui?.ChoiceItems is { } choices)
            foreach (var c in choices) tokens.Add(c.Label);
        return string.Join(' ', tokens);
    }

    internal static bool SupportsRangeLock(JsonElement? schema)
    {
        if (schema is not { ValueKind: JsonValueKind.Object } obj) return false;
        if (obj.TryGetProperty("enum", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() >= 2)
            return true;
        if (obj.TryGetProperty("type", out var t))
        {
            var kind = t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.String && e.GetString() != "null").GetString()
                : t.GetString();
            return kind is "integer" or "number";
        }
        return false;
    }

    private static bool IsNullableSchema(JsonElement? schema)
    {
        if (schema is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("type", out var t)) return false;
        return t.ValueKind == JsonValueKind.Array &&
               t.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == "null");
    }

    private static (double Min, double Max, double Step, bool IsInt) ReadNumberBounds(JsonElement? schema)
    {
        double min = 0, max = 100000, step = 1;
        bool isInt = true;
        if (schema is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "number")
                isInt = false;
            if (obj.TryGetProperty("minimum", out var mn) && mn.TryGetDouble(out var mnv)) min = mnv;
            if (obj.TryGetProperty("maximum", out var mx) && mx.TryGetDouble(out var mxv)) max = mxv;
            if (obj.TryGetProperty("step", out var st) && st.TryGetDouble(out var stv) && stv > 0) step = stv;
        }
        return (min, max, step, isInt);
    }

    private static JsonElement? SerializeCurrent(object? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value);

    private static bool CoerceBool(object? value) => value switch
    {
        bool b => b,
        string s => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1",
        _ => false,
    };

    private static bool TryCoerceDouble(object? value, out double result)
    {
        switch (value)
        {
            case int i: result = i; return true;
            case long l: result = l; return true;
            case double d: result = d; return true;
            case decimal m: result = (double)m; return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d): result = d; return true;
            default: result = 0; return false;
        }
    }

    private static string FormatScalar(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        string[] arr => string.Join(", ", arr),
        IEnumerable<string> seq => string.Join(", ", seq),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
