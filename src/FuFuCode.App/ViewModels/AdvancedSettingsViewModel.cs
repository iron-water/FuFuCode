using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 高级：FUMO 内核运行参数、写入隔离、模型授权。</summary>
public sealed partial class AdvancedSettingsViewModel : ObservableObject
{
    public sealed record ShellOption(string Id, string Label, bool Installed)
    {
        public override string ToString() => Label;
    }

    public sealed record CheckpointOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record ChoiceOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private AppSettingsStore? _store;
    private SecurityCenterViewModel? _security;
    private PermissionLockStore? _locks;

    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _hasError;

    public IReadOnlyList<ShellOption> ShellOptions { get; private set; } = [];
    public IReadOnlyList<CheckpointOption> CheckpointOptions { get; } =
    [
        new(FumoSettings.CheckpointsAuto, "自动"),
        new(FumoSettings.CheckpointsOn, "开启"),
        new(FumoSettings.CheckpointsOff, "关闭")
    ];
    public IReadOnlyList<ChoiceOption> TeamCompletionDeliveryOptions { get; } =
    [
        new(TeamReportSettings.DeliveryPull, "按需拉取"),
        new(TeamReportSettings.DeliveryPassive, "全量被动"),
        new(TeamReportSettings.DeliveryFollowup, "主动唤醒")
    ];
    public IReadOnlyList<ChoiceOption> TeamBusyOperatorSendOptions { get; } =
    [
        new(TeamReportSettings.SendInTurn, "当轮安全点"),
        new(TeamReportSettings.SendFollowup, "回合后跟进")
    ];
    public IReadOnlyList<ChoiceOption> TeamIdleRootSendOptions { get; } =
    [
        new(TeamReportSettings.IdleRootPassive, "被动待读"),
        new(TeamReportSettings.IdleRootWake, "自动唤醒")
    ];

    public IPermissionLocks? PermissionLocks => _locks;
    public SurfaceControlConfig SurfaceControls =>
        _store is null ? SurfaceControlConfig.Default : SurfaceControlsFile.Load(_store.DataRoot);

    public void Attach(AppSettingsStore store, SecurityCenterViewModel? security = null)
    {
        if (_security is not null) _security.PropertyChanged -= OnSecurityChanged;
        _store = store;
        _security = security;
        _locks = new PermissionLockStore(store.DataRoot);
        if (_security is not null) _security.PropertyChanged += OnSecurityChanged;
        IsAvailable = true;
        Refresh();
    }

    private void OnSecurityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SecurityCenterViewModel.Settings) or nameof(SecurityCenterViewModel.IsAvailable))
        {
            OnPropertyChanged(nameof(Policy));
            OnPropertyChanged(nameof(IsPolicyAvailable));
        }
    }

    /// <summary>重新探测本机解释器与内核策略。</summary>
    public void Refresh()
    {
        ShellOptions = CommandShells.All
            .Select(kind =>
            {
                var installed = CommandShells.FindExecutable(kind.Id) is not null;
                return new ShellOption(kind.Id, installed ? kind.DisplayName : kind.DisplayName + "（未安装）", installed);
            })
            .ToArray();
        _security?.Refresh();
        OnPropertyChanged(nameof(ShellOptions));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(TeamReports));
        OnPropertyChanged(nameof(Policy));
        OnPropertyChanged(nameof(IsPolicyAvailable));
        OnPropertyChanged(nameof(EffectiveShellText));
        OnPropertyChanged(nameof(SurfaceControls));
    }

    public FumoSettings Current => _store?.Current.Fumo ?? new FumoSettings();
    public TeamReportSettings TeamReports => _store?.Current.EffectiveTeamReports ?? new TeamReportSettings();
    public SecuritySettings Policy => _security?.Settings ?? new SecuritySettings();
    public bool IsPolicyAvailable => _security?.IsAvailable == true;

    public string SelectedShellId => Current.Shell ?? CommandShells.DefaultId;
    public string SelectedCheckpointsMode => Current.EffectiveCheckpoints;

    public string EffectiveShellText
    {
        get
        {
            var resolved = CommandShells.Resolve(Current.Shell, out var error);
            if (resolved is null) return error ?? "不可用";
            return resolved.IsFallback
                ? $"{CommandShells.Find(CommandShells.DefaultId)?.DisplayName} 未安装，正在使用 {resolved.Kind.DisplayName} · {resolved.Executable}"
                : resolved.Executable;
        }
    }

    public void SetShell(string id)
    {
        if (string.Equals(id, SelectedShellId, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { Shell = CommandShells.Find(id)?.Id ?? id });
    }

    public void SetLoadProfile(bool value) => Save(current => current with { LoadShellProfile = value });

    public void SetCommandTimeout(int seconds) =>
        Save(current => current with { CommandTimeoutSeconds = Math.Clamp(seconds, 1, FumoSettings.MaxCommandTimeoutSeconds) });

    public void SetAllowCommandTimeoutOverride(bool value) =>
        Save(current => current with { AllowCommandTimeoutOverride = value });

    public void SetNativeWebSearch(bool value) => Save(current => current with { NativeWebSearch = value });

    public void SetProjectDocMaxChars(int chars) =>
        Save(current => current with { ProjectDocMaxChars = Math.Clamp(chars, 1, FumoSettings.MaxProjectDocMaxChars) });

    public void SetRulesMaxChars(int chars) =>
        Save(current => current with { RulesMaxChars = Math.Clamp(chars, 1, FumoSettings.MaxRulesMaxChars) });

    public void SetCheckpoints(string mode)
    {
        var normalized = FumoSettings.NormalizeCheckpointsMode(mode);
        if (string.Equals(normalized, SelectedCheckpointsMode, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { Checkpoints = normalized });
    }

    public void SetTeamCompletionDelivery(string mode)
    {
        var normalized = TeamReportSettings.NormalizeCompletionDelivery(mode);
        if (string.Equals(normalized, TeamReports.EffectiveCompletionDelivery, StringComparison.OrdinalIgnoreCase)) return;
        SaveTeamReports(current => current with { CompletionDelivery = normalized });
    }

    public void SetTeamBusyOperatorSend(string mode)
    {
        var normalized = TeamReportSettings.NormalizeBusyOperatorSend(mode);
        if (string.Equals(normalized, TeamReports.EffectiveBusyOperatorSend, StringComparison.OrdinalIgnoreCase)) return;
        SaveTeamReports(current => current with { BusyOperatorSend = normalized });
    }

    public void SetTeamIdleRootSend(string mode)
    {
        var normalized = TeamReportSettings.NormalizeIdleRootSend(mode);
        if (string.Equals(normalized, TeamReports.EffectiveIdleRootSend, StringComparison.OrdinalIgnoreCase)) return;
        SaveTeamReports(current => current with { IdleRootSend = normalized });
    }

    public bool IsLocked(string key) => _locks?.IsLocked(key) == true;

    public bool ToggleLock(string key) => SetLocked(key, !IsLocked(key));

    public bool SetLocked(string key, bool locked)
    {
        if (_locks is null) { SetError("权限锁存储不可用"); return false; }
        try
        {
            var result = _locks.SetHumanLocked(key, locked);
            if (!result.Success) { SetError(result.Message); return false; }
            HasError = false;
            Status = null;
            OnPropertyChanged(nameof(Current));
            OnPropertyChanged(nameof(TeamReports));
            OnPropertyChanged(nameof(Policy));
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetError("更新锁失败：" + error.GetBaseException().Message);
            return false;
        }
    }

    public bool ToggleFumoLock(string key) => ToggleLock(key);

    public bool ToggleTeamReportLock(string key) => ToggleLock(key);

    public bool TogglePolicyLock(string key) => ToggleLock(key);

    private void SaveTeamReports(Func<TeamReportSettings, TeamReportSettings> change)
    {
        if (_store is null) return;
        try
        {
            _store.Update(settings =>
            {
                var next = change(settings.EffectiveTeamReports);
                return settings with { TeamReports = next == new TeamReportSettings() ? null : next };
            });
            HasError = false;
            Status = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            HasError = true;
            Status = "保存失败：" + error.GetBaseException().Message;
        }
        OnPropertyChanged(nameof(TeamReports));
    }

    public void SetSurfaceControl(string canonicalKey, object? raw)
    {
        if (_store is null) return;
        try
        {
            var json = raw switch
            {
                null => JsonSerializer.SerializeToElement<string?>(null),
                JsonElement je => je,
                string[] arr => JsonSerializer.SerializeToElement(arr),
                IEnumerable<string> seq => JsonSerializer.SerializeToElement(seq.ToArray()),
                _ => JsonSerializer.SerializeToElement(raw),
            };
            SurfaceControlsFile.Update(_store.DataRoot, current => current.Apply(canonicalKey, json));
            HasError = false;
            Status = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            SetError("保存界面总控失败：" + error.GetBaseException().Message);
        }
        OnPropertyChanged(nameof(SurfaceControls));
    }

    public bool SetDispatchFromRegistry(string canonicalKey, string rawText) =>
        SavePolicy(s => SecurityPolicyKeys.Apply(s, canonicalKey, rawText));

    public void Reset() => Save(_ => new FumoSettings(), clear: true);

    public bool SavePolicy(Func<SecuritySettings, SecuritySettings> change)
    {
        if (_security is null) return false;
        var ok = _security.Save(change);
        HasError = !ok && _security.HasError;
        Status = HasError ? _security.Status : null;
        OnPropertyChanged(nameof(Policy));
        return ok;
    }

    public bool AddWritableRoot(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) { SetError("请输入完整目录路径"); return false; }
        string full;
        try
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) { SetError("可写目录必须为完整路径"); return false; }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) { SetError("路径无效：" + ex.Message); return false; }
        return SavePolicy(s =>
        {
            if (s.WritableRoots.Any(p => string.Equals(p, full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                return s;
            return s with { WritableRoots = [.. s.WritableRoots, full] };
        });
    }

    public bool RemoveWritableRoot(string path) => SavePolicy(s =>
        s with { WritableRoots = s.WritableRoots.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToArray() });

    public bool AddProjectModelGrant(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) { SetError("请输入项目完整路径"); return false; }
        string full;
        try
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) { SetError("项目路径必须为完整路径"); return false; }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) { SetError("路径无效：" + ex.Message); return false; }
        return SavePolicy(s =>
        {
            var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!map.ContainsKey(full)) map[full] = s.ModelGrants;
            return s with { ProjectModelGrants = map };
        });
    }

    public bool UpdateProjectModelGrant(string projectPath, ModelGrant flag, bool enabled) => SavePolicy(s =>
    {
        var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!map.TryGetValue(projectPath, out var current)) current = s.ModelGrants;
        map[projectPath] = enabled ? current | flag : current & ~flag;
        return s with { ProjectModelGrants = map };
    });

    public bool RemoveProjectModelGrant(string projectPath) => SavePolicy(s =>
    {
        var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        map.Remove(projectPath);
        return s with { ProjectModelGrants = map };
    });

    public bool ResetKernelPolicies() => SavePolicy(s => s with
    {
        WriteIsolation = false,
        DisableIsolationInFullMode = false,
        WritableRoots = [],
        ModelGrants = ModelGrant.All,
        ProjectModelGrants = new Dictionary<string, ModelGrant>(),
    });

    public void ReportError(string message) => SetError(message);

    private void SetError(string message)
    {
        HasError = true;
        Status = message;
    }

    private void Save(Func<FumoSettings, FumoSettings> change, bool clear = false)
    {
        if (_store is null) return;
        try
        {
            _store.Update(settings =>
            {
                var next = change(settings.Fumo ?? new FumoSettings());
                return settings with { Fumo = clear || next == new FumoSettings() ? null : next };
            });
            HasError = false;
            Status = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            HasError = true;
            Status = "保存失败：" + error.GetBaseException().Message;
        }
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(EffectiveShellText));
    }
}
