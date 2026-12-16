using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.Core.Services;

namespace FuFuCode.Core.Backend;

/// <summary>脚本按作用域登记；写入或执行都重新检查授权，磁盘内容和自报效应均不被当作可信实现。</summary>
public sealed partial class ScriptCatalog(string project, string data, ModelAuthority authority, KernelEventLog log,
    Func<KernelPermissions> permissions, Func<bool>? projectTrusted = null) : IAsyncDisposable, IKernelInspector
{
    private const string ProjectBlocked = "项目未受信任，不能加载、执行或保存项目脚本。";
    private const int MaxManifestBytes = 128_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly KernelServices _services = new();
    private readonly ScriptRuntime _runtime = new();
    private readonly SemaphoreSlim _change = new(1);
    // 团队身份是来源键的一部分，而不是一个可随意切换的当前目录；同名同哈希的脚本也不能跨团队复用 lease。
    private readonly record struct SourceScope(string Name, string? TeamId = null);
    private sealed record ScriptRoute(SourceScope Scope, string ModuleId, Capability Capability);
    private readonly Dictionary<(SourceScope Scope, string Name), (IAsyncDisposable Lease, string Hash, ScriptTool Tool)> _sources = [];
    private readonly Dictionary<(SourceScope Scope, string Name), (string Status, string Detail)> _manifestIssues = [];
    private bool _disposed;
    private IAsyncDisposable[]? _bindings;
    private bool IsProjectTrusted => projectTrusted?.Invoke() ?? true;

    /// <summary>模型的成员权限独立于语言/持久化授权。注册时的快照不得用于后续调用。</summary>
    public Func<AgentGrants>? AgentGrantsProvider { get; set; }
    private bool DynamicToolsAllowed => AgentGrantsProvider?.Invoke().HasFlag(AgentGrants.DynamicTools) ?? true;
    private const string DynamicToolsDenied = "当前成员未获 DynamicTools 授权，不能修改或执行动态脚本。";
    private void DemandDynamicTools()
    {
        if (!DynamicToolsAllowed) throw new UnauthorizedAccessException(DynamicToolsDenied);
    }

    public IEnumerable<Capability> Capabilities => Routes.Select(route => route.Capability);

    private IEnumerable<ScriptRoute> Routes
    {
        get
        {
            if (!DynamicToolsAllowed) yield break;
            bool? trusted = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var route in _services.All<ScriptRoute>().Reverse())
            {
                if (IsReserved(route.Capability.Descriptor.Name)) continue;
                if (route.Scope.Name == "team" && route.Scope != CurrentTeam()) continue;
                if (route.Scope.Name == "project")
                {
                    trusted ??= IsProjectTrusted;
                    if (trusted == false) continue;
                }
                if (names.Add(route.Capability.Descriptor.Name)) yield return route;
            }
        }
    }

    private void DemandScopeTrust(SourceScope scope)
    {
        DemandTeam(scope);
        if (scope.Name == "project" && !IsProjectTrusted) throw new UnauthorizedAccessException(ProjectBlocked);
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RefreshCatalogAsync(ct).ConfigureAwait(false);
        }
        finally { _change.Release(); }
    }
    private async Task RefreshCatalogAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsProjectTrusted)
            foreach (var key in _sources.Keys.Where(k => k.Scope.Name == "project").ToArray())
                await Remove(key.Scope, key.Name);
        await BindServicesAsync(ct).ConfigureAwait(false);
        await RefreshScopeAsync(new("global"), ct).ConfigureAwait(false);
        await RefreshScopeAsync(new("project"), ct).ConfigureAwait(false);
        var team = CurrentTeam();
        await RetireOtherTeamsAsync(team).ConfigureAwait(false);
        if (team is { } scope) await RefreshScopeAsync(scope, ct).ConfigureAwait(false);
    }

    private async Task RefreshScopeAsync(SourceScope scope, CancellationToken ct)
    {
        var folder = Folder(scope);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _manifestIssues.Keys.Where(k => k.Scope == scope).ToArray()) _manifestIssues.Remove(key);
        string[] files;
        try
        {
            EnsureLocal(folder);
            files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _manifestIssues[(scope, string.Empty)] = ("error", e.Message);
            files = [];
        }
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file);
            seen.Add(name);
            await LoadManifestAsync(scope, name, file, ct).ConfigureAwait(false);
        }
        foreach (var key in _sources.Keys.Where(k => k.Scope == scope && !seen.Contains(k.Name)).ToArray())
            await Remove(key.Scope, key.Name);
    }

    private async Task LoadManifestAsync(SourceScope scope, string name, string file, CancellationToken ct)
    {
        var key = (scope, name);
        if (scope.Name == "project" && !IsProjectTrusted)
        {
            await Remove(scope, name);
            _manifestIssues[key] = ("blocked", ProjectBlocked);
            return;
        }
        try
        {
            DemandTeam(scope);
            EnsureLocalBelow(Path.GetDirectoryName(file)!, file);
            if (new FileInfo(file).Length > MaxManifestBytes) throw new InvalidDataException("脚本清单过大。");
            var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            DemandScopeTrust(scope);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (_sources.TryGetValue(key, out var old) && old.Hash == hash) return;
            var spec = JsonSerializer.Deserialize<ScriptTool>(bytes, Json) ?? throw new InvalidDataException("空脚本清单。");
            if (spec.Name != name) throw new InvalidDataException("文件名与工具名不一致。");
            try { await Register(scope, spec, hash, ct); }
            catch (UnauthorizedAccessException e) when (scope.Name != "project" || IsProjectTrusted)
            {
                await Remove(scope, name);
                _manifestIssues[key] = ("disabled", e.Message);
            }
        }
        catch (UnauthorizedAccessException) when (scope.Name == "project" && !IsProjectTrusted)
        {
            await Remove(scope, name);
            _manifestIssues[key] = ("blocked", ProjectBlocked);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await Remove(scope, name);
            _manifestIssues[key] = ("error", e.Message);
        }
    }

    private static void EnsureLocal(string path)
    {
        var full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 不越过脚本根目录追溯到 `/`，兼容 Silverblue `/home -> /var/home` 等系统级祖先软链。
            if (PlatformFs.IsSymlinkOrReparsePoint(full))
                throw new IOException("脚本目录不接受链接：" + full);
            return;
        }
        for (FileSystemInfo? file = new FileInfo(full); file is not null; file = file is FileInfo f ? f.Directory : ((DirectoryInfo)file).Parent)
            if (File.Exists(file.FullName) || Directory.Exists(file.FullName))
                if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0) throw new IOException("脚本目录不接受链接：" + file.FullName);
    }

    private static void EnsureLocalBelow(string anchorRoot, string path)
    {
        PlatformFs.EnsureNoSymlinkBelowAnchor(anchorRoot, path, "脚本路径");
        EnsureLocal(anchorRoot);
    }
    // 裸内核加载编码底座后可能新增原语；不能让先前注册的脚本继续冒用保留名。
    private static bool IsReserved(string name) => CapabilityNames.IsMeta(name) || KernelToolDefaults.BuiltinDefinitions.ContainsKey(name);

    private static ScriptTool Validate(ScriptTool tool)
    {
        if (tool.Name is null || !Regex.IsMatch(tool.Name, @"^[a-z][a-z0-9_]{0,63}\z") || IsReserved(tool.Name) ||
            tool.Parameters.ValueKind != JsonValueKind.Object || !tool.Parameters.TryGetProperty("type", out var type) || type.GetString() != "object" ||
            string.IsNullOrWhiteSpace(tool.Description) || string.IsNullOrWhiteSpace(tool.Source) || tool.Source.Length > 128_000)
            throw new InvalidDataException("无效的脚本描述符或受保护工具名。");
        return tool;
    }
    private ModelGrant Grant(ScriptTool tool) => tool.Language switch
    { "js" or "lua" or "json" => ModelGrant.SessionScripts, "csharp" => ModelGrant.SessionCSharp, _ => throw new NotSupportedException("未知脚本语言：" + tool.Language) };
    private async ValueTask Register(SourceScope scope, ScriptTool tool, string hash, CancellationToken ct)
    {
        await BindServicesAsync(ct).ConfigureAwait(false);
        DemandScopeTrust(scope);
        DemandDynamicTools();
        Validate(tool);
        ValidateTeamTool(scope, tool);
        authority.Demand(Grant(tool));
        var required = tool.Requires ?? []; var optional = tool.Optional ?? [];
        if (required.Concat(optional).Any(s => s is not ("kernel" or "events"))) throw new InvalidDataException("未知的 JSON 服务契约。");
        static Type Contract(string name) => name == "kernel" ? typeof(IScriptSnapshot) : typeof(IScriptNotifications);
        // 团队来源优先级最低，不覆盖使用方已有的脚本。
        var priority = scope.Name switch { "session" => 3, "project" => 2, "global" => 1, _ => 0 };
        var moduleId = $"{scope.Name}:{tool.Name}:{Guid.NewGuid():N}";
        var lease = await _services.RegisterAsync(new(moduleId, [new(typeof(ScriptRoute), ServiceCardinality.Collection)],
            required.Select(Contract).ToArray(), optional.Select(Contract).ToArray(), (life, activationToken) =>
        {
            var bindings = new Bindings(tool, life.Get<IScriptSnapshot>(), life.Get<IScriptNotifications>());
            var faulty = new System.Collections.Concurrent.ConcurrentDictionary<long, int>();
            async Task<string> Run(string json, CancellationToken token)
            {
                DemandScopeTrust(scope);
                DemandDynamicTools(); // 保留的旧 route 与事件订阅同样必须服从实时撤权。
                if (IsReserved(tool.Name)) throw new UnauthorizedAccessException("脚本名已被内核保留。");
                using var lease = life.EnterCall();
                authority.Demand(Grant(tool));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
                if (scope.Name == "team")
                    await VerifyTeamManifestAsync(scope, tool.Name, hash, linked.Token).ConfigureAwait(false);
                var generation = log.CurrentGeneration;
                if (faulty.GetValueOrDefault(generation) >= 3) throw new InvalidOperationException("本代工具已连续故障三次，需重新挂载或换代。");
                string result;
                try { result = await _runtime.RunAsync(tool, json, bindings, linked.Token, generation).ConfigureAwait(false); }
                catch (Exception e) when (!linked.IsCancellationRequested) { faulty.AddOrUpdate(generation, 1, (_, n) => n + 1); log.Append(new("plugin-fault", Detail: tool.Name + ": " + e.Message)); throw; }
                DemandTeam(scope);
                faulty.TryRemove(generation, out _);
                return result;
            }
            var descriptor = CapabilityDescriptor.External(new(tool.Name, tool.Description, tool.Parameters.GetRawText()), ToolSource.Script, $"script:{scope.Name}");
            life.Provide(new ScriptRoute(scope, moduleId, new Capability(descriptor,
                async (call, token) => new(call.Id, true, await Run(call.ArgumentsJson, token)))));
            if (tool.Topic is { Length: > 0 } topic)
                life.On<ScriptNotice>(async (notice, token) => { if (notice.Topic == topic && notice.Publisher != tool.Name) _ = await Run(notice.Json, token); });
            return ValueTask.CompletedTask;
        }, priority), ct);
        try
        {
            await Remove(scope, tool.Name);
            DemandTeam(scope);
            _sources[(scope, tool.Name)] = (lease, hash, tool);
        }
        catch { await lease.DisposeAsync(); throw; }
        _manifestIssues.Remove((scope, tool.Name));
        log.Append(new("tool-mounted", Detail: $"{scope.Name}:{tool.Name}:{hash}"));
    }
    private async ValueTask Remove(SourceScope scope, string name)
    {
        if (_sources.Remove((scope, name), out var old)) { await old.Lease.DisposeAsync(); log.Append(new("tool-unmounted", Detail: scope.Name + ":" + name)); }
    }
    private interface IScriptSnapshot { string Inspect(); }
    private interface IScriptNotifications { void Publish(ScriptNotice notice); }
    private sealed record Snapshot(KernelEventLog Log, KernelPermissions Permissions) : IScriptSnapshot
    { public string Inspect() => JsonSerializer.Serialize(new { generation = Log.CurrentGeneration, approval = Permissions.Level.ToString() }); }
    private sealed record Notifications(KernelEventBus Events) : IScriptNotifications
    { public void Publish(ScriptNotice notice) => Events.Publish(notice); }
    private async ValueTask BindServicesAsync(CancellationToken ct)
    {
        if (_bindings is not null) return;
        _bindings = [await _services.ProvideAsync<IScriptSnapshot>(new Snapshot(log, permissions()), ct).ConfigureAwait(false),
            await _services.ProvideAsync<IScriptNotifications>(new Notifications(_services.Events), ct).ConfigureAwait(false)];
    }
    private sealed class Bindings(ScriptTool tool, IScriptSnapshot? snapshot, IScriptNotifications? bus) : IScriptServices
    {
        private bool Declared(string name) => (tool.Requires ?? []).Contains(name) || (tool.Optional ?? []).Contains(name);
        public string? Read(string name) => Declared(name) && name == "kernel" ? snapshot?.Inspect() : null;
        public void Emit(string topic, string json)
        {
            if (!Declared("events") || bus is null) throw new UnauthorizedAccessException("未声明或无法取得 events 服务。");
            if (topic.Length > 128 || json.Length > 32_768) throw new ArgumentException("通知过大。");
            using var doc = JsonDocument.Parse(json); bus.Publish(new ScriptNotice(tool.Name, topic, doc.RootElement.GetRawText()));
        }
    }
    public async ValueTask DisposeAsync() { await _change.WaitAsync(); try { _disposed = true; await _services.DisposeAsync(); } finally { _change.Release(); } }
}
