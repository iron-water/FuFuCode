using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Features.Shortcuts;

namespace FuFuCode.App.Views;

/// <summary>快捷键：绑定加载、动作清单与标签刷新、可配置快捷键的路由（含原生子窗口按键转交）。</summary>
internal sealed class ShortcutRouting(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal ShortcutManagerViewModel Manager { get; set; } = null!;
    internal ShortcutsPage Page { get; set; } = null!;
    internal ShortcutAction[] Actions { get; set; } = [];
    private string _shortcutActionSignature = "";
    internal ShortcutManagerViewModel ShortcutsForTesting => Manager;

    internal void InitializeShortcuts()
    {
        var store = new ShortcutBindingsStore(Program.SelfTestDataRoot ?? _shell.Options.CreateAppDataLayout().Root);
        Manager = new(() => store);
        SyncShortcutCatalog();
        Manager.Changed += UpdateShortcutLabels;
        Page = new(Manager) { CompositionProbe = IsShortcutCompositionActive };
        _shell.Actions.Changed += OnShortcutCapabilitiesChanged;
        UpdateShortcutLabels();
    }

    private void SyncShortcutCatalog()
    {
        var signature = string.Join("|", _shell.Actions.Actions.Select(action => action.Id).OrderBy(id => id, StringComparer.Ordinal));
        if (signature == _shortcutActionSignature) return;
        _shortcutActionSignature = signature;
        Actions = _shell.Actions.Actions.Select(action => new ShortcutAction(action.Id, action.Title, action.Group,
            ShortcutDefaults.ScopeOf(action.Id), ShortcutDefaults.DefaultGestures(action.Id, action.Shortcut), action.Description)).ToArray();
        Manager.SetActions(Actions, _shell.Actions.GetDisabledReason);
        UpdateShortcutLabels();
    }

    internal void UpdateShortcutLabels()
    {
        _shell.Actions.UpdateShortcutLabels(Label);
        foreach (var page in _shell.WorkbenchPages.Values)
            page.WorkspacePage?.UpdateShortcutLabels(Label);
        string Label(string id) => Actions.FirstOrDefault(action => action.Id == id) is { } action ? Manager.BindingText(action) : string.Empty;
    }

    internal void OnShortcutCapabilitiesChanged()
    {
        SyncShortcutCatalog();
        foreach (var row in Manager.Rows)
            row.RefreshUnavailable(() => _shell.Actions.GetDisabledReason(row.Id));
    }

    internal bool IsShortcutCompositionActive() => IsShortcutCompositionActive(_shell.Window.FocusManager?.GetFocusedElement() as Control);
    internal static bool IsShortcutCompositionActive(Control? focused) =>
        focused?.GetVisualDescendants()
            .OfType<TextPresenter>().Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText)) == true;

    internal bool RouteConfiguredShortcut(KeyEventArgs e, Control? focused)
    {
        if (Manager is null) return false;
        if (_shell.TerminalPage is { } terminalPage &&
            (ReferenceEquals(focused, terminalPage.View) || focused?.GetVisualAncestors().Any(x => ReferenceEquals(x, terminalPage.View)) == true))
            return TryScope(ShortcutScope.Terminal);
        if (focused is TextBox && TryScope(ShortcutScope.Editor)) return true;
        if (_shell.WorkbenchPages.ContainsKey("browser"))
        {
            var browserContent = _shell.WorkbenchPages["browser"].Content;
            if ((ReferenceEquals(focused, browserContent) || focused?.GetVisualAncestors().Any(x => ReferenceEquals(x, browserContent)) == true) &&
                TryScope(ShortcutScope.Browser))
                return true;
        }
        if (_shell.ViewModel?.IsChatPage == true && TryScope(ShortcutScope.Chat)) return true;
        return TryScope(ShortcutScope.Global);

        bool TryScope(ShortcutScope scope)
        {
            var candidates = Actions.Where(action => action.Scope == scope &&
                Manager.EffectiveGestures(action).Any(gesture => gesture.Key == e.Key && gesture.Modifiers == e.KeyModifiers)).ToArray();
            if (candidates.Length == 0) return false;
            if (candidates.Length == 1 && candidates[0].Id == "terminal.copy-or-interrupt" && focused is TextBox text &&
                (!ReferenceEquals(text, _shell.TerminalPage?.CommandInput) || !string.IsNullOrEmpty(text.SelectedText))) return false;
            if (candidates.Length > 1)
            {
                _shell.ViewModel?.Timeline.AddNotification("快捷键冲突，请在设置中修改：" + string.Join("、", candidates.Select(action => action.Title)));
                return true;
            }
            _ = _shell.Actions.ExecuteAsync(candidates[0].Id);
            return true;
        }
    }

    /// <summary>供包含原生子窗口的扩展（例如 WebView2）按作用域路由 Win32 虚拟键快捷键。</summary>
    internal bool TryRouteScopedNativeShortcut(
        string scopeName, uint virtualKey, KeyModifiers modifiers,
        IReadOnlyCollection<string> knownActionIds, Action<string> dispatch)
    {
        if (Manager is null || Page?.IsRecording == true) return false;
        if (!Enum.TryParse<ShortcutScope>(scopeName, ignoreCase: true, out var scope)) return false;

        var matches = Actions.Where(a => a.Scope == scope &&
            Manager.EffectiveGestures(a).Any(g => VirtualKeyOf(g.Key) == virtualKey && g.Modifiers == modifiers)).ToArray();
        if (matches.Length == 0)
        {
            return knownActionIds.SelectMany(id =>
                    ShortcutDefaults.DefaultGestures(id, _shell.Actions.Actions.FirstOrDefault(a => a.Id == id)?.Shortcut))
                .Any(g => VirtualKeyOf(g.Key) == virtualKey && g.Modifiers == modifiers);
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (matches.Length > 1)
            {
                _shell.ViewModel?.Timeline.AddNotification("快捷键冲突，请在设置中修改。");
                return;
            }
            dispatch(matches[0].Id);
        });
        return true;
    }

    private static uint VirtualKeyOf(Key key)
    {
        if (key >= Key.A && key <= Key.Z) return (uint)(0x41 + key - Key.A);
        if (key >= Key.D0 && key <= Key.D9) return (uint)(0x30 + key - Key.D0);
        if (key >= Key.F1 && key <= Key.F24) return (uint)(0x70 + key - Key.F1);
        if (key >= Key.NumPad0 && key <= Key.NumPad9) return (uint)(0x60 + key - Key.NumPad0);
        return key switch
        {
            Key.Back => 8, Key.Tab => 9, Key.Return => 13, Key.Escape => 27, Key.Space => 32,
            Key.PageUp => 33, Key.PageDown => 34, Key.End => 35, Key.Home => 36,
            Key.Left => 37, Key.Up => 38, Key.Right => 39, Key.Down => 40,
            Key.Insert => 45, Key.Delete => 46, Key.OemPlus => 187, Key.OemMinus => 189,
            Key.OemComma => 188, Key.OemPeriod => 190,
            _ => key.ToString() switch
            {
                "OemSemicolon" or "Oem1" => 186, "OemQuestion" or "Oem2" => 191,
                "OemTilde" or "Oem3" => 192, "OemOpenBrackets" or "Oem4" => 219,
                "OemPipe" or "Oem5" => 220, "OemCloseBrackets" or "Oem6" => 221,
                "OemQuotes" or "Oem7" => 222, "OemBackslash" or "Oem102" => 226,
                "Multiply" => 106, "Add" => 107, "Subtract" => 109, "Decimal" => 110,
                "Divide" => 111, "NumLock" => 144, "Scroll" => 145,
                "CapsLock" or "Capital" => 20, "Pause" => 19, "PrintScreen" => 44,
                _ => 0,
            },
        };
    }
}
