using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.Views;

/// <summary>设置 → 高级：由 <see cref="CapabilityRegistry"/> 驱动 FUMO 内核参数、团队汇报、写入隔离、模型授权、团队派发边界与元侧边栏/灵动岛总控。</summary>
public sealed class AdvancedSettingsView : UserControl
{
    private AdvancedSettingsViewModel? _model;
    private bool _syncing;
    private readonly ComboBox _shell = new() { MinWidth = 220 };
    private readonly TextBlock _status = SettingsLayout.Note(string.Empty, warning: true);
    private readonly StackPanel _body = new() { Spacing = 0 };
    private readonly List<Action> _refreshActions = [];

    public AdvancedSettingsView()
    {
        AutomationProperties.SetAutomationId(_shell, "advanced-fumo-shell");
        _status.IsVisible = false;

        _shell.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _shell.SelectedItem is AdvancedSettingsViewModel.ShellOption option)
                _model?.SetShell(option.Id);
        };

        Content = _body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as AdvancedSettingsViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            RebuildOrSync();
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible) _model?.Refresh();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => RebuildOrSync();

    private void RebuildOrSync()
    {
        if (_model is null)
        {
            _body.Children.Clear();
            return;
        }
        BuildPage();
        Sync();
    }

    private void BuildPage()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            _body.Children.Clear();
            _refreshActions.Clear();

            var locks = _model.PermissionLocks;
            var entries = CapabilityRegistry.EntriesForPage(SettingsSections.Advanced);

            // ── 1. FUMO 内核运行与检查点 ──
            var shellEntry = entries.FirstOrDefault(e => e.Key == "fumo.shell");
            var shellRow = SettingsLayout.Row(shellEntry?.Title ?? "命令解释器", " ", _shell, shellEntry?.Ui?.Icon ?? "Terminal");
            var effText = shellRow.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));
            AutomationProperties.SetAutomationId(effText, "advanced-fumo-shell-effective");
            if (shellEntry is not null && locks is not null)
            {
                var shellLock = SettingsLockControl.Create(
                    shellEntry, locks, () => JsonSerializer.SerializeToElement(_model.SelectedShellId),
                    msg => _model.ReportError(msg), () => Sync(), "advanced-lock-fumo.shell");
                AppendInline(shellRow, shellLock);
                _refreshActions.Add(() => SettingsLockControl.Refresh(shellLock, shellEntry, locks));
            }
            _refreshActions.Add(() => effText.Text = _model.EffectiveShellText);

            var fumoControls = new List<Control> { shellRow };
            foreach (var entry in entries.Where(e => e.Ui?.Group == "运行与检查点" && e.Key != "fumo.shell"))
            {
                var binding = CreateFumoBinding(entry, locks);
                if (binding is null) continue;
                var rendered = SettingsEntryRenderer.Render(binding);
                fumoControls.Add(rendered.Row);
                _refreshActions.Add(rendered.Refresh);
            }

            if (CapabilityRegistry.TryResolve(CapabilityRegistry.SessionApproval, out var approvalDef) && locks is not null)
            {
                var approvalLock = SettingsLockControl.Create(
                    approvalDef, locks, null, msg => _model.ReportError(msg), () => Sync(), "advanced-lock-session.approval");
                var approvalDesc = $"{approvalDef.Description}（支持开关锁 + 范围锁：Full / Automatic / Rules / Human）";
                fumoControls.Add(SettingsLayout.Row("会话审批档位锁（session.approval）", approvalDesc, approvalLock, "ShieldCheckmark"));
                _refreshActions.Add(() => SettingsLockControl.Refresh(approvalLock, approvalDef, locks));
            }

            var reset = Button("恢复默认", () => _model.Reset(), "advanced-fumo-reset");
            fumoControls.Add(SettingsLayout.Row("恢复 FUMO 默认设置", null, reset, "ArrowUndo"));

            _body.Children.Add(SettingsLayout.GroupHeader("FUMO 内核", first: true));
            _body.Children.Add(SettingsLayout.Group(fumoControls.ToArray()));

            // ── 2. 团队协作汇报 ──
            var teamControls = new List<Control>();
            foreach (var entry in entries.Where(e => e.Ui?.Group == "团队协作汇报"))
            {
                var binding = CreateTeamBinding(entry, locks);
                if (binding is null) continue;
                var rendered = SettingsEntryRenderer.Render(binding);
                teamControls.Add(rendered.Row);
                _refreshActions.Add(rendered.Refresh);
            }
            if (teamControls.Count > 0)
            {
                _body.Children.Add(SettingsLayout.GroupHeader("团队协作回报"));
                _body.Children.Add(SettingsLayout.Group(teamControls.ToArray()));
            }

            // ── 3. 元侧边栏与灵动岛总控（SurfaceControl）──
            var surfaceControls = new List<Control>();
            foreach (var entry in entries.Where(e => e.Kind == EntryKind.SurfaceControl))
            {
                var rendered = SettingsEntryRenderer.Render(CreateSurfaceControlBinding(entry, locks));
                surfaceControls.Add(rendered.Row);
                _refreshActions.Add(rendered.Refresh);
            }
            if (surfaceControls.Count > 0)
            {
                _body.Children.Add(SettingsLayout.GroupHeader("元侧边栏与灵动岛权限"));
                _body.Children.Add(SettingsLayout.Group(surfaceControls.ToArray()));
            }

            _body.Children.Add(_status);

            // ── 4. 安全中心关联内核策略（写入隔离 / 模型授权 / 团队派发边界）──
            if (_model.IsPolicyAvailable)
                RenderKernelPolicies(entries, locks);
        }
        finally { _syncing = false; }
    }

    private void Sync()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            if (!ReferenceEquals(_shell.ItemsSource, _model.ShellOptions)) _shell.ItemsSource = _model.ShellOptions;
            _shell.SelectedItem = _model.ShellOptions.FirstOrDefault(option =>
                string.Equals(option.Id, _model.SelectedShellId, StringComparison.OrdinalIgnoreCase));
            _status.Text = _model.Status ?? string.Empty;
            _status.IsVisible = _model.HasError;
            IsEnabled = _model.IsAvailable;
            foreach (var refresh in _refreshActions) refresh();
        }
        finally { _syncing = false; }
    }

    private SettingEntryBinding? CreateFumoBinding(RegistryEntry entry, IPermissionLocks? locks)
    {
        if (_model is null) return null;
        var autoId = entry.Key switch
        {
            "fumo.shell-profile" => "advanced-fumo-shell-profile",
            "fumo.command-timeout" => "advanced-fumo-command-timeout",
            "fumo.allow-command-timeout-override" => "advanced-fumo-allow-command-timeout-override",
            "fumo.native-web-search" => "advanced-fumo-native-web-search",
            SettingKeys.FumoCheckpoints => "advanced-fumo-checkpoints",
            "fumo.project-doc-max-chars" => "advanced-fumo-project-doc-max",
            "fumo.rules-max-chars" => "advanced-fumo-rules-max",
            _ => "advanced-" + entry.Key,
        };
        return new SettingEntryBinding(
            entry,
            ReadValue: () => entry.Key switch
            {
                "fumo.shell-profile" => _model.Current.LoadShellProfile,
                "fumo.command-timeout" => _model.Current.CommandTimeoutSeconds,
                "fumo.allow-command-timeout-override" => _model.Current.AllowCommandTimeoutOverride,
                "fumo.native-web-search" => _model.Current.NativeWebSearch,
                SettingKeys.FumoCheckpoints => _model.SelectedCheckpointsMode,
                "fumo.project-doc-max-chars" => _model.Current.ProjectDocMaxChars,
                "fumo.rules-max-chars" => _model.Current.RulesMaxChars,
                _ => null,
            },
            WriteValue: v =>
            {
                switch (entry.Key)
                {
                    case "fumo.shell-profile": _model.SetLoadProfile(v is true); break;
                    case "fumo.command-timeout": _model.SetCommandTimeout(Convert.ToInt32(v)); break;
                    case "fumo.allow-command-timeout-override": _model.SetAllowCommandTimeoutOverride(v is true); break;
                    case "fumo.native-web-search": _model.SetNativeWebSearch(v is true); break;
                    case SettingKeys.FumoCheckpoints: _model.SetCheckpoints(v?.ToString() ?? FumoSettings.CheckpointsAuto); break;
                    case "fumo.project-doc-max-chars": _model.SetProjectDocMaxChars(Convert.ToInt32(v)); break;
                    case "fumo.rules-max-chars": _model.SetRulesMaxChars(Convert.ToInt32(v)); break;
                }
            },
            Locks: locks,
            ControlAutomationId: autoId,
            LockAutomationId: "advanced-lock-" + entry.Key,
            AfterChange: () => Sync());
    }

    private SettingEntryBinding? CreateTeamBinding(RegistryEntry entry, IPermissionLocks? locks)
    {
        if (_model is null) return null;
        var autoId = entry.Key switch
        {
            SettingKeys.TeamCompletionDelivery => "advanced-team-completion-delivery",
            SettingKeys.TeamBusyOperatorSend => "advanced-team-busy-operator-send",
            SettingKeys.TeamIdleRootSend => "advanced-team-idle-root-send",
            _ => "advanced-" + entry.Key,
        };
        return new SettingEntryBinding(
            entry,
            ReadValue: () => entry.Key switch
            {
                SettingKeys.TeamCompletionDelivery => _model.TeamReports.EffectiveCompletionDelivery,
                SettingKeys.TeamBusyOperatorSend => _model.TeamReports.EffectiveBusyOperatorSend,
                SettingKeys.TeamIdleRootSend => _model.TeamReports.EffectiveIdleRootSend,
                _ => null,
            },
            WriteValue: v =>
            {
                var mode = v?.ToString() ?? "";
                switch (entry.Key)
                {
                    case SettingKeys.TeamCompletionDelivery: _model.SetTeamCompletionDelivery(mode); break;
                    case SettingKeys.TeamBusyOperatorSend: _model.SetTeamBusyOperatorSend(mode); break;
                    case SettingKeys.TeamIdleRootSend: _model.SetTeamIdleRootSend(mode); break;
                }
            },
            Locks: locks,
            ControlAutomationId: autoId,
            LockAutomationId: "advanced-lock-" + entry.Key,
            AfterChange: () => Sync());
    }

    private SettingEntryBinding CreateSurfaceControlBinding(RegistryEntry entry, IPermissionLocks? locks)
    {
        return new SettingEntryBinding(
            entry,
            ReadValue: () => _model!.SurfaceControls.Read(entry.Key),
            WriteValue: v => _model!.SetSurfaceControl(entry.Key, v),
            Locks: locks,
            ControlAutomationId: "advanced-" + entry.Key,
            LockAutomationId: "advanced-lock-" + entry.Key,
            AfterChange: () => Sync());
    }

    private void RenderKernelPolicies(IReadOnlyList<RegistryEntry> entries, IPermissionLocks? locks)
    {
        if (_model is null) return;
        var p = _model.Policy;

        // ── 写入隔离（OS 写沙箱）──
        var isoControls = new List<Control>();
        foreach (var key in new[] { SecurityPolicyKeys.WriteIsolation, SecurityPolicyKeys.DisableIsolationInFull })
        {
            var def = entries.FirstOrDefault(e => e.Key == key);
            if (def is null) continue;
            var autoId = key == SecurityPolicyKeys.WriteIsolation ? "advanced-isolate-writes" : "advanced-isolate-bypass-full";
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                def,
                ReadValue: () => SecurityPolicyKeys.Read(_model.Policy, key),
                WriteValue: v => _model.SetDispatchFromRegistry(key, v is true ? "true" : "false"),
                Locks: locks,
                ControlAutomationId: autoId,
                LockAutomationId: autoId + "-lock",
                IsEnabled: () => key != SecurityPolicyKeys.DisableIsolationInFull || SecurityPolicyKeys.IsWriteIsolationSupported,
                AfterChange: () => Sync()));
            isoControls.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }

        var rootInput = Input("完整目录路径", "advanced-writable-root-input");
        var addRootBtn = Button("添加", () =>
        {
            if (_model.AddWritableRoot(rootInput.Text ?? "")) rootInput.Text = "";
        }, "advanced-add-writable-root");
        var rootControls = new List<Control> { rootInput, addRootBtn };
        if (CapabilityRegistry.TryResolve(SecurityPolicyKeys.WritableRoots, out var rootsDef) && locks is not null)
        {
            var rootsLock = SettingsLockControl.Create(
                rootsDef,
                locks,
                () => JsonSerializer.SerializeToElement(_model.Policy.WritableRoots),
                msg => _model.ReportError(msg),
                () => Sync(),
                "advanced-writable-roots-lock");
            rootControls.Add(rootsLock);
            _refreshActions.Add(() => SettingsLockControl.Refresh(rootsLock, rootsDef, locks));
        }
        isoControls.Add(Panel(Actions(rootControls.ToArray())));
        foreach (var root in p.WritableRoots)
        {
            var captured = root;
            isoControls.Add(SettingsLayout.Row(captured, null, Button("删除", () => _model.RemoveWritableRoot(captured)), "Folder"));
        }
        _body.Children.Add(SettingsLayout.GroupHeader("写入隔离"));
        _body.Children.Add(SettingsLayout.Group(isoControls.ToArray()));

        // ── 模型授权（全局 + 按项目覆写）──
        var grantRows = new List<Control>();
        foreach (var pair in ModelAuthority.Labels)
        {
            var key = "fumo.model-grant." + pair.Key.ToString().ToLowerInvariant();
            var def = entries.FirstOrDefault(e => e.Key == key);
            if (def is null) continue;
            var autoId = "advanced-grant-" + pair.Key;
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                def,
                ReadValue: () => _model.Policy.ModelGrants.HasFlag(pair.Key),
                WriteValue: v =>
                {
                    var enabled = v is true;
                    _model.SavePolicy(x => x with { ModelGrants = enabled ? x.ModelGrants | pair.Key : x.ModelGrants & ~pair.Key });
                },
                Locks: locks,
                ControlAutomationId: autoId,
                LockAutomationId: autoId + "-lock",
                AfterChange: () => Sync()));
            grantRows.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }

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
        _body.Children.Add(SettingsLayout.CollapsibleGroupHeader("模型授权", grantGroup, ModelAuthority.Labels.Count + p.ProjectModelGrants.Count));
        _body.Children.Add(grantGroup);

        // ── 团队派发边界（全量 19 项单表投影）──
        var dispatchRows = new List<Control>();
        foreach (var entry in entries.Where(e => e.Ui?.Group == "团队派发边界"))
        {
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                entry,
                ReadValue: () => ReadDispatchForUi(_model.Policy, entry.Key),
                WriteValue: v =>
                {
                    var text = v switch
                    {
                        null => "null",
                        bool b => b ? "true" : "false",
                        IEnumerable<string> seq => string.Join(',', seq),
                        _ => v.ToString() ?? ""
                    };
                    _model.SetDispatchFromRegistry(entry.Key, text);
                },
                Locks: locks,
                ControlAutomationId: "advanced-" + entry.Key,
                LockAutomationId: "advanced-lock-" + entry.Key,
                AfterChange: () => Sync()));
            dispatchRows.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }
        if (dispatchRows.Count > 0)
        {
            var dispatchGroup = SettingsLayout.Group(dispatchRows.ToArray());
            _body.Children.Add(SettingsLayout.CollapsibleGroupHeader("团队派发边界", dispatchGroup, dispatchRows.Count));
            _body.Children.Add(dispatchGroup);
        }

        _body.Children.Add(SettingsLayout.Row("恢复内核策略默认", null,
            Button("恢复默认", () => _model.ResetKernelPolicies(), "advanced-kernel-policy-reset"), "ArrowUndo"));
    }

    private static object? ReadDispatchForUi(SecuritySettings policy, string key)
    {
        var raw = SecurityPolicyKeys.Read(policy, key);
        if (raw is IEnumerable<string> seq)
            return string.Join(", ", seq);
        return raw;
    }

    private static void AppendInline(Border row, Control control)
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
