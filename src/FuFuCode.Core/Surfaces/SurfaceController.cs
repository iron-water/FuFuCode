using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;

namespace FuFuCode.Core.Surfaces;

public sealed record SurfaceCommand
{
    public required string Action { get; init; }
    public string? Id { get; init; }
    public string? Title { get; init; }
    public string? ShortTitle { get; init; }
    public string? Icon { get; init; }
    public string? AppIconKey { get; init; }
    public string? Target { get; init; }
    public string? Scope { get; init; }
    public int? Order { get; init; }
    public string? Language { get; init; }
    public string? Source { get; init; }
    public string[]? Triggers { get; init; }
    public JsonElement? State { get; init; }
    public string? ActionId { get; init; }
    public string? Value { get; init; }
    public string[]? Values { get; init; }
    // layout fields
    public string? TabId { get; init; }
    public string? Zone { get; init; }
    public bool? Visible { get; init; }
    public bool? Activate { get; init; }
    public string[]? TabsOrder { get; init; }
    // compile_native optional source dir
    public string? OutputDir { get; init; }
}

public sealed record SurfaceMutationResult(
    bool Success,
    string Message,
    object? Payload = null);

public interface ISurfaceController
{
    Task<SurfaceMutationResult> ExecuteAsync(SurfaceCommand command, SurfaceEvalContext context,
        bool isModelCall, CancellationToken ct = default);
}

/// <summary>
/// 统一 <c>surface</c> 元工具与跨端控制器实现：执行全部三闸门 / 范围锁校验（ui.sidebar.* / ui.island.* / ui.surface.*），
/// 并协调 <see cref="SurfaceStore"/> 与 <see cref="SurfaceScriptRunner"/>。
/// </summary>
public class LocalSurfaceController : ISurfaceController
{
    private readonly SurfaceStore _store;
    private readonly SurfaceScriptRunner _runner = new();
    private readonly IPermissionLocks _locks;
    private readonly Func<bool>? _projectTrusted;
    private readonly Func<ModelGrant>? _grantsProvider;
    private readonly Func<IReadOnlyList<SidebarPanelDescriptor>>? _extraPanels;
    private readonly Func<string, string, string, Task<(bool Ok, string Message)>>? _nativeCompiler;

    public LocalSurfaceController(
        SurfaceStore store,
        IPermissionLocks locks,
        Func<bool>? projectTrusted = null,
        Func<ModelGrant>? grantsProvider = null,
        Func<IReadOnlyList<SidebarPanelDescriptor>>? extraPanels = null,
        Func<string, string, string, Task<(bool Ok, string Message)>>? nativeCompiler = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _locks = locks ?? throw new ArgumentNullException(nameof(locks));
        _projectTrusted = projectTrusted;
        _grantsProvider = grantsProvider;
        _extraPanels = extraPanels;
        _nativeCompiler = nativeCompiler;
    }

    public SurfaceStore Store => _store;

    public HostSurfaceStateSnapshot CaptureSnapshot(string epoch, string? projectRoot, string? sessionId)
    {
        var controls = _store.LoadControls();
        var surfaces = _store.ListSurfaces(projectRoot, sessionId);
        var snapshots = _store.ListSnapshots(surfaces);
        var layout = _store.LoadLayout(projectRoot);
        var panels = BuildPanelCatalog(surfaces);
        return new HostSurfaceStateSnapshot(epoch, _store.Revision, sessionId, projectRoot,
            controls, surfaces, snapshots, panels, layout);
    }

    public IReadOnlyList<SidebarPanelDescriptor> BuildPanelCatalog(IReadOnlyList<MetaSurfaceSpec> surfaces)
    {
        var map = new Dictionary<string, SidebarPanelDescriptor>(StringComparer.OrdinalIgnoreCase);
        if (_extraPanels is not null)
        {
            foreach (var p in _extraPanels())
                map[p.Id] = p;
        }
        foreach (var s in surfaces.Where(s => s.IsSidebarSurface))
        {
            if (!map.ContainsKey(s.Id))
                map[s.Id] = s.ToPanelDescriptor();
        }
        return map.Values.OrderBy(p => p.Order).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
    }

    public async Task<SurfaceMutationResult> ExecuteAsync(SurfaceCommand command, SurfaceEvalContext context,
        bool isModelCall, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var action = (command.Action ?? "").Trim().ToLowerInvariant();
        var controls = _store.LoadControls();

        switch (action)
        {
            case "inspect":
            {
                var surfaces = _store.ListSurfaces(context.ProjectRoot, context.SessionId);
                var panels = BuildPanelCatalog(surfaces);
                var snapshots = _store.ListSnapshots(surfaces);
                var layout = _store.LoadLayout(context.ProjectRoot);
                return new(true, "已获取工作台元侧栏、灵动岛与表面列表。", new
                {
                    controls,
                    layout,
                    panels = panels.Select(p => new
                    {
                        p.Id, p.Title, p.ShortTitle, p.Icon, p.AppIconKey,
                        zone = layout.ResolveZone(p).ToString().ToLowerInvariant(),
                        hidden = layout.IsHidden(p.Id),
                        active = layout.ActiveTabs.TryGetValue(layout.ResolveZone(p), out var actId) && string.Equals(actId, p.Id, StringComparison.OrdinalIgnoreCase),
                        source = p.Source.ToString(),
                        @protected = controls.ProtectedTabs.Contains(p.Id, StringComparer.OrdinalIgnoreCase),
                    }),
                    surfaces = surfaces.Select(s => new
                    {
                        s.Id, s.Title, target = s.Target.ToString(), scope = s.Scope.ToString(),
                        s.Language, s.Order, s.FaultCount, s.Disabled, s.LastError,
                        snapshot = snapshots.TryGetValue(s.Id, out var snap) ? snap : null,
                    }),
                });
            }

            case "layout":
                return HandleLayout(command, context, controls, isModelCall);

            case "mount" or "update":
                return await HandleMountOrUpdateAsync(command, context, controls, isModelCall, isUpdate: action == "update", ct).ConfigureAwait(false);

            case "test":
                return await HandleTestAsync(command, context, ct).ConfigureAwait(false);

            case "unmount":
                return HandleUnmount(command, context, controls, isModelCall);

            case "action":
                return await HandleActionInvocationAsync(command, context, ct).ConfigureAwait(false);

            case "compile_native":
                return await HandleCompileNativeAsync(command, context, controls, isModelCall).ConfigureAwait(false);

            default:
                return new(false, $"未知 surface action：'{command.Action}'（可选：inspect / layout / mount / test / update / unmount / action / compile_native）。");
        }
    }

    private SurfaceMutationResult HandleLayout(SurfaceCommand command, SurfaceEvalContext context,
        SurfaceControlConfig controls, bool isModelCall)
    {
        if (string.IsNullOrWhiteSpace(command.TabId))
            return new(false, "layout 操作需要指定 tabId。");
        var tabId = command.TabId.Trim();

        if (isModelCall)
        {
            if (controls.SidebarControl == SurfaceControlConfig.SidebarReadOnly)
                return new(false, "ui.sidebar.control 当前为 readonly，模型不可修改侧栏布局。");
            var lockRes = _locks.Resolve("ui.surface." + tabId.ToLowerInvariant());
            if (lockRes.IsLocked)
                return new(false, $"页签 '{tabId}' 已上锁，仅人类可解锁。");
            if (controls.ProtectedTabs.Contains(tabId, StringComparer.OrdinalIgnoreCase) && command.Visible == false)
                return new(false, $"页签 '{tabId}' 在 ui.sidebar.protected-tabs 受保护列表中，不能隐藏。");
            if (controls.SidebarControl == SurfaceControlConfig.SidebarToggleOnly && command.Zone is not null)
                return new(false, "ui.sidebar.control 当前为 toggle-only，仅可切换显隐与激活，不能移动停靠区。");
        }

        SidebarZone? zone = null;
        if (!string.IsNullOrWhiteSpace(command.Zone))
        {
            if (!Enum.TryParse<SidebarZone>(command.Zone.Trim(), ignoreCase: true, out var parsedZone))
                return new(false, $"无效 zone：'{command.Zone}'（可选：Left / Right / Bottom）。");
            zone = parsedZone;
        }

        var updated = _store.UpdateLayout(null, layout =>
        {
            if (zone is { } z) layout.Zones[tabId] = z;
            if (command.Visible == false) layout.HiddenTabs.Add(tabId);
            else if (command.Visible == true) layout.HiddenTabs.Remove(tabId);
            if (command.Activate == true)
            {
                layout.HiddenTabs.Remove(tabId);
                var targetZone = zone ?? (layout.Zones.TryGetValue(tabId, out var z0) ? z0 : SidebarZone.Right);
                layout.ActiveTabs[targetZone] = tabId;
            }
            if (command.TabsOrder is { Length: > 0 } order)
            {
                layout.PinnedOrder.Clear();
                layout.PinnedOrder.AddRange(order.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
            }
        });

        return new(true, $"已更新页签 '{tabId}' 语义布局。", updated);
    }

    private async Task<SurfaceMutationResult> HandleMountOrUpdateAsync(SurfaceCommand command, SurfaceEvalContext context,
        SurfaceControlConfig controls, bool isModelCall, bool isUpdate, CancellationToken ct)
    {
        MetaSurfaceSpec? existing = null;
        string id;
        try
        {
            if (string.IsNullOrWhiteSpace(command.Id))
                return new(false, "需要指定表面 id。");
            id = MetaSurfaceSpec.NormalizeId(command.Id);
            existing = _store.FindSurface(id, context.ProjectRoot, context.SessionId);
        }
        catch (ArgumentException ex)
        {
            return new(false, ex.Message);
        }

        if (isUpdate && existing is null)
            return new(false, $"找不到动态表面 '{id}'，无法 update（请先 mount）。");

        var target = !string.IsNullOrWhiteSpace(command.Target)
            ? MetaSurfaceSpec.ParseTarget(command.Target)
            : existing?.Target ?? SurfaceTarget.SidebarRight;

        // 决策 #2：默认作用域为 session
        var scope = !string.IsNullOrWhiteSpace(command.Scope)
            ? MetaSurfaceSpec.ParseScope(command.Scope)
            : existing?.Scope ?? SurfaceScope.Session;

        if (isModelCall)
        {
            var err = ValidateModelWriteGate(id, target, scope, command.Language ?? existing?.Language ?? "js", controls);
            if (err is not null) return new(false, err);
        }

        var lang = (command.Language ?? existing?.Language ?? "js").Trim().ToLowerInvariant();
        if (lang is not ("json" or "js" or "lua" or "csharp"))
            return new(false, $"不支持的语言 '{lang}'（可选：json / js / lua / csharp）。");

        var spec = new MetaSurfaceSpec
        {
            Id = id,
            Title = !string.IsNullOrWhiteSpace(command.Title) ? command.Title.Trim() : existing?.Title ?? id,
            ShortTitle = !string.IsNullOrWhiteSpace(command.ShortTitle) ? command.ShortTitle.Trim() : existing?.ShortTitle ?? "",
            Icon = !string.IsNullOrWhiteSpace(command.Icon) ? command.Icon.Trim() : existing?.Icon ?? "◈",
            AppIconKey = !string.IsNullOrWhiteSpace(command.AppIconKey) ? command.AppIconKey.Trim() : existing?.AppIconKey ?? "Sparkle",
            Target = target,
            Order = command.Order ?? existing?.Order ?? 200,
            Scope = scope,
            SessionId = scope == SurfaceScope.Session ? context.SessionId : null,
            Language = lang,
            Source = command.Source ?? existing?.Source ?? "",
            Triggers = command.Triggers is { Length: > 0 } tr ? tr : existing?.Triggers ?? ["manual"],
            State = command.State ?? existing?.State,
            CreatedBy = isModelCall ? (existing?.CreatedBy ?? "model") : "human",
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            FaultCount = 0,
            LastError = null,
            Disabled = false,
        };

        var evalCtx = context with { AllowNativeCSharp = CanRunNativeCSharp(controls) };
        var eval = await _runner.RenderAsync(spec, evalCtx, _store.Revision + 1, ct).ConfigureAwait(false);
        if (!eval.Success)
        {
            return new(false, $"挂载/更新表面 '{spec.Id}' 失败：{eval.Error}", eval.Snapshot);
        }

        var saved = spec with { State = eval.NextState ?? spec.State };
        _store.UpsertSurface(saved, eval.Snapshot, context.ProjectRoot);
        return new(true, $"表面 '{saved.Id}' 已{(isUpdate ? "更新" : "挂载")}（target={saved.Target}, scope={saved.Scope}）。", eval.Snapshot);
    }

    private async Task<SurfaceMutationResult> HandleTestAsync(SurfaceCommand command, SurfaceEvalContext context, CancellationToken ct)
    {
        var language = (command.Language ?? "js").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(command.Source))
            return new(false, "test 需要传入待试跑的 source。");
        var draft = new MetaSurfaceSpec
        {
            Id = string.IsNullOrWhiteSpace(command.Id) ? "preview" : command.Id.Trim().ToLowerInvariant(),
            Title = command.Title ?? "试跑预览",
            Target = !string.IsNullOrWhiteSpace(command.Target) ? MetaSurfaceSpec.ParseTarget(command.Target) : SurfaceTarget.SidebarRight,
            Scope = SurfaceScope.Session,
            Language = language,
            Source = command.Source,
            State = command.State,
        };
        var controls = _store.LoadControls();
        var eval = await _runner.RenderAsync(draft, context with { AllowNativeCSharp = CanRunNativeCSharp(controls) }, 0, ct).ConfigureAwait(false);
        return new(eval.Success, eval.Success ? "干跑通过，快照结构合法。" : $"干跑失败：{eval.Error}", eval.Snapshot);
    }

    private SurfaceMutationResult HandleUnmount(SurfaceCommand command, SurfaceEvalContext context,
        SurfaceControlConfig controls, bool isModelCall)
    {
        if (string.IsNullOrWhiteSpace(command.Id))
            return new(false, "unmount 需要指定表面 id。");
        var id = MetaSurfaceSpec.NormalizeId(command.Id);
        var existing = _store.FindSurface(id, context.ProjectRoot, context.SessionId);
        if (existing is null)
            return new(false, $"未找到表面 '{id}'。");

        if (isModelCall)
        {
            if (controls.ProtectedTabs.Contains(id, StringComparer.OrdinalIgnoreCase))
                return new(false, $"表面 '{id}' 受 ui.sidebar.protected-tabs 保护，不能卸载。");
            var surfLock = _locks.Resolve("ui.surface." + id);
            if (surfLock.IsLocked)
                return new(false, $"表面 '{id}' 已锁定，仅人类可解锁或移除。");
            if (existing.IsSidebarSurface && controls.SidebarControl is SurfaceControlConfig.SidebarReadOnly or SurfaceControlConfig.SidebarToggleOnly)
                return new(false, $"ui.sidebar.control 当前为 {controls.SidebarControl}，禁止模型卸载侧栏表面。");
            if (existing.IsIslandSurface && controls.IslandControl == SurfaceControlConfig.IslandOff)
                return new(false, "ui.island.control 当前为 off，禁止模型移除灵动岛表面。");
        }

        var ok = _store.RemoveSurface(id, context.ProjectRoot);
        return ok
            ? new(true, $"已卸载表面 '{id}'。")
            : new(false, $"卸载表面 '{id}' 失败。");
    }

    private async Task<SurfaceMutationResult> HandleActionInvocationAsync(SurfaceCommand command, SurfaceEvalContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command.Id) || string.IsNullOrWhiteSpace(command.ActionId))
            return new(false, "触发交互动作需要 id 与 actionId。");
        var id = MetaSurfaceSpec.NormalizeId(command.Id);
        var spec = _store.FindSurface(id, context.ProjectRoot, context.SessionId);
        if (spec is null)
            return new(false, $"找不到表面 '{id}'。");

        var controls = _store.LoadControls();
        var req = new SurfaceActionRequest(id, command.ActionId.Trim(), command.Value, command.Values, command.State);
        var eval = await _runner.InvokeActionAsync(spec, req, context with { AllowNativeCSharp = CanRunNativeCSharp(controls) }, _store.Revision + 1, ct).ConfigureAwait(false);
        if (!eval.Success)
        {
            var faulted = spec with
            {
                FaultCount = eval.Snapshot.FaultCount,
                LastError = eval.Error,
                Disabled = eval.Snapshot.Disabled,
            };
            _store.UpsertSurface(faulted, eval.Snapshot, context.ProjectRoot);
            return new(false, eval.Error ?? "交互执行失败。", eval.Snapshot);
        }

        var updated = spec with
        {
            FaultCount = 0,
            LastError = null,
            Disabled = false,
            State = eval.NextState ?? spec.State,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        _store.UpsertSurface(updated, eval.Snapshot, context.ProjectRoot);
        return new(true, eval.Snapshot.Feedback ?? "交互已生效。", eval.Snapshot);
    }

    private async Task<SurfaceMutationResult> HandleCompileNativeAsync(SurfaceCommand command, SurfaceEvalContext context,
        SurfaceControlConfig controls, bool isModelCall)
    {
        if (!CanRunNativeCSharp(controls))
        {
            return new(false,
                "原生扩展编译已被门控拦截：必须同时满足 ui.surface.native-compile=true、项目已受信任（project.trusted）及 SessionCSharp 授权。",
                null);
        }
        var gateLock = _locks.Resolve(CapabilityRegistry.UiSurfaceNativeCompile);
        if (isModelCall && gateLock.IsLocked)
        {
            return new(false, "ui.surface.native-compile 当前已锁定，禁止未授权编译。");
        }
        if (_nativeCompiler is null)
            return new(false, "当前宿主未注册原生扩展编译管道。");
        if (string.IsNullOrWhiteSpace(command.Id) || string.IsNullOrWhiteSpace(command.Source))
            return new(false, "compile_native 需要指定扩展 id 与源码路径或内容。");

        var (ok, message) = await _nativeCompiler(command.Id, command.Source, command.OutputDir ?? context.ProjectRoot ?? "").ConfigureAwait(false);
        return new(ok, message);
    }

    private bool CanRunNativeCSharp(SurfaceControlConfig controls)
    {
        if (!controls.NativeCompile) return false;
        if (_projectTrusted is not null && !_projectTrusted()) return false;
        if (_grantsProvider is not null && !_grantsProvider().HasFlag(ModelGrant.SessionCSharp)) return false;
        return true;
    }

    private string? ValidateModelWriteGate(string id, SurfaceTarget target, SurfaceScope scope, string language, SurfaceControlConfig controls)
    {
        if (controls.ProtectedTabs.Contains(id, StringComparer.OrdinalIgnoreCase))
            return $"表面 '{id}' 在 ui.sidebar.protected-tabs 受保护清单内，禁止模型覆写。";

        var itemLock = _locks.Resolve("ui.surface." + id);
        if (itemLock.IsLocked)
            return $"表面 'ui.surface.{id}' 已锁定，仅人类可解锁。";

        if (target is SurfaceTarget.SidebarLeft or SurfaceTarget.SidebarRight or SurfaceTarget.SidebarBottom)
        {
            if (controls.SidebarControl is SurfaceControlConfig.SidebarReadOnly or SurfaceControlConfig.SidebarToggleOnly)
                return $"ui.sidebar.control 当前为 {controls.SidebarControl}，禁止模型挂载或修改侧栏表面。";
        }
        else
        {
            if (controls.IslandControl == SurfaceControlConfig.IslandOff)
                return "ui.island.control 当前为 off，禁止模型写入灵动岛。";
            if (target == SurfaceTarget.IslandCard && controls.IslandControl == SurfaceControlConfig.IslandChipsOnly)
                return "ui.island.control 当前为 chips-only，不允许挂载灵动岛卡片。";
            if (target == SurfaceTarget.IslandAction && controls.IslandControl is SurfaceControlConfig.IslandChipsOnly or SurfaceControlConfig.IslandCards)
                return $"ui.island.control 当前为 {controls.IslandControl}，不允许挂载灵动岛动作磁贴。";
            if (target == SurfaceTarget.IslandChip && !controls.IslandChip)
                return "ui.island.chip 当前已关闭，不允许修改灵动岛状态胶囊。";
        }

        // 校验 ui.sidebar.scripts 门控及 Bounded 范围锁（决策 #2）
        var scriptsVal = controls.SidebarScripts;
        if (scriptsVal == SurfaceControlConfig.ScriptsOff)
            return "ui.sidebar.scripts 当前为 off，已禁用动态表面脚本挂载。";
        if (scriptsVal == SurfaceControlConfig.ScriptsSession && scope != SurfaceScope.Session)
            return "ui.sidebar.scripts 限制为 session，仅允许挂载 session 作用域表面。";

        var scriptsLock = _locks.Resolve(CapabilityRegistry.UiSidebarScripts);
        var scopeJson = JsonSerializer.SerializeToElement(scope.ToString().ToLowerInvariant());
        if (scriptsLock.IsLocked && scope != SurfaceScope.Session)
            return "ui.sidebar.scripts 已锁定，非 session 作用域不可改动。";
        if (scriptsLock.IsBounded && scriptsLock.Bound is { } b && !PermissionLockBound.Allows(b, scopeJson))
            return $"ui.sidebar.scripts 范围锁不允许作用域 '{scope}'（允许：{PermissionLockBound.Format(b)}）。";

        if (string.Equals(language, "csharp", StringComparison.OrdinalIgnoreCase) && !CanRunNativeCSharp(controls))
            return "C# 表面脚本未解锁：需开启 ui.surface.native-compile、信任当前项目且持有 SessionCSharp 授权。";

        return null;
    }
}
