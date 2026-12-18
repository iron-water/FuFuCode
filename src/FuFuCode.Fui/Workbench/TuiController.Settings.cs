namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string SettingsGroupPrefix = "settings-group:";
    private const string SettingsCategoryPrefix = "settings-cat:";
    private const string SettingsBackValue = "settings-back";
    private const string SettingsMetaPrefix = "settings-meta:";
    private const string RenderPresetPrefix = "render-preset:";
    private const string RenderExtPrefix = "render-ext:";
    private const string RenderProbeDoctorValue = "render-probe:doctor";
    private const string MissingDiagramExtensionHint =
        "未发现图表扩展。请检查 <安装目录>/ext/<扩展目录>/manifest.json 或 FUFUCODE_EXTENSION_ROOT 指定的扩展目录。";
    private string? _keyCaptureAction;
    private string? _settingsCategory;
    private FuFuCode.Core.AppSettingsStore? _lazyAppSettings;
    private FuFuCode.Core.Security.SecurityPolicyStore? _lazySecurityStore;
    private FuFuCode.Core.Backend.PermissionLockStore? _lazyLockStore;
    private string? _lazyLockRoot;
    private string? _lazyLockProject;
    private FuFuCode.Core.FumoSettings _ephemeralFumoSettings = new();
    private FuFuCode.Core.TeamReportSettings _ephemeralTeamReports = new();
    private FuFuCode.Core.Security.SecuritySettings _ephemeralSecuritySettings = new();
    private FuFuCode.Core.Surfaces.SurfaceControlConfig _ephemeralSurfaceControls = new();
    private readonly HashSet<string> _ephemeralLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, System.Text.Json.JsonElement> _ephemeralBounds = new(StringComparer.OrdinalIgnoreCase);
    private string? _boundPickerReturnQuery;
    private string? _boundPickerReturnCategory;

    private sealed record InlineEditSession(
        string Kind,
        string Title,
        string Hint,
        string? SettingKey,
        string? ReturnQuery,
        ComposerDraftState SavedDraft,
        string? ReturnCategory = null);

    private InlineEditSession? _inlineEdit;
    internal bool IsInlineEditing => _inlineEdit is not null;

    private void BeginSettingEdit(FuiSettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Key == "title-model"
            ? _settings.TitleModel
            : definition.Read(_settings);
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginFumoSettingEdit(FuiFumoSettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Read(CurrentFumoSettings());
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "fumo-setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginSecuritySettingEdit(FuiSecuritySettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Read(CurrentSecuritySettings());
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "security-setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private FuFuCode.Core.AppSettingsStore? TryGetAppSettingsStore()
    {
        if (_active is IFuiAppSettingsSession appSession)
            return appSession.AppSettings;
        if (!string.IsNullOrWhiteSpace(_dataRoot))
            return _lazyAppSettings ??= new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(_dataRoot));
        return null;
    }

    private string? EffectiveDataRoot() => TryGetAppSettingsStore()?.DataRoot ?? _dataRoot;

    private FuFuCode.Core.Security.SecurityPolicyStore? TryGetSecurityPolicyStore()
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        return _lazySecurityStore ??= new FuFuCode.Core.Security.SecurityPolicyStore(root);
    }

    private FuFuCode.Core.Backend.PermissionLockStore? TryGetPermissionLockStore()
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        var project = _active?.Project is { Length: > 0 } p ? p : null;
        if (_lazyLockStore is null ||
            !string.Equals(_lazyLockRoot, root, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_lazyLockProject, project, StringComparison.OrdinalIgnoreCase))
        {
            _lazyLockRoot = root;
            _lazyLockProject = project;
            _lazyLockStore = new FuFuCode.Core.Backend.PermissionLockStore(root, project);
        }
        return _lazyLockStore;
    }

    private FuFuCode.Core.Backend.PermissionLockResolution ResolveKeyLockResolution(string key)
    {
        if (TryGetPermissionLockStore() is { } locks)
            return locks.Resolve(key);
        var canonical = FuFuCode.Core.Backend.CapabilityRegistry.TryCanonicalize(key) ?? key;
        if (_ephemeralLocks.Contains(canonical))
            return new(canonical, FuFuCode.Core.Backend.PermissionLockState.Locked, null, "memory", "human");
        if (_ephemeralBounds.TryGetValue(canonical, out var bound))
            return new(canonical, FuFuCode.Core.Backend.PermissionLockState.Bounded, bound, "memory", "human");
        return new(canonical, FuFuCode.Core.Backend.PermissionLockState.Free, null, null, null);
    }

    private bool IsKeyLocked(string key) =>
        ResolveKeyLockResolution(key).IsLocked;

    private bool ApplyKeyLock(string key, bool locked, string label, bool statusOnly = false, bool projectScope = false)
    {
        return ApplyKeyLockSpec(key, locked ? FuFuCode.Core.Backend.PermissionLockState.Locked : FuFuCode.Core.Backend.PermissionLockState.Free,
            bound: null, label, statusOnly, projectScope);
    }

    private bool ApplyKeyLockSpec(string key, FuFuCode.Core.Backend.PermissionLockState state, System.Text.Json.JsonElement? bound,
        string label, bool statusOnly = false, bool projectScope = false)
    {
        try
        {
            var def = FuFuCode.Core.Backend.PermissionKeyRegistry.RequireLockable(key);
            var layerNote = "";
            if (TryGetPermissionLockStore() is { } locks)
            {
                if (projectScope && string.IsNullOrWhiteSpace(locks.ProjectFilePath))
                {
                    Error("当前没有打开项目，无法写入项目层锁。");
                    return false;
                }
                var spec = new FuFuCode.Core.Backend.LockSpec(state, bound, SetBy: "human");
                var result = state == FuFuCode.Core.Backend.PermissionLockState.Free
                    ? (projectScope ? locks.ClearProject(def.Key) : locks.ClearHuman(def.Key))
                    : (projectScope ? locks.SetProject(def.Key, spec) : locks.SetHuman(def.Key, spec));
                if (!result.Success)
                {
                    Error(result.Message);
                    return false;
                }
                if (state == FuFuCode.Core.Backend.PermissionLockState.Free)
                {
                    var after = locks.Resolve(def.Key);
                    if (!after.IsFree)
                    {
                        var clearedLayer = projectScope ? "项目" : "全局";
                        layerNote = $"（已清除{clearedLayer}层锁，但仍受 {after.Layer ?? "other"}/{after.SetBy ?? "human"} 层锁约束）";
                    }
                }
            }
            else
            {
                if (projectScope)
                {
                    Error("未连接数据根，无法写入项目层锁。");
                    return false;
                }
                _ephemeralLocks.Remove(def.Key);
                _ephemeralBounds.Remove(def.Key);
                if (state == FuFuCode.Core.Backend.PermissionLockState.Locked)
                    _ephemeralLocks.Add(def.Key);
                else if (state == FuFuCode.Core.Backend.PermissionLockState.Bounded && bound is { } b)
                    _ephemeralBounds[def.Key] = b.Clone();
            }
            var scopeTag = projectScope ? "[项目] " : "";
            var notice = state switch
            {
                FuFuCode.Core.Backend.PermissionLockState.Locked => $"已锁定：{scopeTag}{label}",
                FuFuCode.Core.Backend.PermissionLockState.Bounded =>
                    $"已设范围锁：{scopeTag}{label}（{(bound is { } b ? FuFuCode.Core.Backend.PermissionLockBound.Format(b) : "")}）",
                _ => string.IsNullOrEmpty(layerNote) ? $"已解锁：{scopeTag}{label}" : $"{label}{layerNote}"
            };
            if (statusOnly) _status = notice;
            else Info(notice);
            Dirty = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
    }

    private FuFuCode.Core.Surfaces.SurfaceControlConfig CurrentSurfaceControls()
    {
        if (EffectiveDataRoot() is { Length: > 0 } root)
            return FuFuCode.Core.Surfaces.SurfaceControlsFile.Load(root);
        return _ephemeralSurfaceControls;
    }

    private bool ApplySurfaceControl(string key, string rawValue, string? label = null, bool statusOnly = false)
    {
        try
        {
            var elem = rawValue.TrimStart().StartsWith('[') || rawValue.TrimStart().StartsWith('{')
                ? System.Text.Json.JsonDocument.Parse(rawValue).RootElement.Clone()
                : System.Text.Json.JsonSerializer.SerializeToElement(rawValue);
            FuFuCode.Core.Surfaces.SurfaceControlConfig next;
            if (EffectiveDataRoot() is { Length: > 0 } root)
                next = FuFuCode.Core.Surfaces.SurfaceControlsFile.Update(root, c => c.Apply(key, elem));
            else
                next = _ephemeralSurfaceControls = _ephemeralSurfaceControls.Apply(key, elem).Normalize();
            var formatted = FormatSurfaceControlValue(key, next);
            var msg = $"{label ?? key}：{formatted}";
            if (statusOnly) _status = msg;
            else Info(msg);
            Dirty = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
    }

    private static string FormatSurfaceControlValue(string key, FuFuCode.Core.Surfaces.SurfaceControlConfig controls) =>
        controls.Read(key) switch
        {
            bool b => b ? "开" : "关",
            string[] arr => arr.Length == 0 ? "无" : string.Join(", ", arr),
            object o => o.ToString() ?? "",
            null => ""
        };

    private FuFuCode.Core.Security.SecuritySettings CurrentSecuritySettings()
    {
        if (TryGetSecurityPolicyStore() is { } store)
        {
            try { return store.Current; }
            catch (FuFuCode.Core.Security.SecurityPolicyException) { return new FuFuCode.Core.Security.SecuritySettings(); }
        }
        return _ephemeralSecuritySettings;
    }

    private bool ApplySecuritySettings(Func<FuFuCode.Core.Security.SecuritySettings, FuFuCode.Core.Security.SecuritySettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            var beforeGrants = FuFuCode.Core.Backend.ModelGrant.None;
            var afterGrants = FuFuCode.Core.Backend.ModelGrant.None;
            if (TryGetSecurityPolicyStore() is { } store)
            {
                store.Update(current =>
                {
                    beforeGrants = current.ModelGrants;
                    var next = change(current);
                    afterGrants = next.ModelGrants;
                    return next;
                });
                if ((beforeGrants & ~afterGrants) != FuFuCode.Core.Backend.ModelGrant.None &&
                    TryGetPermissionLockStore() is { } lockStore)
                {
                    FuFuCode.Core.Backend.PermissionLockStore.LockRevokedModelGrants(lockStore, beforeGrants, afterGrants);
                }
            }
            else
            {
                beforeGrants = _ephemeralSecuritySettings.ModelGrants;
                _ephemeralSecuritySettings = change(_ephemeralSecuritySettings);
                afterGrants = _ephemeralSecuritySettings.ModelGrants;
                var revoked = beforeGrants & ~afterGrants;
                if (revoked != FuFuCode.Core.Backend.ModelGrant.None)
                {
                    foreach (var flag in FuFuCode.Core.Backend.ModelAuthority.Labels.Keys)
                    {
                        if (revoked.HasFlag(flag))
                            _ephemeralLocks.Add("fumo.model-grant." + flag.ToString().ToLowerInvariant());
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or FuFuCode.Core.Security.SecurityPolicyException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }

    private FuFuCode.Core.FumoSettings CurrentFumoSettings()
    {
        if (TryGetAppSettingsStore() is { } store)
        {
            store.ReloadIfChanged();
            return store.Current.Fumo ?? new FuFuCode.Core.FumoSettings();
        }
        return _ephemeralFumoSettings;
    }

    private bool ApplyFumoSettings(Func<FuFuCode.Core.FumoSettings, FuFuCode.Core.FumoSettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            if (TryGetAppSettingsStore() is { } store)
            {
                store.Update(settings =>
                {
                    var next = change(settings.Fumo ?? new FuFuCode.Core.FumoSettings());
                    return settings with { Fumo = next == new FuFuCode.Core.FumoSettings() ? null : next };
                });
            }
            else
            {
                _ephemeralFumoSettings = change(_ephemeralFumoSettings);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }

        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }

    private FuFuCode.Core.TeamReportSettings CurrentTeamReportSettings()
    {
        if (TryGetAppSettingsStore() is { } store)
        {
            store.ReloadIfChanged();
            return store.Current.EffectiveTeamReports;
        }
        return _ephemeralTeamReports;
    }

    private bool ApplyTeamReportSettings(Func<FuFuCode.Core.TeamReportSettings, FuFuCode.Core.TeamReportSettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            if (TryGetAppSettingsStore() is { } store)
            {
                store.Update(settings =>
                {
                    var next = change(settings.EffectiveTeamReports);
                    return settings with { TeamReports = next == new FuFuCode.Core.TeamReportSettings() ? null : next };
                });
            }
            else
            {
                _ephemeralTeamReports = change(_ephemeralTeamReports);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }

    private void BeginRenameEdit()
    {
        if (_active is not IFuiWorkbenchSession)
        {
            Error("当前会话不支持重命名。");
            return;
        }
        if (_busy || _job is not null)
        {
            Error("请在回合结束后再重命名会话。");
            return;
        }
        ClosePicker();
        var current = CurrentSessionTitle ?? "";
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new("rename", "重命名会话", "输入新名称后按 Enter 保存，Esc 取消", null, null, savedDraft);
        _composer.Replace(current, current.Length);
        _status = "✎ 重命名会话（Enter 保存 · Esc 取消）";
        Dirty = true;
    }

    private void BeginSteerEdit()
    {
        if (!_busy)
        {
            Error("仅能向运行中的回合插话。");
            return;
        }
        ClosePicker();
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new("steer", "插话内容", "输入插话内容后按 Enter 发送，Esc 取消", null, null, savedDraft);
        _composer.Clear();
        _status = "✎ 输入插话内容（Enter 发送 · Esc 取消）";
        Dirty = true;
    }

    private bool HandleInlineEditKey(ConsoleKeyInfo key, int viewportRows)
    {
        if (_inlineEdit is not { } edit) return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (key.Key == ConsoleKey.Escape || (ctrl && key.Key == ConsoleKey.C && !_composer.HasSelection))
        {
            CancelInlineEdit();
            return true;
        }
        if (key.Key == ConsoleKey.Enter && !key.Modifiers.HasFlag(ConsoleModifiers.Alt))
        {
            SubmitInlineEdit();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.V)
        {
            PasteClipboardText();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.C && _composer.HasSelection)
        {
            CopyComposerSelection();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.X && _composer.HasSelection)
        {
            CutComposerSelection();
            return true;
        }
        _composer.Edit(key, Math.Max(1, viewportRows - 1));
        Dirty = true;
        return true;
    }

    private void CancelInlineEdit(bool reopenSettings = true)
    {
        if (_inlineEdit is not { } edit) return;
        _inlineEdit = null;
        _composer.ImportDraft(edit.SavedDraft);
        _status = "已取消编辑";
        if (reopenSettings && edit.Kind is "setting" or "fumo-setting" or "security-setting" or "surface-control" or "setting-bound")
            OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, edit.SettingKey);
        Dirty = true;
    }

    private void SubmitInlineEdit()
    {
        if (_inlineEdit is not { } edit) return;
        var raw = (_composer.HasAtoms ? _composer.ExpandText() : _composer.Text).Trim();
        switch (edit.Kind)
        {
            case "labmen" when _labmenEdit is { } command:
                SubmitLabmenInlineEdit(edit, raw, command);
                return;
            case "setting" when edit.SettingKey is { } key && FuiSettingCatalog.Find(key) is { } definition:
                try
                {
                    var next = FuiSettingCatalog.Set(_settings, definition, raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, definition.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "fumo-setting" when edit.SettingKey is { } fumoKey && FuiFumoSettingsCatalog.Find(fumoKey) is { } fumoDef:
                try
                {
                    var preview = fumoDef.Apply(CurrentFumoSettings(), raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    if (ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}"))
                        OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, fumoDef.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "security-setting" when edit.SettingKey is { } secKey && FuiSecuritySettingsCatalog.Find(secKey) is { } secDef:
                try
                {
                    var preview = secDef.Apply(CurrentSecuritySettings(), raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    if (ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}"))
                        OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, secDef.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "surface-control" when edit.SettingKey is { } surfKey:
                if (ApplySurfaceControl(surfKey, raw, FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(surfKey, out var surfEntry) ? surfEntry.Title : surfKey))
                {
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, surfKey);
                }
                return;
            case "setting-bound" when edit.SettingKey is { } boundKey:
            {
                if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(boundKey, out var def) || !def.Lockable)
                {
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    return;
                }
                if (!FuFuCode.Core.Backend.PermissionLockBound.TryParseHumanSpec(raw, def.Schema, out var state, out var bound, out var parseErr))
                {
                    _status = "输入无效：" + parseErr;
                    Error(parseErr);
                    return;
                }
                if (ApplyKeyLockSpec(def.Key, state, bound, ResolveLockDisplayLabel(def.Key)))
                {
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, def.Key);
                }
                return;
            }
            case "surface-input" when edit.SettingKey is { } surfTarget:
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                var parts = surfTarget.Split('|', 2);
                if (parts.Length == 2)
                    ExecuteSurfaceActionAsync(parts[0], parts[1], raw);
                Dirty = true;
                return;
            case "rename":
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                if (raw.Length == 0)
                {
                    _status = "名称为空，未修改";
                    Dirty = true;
                    return;
                }
                if (FuiCommands.Get("rename") is { } renameCmd && CanRun(renameCmd, raw))
                    Run(renameCmd, raw);
                return;
            case "steer":
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                if (raw.Length == 0)
                {
                    _status = "插话为空，已取消";
                    Dirty = true;
                    return;
                }
                if (FuiCommands.Get("steer") is { } steerCmd && CanRun(steerCmd, raw))
                    Run(steerCmd, raw);
                return;
            default:
                CancelInlineEdit();
                return;
        }
    }

    private void RunSettingsCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenSettings();
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "config":
                RunConfigCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "show" or "list" or "path" or "reload" or "export" or "reset" or "set":
                RunConfigCommand(trimmed);
                return;
            case "theme":
                if (parts.Length == 1) OpenTheme();
                else SetSetting("theme", parts[1].ToLowerInvariant(), announce: true, preserveScroll: true);
                return;
            case "border-color" or "border" or "line-color":
                if (parts.Length == 1) OpenBorderColor();
                else ApplyConfigSet("border-color", parts[1]);
                return;
            case "keys":
                OpenKeys();
                return;
            case "title-model":
                OpenTitleModel(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "vim":
                if (parts.Length == 1) ToggleSetting("vim-mode");
                else SetSetting("vim-mode", parts[1], announce: true, preserveScroll: true);
                return;
            case "thoughts":
                if (parts.Length == 1) ToggleSetting("show-thinking");
                else SetSetting("show-thinking", parts[1], announce: true, preserveScroll: true);
                return;
            case "math-syntax" or "math":
                RunMathSyntaxCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "math-size" or "math-scale":
                RunMathSizeCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "render-max":
                ApplyRenderPresetAndNotify("max", reopenCategory: null);
                return;
            case "render" or "rendering" or "渲染":
                if (parts.Length == 1) OpenSettings(categoryId: FuFuCode.Core.SettingsSections.Appearance, selectedValue: RenderPresetPrefix + "max");
                else ApplyRenderPresetAndNotify(parts[1], reopenCategory: null);
                return;
            case "checkpoints" or "shadow-git":
                if (parts.Length == 1) OpenSettings(categoryId: FuFuCode.Core.SettingsSections.Advanced, selectedValue: FuFuCode.Core.SettingKeys.FumoCheckpoints);
                else ApplyConfigSet(FuFuCode.Core.SettingKeys.FumoCheckpoints, parts[1]);
                return;
            default:
                if (parts.Length == 1 && FuiSettingsSections.Find(trimmed) is { } section)
                {
                    OpenSettings(categoryId: section.Id);
                    return;
                }
                OpenSettings(trimmed);
                return;
        }
    }

    private void RunConfigCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenPicker("config", "FUI 配置文件管理",
            [
                new("show", "查看全部配置表", $"当前文件：{_settingsStore.Path}"),
                new("export", "导出带中文注释的配置模板 (.jsonc)", "写入 settings.example.jsonc 方便对照手调"),
                new("reload", "从磁盘热重载 fui/settings.json", "外部编辑器改完后立即生效，无需重启"),
                new("path", "显示并复制配置文件路径", _settingsStore.Path),
                new("settings", "打开交互式设置中心 (/settings)", "分类浏览、切换与直接输入修改"),
                new("reset", "恢复全部默认配置", "将所有 FUI 配置项和快捷键恢复默认")
            ], options: new(PreserveOrder: true, Detail: choice => choice.Detail));
            return;
        }

        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "show" or "list":
                var appSettingsPath = TryGetAppSettingsStore() is { } appStore
                    ? Path.Combine(appStore.DataRoot, "settings.json")
                    : null;
                Info(FuiConfigGuide.BuildOverviewSummary(_settingsStore.Path, _settings, appSettingsPath, CurrentFumoSettings(), CurrentTeamReportSettings()));
                return;
            case "path":
                var copied = _clipboard.CopyText(_settingsStore.Path);
                Info($"FUI 配置文件路径：{_settingsStore.Path}" + (copied.Success ? "（已复制）" : ""));
                return;
            case "reload":
                var reloaded = _settingsStore.Reload();
                if (!reloaded.Ok) { Error(reloaded.Error ?? "配置重载失败。"); return; }
                TryGetAppSettingsStore()?.ReloadIfChanged();
                SyncLiveSettingsState(_settingsStore.Current);
                Info($"已从磁盘热重载配置：{_settingsStore.Path}");
                return;
            case "export":
                ExportAnnotatedConfig();
                return;
            case "reset":
                if (parts.Length >= 2 && parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
                {
                    ApplySettings(FuiSettings.Default, "已将全部 FUI 配置恢复为默认值。");
                    return;
                }
                OpenConfigResetConfirmDialog();
                return;
            case "set":
                if (parts.Length < 3)
                {
                    Error("用法：/settings set <键> <值> [--project]（例如 /settings set session.approval.locked true --project 或 /settings set key.panel-left ctrl+alt+l）");
                    return;
                }
                var setKey = parts[1];
                var setValue = parts[2];
                var projectScope = false;
                var valueParts = setValue.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (valueParts.Length >= 2 &&
                    (string.Equals(valueParts[^1], "--project", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(valueParts[^1], "-p", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(valueParts[^1], "project", StringComparison.OrdinalIgnoreCase)))
                {
                    projectScope = true;
                    setValue = string.Join(' ', valueParts[..^1]);
                }
                ApplyConfigSet(setKey, setValue, projectScope);
                return;
            default:
                Error($"未知设置子命令：{verb}。可选：show、path、set、reload、export、reset。");
                return;
        }
    }

    private void ApplyConfigChoice(string value)
    {
        switch (value)
        {
            case "show": RunConfigCommand("show"); break;
            case "export": ExportAnnotatedConfig(); break;
            case "reload": RunConfigCommand("reload"); break;
            case "path": RunConfigCommand("path"); break;
            case "settings": OpenSettings(); break;
            case "reset": OpenConfigResetConfirmDialog(); break;
            case "extensions": ClosePicker(); Extensions(""); break;
        }
    }

    private void ExportAnnotatedConfig()
    {
        var dir = Path.GetDirectoryName(_settingsStore.Path) ?? Path.GetTempPath();
        var examplePath = Path.Combine(dir, "settings.example.jsonc");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(examplePath, FuiConfigGuide.BuildAnnotatedTemplate(_settings));
            var copied = _clipboard.CopyText(examplePath);
            Info($"已导出带中文注释的配置参考模板：\n{examplePath}" + (copied.Success ? "\n（路径已复制）" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error($"导出配置模板失败：{ex.GetBaseException().Message}");
        }
    }

    private void ApplyConfigSet(string key, string value, bool projectScope = false)
    {
        if (key.StartsWith("key.", StringComparison.OrdinalIgnoreCase))
        {
            var actionId = key[4..].Trim().ToLowerInvariant();
            if (!FuiKeyChord.TryParse(value, out var chord, out var parseErr))
            {
                Error($"快捷键格式无效：{parseErr}");
                return;
            }
            if (!FuiKeyBindingCatalog.TrySet(_settings, actionId, chord, out var nextKeys, out var bindErr))
            {
                Error($"快捷键设置失败：{bindErr}");
                return;
            }
            var actionLabel = FuiKeyBindingCatalog.Find(actionId)?.Label ?? actionId;
            ApplySettings(nextKeys, $"{actionLabel}：{chord.Format()}（已保存）");
            return;
        }
        if (key.EndsWith(".bound", StringComparison.OrdinalIgnoreCase) &&
            TrySetSettingBound(key[..^".bound".Length], value, projectScope))
            return;
        if (key.EndsWith(".locked", StringComparison.OrdinalIgnoreCase) &&
            TrySetSettingLock(key[..^".locked".Length], value, projectScope))
            return;
        if (FuiBrowserSettingsCatalog.Find(key) is { } browserDef)
        {
            ApplyBrowserSetting(browserDef, value);
            return;
        }
        if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var surfEntry) &&
            surfEntry.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
        {
            ApplySurfaceControl(surfEntry.Key, value, surfEntry.Title);
            return;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
        {
            FuFuCode.Core.FumoSettings preview;
            try { preview = fumoDef.Apply(CurrentFumoSettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}");
            return;
        }
        if (FuiTeamSettingsCatalog.Find(key) is { } teamDef)
        {
            FuFuCode.Core.TeamReportSettings preview;
            try { preview = teamDef.Apply(CurrentTeamReportSettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplyTeamReportSettings(_ => preview, $"{teamDef.Label}：{teamDef.FormatValue(preview)}");
            return;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
        {
            FuFuCode.Core.Security.SecuritySettings preview;
            try { preview = secDef.Apply(CurrentSecuritySettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}");
            return;
        }
        if (FuFuCode.Core.Security.SecurityPolicyKeys.IsKnown(key))
        {
            FuFuCode.Core.Security.SecuritySettings preview;
            try { preview = FuFuCode.Core.Security.SecurityPolicyKeys.Apply(CurrentSecuritySettings(), key, value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplySecuritySettings(_ => preview, $"{key}：{value}");
            return;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知配置键：{key}。运行 /settings show 查看全部键名。");
            return;
        }
        try
        {
            var next = FuiSettingCatalog.Set(_settings, definition, value);
            ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
        }
    }

    private void OpenSettings(string query = "", string? categoryId = null, string? selectedValue = null)
    {
        var section = FuiSettingsSections.Find(categoryId);
        _settingsCategory = section?.Id;
        var title = section is not null ? $"设置 › {section.Title}" : "设置";
        var choices = section is not null
            ? SectionChoices(section)
            : string.IsNullOrWhiteSpace(query) ? SettingsHubChoices() : SettingsSearchChoices();
        var footer = section is not null
            ? "←→ 滑条/选项微调 · Space 开关 · Ctrl+L 锁/解 · Ctrl+B 范围锁 · Esc/Backspace 返回"
            : $"Enter 进入分区 · Ctrl+L 锁/解 · Ctrl+B 范围锁 · 直接输入关键词跨分区搜索 · 再点{FuiGlyphs.Settings}收起";

        OpenPicker("settings", title, choices, query,
            new FuiPickerOptions(
                Detail: choice => choice.Detail,
                GroupHeader: choice => choice.Value.StartsWith(SettingsGroupPrefix, StringComparison.Ordinal),
                PreserveOrder: true,
                // 主页保持分层顺序；一旦输入关键词即跨分区按匹配度排序。
                RankQueries: section is null,
                Footer: footer),
            selectedValue: selectedValue);
        // OpenPicker 会重置 _settingsCategory；打开后补回。
        _settingsCategory = section?.Id;
    }

    private void RefreshSettingsRootChoices()
    {
        if (_picker is null || _pickerAction != "settings" || _settingsCategory is not null) return;
        var hasQuery = !string.IsNullOrWhiteSpace(_picker.View.Query);
        _picker.ReplaceChoices(hasQuery ? SettingsSearchChoices() : SettingsHubChoices());
        Dirty = true;
    }

    private IReadOnlyList<FuiChoice> CurrentSettingsChoices()
    {
        if (FuiSettingsSections.Find(_settingsCategory) is { } section)
            return SectionChoices(section);
        if (_picker is not null && !string.IsNullOrWhiteSpace(_picker.View.Query))
            return SettingsSearchChoices();
        return SettingsHubChoices();
    }

    /// <summary>设置主页：按 Core 的三级骨架（基础类 / 大功能 / 其他）列出分区，与桌面端同构。</summary>
    private IReadOnlyList<FuiChoice> SettingsHubChoices()
    {
        var permissions = PermissionIndex();
        var choices = new List<FuiChoice>(FuiSettingsSections.All.Count + 6);
        foreach (var tier in FuFuCode.Core.SettingsSections.TierOrder)
        {
            var sections = FuiSettingsSections.All.Where(s => s.Tier == tier).ToArray();
            if (sections.Length == 0) continue;
            var tierTitle = FuFuCode.Core.SettingsSections.TierTitle(tier);
            choices.Add(new(SettingsGroupPrefix + tierTitle, tierTitle));
            foreach (var section in sections)
            {
                var lockedCount = section.Items.Count(item => IsItemLocked(item, permissions));
                var preview = SectionPreview(section);
                if (lockedCount > 0) preview += $" · 已锁 {lockedCount} 项";
                choices.Add(new(
                    SettingsCategoryPrefix + section.Id,
                    section.Title,
                    preview,
                    SearchText: $"{section.Id} {section.Title} {string.Join(' ', section.Items.Select(i => i.Value))}"));
            }
        }
        return choices;
    }

    private IReadOnlyList<FuiChoice> SectionChoices(FuiSettingsSection section)
    {
        var permissions = PermissionIndex();
        var choices = new List<FuiChoice>(section.Items.Count + 4)
        {
            new(SettingsBackValue, "← 返回设置主页")
        };
        AppendSectionItems(choices, section, permissions);
        return choices;
    }

    /// <summary>跨分区搜索：全部分区平铺，分区名作为分组标题。</summary>
    private IReadOnlyList<FuiChoice> SettingsSearchChoices()
    {
        var permissions = PermissionIndex();
        var choices = new List<FuiChoice>(256);
        foreach (var section in FuiSettingsSections.All)
        {
            choices.Add(new(SettingsGroupPrefix + section.Title, section.Title));
            AppendSectionItems(choices, section, permissions, groupsAsSearchText: true);
        }
        return choices;
    }

    private void AppendSectionItems(List<FuiChoice> choices, FuiSettingsSection section,
        IReadOnlyDictionary<string, FuFuCode.Core.Backend.PolicyEntry> permissions, bool groupsAsSearchText = false)
    {
        string? group = null;
        foreach (var item in section.Items)
        {
            switch (item.Kind)
            {
                case FuiSectionItemKind.Group:
                    group = item.Value;
                    // 搜索视图里分区名已是分组标题，小分组只并入搜索词，避免两级标题叠在一起。
                    if (!groupsAsSearchText)
                        choices.Add(new(SettingsGroupPrefix + section.Id + ":" + item.Value, item.Value));
                    break;
                case FuiSectionItemKind.Block:
                    choices.AddRange(BuildSectionBlock(item.Value));
                    break;
                default:
                    if (BuildSectionRow(item, permissions) is { } row)
                        choices.Add(groupsAsSearchText && group is not null
                            ? row with { SearchText = $"{row.SearchText} {section.Title} {group}" }
                            : row);
                    break;
            }
        }
    }

    private FuiChoice? BuildSectionRow(FuiSectionItem item, IReadOnlyDictionary<string, FuFuCode.Core.Backend.PolicyEntry> permissions)
    {
        switch (item.Kind)
        {
            case FuiSectionItemKind.Ui when FuiSettingCatalog.Find(item.Value) is { } def:
            {
                var choice = BuildSettingChoice(def);
                var defaultValue = FuiSettingCatalog.GroupValue(new FuiSettings(), def);
                return WithPermissionMetadata(choice, entry: null, locked: false, lockable: false, defaultValue);
            }
            case FuiSectionItemKind.Fumo when FuiFumoSettingsCatalog.Find(item.Value) is { } def:
            {
                var current = CurrentFumoSettings();
                var choice = FuiFumoSettingsCatalog.BuildChoice(current, def);
                choice = choice with { Detail = choice.Detail ?? def.Detail };
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(def.Key), lockable: true,
                    def.FormatValue(new FuFuCode.Core.FumoSettings()));
            }
            case FuiSectionItemKind.Team when FuiTeamSettingsCatalog.Find(item.Value) is { } def:
            {
                var current = CurrentTeamReportSettings();
                var choice = FuiTeamSettingsCatalog.BuildChoice(current, def);
                choice = choice with { Detail = choice.Detail ?? def.Detail };
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(def.Key), lockable: true,
                    def.FormatValue(new FuFuCode.Core.TeamReportSettings()));
            }
            case FuiSectionItemKind.Security when FuiSecuritySettingsCatalog.Find(item.Value) is { } def:
            {
                var current = CurrentSecuritySettings();
                var choice = FuiSecuritySettingsCatalog.BuildChoice(current, def);
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry,
                    ResolveKeyLockResolution(def.Key), lockable: true,
                    def.FormatValue(new FuFuCode.Core.Security.SecuritySettings()));
            }
            case FuiSectionItemKind.Browser when FuiBrowserSettingsCatalog.Find(item.Value) is { } def:
            {
                var doc = FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot());
                var choice = FuiBrowserSettingsCatalog.BuildChoice(doc, def);
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(def.Key), lockable: true,
                    FuiBrowserSettingsCatalog.FormatDefault(def));
            }
            case FuiSectionItemKind.SurfaceControl when FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(item.Value, out var reg):
            {
                var controls = CurrentSurfaceControls();
                var val = controls.Read(reg.Key);
                var formatted = FormatSurfaceControlValue(reg.Key, controls);
                var editor = FuFuCode.Core.Backend.CapabilityRegistry.InferEditor(reg);
                FuiChoiceControl? control = editor switch
                {
                    "toggle" => new(FuiChoiceControlKind.Toggle, BoolValue: val is true, SettingKey: reg.Key),
                    "choice" => new(FuiChoiceControlKind.Choice, ValueLabel: formatted, SettingKey: reg.Key),
                    _ => null,
                };
                var editable = editor == "list" ? " ✎" : "";
                var choice = new FuiChoice(
                    reg.Key,
                    $"{reg.Title}  {formatted}{editable}",
                    reg.Description,
                    SearchText: $"{reg.Key} ui surface island sidebar {reg.Title} {formatted}")
                {
                    Control = control,
                };
                permissions.TryGetValue(reg.Key, out var entry);
                var defVal = FuFuCode.Core.Backend.CapabilityRegistry.UnwrapJsonDefault(reg.Default)?.ToString() ?? "";
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(reg.Key), lockable: true, defVal);
            }
            case FuiSectionItemKind.Lock:
            {
                var lockRes = ResolveKeyLockResolution(item.Value);
                permissions.TryGetValue(item.Value, out var entry);
                var title = string.Equals(item.Value, FuFuCode.Core.Backend.PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase)
                    ? "会话审批档位锁"
                    : item.Value;
                var choice = new FuiChoice(
                    item.Value,
                    $"{title}  {(lockRes.IsLocked ? "已锁" : lockRes.IsBounded ? "受限" : "未锁")}",
                    "全局锁（未附着会话审批档位读取接口）：锁定后模型不得通过 kernel(set_permission / tighten_approval) 修改会话审批档位；支持开关锁 + 范围锁（Full / Automatic / Rules / Human）。",
                    SearchText: $"{item.Value} approval.level {title} 审批 锁 lock bounded")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Toggle, BoolValue: lockRes.IsLocked, SettingKey: item.Value)
                };
                return WithPermissionMetadata(choice, entry, lockRes, lockable: true, defaultValue: "未锁");
            }
            default:
                return null;
        }
    }

    private IEnumerable<FuiChoice> BuildSectionBlock(string block)
    {
        switch (block)
        {
            case FuiSettingsSections.BlockRenderPresets:
                return BuildRenderPresetChoices();
            case FuiSettingsSections.BlockRenderExtensions:
                return BuildRenderExtensionAndProbeChoices();
            case FuiSettingsSections.BlockSecurityActions:
            {
                var sec = CurrentSecuritySettings();
                var alwaysAllowCount = EffectiveDataRoot() is { Length: > 0 } r ? FuFuCode.Core.Security.ApprovalRuleStore.List(r).Count : 0;
                return
                [
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "load-presets", $"载入常用敏感路径预设  当前 {sec.FileRules.Count} 条"),
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "clear-always-allow", $"清空始终允许放行表  当前 {alwaysAllowCount} 条"),
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "reset-security", "重置安全策略为默认"),
                ];
            }
            case FuiSettingsSections.BlockConfigMeta:
                return
                [
                    new(SettingsMetaPrefix + "show", "查看全部生效配置", $"配置文件：{_settingsStore.Path}"),
                    new(SettingsMetaPrefix + "reload", "从磁盘热重载配置", "外部编辑 fui/settings.json 与 settings.json 后立即热加载"),
                    new(SettingsMetaPrefix + "export", "导出带注释的配置模板", "写出 settings.example.jsonc 并复制路径"),
                    new(SettingsMetaPrefix + "reset", "恢复全部默认配置", "打开确认对话框，将全部设置与快捷键恢复默认"),
                ];
            case FuiSettingsSections.BlockExtensionsLink:
            {
                var summary = ExtensionCounts() is var (enabled, total)
                    ? total > 0 ? $"已启用 {enabled}/{total} · 启停、锁定与详情在扩展管理中操作" : "未发现已安装扩展"
                    : "当前会话未挂载扩展运行时";
                return [new(SettingsMetaPrefix + "extensions", "打开扩展管理  /extensions", summary)];
            }
            default:
                return [];
        }
    }

    private (int Enabled, int Total)? ExtensionCounts()
    {
        if (_active is not IFuiExtensionSession ext) return null;
        var all = FuiExtensionsWorkbench.Statuses(ext).ToArray();
        return (all.Count(e => e.Enabled), all.Length);
    }

    private string SectionPreview(FuiSettingsSection section)
    {
        var s = _settings;
        switch (section.Id)
        {
            case FuFuCode.Core.SettingsSections.Appearance:
                return $"{s.Theme} · {FuiBorderColors.FormatLabel(s.BorderColor)} · {s.ComposerShape} · " +
                       (FuiSettingCatalog.IsRenderMaxEnabled(s) ? "渲染全开" : $"图形 {s.GraphicsMode} · 公式 {s.InlineMathMode}");
            case FuFuCode.Core.SettingsSections.Shortcuts:
                return $"{FuiKeyBindingCatalog.All.Count()} 项快捷键";
            case FuFuCode.Core.SettingsSections.Security:
            {
                var alwaysAllowCount = EffectiveDataRoot() is { Length: > 0 } r ? FuFuCode.Core.Security.ApprovalRuleStore.List(r).Count : 0;
                return FuiSecuritySettingsCatalog.SecurityCategoryPreview(CurrentSecuritySettings(), alwaysAllowCount);
            }
            case FuFuCode.Core.SettingsSections.Advanced:
                return $"{FuiFumoSettingsCatalog.CategoryPreview(CurrentFumoSettings())} · {FuiSecuritySettingsCatalog.KernelExtrasPreview(CurrentSecuritySettings())}";
            case FuFuCode.Core.SettingsSections.Extensions:
                return ExtensionCounts() is var (enabled, total) && total > 0 ? $"已启用 {enabled}/{total}" : "扩展管理";
            case FuFuCode.Core.SettingsSections.Browser:
                return FuiBrowserSettingsCatalog.CategoryPreview(FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot()));
            case FuFuCode.Core.SettingsSections.Terminal:
                return $"滚轮 {(s.MouseWheel ? (s.WheelLines == 0 ? "自动" : $"{s.WheelLines}行") : "关")} · 键盘 {s.KeyboardProtocol} · 状态栏 {s.StatusSegments.Count} 段";
            case FuFuCode.Core.SettingsSections.Notifications:
                return $"声音 {(s.NotificationSound ? "开" : "关")} · 完成 {FuiAudioPlayer.LabelFor(s.SoundOnComplete)} · 确认 {FuiAudioPlayer.LabelFor(s.SoundOnAttention)}";
            case FuFuCode.Core.SettingsSections.Background:
                return FuiSettingCatalog.Find("exit-while-running") is { } exitDef ? FuiSettingCatalog.GroupValue(s, exitDef) : "";
            case FuFuCode.Core.SettingsSections.Config:
                return _settingsStore.Path;
            case FuFuCode.Core.SettingsSections.Functions:
                return $"思考 {(s.ShowThinking ? "开" : "关")} · 工具 {s.ToolDetail} · " +
                       $"{(s.EnterScheme == FuiEnterProfiles.IdleSendId ? "Enter发送" : "Enter换行")} · 命名 {FuiSettingCatalog.AutoTitleModeLabel(s.AutoTitleMode, s.AutoTitleInterval)}";
            default:
                return $"{section.Items.Count(i => i.Kind is not (FuiSectionItemKind.Group or FuiSectionItemKind.Block))} 项";
        }
    }

    private bool IsItemLocked(FuiSectionItem item, IReadOnlyDictionary<string, FuFuCode.Core.Backend.PolicyEntry> permissions) =>
        item.Kind is FuiSectionItemKind.Fumo or FuiSectionItemKind.Team or FuiSectionItemKind.Security
            or FuiSectionItemKind.Browser or FuiSectionItemKind.SurfaceControl or FuiSectionItemKind.Lock
        && !ResolveKeyLockResolution(item.Value).IsFree;

    /// <summary>
    /// 与模型经 kernel(permissions) 看到的同一份权限投影（前哨 + 三闸门 + 后哨）。
    /// 设置页不持有运行中会话，因此以“人类视图”构造：不含会话审批与成员身份项。
    /// </summary>
    private IReadOnlyDictionary<string, FuFuCode.Core.Backend.PolicyEntry> PermissionIndex()
    {
        try
        {
            if (TryGetAppSettingsStore() is not { } app || TryGetSecurityPolicyStore() is not { } security)
                return new Dictionary<string, FuFuCode.Core.Backend.PolicyEntry>();
            var project = _active?.Project is { Length: > 0 } p ? p : Directory.GetCurrentDirectory();
            var view = new FuFuCode.Core.Backend.PermissionCatalogService(app, security, host: null, project, locks: TryGetPermissionLockStore());
            return view.ListEntries()
                .GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return new Dictionary<string, FuFuCode.Core.Backend.PolicyEntry>();
        }
    }

    /// <summary>
    /// 每一行统一附上权限模型的四个事实：模型可见性（闸门 1/2）、锁（闸门 3）、改动建议（后哨）与默认值（预填）。
    /// 纯界面偏好不对模型开放，因此只有默认值，没有锁。
    /// </summary>
    private static FuiChoice WithPermissionMetadata(FuiChoice choice, FuFuCode.Core.Backend.PolicyEntry? entry,
        FuFuCode.Core.Backend.PermissionLockResolution lockRes, bool lockable, string? defaultValue)
    {
        var locked = lockRes.IsLocked;
        var bounded = lockRes.IsBounded;
        var boundText = bounded && lockRes.Bound is { } b ? FuFuCode.Core.Backend.PermissionLockBound.Format(b) : null;

        var supportsRange = lockable &&
                            FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(choice.Value, out var regDef) &&
                            SupportsRangeLock(regDef.Schema);
        var lines = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(choice.Detail)) lines.Add(choice.Detail!);
        if (entry is { ModelExposed: true })
        {
            lines.Add(entry.PromptVisible ? "模型：开放 · 首轮提示词直接告知" : "模型：开放 · 按需经 kernel(permissions) 拉取");
            if (AdvisoryLabel(entry.Advisory) is { } advisory) lines.Add($"改动建议：{advisory}");
        }
        else
        {
            lines.Add("模型：不开放（仅人类可改）");
        }
        if (!string.IsNullOrWhiteSpace(defaultValue)) lines.Add($"默认：{defaultValue}");
        lines.Add(lockable
            ? (supportsRange ? "锁型：开关锁 + 范围锁" : "锁型：仅开关锁")
            : "锁型：不可锁");
        if (lockable)
        {
            var rangeHint = supportsRange ? " · Ctrl+B 设范围锁" : "";
            if (locked)
                lines.Add($"锁：已锁定（来源：{lockRes.Layer ?? "global"}/{lockRes.SetBy ?? "human"} · Ctrl+L 解锁{(supportsRange ? " · Ctrl+B 改范围" : "")}）");
            else if (bounded)
                lines.Add($"锁：范围受限 [{boundText}]（来源：{lockRes.Layer ?? "global"}/{lockRes.SetBy ?? "human"} · Ctrl+B 改范围 · Ctrl+L 全锁/解锁）");
            else
                lines.Add($"锁：未锁定（模型可改 · Ctrl+L 锁定{rangeHint}）");
        }

        var badge = locked ? " [锁]" : bounded ? $" [界:{boundText}]" : "";
        var searchExtra = locked
            ? " 已锁 锁定 lock locked"
            : bounded
                ? $" 受限 范围锁 bounded {boundText}"
                : "";
        return choice with
        {
            Label = choice.Label + badge,
            Detail = string.Join("\n", lines),
            SearchText = string.IsNullOrEmpty(searchExtra) ? choice.SearchText : (choice.SearchText ?? choice.Label) + searchExtra,
        };
    }

    private static FuiChoice WithPermissionMetadata(FuiChoice choice, FuFuCode.Core.Backend.PolicyEntry? entry,
        bool locked, bool lockable, string? defaultValue) =>
        WithPermissionMetadata(choice, entry,
            new FuFuCode.Core.Backend.PermissionLockResolution(choice.Value,
                locked ? FuFuCode.Core.Backend.PermissionLockState.Locked : FuFuCode.Core.Backend.PermissionLockState.Free,
                null, null, null),
            lockable, defaultValue);

    private static string? AdvisoryLabel(FuFuCode.Core.Backend.PolicyAdvisory advisory) => advisory switch
    {
        FuFuCode.Core.Backend.PolicyAdvisory.Safe => "无风险",
        FuFuCode.Core.Backend.PolicyAdvisory.Risky => "有风险，改动需审慎",
        FuFuCode.Core.Backend.PolicyAdvisory.AskHuman => "建议先征求人类意见",
        FuFuCode.Core.Backend.PolicyAdvisory.ExplicitInstructionOnly => "仅在人类或项目明确要求时修改",
        _ => null
    };

    private static bool SupportsRangeLock(System.Text.Json.JsonElement? schema)
    {
        if (schema is not { ValueKind: System.Text.Json.JsonValueKind.Object } s) return false;
        if (s.TryGetProperty("enum", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Array && e.GetArrayLength() >= 2)
            return true;
        if (s.TryGetProperty("type", out var t))
        {
            if (t.ValueKind == System.Text.Json.JsonValueKind.String)
                return t.GetString() is "integer" or "number";
            if (t.ValueKind == System.Text.Json.JsonValueKind.Array)
                return t.EnumerateArray().Any(x => x.ValueKind == System.Text.Json.JsonValueKind.String && x.GetString() is "integer" or "number");
        }
        return false;
    }

    private string ResolveLockDisplayLabel(string canonicalKey) =>
        FuiFumoSettingsCatalog.Find(canonicalKey)?.Label
        ?? FuiTeamSettingsCatalog.Find(canonicalKey)?.Label
        ?? FuiSecuritySettingsCatalog.Find(canonicalKey)?.Label
        ?? FuiBrowserSettingsCatalog.Find(canonicalKey)?.Label
        ?? (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(canonicalKey, out var reg) ? reg.Title : canonicalKey);

    private bool ToggleSettingLockInline(string key)
    {
        if (!FuFuCode.Core.Backend.PermissionKeyRegistry.TryResolve(key, out var def) || !def.Lockable)
            return false;
        var res = ResolveKeyLockResolution(def.Key);
        var nextState = res.IsFree
            ? FuFuCode.Core.Backend.PermissionLockState.Locked
            : FuFuCode.Core.Backend.PermissionLockState.Free;
        var projectScope = nextState == FuFuCode.Core.Backend.PermissionLockState.Free &&
                           string.Equals(res.Layer, "project", StringComparison.OrdinalIgnoreCase) &&
                           !string.IsNullOrWhiteSpace(TryGetPermissionLockStore()?.ProjectFilePath);
        if (!ApplyKeyLockSpec(def.Key, nextState, bound: null, ResolveLockDisplayLabel(def.Key), statusOnly: true, projectScope: projectScope))
            return false;
        RefreshSettingsPickerInPlace();
        return true;
    }

    private bool BeginSettingBoundEdit(string key, string returnQuery, string? returnCategory)
    {
        if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var def) || !def.Lockable)
        {
            _status = "当前条目不支持设置范围锁。";
            Dirty = true;
            return false;
        }
        if (!SupportsRangeLock(def.Schema))
        {
            _status = $"「{ResolveLockDisplayLabel(def.Key)}」仅支持开关锁（Ctrl+L），不支持范围锁。";
            Dirty = true;
            return false;
        }
        var label = ResolveLockDisplayLabel(def.Key);
        if (def.Schema is { ValueKind: System.Text.Json.JsonValueKind.Object } schema &&
            schema.TryGetProperty("enum", out var enumArr) && enumArr.ValueKind == System.Text.Json.JsonValueKind.Array &&
            enumArr.GetArrayLength() >= 2)
        {
            _boundPickerReturnQuery = returnQuery;
            _boundPickerReturnCategory = returnCategory;
            OpenBoundEnumPicker(def, label);
            return true;
        }

        ClosePicker();
        var currentRes = ResolveKeyLockResolution(def.Key);
        var initial = currentRes.IsLocked ? "locked"
            : currentRes.IsBounded && currentRes.Bound is { } b ? FuFuCode.Core.Backend.PermissionLockBound.Format(b)
            : "";
        var savedDraft = _composer.ExportDraft();
        var hint = "输入范围：min..max / >=min / <=max / enum:a,b / locked / null（Enter 保存 · Esc 取消）";
        _inlineEdit = new("setting-bound", $"{label} · 范围锁", hint, def.Key, returnQuery, savedDraft, returnCategory);
        _composer.Replace(initial, initial.Length);
        _status = $"✎ 设置 {label} 范围锁（{hint}）";
        Dirty = true;
        return true;
    }

    private void OpenBoundEnumPicker(FuFuCode.Core.Backend.RegistryEntry def, string label)
    {
        OpenPicker("bound-enum:" + def.Key, $"范围锁 › {label}", BuildBoundEnumChoices(def),
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "Space/←→ 切换允许值（全选即自动解锁）· Enter 执行动作 · Esc 返回设置"));
    }

    private IReadOnlyList<FuiChoice> BuildBoundEnumChoices(FuFuCode.Core.Backend.RegistryEntry def)
    {
        var res = ResolveKeyLockResolution(def.Key);
        var allowed = res.IsBounded && res.Bound is { ValueKind: System.Text.Json.JsonValueKind.Object } rb &&
                      rb.TryGetProperty("enum", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var list = new List<FuiChoice>
        {
            new("back", "← 返回设置"),
            new("free", "恢复完全自由 (Free)", "清除所有锁定与范围限制"),
            new("locked", "完全锁定 (Locked)", "完全禁止模型改动，仅人类可解锁"),
        };
        if (def.Schema is { ValueKind: System.Text.Json.JsonValueKind.Object } schema &&
            schema.TryGetProperty("enum", out var enumArr) && enumArr.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in enumArr.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                var val = item.GetString()!;
                var checkedVal = !res.IsLocked && (allowed is null || allowed.Contains(val));
                var display = def.Ui?.ChoiceItems?.FirstOrDefault(c => string.Equals(c.Value, val, StringComparison.OrdinalIgnoreCase))?.Label ?? val;
                list.Add(new("opt:" + val, display, $"允许模型选择 {display} ({val})")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: checkedVal, SettingKey: val)
                });
            }
        }
        return list;
    }

    private void ApplyBoundEnumChoice(string key, string actionValue)
    {
        if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var def)) return;
        var label = ResolveLockDisplayLabel(def.Key);
        if (actionValue == "back")
        {
            OpenSettings(_boundPickerReturnQuery ?? "", _boundPickerReturnCategory, def.Key);
            return;
        }
        if (actionValue == "free")
        {
            ApplyKeyLockSpec(def.Key, FuFuCode.Core.Backend.PermissionLockState.Free, null, label, statusOnly: true);
            OpenBoundEnumPicker(def, label);
            return;
        }
        if (actionValue == "locked")
        {
            ApplyKeyLockSpec(def.Key, FuFuCode.Core.Backend.PermissionLockState.Locked, null, label, statusOnly: true);
            OpenBoundEnumPicker(def, label);
            return;
        }
        if (actionValue.StartsWith("opt:", StringComparison.Ordinal))
        {
            ToggleBoundEnumOption(def, actionValue["opt:".Length..]);
            OpenBoundEnumPicker(def, label);
        }
    }

    private bool ToggleBoundEnumOption(FuFuCode.Core.Backend.RegistryEntry def, string optionValue)
    {
        if (def.Schema is not { ValueKind: System.Text.Json.JsonValueKind.Object } schema ||
            !schema.TryGetProperty("enum", out var enumArr) || enumArr.ValueKind != System.Text.Json.JsonValueKind.Array)
            return false;
        var all = enumArr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).ToArray();
        var res = ResolveKeyLockResolution(def.Key);
        var current = res.IsLocked ? [] : res.IsBounded && res.Bound is { ValueKind: System.Text.Json.JsonValueKind.Object } rb &&
                      rb.TryGetProperty("enum", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : all.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!current.Remove(optionValue)) current.Add(optionValue);
        var ordered = all.Where(a => current.Contains(a)).ToArray();
        var label = ResolveLockDisplayLabel(def.Key);
        if (ordered.Length == 0)
            ApplyKeyLockSpec(def.Key, FuFuCode.Core.Backend.PermissionLockState.Locked, null, label, statusOnly: true);
        else if (ordered.Length == all.Length)
            ApplyKeyLockSpec(def.Key, FuFuCode.Core.Backend.PermissionLockState.Free, null, label, statusOnly: true);
        else
            ApplyKeyLockSpec(def.Key, FuFuCode.Core.Backend.PermissionLockState.Bounded,
                System.Text.Json.JsonSerializer.SerializeToElement(new { @enum = ordered }), label, statusOnly: true);
        _picker?.ReplaceChoices(BuildBoundEnumChoices(def));
        Dirty = true;
        return true;
    }

    private bool TrySetSettingBound(string key, string rawValue, bool projectScope = false)
    {
        try
        {
            var def = FuFuCode.Core.Backend.CapabilityRegistry.RequireLockable(key);
            if (!FuFuCode.Core.Backend.PermissionLockBound.TryParseHumanSpec(rawValue, def.Schema, out var state, out var bound, out var err))
            {
                Error(err);
                return true;
            }
            ApplyKeyLockSpec(def.Key, state, bound, ResolveLockDisplayLabel(def.Key), projectScope: projectScope);
            return true;
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return true;
        }
    }

    private bool TrySetSettingLock(string key, string rawValue, bool projectScope = false)
    {
        FuFuCode.Core.Backend.LockKeyDef def;
        bool locked;
        try
        {
            def = FuFuCode.Core.Backend.PermissionKeyRegistry.RequireLockable(key);
            locked = FuFuCode.Core.Security.SecurityPolicyKeys.ParseBool(rawValue, def.Key + ".locked");
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return true;
        }
        ApplyKeyLock(def.Key, locked, ResolveLockDisplayLabel(def.Key), projectScope: projectScope);
        return true;
    }

    private bool ApplyBrowserSetting(FuiBrowserSettingDefinition def, string rawValue, bool statusOnly = false)
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            Error("未连接数据根，无法写入 browser-settings.json。");
            return false;
        }
        try
        {
            var formatted = FuiBrowserSettingsCatalog.WriteValue(root, def, rawValue);
            var msg = $"{def.Label}：{formatted}";
            if (statusOnly) _status = msg;
            else Info(msg);
            Dirty = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
    }

    private void RefreshSettingsPickerInPlace()
    {
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
    }

    private FuiChoice BuildSettingChoice(FuiSettingDefinition definition)
    {
        var value = FuiSettingCatalog.GroupValue(_settings, definition);
        var editable = definition.Kind is FuiSettingKind.Number or FuiSettingKind.Text ? " ✎" : "";
        var restart = definition.RestartRequired ? " · 需新进程" : "";
        return new FuiChoice(
            definition.Key,
            $"{definition.Label}  {value}{editable}{restart}",
            FuiSettingCatalog.Description(definition),
            SearchText: $"{definition.Key} {definition.Group} {definition.Label} {value}")
        {
            Control = BuildSettingControl(_settings, definition)
        };
    }

    // 运行中以渲染器注册为准；未启用时仍能通过图表类别或命名空间找到开关。
    private static IEnumerable<FuFuCode.Core.Extensions.ExtensionStatus> DiagramExtensions(IFuiExtensionSession session) =>
        FuiExtensionsWorkbench.Statuses(session).Where(e => FuiDiagramHost.Default.HasRenderer(e.Id) ||
            e.Manifest.Category.Equals("diagram", StringComparison.OrdinalIgnoreCase) ||
            e.Id.StartsWith("diagram.", StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<FuiChoice> BuildRenderPresetChoices()
    {
        var inactiveDiagrams = 0;
        if (_active is IFuiExtensionSession extSession)
        {
            inactiveDiagrams = DiagramExtensions(extSession).Count(e => !e.IsActive);
        }
        var maxOn = FuiSettingCatalog.IsRenderMaxEnabled(_settings) && inactiveDiagrams == 0;
        var maxLabel = _job?.Id == "settings-render-ext"
            ? "◐ 一键解锁全部渲染能力  正在启用图表扩展…"
            : maxOn
                ? "● 一键解锁全部渲染能力  已全开"
                : inactiveDiagrams > 0
                    ? $"✦ 一键解锁全部渲染能力（将同步启用 {inactiveDiagrams} 项图表扩展）"
                    : "✦ 一键解锁全部渲染能力";
        return
        [
            new(RenderPresetPrefix + "max",
                maxLabel,
                "同步开启：Sixel/自动图形 + 行内高清公式 + 语义彩色公式 + TikZ 自动回退本机 TeX + 印刷标点 + 标题自动编号 + 代码行号 + OSC 8 超链接，并尝试启用已安装的图表扩展。",
                SearchText: "render max 解锁全部 渲染能力 sixel tikz typst diagram 图表 扩展"),
            new(RenderPresetPrefix + "balanced",
                "◐ 平衡推荐模式",
                "日常混排推荐：自动 Sixel + 简单行内公式走 Unicode/复杂公式走图形 + 显式颜色 + TikZ 自动回退 + 代码行号。",
                SearchText: "render balanced 平衡 默认 渲染"),
            new(RenderPresetPrefix + "minimal",
                "○ 纯文本轻量模式",
                "适合极慢 SSH 或低配终端：关闭 Sixel 图形、行内纯字符公式、单色公式、关闭标点/编号修饰。",
                SearchText: "render minimal 轻量 纯文本")
        ];
    }

    private IReadOnlyList<FuiChoice> BuildRenderExtensionAndProbeChoices()
    {
        var items = new List<FuiChoice>(4);
        var updatingDiagrams = _job?.Id == "settings-render-ext";
        if (_active is IFuiExtensionSession extSession)
        {
            var diagramExts = DiagramExtensions(extSession)
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var ext in diagramExts)
            {
                var isActive = ext.Enabled && ext.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Active;
                var statusNote = updatingDiagrams
                    ? "正在启用并加载扩展…"
                    : ext.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Failed
                        ? $"加载失败：{ext.Error}"
                        : isActive
                            ? "已安装并激活（Space/Enter/点击开关可停用）"
                            : ext.Enabled
                                ? $"已勾选启用，状态：{ext.Phase}"
                                : "已安装但未启用（Space/Enter/点击开关可立即启用）";
                items.Add(new(
                    RenderExtPrefix + ext.Id,
                    $"{ext.Manifest.Name} ({ext.Id})",
                    $"{ext.Manifest.Description}\n状态：{statusNote}",
                    SearchText: $"{ext.Id} {ext.Manifest.Name} 图表 扩展 渲染")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Toggle,
                        BoolValue: ext.Enabled && ext.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Failed,
                        SettingKey: RenderExtPrefix + ext.Id)
                });
            }
            if (diagramExts.Length == 0)
            {
                items.Add(new(
                    RenderPresetPrefix + "max",
                    "图表扩展（点击应用全开预设并重新扫描）",
                    MissingDiagramExtensionHint,
                    SearchText: "diagram 图表 扩展 安装 扫描"));
            }
        }
        var termShort = FuiDoctor.ShortTerminalLabel(_terminal, TerminalState());
        var typstReady = TypstRaster.DetectBinary() is not null ? "已就绪" : "未安装";
        var texReady = ExternalTexRaster.DetectToolchain().IsAvailable ? "已就绪" : "未安装";
        items.Add(new(
            RenderProbeDoctorValue,
            $"✚ 能力探针  {termShort} · Typst {typstReady} · TeX {texReady}",
            "点击运行完整实时 /doctor 检查 Sixel 握手、本机 Typst/TeX 工具链与全部扩展详情。\n提示：安装 typst 可解锁 ```typst/CeTZ；安装 tectonic(或xelatex)+dvisvgm 可解锁完整 TikZ T2。",
            SearchText: "probe doctor sixel typst tex 探针 诊断"));
        return items;
    }

    private static FuiChoiceControl? BuildSettingControl(FuiSettings settings, FuiSettingDefinition definition) =>
        definition.Kind switch
        {
            FuiSettingKind.Toggle => new(FuiChoiceControlKind.Toggle,
                BoolValue: string.Equals(definition.Read(settings), "true", StringComparison.Ordinal),
                SettingKey: definition.Key),
            FuiSettingKind.Choice => new(FuiChoiceControlKind.Choice,
                ValueLabel: definition.Options.FirstOrDefault(o => o.Value == definition.Read(settings))?.Label
                    ?? definition.Read(settings),
                SettingKey: definition.Key),
            FuiSettingKind.Number => definition.Key switch
            {
                "wheel-lines" => new(FuiChoiceControlKind.Slider, NumericValue: settings.WheelLines,
                    Min: 0, Max: 20, Step: 1, CoarseStep: 5,
                    ValueLabel: settings.WheelLines == 0 ? "自动" : $"{settings.WheelLines}行",
                    SettingKey: definition.Key),
                "auto-title-interval" => new(FuiChoiceControlKind.Slider, NumericValue: settings.AutoTitleInterval,
                    Min: 1, Max: 20, Step: 1, CoarseStep: 2,
                    ValueLabel: settings.AutoTitleInterval == 1 ? "每轮" : $"每{settings.AutoTitleInterval}轮",
                    SettingKey: definition.Key),
                "timeline-page-size" => new(FuiChoiceControlKind.Slider, NumericValue: settings.TimelinePageSize,
                    Min: 6, Max: 40, Step: 1, CoarseStep: 4,
                    ValueLabel: $"{settings.TimelinePageSize}轮",
                    SettingKey: definition.Key),
                "large-paste-lines" => new(FuiChoiceControlKind.Slider, NumericValue: settings.LargePasteLines,
                    Min: 20, Max: 2000, Step: 10, CoarseStep: 100,
                    ValueLabel: $"{settings.LargePasteLines}",
                    SettingKey: definition.Key),
                "max-draft-rows" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MaxDraftRows,
                    Min: 2, Max: 16, Step: 1, CoarseStep: 2,
                    ValueLabel: $"{settings.MaxDraftRows}行",
                    SettingKey: definition.Key),
                "left-panel-ratio" => new(FuiChoiceControlKind.Slider, NumericValue: Math.Round(settings.SidePanelRatio * 100),
                    Min: 16, Max: 55, Step: 1, CoarseStep: 5,
                    ValueLabel: $"{Math.Round(settings.SidePanelRatio * 100):0}%",
                    SettingKey: definition.Key),
                "right-panel-ratio" => new(FuiChoiceControlKind.Slider, NumericValue: Math.Round(settings.RightPanelRatio * 100),
                    Min: 16, Max: 55, Step: 1, CoarseStep: 5,
                    ValueLabel: $"{Math.Round(settings.RightPanelRatio * 100):0}%",
                    SettingKey: definition.Key),
                "math-scale" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MathScale,
                    Min: 0.4, Max: 2.5, Step: 0.05, CoarseStep: 0.2,
                    ValueLabel: $"{settings.MathScale:0.##}×",
                    SettingKey: definition.Key),
                "math-brightness" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MathBrightness,
                    Min: 0.8, Max: 1.6, Step: 0.05, CoarseStep: 0.15,
                    ValueLabel: $"{settings.MathBrightness:0.##}",
                    SettingKey: definition.Key),
                _ => null
            },
            _ => null
        };

    private bool AdjustSettingInline(string key, int direction, bool coarse = false, double? sliderRatio = null)
    {
        if (_pickerAction is { Length: > 0 } boundAct &&
            boundAct.StartsWith("bound-enum:", StringComparison.Ordinal) &&
            FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(boundAct["bound-enum:".Length..], out var boundDef))
        {
            return ToggleBoundEnumOption(boundDef, key);
        }
        if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var surfEntry) &&
            surfEntry.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
        {
            var controls = CurrentSurfaceControls();
            var editor = FuFuCode.Core.Backend.CapabilityRegistry.InferEditor(surfEntry);
            string nextRaw;
            if (editor == "toggle")
            {
                var cur = controls.Read(surfEntry.Key) is true;
                var nextBool = direction == 0 ? !cur : direction > 0;
                nextRaw = nextBool ? "true" : "false";
            }
            else if (editor == "choice" && surfEntry.Ui?.ChoiceItems is { Count: > 0 } choices)
            {
                var cur = controls.Read(surfEntry.Key)?.ToString() ?? "";
                var idx = 0;
                for (var i = 0; i < choices.Count; i++)
                {
                    if (string.Equals(choices[i].Value, cur, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                }
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                nextRaw = choices[(idx + delta + choices.Count) % choices.Count].Value;
            }
            else
            {
                return false;
            }
            if (!ApplySurfaceControl(surfEntry.Key, nextRaw, surfEntry.Title, statusOnly: true))
                return false;
            RefreshSettingsPickerInPlace();
            return true;
        }
        if (_pickerAction == "extension-detail")
            return AdjustExtensionSettingInline(key, direction);
        if (_pickerAction == "status-segments")
        {
            ApplySettings(FuiStatusSegmentCatalog.Toggle(_settings, key), null);
            _picker?.ReplaceChoices(StatusSegmentChoices());
            _status = "已更新状态栏分段";
            Dirty = true;
            return true;
        }
        if (_pickerAction == "side-panel-tabs")
        {
            var nextTabs = FuiSidePanelCatalog.ToggleVisibleTab(_settings, SidebarRegistry, key);
            if (ReferenceEquals(nextTabs, _settings))
            {
                _status = "侧栏至少需保留 1 个可见页签";
                Dirty = true;
                return true;
            }
            ApplySettings(nextTabs, null);
            _picker?.ReplaceChoices(SidePanelTabChoices());
            _status = "已更新侧栏可见页签";
            Dirty = true;
            return true;
        }
        if (key.StartsWith(RenderExtPrefix, StringComparison.Ordinal))
        {
            ToggleRenderExtension(key[RenderExtPrefix.Length..], reopenCategory: _settingsCategory);
            return true;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
            return AdjustFumoSettingInline(fumoDef, direction, coarse, sliderRatio);
        if (FuiTeamSettingsCatalog.Find(key) is { } teamDef)
        {
            var nextTeam = FuiTeamSettingsCatalog.Cycle(CurrentTeamReportSettings(), teamDef, direction);
            if (!ApplyTeamReportSettings(_ => nextTeam, $"{teamDef.Label}：{teamDef.FormatValue(nextTeam)}", statusOnly: true))
                return false;
            if (_picker is not null && _pickerAction == "settings")
                _picker.ReplaceChoices(CurrentSettingsChoices());
            Dirty = true;
            return true;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
            return AdjustSecuritySettingInline(secDef, direction);
        if (FuiBrowserSettingsCatalog.Find(key) is { } browserDef)
        {
            var doc = FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot());
            var nextRaw = FuiBrowserSettingsCatalog.CycleValue(doc, browserDef, direction);
            if (!ApplyBrowserSetting(browserDef, nextRaw, statusOnly: true))
                return false;
            RefreshSettingsPickerInPlace();
            return true;
        }
        if (string.Equals(key, FuFuCode.Core.Backend.PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
        {
            var currentLocked = IsKeyLocked(key);
            var targetLocked = direction == 0 ? !currentLocked : direction > 0;
            if (targetLocked == currentLocked && direction != 0) return true;
            if (!ApplyKeyLock(key, targetLocked, ResolveLockDisplayLabel(key), statusOnly: true))
                return false;
            RefreshSettingsPickerInPlace();
            return true;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition || definition.Apply is null)
            return false;

        FuiSettings next;
        switch (definition.Kind)
        {
            case FuiSettingKind.Toggle:
                var currentBool = string.Equals(definition.Read(_settings), "true", StringComparison.Ordinal);
                var targetBool = direction == 0 ? !currentBool : direction > 0;
                if (targetBool == currentBool && direction != 0) return true;
                next = definition.Apply(_settings, targetBool ? "true" : "false");
                break;

            case FuiSettingKind.Choice when definition.Options.Count > 0:
                var curVal = definition.Read(_settings);
                var idx = definition.Options.FindIndex(o => o.Value == curVal);
                if (idx < 0) idx = 0;
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + definition.Options.Count) % definition.Options.Count;
                next = definition.Apply(_settings, definition.Options[nextIdx].Value);
                break;

            case FuiSettingKind.Number when BuildSettingControl(_settings, definition) is { Kind: FuiChoiceControlKind.Slider } slider:
                double raw;
                if (sliderRatio is { } ratio)
                {
                    raw = slider.Min + (slider.Max - slider.Min) * Math.Clamp(ratio, 0.0, 1.0);
                }
                else
                {
                    var step = coarse ? slider.CoarseStep : slider.Step;
                    raw = slider.NumericValue + step * Math.Sign(direction == 0 ? 1 : direction);
                }
                var snapped = Math.Clamp(slider.Min + Math.Round((Math.Clamp(raw, slider.Min, slider.Max) - slider.Min) / slider.Step) * slider.Step,
                    slider.Min, slider.Max);
                var formatted = definition.Key is "left-panel-ratio" or "right-panel-ratio"
                    ? $"{Math.Round(snapped):0}%"
                    : slider.Step < 1.0
                        ? Math.Round(snapped, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                        : Math.Round(snapped).ToString(System.Globalization.CultureInfo.InvariantCulture);
                next = FuiSettingCatalog.Set(_settings, definition, formatted);
                break;

            default:
                return false;
        }

        ApplySettings(next, null);
        _status = $"{definition.Label}：{FuiSettingCatalog.GroupValue(_settings, definition)}";
        if (IsSoundSettingKey(definition.Key))
            PreviewSound(definition.Read(_settings));
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private bool AdjustFumoSettingInline(FuiFumoSettingDefinition def, int direction, bool coarse, double? sliderRatio)
    {
        var current = CurrentFumoSettings();
        FuFuCode.Core.FumoSettings next;
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var currentBool = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                var targetBool = direction == 0 ? !currentBool : direction > 0;
                if (targetBool == currentBool && direction != 0) return true;
                next = def.Apply(current, targetBool ? "true" : "false");
                break;

            case FuiSettingKind.Choice when def.Options.Count > 0:
                var curVal = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, curVal, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + def.Options.Count) % def.Options.Count;
                next = def.Apply(current, def.Options[nextIdx].Value);
                break;

            case FuiSettingKind.Number when FuiFumoSettingsCatalog.BuildControl(current, def) is { Kind: FuiChoiceControlKind.Slider } slider:
                double raw;
                if (sliderRatio is { } ratio)
                    raw = slider.Min + (slider.Max - slider.Min) * Math.Clamp(ratio, 0.0, 1.0);
                else
                    raw = slider.NumericValue + (coarse ? slider.CoarseStep : slider.Step) * Math.Sign(direction == 0 ? 1 : direction);
                var snapped = Math.Clamp(
                    slider.Min + Math.Round((Math.Clamp(raw, slider.Min, slider.Max) - slider.Min) / slider.Step) * slider.Step,
                    slider.Min, slider.Max);
                next = def.Apply(current, Math.Round(snapped).ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;

            default:
                return false;
        }

        if (!ApplyFumoSettings(_ => next, $"{def.Label}：{def.FormatValue(next)}", statusOnly: true))
            return false;
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private bool AdjustSecuritySettingInline(FuiSecuritySettingDefinition def, int direction)
    {
        var current = CurrentSecuritySettings();
        FuFuCode.Core.Security.SecuritySettings next;
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var curBool = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                var target = direction == 0 ? !curBool : direction > 0;
                if (target == curBool) return false;
                next = def.Apply(current, target ? "true" : "false");
                break;
            case FuiSettingKind.Choice when def.Options.Count > 0:
                var curVal = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, curVal, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                var step = direction == 0 ? 1 : direction > 0 ? 1 : -1;
                var nextIdx = (idx + step + def.Options.Count) % def.Options.Count;
                next = def.Apply(current, def.Options[nextIdx].Value);
                break;
            default:
                return false;
        }
        if (!ApplySecuritySettings(_ => next, $"{def.Label}：{def.FormatValue(next)}", statusOnly: true))
            return false;
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private void HandleSecurityAction(string action, string query, string? categoryId)
    {
        switch (action)
        {
            case "load-presets":
                ApplySecuritySettings(s =>
                {
                    var existing = new HashSet<string>(s.FileRules.Select(r => r.Pattern), StringComparer.OrdinalIgnoreCase);
                    var added = FuFuCode.Core.Security.SecuritySettings.SensitiveFileRulePresets
                        .Where(r => !existing.Contains(r.Pattern)).ToArray();
                    return added.Length == 0 ? s : s with { FileRules = s.FileRules.Concat(added).ToArray() };
                }, "已载入常用敏感路径预设");
                break;
            case "clear-always-allow":
                if (EffectiveDataRoot() is { Length: > 0 } root)
                {
                    FuFuCode.Core.Security.ApprovalRuleStore.Clear(root);
                    Info("已清空始终允许放行表");
                }
                break;
            case "reset-security":
                ApplySecuritySettings(_ => new FuFuCode.Core.Security.SecuritySettings(), "已重置安全策略为默认");
                break;
            default:
                return;
        }
        OpenSettings(query, categoryId);
    }

    private bool HandlePickerControlClick(PickerControlHit hit, int chatCol, out bool startSliderDrag, double? timestampMs = null)
    {
        startSliderDrag = false;
        if (_picker is null) return false;
        _picker.SelectIndex(hit.ItemIndex);
        switch (hit.Kind)
        {
            case PickerControlHitKind.Toggle:
            case PickerControlHitKind.Checkbox:
                return AdjustSettingInline(hit.SettingKey, 0);
            case PickerControlHitKind.ChoicePrev:
            case PickerControlHitKind.SliderMinus:
                return AdjustSettingInline(hit.SettingKey, -1);
            case PickerControlHitKind.ChoiceNext:
            case PickerControlHitKind.SliderPlus:
                return AdjustSettingInline(hit.SettingKey, 1);
            case PickerControlHitKind.SliderTrack:
                startSliderDrag = true;
                var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
                var ratio = (chatCol - hit.StartCol) / (double)span;
                return AdjustSettingInline(hit.SettingKey, 0, sliderRatio: ratio);
            case PickerControlHitKind.DetailOption when hit.SettingKey.StartsWith("effort:", StringComparison.Ordinal):
                return HandleModelEffortDetailClick(hit.SettingKey["effort:".Length..], timestampMs);
            case PickerControlHitKind.DetailOption when hit.SettingKey.StartsWith("tool-badge:", StringComparison.Ordinal):
                return HandleToolsHubDetailClick(hit.SettingKey["tool-badge:".Length..]);
            default:
                return false;
        }
    }

    private void HandlePickerSliderDrag(PickerControlHit hit, int chatCol)
    {
        if (hit.Kind != PickerControlHitKind.SliderTrack) return;
        var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
        var ratio = (chatCol - hit.StartCol) / (double)span;
        AdjustSettingInline(hit.SettingKey, 0, sliderRatio: ratio);
    }

    private IReadOnlyList<FuiChoice> StatusSegmentChoices() =>
        FuiStatusSegmentCatalog.All.Select(segment =>
        {
            var enabled = _settings.StatusSegments.Contains(segment.Id, StringComparer.Ordinal);
            return new FuiChoice(segment.Id, $"{(enabled ? "✓" : "·")} {segment.Label}",
                enabled ? "已显示" : "已隐藏")
            {
                Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: enabled,
                    ValueLabel: segment.Label, SettingKey: segment.Id)
            };
        }).ToArray();

    private void OpenStatusSegments() =>
        OpenPicker("status-segments", "设置 · 状态分段", StatusSegmentChoices(),
            options: new FuiPickerOptions(Detail: choice => choice.Detail, PreserveOrder: true,
                Footer: "Space / 点击复选框开关分段 · Esc 返回"));

    private FuiChoice[] SidePanelTabChoices() =>
        SidebarRegistry.All.Select(tab =>
        {
            var enabled = !_settings.HiddenSidePanelTabs.Contains(tab.Id, StringComparer.OrdinalIgnoreCase);
            var sourceTag = tab.Source == FuFuCode.Core.Extensions.SidebarPanelSource.Core
                ? "核心内置"
                : $"扩展提供（{tab.ExtensionId ?? "extension"}）";
            return new FuiChoice(tab.Id, $"{(enabled ? "✓" : "·")} {tab.Icon} {tab.Title}",
                $"{(enabled ? "已加入侧栏" : "已隐藏")} · {sourceTag} · 命令 /panel {tab.Id}")
            {
                Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: enabled,
                    ValueLabel: tab.Title, SettingKey: tab.Id)
            };
        }).ToArray();

    private void OpenSidePanelTabs() =>
        OpenPicker("side-panel-tabs", "设置 · 侧栏可见页签", SidePanelTabChoices(),
            options: new FuiPickerOptions(Detail: choice => choice.Detail, PreserveOrder: true,
                Footer: "Space / Enter / 点击复选框勾选要显示的侧栏页签 · Esc 返回"));

    private void OpenTheme()
    {
        var current = _settings.Theme;
        var choices = FuiSettingCatalog.OptionsFor(FuiSettingCatalog.Find("theme")!)
            .OrderBy(option => option.Value == current ? 0 : 1)
            .Select(option => new FuiChoice(option.Value,
                option.Value == current ? $"{option.Label} · 当前" : option.Label))
            .ToArray();
        OpenPicker("theme", "主题", choices);
    }

    private void OpenBorderColor() => OpenBorderColorPaletteDialog();

    private void RunMathSyntaxCommand(string argument)
    {
        var norm = argument.Trim().ToLowerInvariant();
        if (norm.Length == 0)
        {
            OpenMathSyntax();
            return;
        }
        if (norm == "typ") norm = "typst";
        else if (norm == "tex") norm = "latex";

        if (!FuiSettingCatalog.MathSyntaxValues.Contains(norm, StringComparer.Ordinal))
        {
            Error($"未知公式语法：{argument}。可选：latex、typst。");
            return;
        }
        SetSetting("math-syntax", norm, announce: true);
    }

    private void OpenMathSyntax()
    {
        var current = _settings.MathSyntax;
        var choices = FuiSettingCatalog.OptionsFor(FuiSettingCatalog.Find("math-syntax")!)
            .Select(option => new FuiChoice(
                option.Value,
                option.Value == current ? $"● {option.Label} ({option.Value}) · 当前" : $"○ {option.Label} ({option.Value})",
                option.Value == "typst"
                    ? "使用 Typst 数学语法解析 $...$ 与 $$...$$（本机 typst 编译高清 SVG，缺失时自动回退 Unicode）"
                    : "使用标准 LaTeX 数学语法解析 $...$ 与 $$...$$（默认，内置 2x SSAA 彩色渲染与 \\ce 化学方程式）"))
            .ToArray();
        OpenPicker("math-syntax", "数学公式语法", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择公式语法 · Enter 立即切换并保存 · Esc 取消"),
            selectedValue: current);
    }

    private void RunMathSizeCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenMathSize();
            return;
        }

        double target;
        switch (trimmed.ToLowerInvariant())
        {
            case "+" or "up" or "larger" or "放大":
                target = Math.Round(Math.Clamp(_settings.MathScale + 0.10, 0.4, 2.5), 2);
                break;
            case "-" or "down" or "smaller" or "缩小":
                target = Math.Round(Math.Clamp(_settings.MathScale - 0.10, 0.4, 2.5), 2);
                break;
            default:
                try
                {
                    target = FuiSettingCatalog.ParseMathScale(trimmed);
                }
                catch (ArgumentException ex)
                {
                    Error(ex.Message);
                    return;
                }
                break;
        }

        SetSetting("math-scale", target.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
            announce: true, preserveScroll: true);
    }

    private void OpenMathSize()
    {
        var current = Math.Round(_settings.MathScale, 2);
        var presets = new (string Value, string Label, string Detail)[]
        {
            ("0.6", "0.6× 极小", "紧凑行高占比，适合密排行内公式与多图总览"),
            ("0.75", "0.75× 紧凑", "偏小清晰排版，降低公式视觉突兀感"),
            ("0.85", "0.85× 偏小", "略小于标准默认值，仍保持高可读性"),
            ("1", "1.0× 标准默认", "校准后的正文协调默认字号（100%）"),
            ("1.2", "1.2× 偏大", "适度放大复杂上下标与分式细节"),
            ("1.5", "1.5× 大号", "演示/高分屏放大视图（或用 /math-size <0.4..2.5>）")
        };

        string? selected = null;
        var choices = new List<FuiChoice>(presets.Length + 1);
        foreach (var (value, label, detail) in presets)
        {
            var presetNum = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            var isCur = Math.Abs(current - presetNum) < 0.015;
            if (isCur && selected is null) selected = value;
            choices.Add(new(value, isCur ? $"● {label} · 当前" : $"○ {label}", detail));
        }

        var customLabel = selected is null
            ? $"✎ 自定义输入倍率 (0.4–2.5 / 40%–250%)…（当前 {current:0.##}×）"
            : "✎ 自定义输入倍率 (0.4–2.5 / 40%–250%)…";
        choices.Add(new("custom", customLabel, "打开公式缩放倍率直接输入框，支持小数倍率、百分比或预设词"));

        OpenPicker("math-size", "数学公式渲染大小", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择公式大小 · Enter 立即生效并保存 · Esc 取消"),
            selectedValue: selected ?? "custom");
    }

    private FuiTerminalRuntimeState TerminalState()
    {
        if (_terminalStateProvider is not null) return _terminalStateProvider();
        if (_terminalState is not null) return _terminalState;
        var codePage = Console.OutputEncoding.CodePage;
        return new(0, 0, codePage, codePage, Console.OutputEncoding.WebName,
            false, false, "未知（未连接 TerminalSurface）", TuiTheme.FromEnvironment(_settings.Theme, requestedBorderColor: _settings.BorderColor),
            _dataRoot ?? "未知",
            KeyboardProtocolMode: _settings.KeyboardProtocol,
            TerminalProgressMode: _settings.TerminalProgress);
    }

    private void OpenTerminalPanel()
    {
        var state = TerminalState();
        OpenPicker("terminal", "终端", FuiDoctor.TerminalChoices(_settings, _terminal, state,
            FuiTerminalDetector.EnvironmentDictionary()));
    }

    private void RunDoctorCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            Doctor();
            return;
        }
        if (arg.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            OpenTerminalPanel();
            return;
        }
        Error($"未知 /doctor 参数：{arg}。可选：留空或 terminal。");
    }

    private void Doctor()
    {
        InvalidateWorkspaceStatusCache();
        var settings = _settings;
        var terminal = _terminal;
        var runtimeState = TerminalState();
        var environment = FuiTerminalDetector.EnvironmentDictionary();
        var projectPath = _active.Project;
        var local = new FuiDoctorLocalContext(
            SettingsPath: _settingsStore.Path,
            SettingsLoadIssue: _settingsStore.LoadIssue,
            ClipboardStatus: FuiDoctor.ProbeClipboardSummary(_clipboard),
            TranscriptLineCount: _lines.Count,
            AttachmentCount: _attachments.Count,
            BackgroundCommandCount: _backgroundCommands.Count);

        if (_active is IFuiDoctorSession doctorSession)
        {
            Begin("doctor", async ct =>
            {
                var live = await doctorSession.CollectDoctorSnapshotAsync(ct).ConfigureAwait(false);
                var report = FuiDoctor.Format(settings, terminal, runtimeState, environment, projectPath, live, local);
                return new Result(Action: new(report));
            }, cancellable: true);
            return;
        }

        var syncReport = FuiDoctor.Format(settings, terminal, runtimeState, environment, projectPath, live: null, local);
        Info(syncReport);
    }

    private void OpenKeys()
    {
        var choices = FuiKeyBindingCatalog.All.Select(action =>
        {
            var key = FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, action.Id, out var chord, out _)
                ? chord.Format() : "无效";
            return new FuiChoice(action.Id, $"{action.Label}  {key}", action.Description);
        }).ToArray();
        OpenPicker("keys", "按键", choices, options: new FuiPickerOptions(
            Detail: choice => FuiKeyBindingCatalog.Find(choice.Value)?.Description,
            PreserveOrder: true));
    }

    private void SettingSelected(string key, string query, string? categoryId = null)
    {
        if (key == SettingsBackValue)
        {
            OpenSettings(selectedValue: !string.IsNullOrWhiteSpace(categoryId) ? SettingsCategoryPrefix + categoryId : null);
            return;
        }
        if (key.StartsWith(SettingsCategoryPrefix, StringComparison.Ordinal))
        {
            OpenSettings(categoryId: key[SettingsCategoryPrefix.Length..]);
            return;
        }
        if (key.StartsWith(SettingsMetaPrefix, StringComparison.Ordinal))
        {
            ApplyConfigChoice(key[SettingsMetaPrefix.Length..]);
            return;
        }
        if (key.StartsWith(RenderPresetPrefix, StringComparison.Ordinal))
        {
            ApplyRenderPresetAndNotify(key[RenderPresetPrefix.Length..], reopenCategory: categoryId ?? FuFuCode.Core.SettingsSections.Appearance);
            return;
        }
        if (key.StartsWith(RenderExtPrefix, StringComparison.Ordinal))
        {
            ToggleRenderExtension(key[RenderExtPrefix.Length..], reopenCategory: categoryId ?? FuFuCode.Core.SettingsSections.Appearance);
            return;
        }
        if (key == RenderProbeDoctorValue)
        {
            Doctor();
            return;
        }
        if (key.StartsWith(FuiSecuritySettingsCatalog.ActionPrefix, StringComparison.Ordinal))
        {
            HandleSecurityAction(key[FuiSecuritySettingsCatalog.ActionPrefix.Length..], query, categoryId);
            return;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
        {
            if (fumoDef.Kind == FuiSettingKind.Number)
            {
                BeginFumoSettingEdit(fumoDef, query, categoryId);
                return;
            }
            var preview = FuiFumoSettingsCatalog.Cycle(CurrentFumoSettings(), fumoDef);
            if (ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, fumoDef.Key);
            return;
        }
        if (FuiTeamSettingsCatalog.Find(key) is { } teamDef)
        {
            var preview = FuiTeamSettingsCatalog.Cycle(CurrentTeamReportSettings(), teamDef);
            if (ApplyTeamReportSettings(_ => preview, $"{teamDef.Label}：{teamDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, teamDef.Key);
            return;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
        {
            if (secDef.Kind is FuiSettingKind.Number or FuiSettingKind.Text)
            {
                BeginSecuritySettingEdit(secDef, query, categoryId);
                return;
            }
            var preview = FuiSecuritySettingsCatalog.Cycle(CurrentSecuritySettings(), secDef);
            if (ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, secDef.Key);
            return;
        }
        if (FuiBrowserSettingsCatalog.Find(key) is { } browserDef)
        {
            var doc = FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot());
            var nextRaw = FuiBrowserSettingsCatalog.CycleValue(doc, browserDef, 1);
            if (ApplyBrowserSetting(browserDef, nextRaw))
                OpenSettings(query, categoryId, browserDef.Key);
            return;
        }
        if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var surfEntry) &&
            surfEntry.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
        {
            if (FuFuCode.Core.Backend.CapabilityRegistry.InferEditor(surfEntry) is "list" or "text")
            {
                ClosePicker();
                var cur = FormatSurfaceControlValue(surfEntry.Key, CurrentSurfaceControls());
                var savedDraft = _composer.ExportDraft();
                var hint = surfEntry.AllowedText ?? "逗号或分号分隔；null 清空";
                _inlineEdit = new("surface-control", surfEntry.Title, hint, surfEntry.Key, query, savedDraft, categoryId);
                _composer.Replace(cur == "无" ? "" : cur, cur == "无" ? 0 : cur.Length);
                _status = $"✎ 编辑 {surfEntry.Title}（{hint}）";
                Dirty = true;
                return;
            }
            if (AdjustSettingInline(surfEntry.Key, 1))
                OpenSettings(query, categoryId, surfEntry.Key);
            return;
        }
        if (string.Equals(key, FuFuCode.Core.Backend.PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
        {
            var nextLocked = !IsKeyLocked(key);
            if (ApplyKeyLock(key, nextLocked, ResolveLockDisplayLabel(key)))
                OpenSettings(query, categoryId, key);
            return;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        if (key == "status-tools")
        {
            OpenToolsHub();
            return;
        }
        if (key == "title-model")
        {
            OpenTitleModel("");
            return;
        }
        if (key == "border-color")
        {
            OpenBorderColor();
            return;
        }
        if (IsSoundSettingKey(key))
        {
            OpenSoundPicker(definition, categoryId ?? "notifications");
            return;
        }
        switch (definition.Kind)
        {
            case FuiSettingKind.MultiSelect:
                if (definition.Key == "side-panel-tabs") OpenSidePanelTabs();
                else OpenStatusSegments();
                return;
            case FuiSettingKind.KeyBinding when definition.KeyAction is { } action:
                BeginKeyCapture(action);
                return;
            case FuiSettingKind.Number:
            case FuiSettingKind.Text:
                BeginSettingEdit(definition, query, categoryId);
                return;
            default:
                var next = FuiSettingCatalog.Cycle(_settings, definition);
                ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                OpenSettings(query, categoryId, definition.Key);
                return;
        }
    }

    private void ApplyRenderPresetAndNotify(string preset, string? reopenCategory)
    {
        FuiSettings next;
        try
        {
            next = FuiSettingCatalog.ApplyRenderPreset(_settings, preset);
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return;
        }

        var presetLabel = preset.Trim().ToLowerInvariant() switch
        {
            "max" or "full" or "all" => "已一键解锁全部渲染能力（Sixel/自动图形 · 高清行内公式 · 语义配色 · TikZ TeX 回退 · 标点/编号/行号 · OSC 8 超链接）",
            "balanced" or "default" => "已切换为平衡推荐渲染模式",
            "minimal" or "text" or "lite" => "已切换为纯文本轻量模式",
            _ => "已应用渲染预设"
        };
        ApplySettings(next, presetLabel, preserveScroll: true);

        var isMax = preset.Trim().ToLowerInvariant() is "max" or "full" or "all";
        if (isMax && _active is IFuiExtensionSession extSession)
        {
            var listedDiagrams = DiagramExtensions(extSession).ToArray();
            var needsExtensionWork = listedDiagrams.Length == 0 ||
                listedDiagrams.Any(e => !e.Enabled || e.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Active);
            if (needsExtensionWork && _job is null)
            {
                Begin("settings-render-ext", async ct =>
                {
                    if (listedDiagrams.Length == 0)
                        await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession, "rescan", "", ct).ConfigureAwait(false);
                    var diagrams = DiagramExtensions(extSession).ToArray();
                    if (diagrams.Length == 0) return new Result(Action: new(MissingDiagramExtensionHint));
                    var targets = diagrams.Where(e => !e.Enabled || e.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Active).ToArray();
                    if (targets.Length == 0) return new Result(Action: new("已安装的图表扩展均已启用。"));
                    var activeNames = new List<string>(targets.Length);
                    var failedNotes = new List<string>();
                    foreach (var ext in targets)
                    {
                        await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession, "enable", ext.Id, ct).ConfigureAwait(false);
                        var after = FuiExtensionsWorkbench.InspectOne(extSession, ext.Id)?.Status;
                        if (after?.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Active)
                            activeNames.Add(ext.Id);
                        else
                            failedNotes.Add($"{ext.Id}({after?.Error ?? after?.Phase.ToString() ?? "未知状态"})");
                    }
                    var parts = new List<string>(2);
                    if (activeNames.Count > 0) parts.Add($"已同步启用图表扩展：{string.Join("、", activeNames)}");
                    if (failedNotes.Count > 0) parts.Add($"启用异常：{string.Join("；", failedNotes)}");
                    return new Result(Action: new(string.Join(" · ", parts)));
                }, cancellable: true);
            }
        }

        if (reopenCategory is not null)
            OpenSettings(categoryId: reopenCategory, selectedValue: RenderPresetPrefix + preset.Trim().ToLowerInvariant());
    }

    private void ToggleRenderExtension(string extensionId, string? reopenCategory)
    {
        if (_active is not IFuiExtensionSession extSession)
        {
            Error("当前会话未挂载扩展运行时。");
            return;
        }
        var current = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)?.Status;
        if (current is null)
        {
            Error($"未找到扩展：{extensionId}");
            return;
        }
        var targetEnable = !(current.Enabled && current.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Failed);
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        Begin("settings-render-ext", async ct =>
        {
            var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession,
                targetEnable ? "enable" : "disable", extensionId, ct).ConfigureAwait(false);
            return new Result(Action: new(notice));
        }, cancellable: true);
        if (reopenCategory is not null)
            OpenSettings(categoryId: reopenCategory, selectedValue: RenderExtPrefix + extensionId);
    }

    private void ToggleSetting(string key, bool preserveScroll = false, int? anchorRow = null)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        var next = FuiSettingCatalog.Cycle(_settings, definition);
        ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}",
            preserveScroll: preserveScroll || key is "expand-tools" or "show-thinking",
            anchorRow: anchorRow);
    }

    private void ToggleDetailedTools() =>
        SetSetting("expand-tools", _settings.ToolDetail == "detailed" ? "collapsed" : "detailed",
            announce: true, preserveScroll: true);

    private void ToggleCompactTools() =>
        SetSetting("expand-tools", _settings.ToolDetail == "compact" ? "collapsed" : "compact",
            announce: true, preserveScroll: true);

    private void SetSetting(string key, string value, bool announce, bool preserveScroll = false, int? anchorRow = null)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        var next = FuiSettingCatalog.Set(_settings, definition, value);
        ApplySettings(next, announce ? $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}" : null,
            preserveScroll: preserveScroll, anchorRow: anchorRow);
    }

    private void ApplySettings(FuiSettings next, string? notice, bool preserveScroll = false, int? anchorRow = null)
    {
        var result = _settingsStore.Update(_ => next);
        if (!result.Ok)
        {
            Error(result.Error ?? "设置未保存。");
            return;
        }
        SyncLiveSettingsState(_settingsStore.Current);
        if (preserveScroll)
        {
            RequestScrollAnchor(anchorRow);
            if (notice is { Length: > 0 }) _status = notice;
            return;
        }
        if (notice is { Length: > 0 }) Info(notice);
    }

    private void SyncLiveSettingsState(FuiSettings updated)
    {
        var vimChanged = _settings.VimMode != updated.VimMode;
        _settings = updated;
        var toolGlobalChanged = _expandTools != _settings.ExpandTools ||
            _detailedTools != string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _expandTools = _settings.ExpandTools;
        _detailedTools = string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _showThinking = _settings.ShowThinking;
        _planDockMode = _settings.PlanDockMode;
        _sidePanelOpen = _settings.SidePanelOpen;
        _sidePanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _settings.SidePanelId);
        _sidePanelRatio = _settings.SidePanelRatio;
        _sidePanelTimeline = _settings.SidePanelTimeline;
        _rightPanelOpen = _settings.RightPanelOpen;
        _rightPanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _settings.RightPanelId);
        _rightPanelRatio = _settings.RightPanelRatio;
        _rightPanelTimeline = _settings.RightPanelTimeline;
        if (!_sidePanelOpen) _sidePanelFocused = false;
        if (!_rightPanelOpen) _rightPanelFocused = false;
        if (toolGlobalChanged) _toolOverrides.Clear();
        if (vimChanged)
        {
            _composer.SetVimEnabled(_settings.VimMode);
            CloseCompletion();
        }
        if (_settings.EmojiAutocomplete != "auto") CloseCompletion();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void BeginKeyCapture(string action)
    {
        if (FuiKeyBindingCatalog.Find(action) is not { } definition)
        {
            Error($"未知按键动作：{action}");
            return;
        }
        ClosePicker();
        _keyCaptureAction = action;
        _status = "等待按键";
        Info($"按下“{definition.Label}”的新按键；Esc 取消。");
        Dirty = true;
    }

    private void CaptureKey(ConsoleKeyInfo key)
    {
        var action = _keyCaptureAction!;
        if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
        {
            _keyCaptureAction = null;
            _status = "就绪";
            Info("按键绑定未修改。");
            return;
        }
        if (MouseInput.IsRoutedKey(key.Key)) return;
        if (!FuiKeyChord.TryFromKey(key, out var chord, out var shapeError))
        {
            Error($"按键未绑定：{shapeError}");
            return;
        }
        if (!FuiKeyBindingCatalog.TrySet(_settings, action, chord, out var next, out var error))
        {
            Error($"按键未绑定：{error}");
            return;
        }

        var name = FuiKeyBindingCatalog.Find(action)!.Label;
        var result = _settingsStore.Update(_ => next);
        if (!result.Ok)
        {
            Error(result.Error ?? "按键设置未保存。");
            return;
        }
        _settings = _settingsStore.Current;
        _keyCaptureAction = null;
        _status = "就绪";
        Info($"{name}：{chord.Format()}（已保存）");
        Dirty = true;
    }

    private static bool IsSoundSettingKey(string key) =>
        key is "sound-complete" or "sound-attention" or "sound-error" or "sound-background";

    private void OpenSoundPicker(FuiSettingDefinition definition, string? returnCategory)
    {
        var current = definition.Read(_settings);
        var choices = FuiAudioPlayer.Presets.Select(preset =>
        {
            var isCur = string.Equals(preset.Id, current, StringComparison.OrdinalIgnoreCase);
            var label = isCur ? $"● {preset.Label} ({preset.Id}) · 当前" : $"○ {preset.Label} ({preset.Id})";
            return new FuiChoice(preset.Id, label, preset.Description, SearchText: $"{preset.Id} {preset.Label} {preset.Description}");
        }).ToArray();
        _settingsCategory = returnCategory;
        OpenPicker("sound-pick:" + definition.Key, $"{definition.Label}（点击或移动即可试听）", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 移动试听 · 点击/Space 试听 · Enter 保存并返回 · Esc 取消"),
            selectedValue: current);
    }

    private void ApplySoundPickerChoice(string settingKey, string presetId)
    {
        if (FuiSettingCatalog.Find(settingKey) is not { } definition) return;
        var next = FuiSettingCatalog.Set(_settings, definition, presetId);
        ApplySettings(next, null);
        PreviewSound(presetId);
        _status = $"{definition.Label}：{FuiAudioPlayer.LabelFor(presetId)}";
        OpenSettings(categoryId: "notifications", selectedValue: settingKey);
    }

    private void MaybePreviewSelectedSound()
    {
        if (_picker is not null && _pickerAction is { Length: > 0 } act &&
            act.StartsWith("sound-pick:", StringComparison.Ordinal) &&
            _picker.Current is { } current)
        {
            PreviewSound(current.Value);
        }
    }

    private void PreviewSound(string? timbreId)
    {
        if (string.IsNullOrWhiteSpace(timbreId) || string.Equals(timbreId, FuiAudioPlayer.OffId, StringComparison.OrdinalIgnoreCase))
            return;
        try { _soundPlayer?.Invoke(timbreId, false); }
        catch (Exception) { }
    }

    private string ProjectShortName()
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_active.Project));
        return string.IsNullOrWhiteSpace(name) ? _active.Project : name;
    }

    private void PlayNotificationSound(FuiNotificationEventKind kind, bool synchronous = false)
    {
        var timbre = FuiAudioPlayer.SoundIdFor(_settings, kind);
        if (timbre == FuiAudioPlayer.OffId) return;
        if (FuiTerminalDetector.NotificationsDisabled(FuiTerminalDetector.EnvironmentDictionary())) return;
        var now = Environment.TickCount64;
        if (_lastSoundTickByKind.TryGetValue(kind, out var last) && now - last < 1200)
            return;
        _lastSoundTickByKind[kind] = now;
        try { _soundPlayer?.Invoke(timbre, synchronous); }
        catch (Exception) { }
    }

    private void NotifyEvent(FuiNotificationEventKind kind, string body)
    {
        PlayNotificationSound(kind);
        try { _notification?.Invoke(_settings, "FUI", body); }
        catch (Exception)
        {
            // Notification delivery never changes the turn outcome or interrupts the UI loop.
        }
    }

    private void NotifyTurn(TuiEvent.TurnFinished turn)
    {
        if (turn.Outcome is not (FuiTurnOutcome.Completed or FuiTurnOutcome.Failed)) return;
        var project = ProjectShortName();
        var body = turn.Outcome == FuiTurnOutcome.Completed
            ? $"{project} · 回合已完成"
            : $"{project} · 回合失败" +
              (string.IsNullOrWhiteSpace(turn.Summary) ? "" : " · " + TerminalText.SingleLine(turn.Summary));
        var kind = turn.Outcome == FuiTurnOutcome.Completed
            ? FuiNotificationEventKind.Complete
            : FuiNotificationEventKind.Error;
        NotifyEvent(kind, body);
    }

    private FuiToolBadgeContext CurrentToolBadgeContext()
    {
        var ver = _versionSnapshot ?? FuiVersionChecker.GetQuickSnapshot(RunningFuiBuild);
        var plan = CurrentPlan;
        var provider = _active as IFuiStatusProvider;
        return new FuiToolBadgeContext(
            ContextTokens: CurrentContextTokens(),
            ContextWindow: CurrentContextWindow(),
            CompactionThreshold: CurrentCompactionThreshold(),
            CurrentVersion: ver.CurrentVersion,
            LatestVersionSummary: ver.Summary,
            PendingLocalVersion: ver.PendingLocalVersion,
            LatestRemoteVersion: ver.LatestRemoteVersion,
            UpdateAvailable: ver.UpdateAvailable,
            PlanCompleted: plan.Completed,
            PlanTotal: plan.Items.Count,
            JobsActive: _backgroundCommands.Count,
            Changes: string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal) ? _sidebarChangesReport : null,
            Busy: _busy,
            ClientElevated: FuFuCode.Core.Hosting.HostElevation.IsCurrentProcessElevated(),
            HostElevated: provider?.HostIsElevated);
    }

    private IReadOnlyList<FuiStatusToolBadge> CurrentToolBadges()
    {
        if (_settings.StatusTools.Contains("changes", StringComparer.Ordinal) &&
            (_sidebarChangesReport is null || !string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal)))
        {
            RefreshSidebarChanges(force: false);
        }
        if (_settings.StatusTools.Contains("info", StringComparer.Ordinal) && _versionSnapshot is null && _active is IFuiDoctorSession)
            RefreshLatestVersion(force: false);
        return FuiToolStatusCatalog.RenderPinnedBadges(_settings, CurrentToolBadgeContext());
    }

    private bool HandleToolsHubDetailClick(string payload)
    {
        var sep = payload.LastIndexOf(':');
        if (sep <= 0 || sep + 1 >= payload.Length) return false;
        var toolId = payload[..sep];
        var mode = payload[(sep + 1)..];
        var target = mode == "show" ? true : mode == "hide" ? false : (bool?)null;
        return ToggleToolsHubBadge(toolId, target);
    }

    private bool ToggleToolsHubBadge(string toolId, bool? pinned = null)
    {
        if (FuiToolStatusCatalog.Find(toolId) is not { } def) return false;
        var next = FuiToolStatusCatalog.TogglePinned(_settings, def.Id, pinned);
        var isPinned = next.StatusTools.Contains(def.Id, StringComparer.Ordinal);
        if (next != _settings)
        {
            ApplySettings(next, $"右下角工具 · {def.Title}：{(isPinned ? "显示" : "隐藏")}", preserveScroll: true);
        }
        else
        {
            _status = $"右下角工具 · {def.Title}：{(isPinned ? "已显示" : "已隐藏")}";
        }
        RefreshToolsHubIfOpen();
        Dirty = true;
        return true;
    }

    private IReadOnlyList<string> StatusSegments()
    {
        var provider = _active as IFuiStatusProvider;
        var project = Path.GetFileName(Path.TrimEndingDirectorySeparator(_active.Project));
        if (project.Length == 0) project = _active.Project;
        var snapshot = new FuiStatusLine.Snapshot(project, _active.Model ?? "未配置",
            provider?.RuntimeLabel ?? "FUMO", provider?.QueuedCount ?? 0,
            provider?.UsageSummary,
            provider?.ThinkingLevel, provider?.ExecutionMode, provider?.ContextWindow);
        var value = FuiStatusLine.Segments(_settings, snapshot);
        if (_extensionStatuses.Count == 0)
            return value.Length == 0 ? [] : [value];
        var extText = string.Join(" · ",
            _extensionStatuses.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Value));
        return value.Length == 0 ? [extText] : [value + " · " + extText];
    }

    private bool IsKeyBoundToAnyAction(ConsoleKeyInfo key) =>
        FuiKeyBindingCatalog.All.Any(action => FuiKeyBindingCatalog.Matches(_settings, key, action.Id));

    private string CommandKeyHint =>
        FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, FuiKeyBindingCatalog.Commands, out var chord, out _)
            ? chord.FormatDisplay() : "Ctrl+P";
}
