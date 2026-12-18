using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.App.Features.Plugins;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>设置 → 浏览器（内置浏览器按平台可用性门控，外部浏览器控制桥跨平台可用）。</summary>
public sealed partial class WorkbenchSectionsView
{
    private void RenderBrowserSettings(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        var browser = _browserSettings;
        if (browser is null)
        {
            Group(rows, "浏览器", SettingsLayout.Row("浏览器设置尚未就绪", null, null));
            return;
        }

        var permControls = new System.Collections.Generic.List<Control>();
        AddBrowserEntry(permControls, browser, CapabilityRegistry.BrowserEnabled,
            () => browser.BrowserUseEnabled,
            v => browser.BrowserUseEnabled = v is true);
        AddBrowserEntry(permControls, browser, CapabilityRegistry.BrowserSiteTools,
            () => browser.EnableSiteTools,
            v => browser.EnableSiteTools = v is true);
        AddBrowserEntry(permControls, browser, CapabilityRegistry.BrowserDefaultBrowse,
            () => BrowserSettings.PermissionModes[Math.Clamp(browser.DefaultBrowsePermissionIndex, 0, BrowserSettings.PermissionModes.Length - 1)],
            v =>
            {
                var idx = Array.IndexOf(BrowserSettings.PermissionModes, v?.ToString() ?? "approval");
                if (idx >= 0) browser.DefaultBrowsePermissionIndex = idx;
            });
        AddBrowserEntry(permControls, browser, CapabilityRegistry.BrowserDefaultDownload,
            () => BrowserSettings.PermissionModes[Math.Clamp(browser.DefaultDownloadPermissionIndex, 0, BrowserSettings.PermissionModes.Length - 1)],
            v =>
            {
                var idx = Array.IndexOf(BrowserSettings.PermissionModes, v?.ToString() ?? "approval");
                if (idx >= 0) browser.DefaultDownloadPermissionIndex = idx;
            });
        if (permControls.Count > 0)
            Group(rows, "权限与智能体控制", permControls.ToArray());

        Group(rows, "开发者模式", BuildCdpRow(vm));

        Group(rows, "设备自带浏览器扩展",
            HostToggleRow("启用外部浏览器控制桥", null, () => browser.ExternalBrowserEnabled, value => browser.ExternalBrowserEnabled = value, "PuzzlePiece"),
            HostTextFieldRow("扩展端口", null,
                () => browser.ExternalBrowserPort.ToString(), value => { if (int.TryParse(value, out var port)) browser.ExternalBrowserPort = port; }),
            HostTextFieldRow("配对 PIN", null, () => browser.ExternalBrowserPin, value => browser.ExternalBrowserPin = value),
            BuildExternalBrowserStatusRow(browser));

        if (browser.HasLoadError)
            rows.Children.Add(SettingsLayout.Note("browser-settings.json 加载失败：" + browser.LoadError, warning: true));
        if (!string.IsNullOrWhiteSpace(browser.Status))
            rows.Children.Add(SettingsLayout.Note(browser.Status));
        rows.Children.Add(SettingsLayout.Note("配置文件：" + browser.SettingsPath));
    }

    private Control BuildCdpRow(WorkbenchCustomizationViewModel vm)
    {
        var browser = _browserSettings;
        var toggle = new ToggleSwitch
        {
            OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center, IsEnabled = false,
        };
        AutomationProperties.SetAutomationId(toggle, "settings-browser-cdp-toggle");
        var applying = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_refreshing || applying || !toggle.IsEnabled || browser is null) return;
            applying = true;
            try { browser.EnableFullCdpAccess = toggle.IsChecked == true; }
            finally { applying = false; }
        };

        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 20 };
        state.Classes.Add("settingsRowDesc");
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        note.Classes.Add("settingsRowDesc");
        AutomationProperties.SetAutomationId(note, "settings-browser-cdp-note");

        void Sync()
        {
            var enabled = PluginAccess.AdvancedControlEnabled(vm);
            toggle.IsEnabled = enabled;
            applying = true;
            try { toggle.IsChecked = enabled && (browser?.EnableFullCdpAccess == true); }
            finally { applying = false; }
            state.Text = enabled ? (browser?.EnableFullCdpAccess == true ? "开" : "关") : "不可用";
            note.Text = PluginAccess.Status(vm);
            note.IsVisible = !enabled;
        }

        _bindings.Add(_ => Sync());
        Sync();

        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        host.Children.Add(state);
        host.Children.Add(toggle);
        if (browser is not null) host.Children.Add(BrowserLockButton(browser, "browser.full-cdp"));
        var cdpDef = CapabilityRegistry.TryResolve(CapabilityRegistry.BrowserFullCdp, out var resolvedCdp) ? resolvedCdp : null;
        var cdpDesc = cdpDef is null
            ? "仅开关锁"
            : $"{cdpDef.Description}（仅开关锁）";
        var layout = new StackPanel();
        layout.Children.Add(SettingsLayout.Row(cdpDef?.Title ?? "启用完整 CDP 访问权限 (Chrome DevTools Protocol)", cdpDesc, host, cdpDef?.Ui?.Icon ?? "Code"));
        layout.Children.Add(note);
        return layout;
    }

    private void AddBrowserEntry(
        System.Collections.Generic.List<Control> target,
        BrowserSettingsViewModel browser,
        string key,
        Func<object?> readValue,
        Action<object?> writeValue)
    {
        if (!CapabilityRegistry.TryResolve(key, out var def)) return;
        var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
            def,
            ReadValue: readValue,
            WriteValue: writeValue,
            Locks: browser.PermissionLocks,
            ControlAutomationId: "settings-browser-" + key,
            LockAutomationId: "browser-lock-" + key,
            AfterChange: () => { browser.RefreshLocks(); }));
        target.Add(rendered.Row);
        _bindings.Add(_ => rendered.Refresh());
    }

    private Control WithBrowserLock(Control control, BrowserSettingsViewModel browser, string key)
    {
        if (control is not Border row || row.Child is not Grid grid) return control;
        var hostBorder = grid.Children.OfType<Border>().FirstOrDefault();
        if (hostBorder is null) return control;
        var btn = BrowserLockButton(browser, key);
        if (hostBorder.Child is StackPanel stack && stack.Orientation == Orientation.Horizontal)
        {
            stack.Children.Add(btn);
            return control;
        }
        var existing = hostBorder.Child;
        hostBorder.Child = null;
        var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (existing is not null) wrap.Children.Add(existing);
        wrap.Children.Add(btn);
        hostBorder.Child = wrap;
        return control;
    }

    private Control BrowserLockButton(BrowserSettingsViewModel browser, string key)
    {
        if (CapabilityRegistry.TryResolve(key, out var entry) && browser.PermissionLocks is { } locks)
        {
            var ctrl = SettingsLockControl.Create(
                entry,
                locks,
                onChanged: browser.RefreshLocks,
                automationId: "browser-lock-" + key);
            _bindings.Add(_ => SettingsLockControl.Refresh(ctrl, entry, locks));
            return ctrl;
        }
        var btn = new Button { Padding = new Thickness(8, 3), VerticalAlignment = VerticalAlignment.Center };
        btn.Classes.Add("subtle");
        AutomationProperties.SetAutomationId(btn, "browser-lock-" + key);
        void Sync()
        {
            var locked = browser.IsLocked(key);
            btn.Content = locked ? "已锁" : "未锁";
            AutomationProperties.SetName(btn, locked ? $"解锁 {key}" : $"锁定 {key}");
        }
        btn.Click += (_, _) => { browser.ToggleLock(key); Sync(); };
        _bindings.Add(_ => Sync());
        Sync();
        return btn;
    }

    private Control BuildExternalBrowserStatusRow(BrowserSettingsViewModel browser)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        status.Classes.Add("settingsRowDesc");
        var path = new TextBlock { TextWrapping = TextWrapping.Wrap };
        path.Classes.Add("settingsRowDesc");
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        details.Classes.Add("settingsRowDesc");
        var open = new Button { Content = "打开扩展目录" };
        AutomationProperties.SetAutomationId(open, "external-browser-open-extension");
        open.Click += (_, _) =>
        {
            var directory = browser.ExternalBrowserExtensionPath;
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        var copy = new Button { Content = "复制配对信息" };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            var text = $"FuFuCode 外部浏览器扩展\n端口：{browser.ExternalBrowserActualPort}\nPIN：{browser.ExternalBrowserPin}\n扩展目录：{browser.ExternalBrowserExtensionPath}";
            try { await clipboard.SetTextAsync(text); }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(open);
        buttons.Children.Add(copy);
        var panel = new StackPanel { Spacing = 6, MinWidth = 260 };
        panel.Children.Add(status);
        panel.Children.Add(path);
        panel.Children.Add(details);
        panel.Children.Add(buttons);

        void Sync()
        {
            status.Text = browser.ExternalBrowserStatus;
            path.Text = "扩展目录：" + (string.IsNullOrWhiteSpace(browser.ExternalBrowserExtensionPath)
                ? "未生成"
                : browser.ExternalBrowserExtensionPath);
            open.IsEnabled = !string.IsNullOrWhiteSpace(browser.ExternalBrowserExtensionPath) &&
                             Directory.Exists(browser.ExternalBrowserExtensionPath);
            var browserName = string.IsNullOrWhiteSpace(browser.ExternalBrowserName) ? "未识别浏览器" : browser.ExternalBrowserName;
            var page = string.IsNullOrWhiteSpace(browser.ExternalBrowserActiveUrl) ? "无活动页面" : browser.ExternalBrowserActiveUrl;
            var capabilities = string.IsNullOrWhiteSpace(browser.ExternalBrowserCapabilities) ? "未上报" : browser.ExternalBrowserCapabilities;
            details.Text = $"{browserName} · {browser.ExternalBrowserTabCount} 个标签页\n当前页：{page}\n能力：{capabilities}";
        }
        browser.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(browser.ExternalBrowserStatus) or nameof(browser.ExternalBrowserConnected) or
                nameof(browser.ExternalBrowserActualPort) or nameof(browser.ExternalBrowserExtensionPath) or
                nameof(browser.ExternalBrowserName) or nameof(browser.ExternalBrowserActiveUrl) or
                nameof(browser.ExternalBrowserTabCount) or nameof(browser.ExternalBrowserCapabilities))
                Sync();
        };
        Sync();
        return SettingsLayout.Row("扩展连接状态", null, panel, "PuzzlePiece");
    }
}
