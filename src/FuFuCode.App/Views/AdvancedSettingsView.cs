using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.Views;

/// <summary>设置 → 高级：FUMO 内核参数、写入隔离、模型授权。</summary>
public sealed class AdvancedSettingsView : UserControl
{
    private AdvancedSettingsViewModel? _model;
    private bool _syncing;
    private readonly ComboBox _shell = new() { MinWidth = 220 };
    private readonly ToggleSwitch _profile = new() { OnContent = "", OffContent = "" };
    private readonly ToggleSwitch _allowCommandTimeoutOverride = new() { OnContent = "", OffContent = "" };
    private readonly ToggleSwitch _nativeWebSearch = new() { OnContent = "", OffContent = "" };
    private readonly ComboBox _checkpoints = new() { MinWidth = 140 };
    private readonly ComboBox _teamCompletionDelivery = new() { MinWidth = 140 };
    private readonly ComboBox _teamBusyOperatorSend = new() { MinWidth = 140 };
    private readonly ComboBox _teamIdleRootSend = new() { MinWidth = 140 };
    private readonly NumericUpDown _timeout = new()
    {
        Minimum = 1, Maximum = FumoSettings.MaxCommandTimeoutSeconds, Increment = 30, Width = 130, FormatString = "0",
    };
    private readonly NumericUpDown _projectDocMax = new()
    {
        Minimum = 1_000, Maximum = FumoSettings.MaxProjectDocMaxChars, Increment = 1_000, Width = 130, FormatString = "0",
    };
    private readonly NumericUpDown _rulesMax = new()
    {
        Minimum = 500, Maximum = FumoSettings.MaxRulesMaxChars, Increment = 500, Width = 130, FormatString = "0",
    };
    private readonly TextBlock _effective;
    private readonly TextBlock _status = SettingsLayout.Note(string.Empty, warning: true);
    private readonly StackPanel _policyHost = new() { Spacing = 0 };
    private readonly List<Action> _lockSyncs = [];

    public AdvancedSettingsView()
    {
        AutomationProperties.SetAutomationId(_shell, "advanced-fumo-shell");
        AutomationProperties.SetAutomationId(_profile, "advanced-fumo-shell-profile");
        AutomationProperties.SetAutomationId(_timeout, "advanced-fumo-command-timeout");
        AutomationProperties.SetAutomationId(_allowCommandTimeoutOverride, "advanced-fumo-allow-command-timeout-override");
        AutomationProperties.SetAutomationId(_nativeWebSearch, "advanced-fumo-native-web-search");
        AutomationProperties.SetAutomationId(_checkpoints, "advanced-fumo-checkpoints");
        AutomationProperties.SetAutomationId(_teamCompletionDelivery, "advanced-team-completion-delivery");
        AutomationProperties.SetAutomationId(_teamBusyOperatorSend, "advanced-team-busy-operator-send");
        AutomationProperties.SetAutomationId(_teamIdleRootSend, "advanced-team-idle-root-send");
        AutomationProperties.SetAutomationId(_projectDocMax, "advanced-fumo-project-doc-max");
        AutomationProperties.SetAutomationId(_rulesMax, "advanced-fumo-rules-max");
        _status.IsVisible = false;

        _shell.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _shell.SelectedItem is AdvancedSettingsViewModel.ShellOption option) _model?.SetShell(option.Id);
        };
        _profile.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing) _model?.SetLoadProfile(_profile.IsChecked == true);
        };
        _timeout.ValueChanged += (_, args) =>
        {
            if (!_syncing && args.NewValue is { } value) _model?.SetCommandTimeout((int)value);
        };
        _allowCommandTimeoutOverride.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing) _model?.SetAllowCommandTimeoutOverride(_allowCommandTimeoutOverride.IsChecked == true);
        };
        _nativeWebSearch.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing) _model?.SetNativeWebSearch(_nativeWebSearch.IsChecked == true);
        };
        _projectDocMax.ValueChanged += (_, args) =>
        {
            if (!_syncing && args.NewValue is { } value) _model?.SetProjectDocMaxChars((int)value);
        };
        _rulesMax.ValueChanged += (_, args) =>
        {
            if (!_syncing && args.NewValue is { } value) _model?.SetRulesMaxChars((int)value);
        };
        _checkpoints.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _checkpoints.SelectedItem is AdvancedSettingsViewModel.CheckpointOption option)
                _model?.SetCheckpoints(option.Id);
        };
        _teamCompletionDelivery.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _teamCompletionDelivery.SelectedItem is AdvancedSettingsViewModel.ChoiceOption option)
                _model?.SetTeamCompletionDelivery(option.Id);
        };
        _teamBusyOperatorSend.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _teamBusyOperatorSend.SelectedItem is AdvancedSettingsViewModel.ChoiceOption option)
                _model?.SetTeamBusyOperatorSend(option.Id);
        };
        _teamIdleRootSend.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _teamIdleRootSend.SelectedItem is AdvancedSettingsViewModel.ChoiceOption option)
                _model?.SetTeamIdleRootSend(option.Id);
        };
        var reset = new Button { Content = "恢复默认" };
        AutomationProperties.SetAutomationId(reset, "advanced-fumo-reset");
        reset.Click += (_, _) => _model?.Reset();

        // 行说明位显示实际生效的可执行文件路径。
        var shellRow = SettingsLayout.Row("命令解释器", " ", _shell, "Terminal");
        _effective = shellRow.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));
        AutomationProperties.SetAutomationId(_effective, "advanced-fumo-shell-effective");

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(SettingsLayout.GroupHeader("FUMO 内核", first: true));
        body.Children.Add(SettingsLayout.Group(
            WithFumoLock(shellRow, "fumo.shell"),
            WithFumoLock(SettingsLayout.ToggleRow("加载 shell 配置文件", null, _profile, "Code"), "fumo.shell-profile"),
            WithFumoLock(SettingsLayout.Row("命令默认超时（秒）", null, _timeout, "History"), "fumo.command-timeout"),
            WithFumoLock(SettingsLayout.ToggleRow("允许模型覆写命令超时", null, _allowCommandTimeoutOverride, "Settings"), "fumo.allow-command-timeout-override"),
            WithFumoLock(SettingsLayout.ToggleRow("模型原生联网搜索", null, _nativeWebSearch, "Globe"), "fumo.native-web-search"),
            WithFumoLock(SettingsLayout.Row("影子 Git 检查点", null, _checkpoints, "Folder"), "fumo.checkpoints"),
            WithFumoLock(SettingsLayout.Row("项目约定字符预算", null, _projectDocMax, "Document"), "fumo.project-doc-max-chars"),
            WithFumoLock(SettingsLayout.Row("RULES.md 字符预算", null, _rulesMax, "Document"), "fumo.rules-max-chars"),
            SettingsLayout.Row("会话审批档位锁（session.approval）", null,
                StaticLockButton(PermissionKeyRegistry.SessionApproval, "advanced-lock-session.approval"), "ShieldCheckmark"),
            SettingsLayout.Row("恢复 FUMO 默认设置", null, reset, "ArrowUndo")));
        body.Children.Add(SettingsLayout.GroupHeader("团队协作回报"));
        body.Children.Add(SettingsLayout.Group(
            WithTeamLock(SettingsLayout.Row("子成员完成汇报", null, _teamCompletionDelivery, "Automation"), SettingKeys.TeamCompletionDelivery),
            WithTeamLock(SettingsLayout.Row("忙碌上级收成员消息", null, _teamBusyOperatorSend, "Chat"), SettingKeys.TeamBusyOperatorSend),
            WithTeamLock(SettingsLayout.Row("空闲主会话收成员消息", null, _teamIdleRootSend, "Alert"), SettingKeys.TeamIdleRootSend)));
        body.Children.Add(_status);
        body.Children.Add(_policyHost);
        Content = body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as AdvancedSettingsViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Sync();
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible) _model?.Refresh();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => Sync();

    private void Sync()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            if (!ReferenceEquals(_shell.ItemsSource, _model.ShellOptions)) _shell.ItemsSource = _model.ShellOptions;
            _shell.SelectedItem = _model.ShellOptions.FirstOrDefault(option =>
                string.Equals(option.Id, _model.SelectedShellId, StringComparison.OrdinalIgnoreCase));
            var current = _model.Current;
            _profile.IsChecked = current.LoadShellProfile;
            _timeout.Value = current.CommandTimeoutSeconds;
            _allowCommandTimeoutOverride.IsChecked = current.AllowCommandTimeoutOverride;
            _projectDocMax.Value = current.ProjectDocMaxChars;
            _rulesMax.Value = current.RulesMaxChars;
            _nativeWebSearch.IsChecked = current.NativeWebSearch;
            if (!ReferenceEquals(_checkpoints.ItemsSource, _model.CheckpointOptions)) _checkpoints.ItemsSource = _model.CheckpointOptions;
            _checkpoints.SelectedItem = _model.CheckpointOptions.FirstOrDefault(option =>
                string.Equals(option.Id, _model.SelectedCheckpointsMode, StringComparison.OrdinalIgnoreCase));
            var teamReports = _model.TeamReports;
            if (!ReferenceEquals(_teamCompletionDelivery.ItemsSource, _model.TeamCompletionDeliveryOptions))
                _teamCompletionDelivery.ItemsSource = _model.TeamCompletionDeliveryOptions;
            _teamCompletionDelivery.SelectedItem = _model.TeamCompletionDeliveryOptions.FirstOrDefault(option =>
                string.Equals(option.Id, teamReports.EffectiveCompletionDelivery, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(_teamBusyOperatorSend.ItemsSource, _model.TeamBusyOperatorSendOptions))
                _teamBusyOperatorSend.ItemsSource = _model.TeamBusyOperatorSendOptions;
            _teamBusyOperatorSend.SelectedItem = _model.TeamBusyOperatorSendOptions.FirstOrDefault(option =>
                string.Equals(option.Id, teamReports.EffectiveBusyOperatorSend, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(_teamIdleRootSend.ItemsSource, _model.TeamIdleRootSendOptions))
                _teamIdleRootSend.ItemsSource = _model.TeamIdleRootSendOptions;
            _teamIdleRootSend.SelectedItem = _model.TeamIdleRootSendOptions.FirstOrDefault(option =>
                string.Equals(option.Id, teamReports.EffectiveIdleRootSend, StringComparison.OrdinalIgnoreCase));
            _effective.Text = _model.EffectiveShellText;
            _status.Text = _model.Status ?? string.Empty;
            _status.IsVisible = _model.HasError;
            IsEnabled = _model.IsAvailable;
            foreach (var sync in _lockSyncs) sync();
            RenderKernelPolicies();
        }
        finally { _syncing = false; }
    }

    private void RenderKernelPolicies()
    {
        _policyHost.Children.Clear();
        if (_model is null || !_model.IsPolicyAvailable) return;
        var p = _model.Policy;

        // ── 写入隔离（OS 写沙箱）──
        var rootInput = Input("完整目录路径", "advanced-writable-root-input");
        var addRootBtn = Button("添加", () =>
        {
            if (_model.AddWritableRoot(rootInput.Text ?? "")) rootInput.Text = "";
        }, "advanced-add-writable-root");

        var isoRows = new List<Control>
        {
            PolicyToggle("Windows 写入隔离", p.WriteIsolation, (x, v) => x with { WriteIsolation = v }, "advanced-isolate-writes", "ShieldCheckmark", SecurityPolicyKeys.WriteIsolation),
            PolicyToggle("完全权限时关闭隔离", p.DisableIsolationInFullMode, (x, v) => x with { DisableIsolationInFullMode = v }, "advanced-isolate-bypass-full", null, SecurityPolicyKeys.DisableIsolationInFull),
            Panel(Actions(rootInput, addRootBtn, PolicyLockButton(SecurityPolicyKeys.WritableRoots, "advanced-writable-roots-lock")))
        };
        foreach (var root in p.WritableRoots)
        {
            var captured = root;
            isoRows.Add(SettingsLayout.Row(captured, null, Button("删除", () => _model.RemoveWritableRoot(captured)), "Folder"));
        }
        _policyHost.Children.Add(SettingsLayout.GroupHeader("写入隔离"));
        _policyHost.Children.Add(SettingsLayout.Group(isoRows.ToArray()));

        // ── 模型授权（全局 + 按项目覆写）──
        var grantRows = ModelAuthority.Labels.Select(pair =>
            (Control)PolicyToggle(pair.Value, p.ModelGrants.HasFlag(pair.Key),
                (x, enabled) => x with { ModelGrants = enabled ? x.ModelGrants | pair.Key : x.ModelGrants & ~pair.Key },
                "advanced-grant-" + pair.Key, "Key", "fumo.model-grant." + pair.Key.ToString().ToLowerInvariant())).ToList();

        var projectInput = Input("按项目覆写：完整项目路径", "advanced-project-grant-path");
        var addProjectBtn = Button("添加项目覆写", () =>
        {
            if (_model.AddProjectModelGrant(projectInput.Text ?? "")) projectInput.Text = "";
        }, "advanced-add-project-grant");
        grantRows.Add(Panel(Actions(projectInput, addProjectBtn)));
        foreach (var entry in p.ProjectModelGrants.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var projPath = entry.Key;
            var projGrants = entry.Value;
            var checks = new List<Control>();
            foreach (var label in ModelAuthority.Labels)
            {
                var flag = label.Key;
                var cb = new CheckBox { Content = label.Value, IsChecked = projGrants.HasFlag(flag) };
                cb.IsCheckedChanged += (_, _) =>
                {
                    if (!_syncing) _model.UpdateProjectModelGrant(projPath, flag, cb.IsChecked == true);
                };
                checks.Add(cb);
            }
            grantRows.Add(Panel(
                SettingsLayout.Row(projPath, null, Button("删除", () => _model.RemoveProjectModelGrant(projPath)), "Folder"),
                Actions(checks.ToArray())));
        }
        var grantGroup = SettingsLayout.Group(grantRows.ToArray());
        _policyHost.Children.Add(SettingsLayout.CollapsibleGroupHeader("模型授权", grantGroup, ModelAuthority.Labels.Count + p.ProjectModelGrants.Count));
        _policyHost.Children.Add(grantGroup);

        _policyHost.Children.Add(SettingsLayout.Row("恢复内核策略默认", null,
            Button("恢复默认", () => _model.ResetKernelPolicies(), "advanced-kernel-policy-reset"), "ArrowUndo"));
    }

    private Border PolicyToggle(string title, bool value, Func<SecuritySettings, bool, SecuritySettings> change, string id,
        string? icon = null, string? lockKey = null)
    {
        var toggle = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "" };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, title);
        var reverting = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncing || reverting || _model is null) return;
            if (_model.SavePolicy(s => change(s, toggle.IsChecked == true))) return;
            reverting = true;
            toggle.IsChecked = !toggle.IsChecked;
            reverting = false;
        };
        var row = SettingsLayout.ToggleRow(title, null, toggle, icon);
        if (lockKey is not null && row.Child is Grid grid && grid.Children.OfType<Border>().FirstOrDefault()?.Child is StackPanel host)
            host.Children.Add(PolicyLockButton(lockKey, id + "-lock"));
        return row;
    }

    private Border WithFumoLock(Border row, string key) =>
        AttachStaticLock(row, key, "advanced-lock-" + key, () => _model?.IsLocked(key) == true, () => _model?.ToggleFumoLock(key));

    private Border WithTeamLock(Border row, string key) =>
        AttachStaticLock(row, key, "advanced-lock-" + key, () => _model?.IsLocked(key) == true, () => _model?.ToggleTeamReportLock(key));

    private Button StaticLockButton(string key, string automationId)
    {
        var btn = CreateLockButton(key, automationId, () => _model?.IsLocked(key) == true, () => _model?.ToggleLock(key));
        _lockSyncs.Add(() => UpdateLockButton(btn, key, _model?.IsLocked(key) == true));
        UpdateLockButton(btn, key, _model?.IsLocked(key) == true);
        return btn;
    }

    private Border AttachStaticLock(Border row, string key, string automationId, Func<bool> readLocked, Action toggleLock)
    {
        var btn = CreateLockButton(key, automationId, readLocked, toggleLock);
        _lockSyncs.Add(() => UpdateLockButton(btn, key, readLocked()));
        UpdateLockButton(btn, key, readLocked());
        AppendLockControl(row, btn);
        return row;
    }

    private Button PolicyLockButton(string lockKey, string automationId)
    {
        var btn = CreateLockButton(lockKey, automationId,
            () => _model?.IsLocked(lockKey) == true,
            () => _model?.TogglePolicyLock(lockKey));
        UpdateLockButton(btn, lockKey, _model?.IsLocked(lockKey) == true);
        return btn;
    }

    private static Button CreateLockButton(string key, string automationId, Func<bool> readLocked, Action toggleLock)
    {
        var btn = new Button { Padding = new Avalonia.Thickness(8, 3), VerticalAlignment = VerticalAlignment.Center };
        btn.Classes.Add("subtle");
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += (_, _) =>
        {
            toggleLock();
            UpdateLockButton(btn, key, readLocked());
        };
        return btn;
    }

    private static void UpdateLockButton(Button btn, string key, bool locked)
    {
        btn.Content = locked ? "已锁" : "未锁";
        AutomationProperties.SetName(btn, locked ? $"解锁 {key}" : $"锁定 {key}");
    }

    private static void AppendLockControl(Border row, Control control)
    {
        if (row.Child is not Grid grid) return;
        var hostBorder = grid.Children.OfType<Border>().FirstOrDefault();
        if (hostBorder is null) return;
        if (hostBorder.Child is StackPanel stack && stack.Orientation == Orientation.Horizontal)
        {
            stack.Children.Add(control);
            return;
        }
        var existing = hostBorder.Child;
        hostBorder.Child = null;
        var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (existing is not null) wrap.Children.Add(existing);
        wrap.Children.Add(control);
        hostBorder.Child = wrap;
    }

    private static TextBox Input(string placeholder, string id)
    {
        var box = new TextBox { PlaceholderText = placeholder, MinWidth = 300, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, placeholder);
        return box;
    }

    private static Button Button(string text, Action action, string? id = null)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, text);
        if (id is not null) AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        return button;
    }

    private static WrapPanel Actions(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var c in controls) wrap.Children.Add(c);
        return wrap;
    }

    private static Border Panel(params Control[] controls)
    {
        var stack = new StackPanel { Spacing = 8 };
        foreach (var c in controls) stack.Children.Add(c);
        var panel = new Border { Child = stack };
        panel.Classes.Add("settingsPanel");
        return panel;
    }
}
