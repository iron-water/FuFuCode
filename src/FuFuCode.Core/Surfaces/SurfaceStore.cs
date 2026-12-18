using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Surfaces;

/// <summary>
/// 元表面多作用域存储与全端状态快照源（Global / Project / Session 三层叠加 + 语义布局 + 控件状态）。
/// Global 写入 <c>&lt;dataRoot&gt;/surfaces.json</c>（与 <c>controls</c> 同文件互不覆写），
/// Project 写入 <c>&lt;projectRoot&gt;/.fumo/surfaces.json</c>，Session 存内存并在关闭时清理（决策 #2）。
/// </summary>
public sealed class SurfaceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly Lock _gate = new();
    private readonly string _dataRoot;
    private readonly ConcurrentDictionary<string, MetaSurfaceSpec> _sessionSurfaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MetaSurfaceSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private long _revision = 1;

    public SurfaceStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _dataRoot = Path.GetFullPath(dataRoot);
    }

    public string DataRoot => _dataRoot;

    public long Revision
    {
        get { lock (_gate) return _revision; }
    }

    public event Action? Changed;

    public SurfaceControlConfig LoadControls() => SurfaceControlsFile.Load(_dataRoot);

    public IReadOnlyList<MetaSurfaceSpec> ListSurfaces(string? projectRoot = null, string? sessionId = null)
    {
        lock (_gate)
        {
            var merged = new Dictionary<string, MetaSurfaceSpec>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in LoadFile(GlobalPath()).Surfaces)
                merged[s.Id] = s;
            if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                foreach (var s in LoadFile(ProjectPath(projectRoot)).Surfaces)
                    merged[s.Id] = s;
            }
            foreach (var s in _sessionSurfaces.Values)
            {
                if (sessionId is null || string.IsNullOrWhiteSpace(s.SessionId) ||
                    string.Equals(s.SessionId, sessionId, StringComparison.Ordinal))
                {
                    merged[s.Id] = s;
                }
            }
            return merged.Values.OrderBy(s => s.Order).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        }
    }

    public MetaSurfaceSpec? FindSurface(string id, string? projectRoot = null, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return ListSurfaces(projectRoot, sessionId)
            .FirstOrDefault(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public MetaSurfaceSnapshot? GetSnapshot(string id) =>
        _snapshots.TryGetValue(id, out var snap) ? snap : null;

    public IReadOnlyDictionary<string, MetaSurfaceSnapshot> ListSnapshots(IEnumerable<MetaSurfaceSpec> surfaces)
    {
        var result = new Dictionary<string, MetaSurfaceSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in surfaces)
        {
            if (_snapshots.TryGetValue(spec.Id, out var snap))
                result[spec.Id] = snap;
        }
        return result;
    }

    public SurfaceLayoutState LoadLayout(string? projectRoot = null)
    {
        lock (_gate)
        {
            var file = LoadFile(GlobalPath());
            var layout = (file.Layout ?? new SurfaceLayoutState()).Copy();
            if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                var proj = LoadFile(ProjectPath(projectRoot)).Layout;
                if (proj is not null)
                {
                    foreach (var kv in proj.Zones) layout.Zones[kv.Key] = kv.Value;
                    foreach (var h in proj.HiddenTabs) layout.HiddenTabs.Add(h);
                    foreach (var a in proj.ActiveTabs) layout.ActiveTabs[a.Key] = a.Value;
                    if (proj.PinnedOrder.Count > 0) layout.PinnedOrder.AddRange(proj.PinnedOrder.Where(x => !layout.PinnedOrder.Contains(x, StringComparer.OrdinalIgnoreCase)));
                }
            }
            return layout;
        }
    }

    public SurfaceLayoutState UpdateLayout(string? projectRoot, Action<SurfaceLayoutState> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        SurfaceLayoutState updated;
        lock (_gate)
        {
            var path = string.IsNullOrWhiteSpace(projectRoot) ? GlobalPath() : ProjectPath(projectRoot);
            var doc = LoadFile(path);
            updated = (doc.Layout ?? new SurfaceLayoutState()).Copy();
            mutate(updated);
            SaveFile(path, new(doc.Controls, updated, doc.Surfaces));
            _revision++;
        }
        Changed?.Invoke();
        return updated;
    }

    public void UpsertSurface(MetaSurfaceSpec spec, MetaSurfaceSnapshot? snapshot = null, string? projectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        lock (_gate)
        {
            switch (spec.Scope)
            {
                case SurfaceScope.Session:
                    _sessionSurfaces[spec.Id] = spec;
                    break;
                case SurfaceScope.Project:
                    if (string.IsNullOrWhiteSpace(projectRoot))
                        throw new InvalidOperationException("作用域为 project 时必须存在有效项目目录。");
                    UpsertInFile(ProjectPath(projectRoot), spec);
                    _sessionSurfaces.TryRemove(spec.Id, out _);
                    break;
                case SurfaceScope.Global:
                    UpsertInFile(GlobalPath(), spec);
                    _sessionSurfaces.TryRemove(spec.Id, out _);
                    break;
            }
            if (snapshot is not null) _snapshots[spec.Id] = snapshot;
            _revision++;
        }
        Changed?.Invoke();
    }

    public void SetSnapshot(string surfaceId, MetaSurfaceSnapshot snapshot)
    {
        _snapshots[surfaceId] = snapshot;
        lock (_gate) _revision++;
        Changed?.Invoke();
    }

    public bool RemoveSurface(string id, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var norm = id.Trim();
        var removed = false;
        lock (_gate)
        {
            if (_sessionSurfaces.TryRemove(norm, out _)) removed = true;
            if (!string.IsNullOrWhiteSpace(projectRoot) && RemoveFromFile(ProjectPath(projectRoot), norm)) removed = true;
            if (RemoveFromFile(GlobalPath(), norm)) removed = true;
            _snapshots.TryRemove(norm, out _);
            if (removed) _revision++;
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public void ClearSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var removedAny = false;
        lock (_gate)
        {
            foreach (var kv in _sessionSurfaces.ToArray())
            {
                if (string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
                {
                    if (_sessionSurfaces.TryRemove(kv.Key, out _))
                    {
                        _snapshots.TryRemove(kv.Key, out _);
                        removedAny = true;
                    }
                }
            }
            if (removedAny) _revision++;
        }
        if (removedAny) Changed?.Invoke();
    }

    public IEntrySource AsEntrySource(string? projectRoot = null, string? sessionId = null) =>
        new SurfaceEntrySource(this, () => projectRoot, () => sessionId);

    public IEntrySource AsEntrySource(Func<string?> projectRoot, Func<string?> sessionId) =>
        new SurfaceEntrySource(this, projectRoot, sessionId);

    private string GlobalPath() => Path.Combine(_dataRoot, SurfaceControlsFile.FileName);
    private static string ProjectPath(string projectRoot) => Path.Combine(Path.GetFullPath(projectRoot), ".fumo", SurfaceControlsFile.FileName);

    private sealed record SurfaceDocument(
        int Version = 1,
        JsonObject? Controls = null,
        SurfaceLayoutState? Layout = null,
        List<MetaSurfaceSpec>? Surfaces = null)
    {
        public List<MetaSurfaceSpec> EffectiveSurfaces => Surfaces ?? [];
    }

    private void UpsertInFile(string path, MetaSurfaceSpec spec)
    {
        var file = LoadFile(path);
        var list = file.Surfaces;
        var idx = list.FindIndex(s => string.Equals(s.Id, spec.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) list[idx] = spec;
        else list.Add(spec);
        SaveFile(path, (file.Controls, file.Layout, list));
    }

    private bool RemoveFromFile(string path, string id)
    {
        if (!File.Exists(path)) return false;
        var file = LoadFile(path);
        var list = file.Surfaces;
        var removed = list.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) SaveFile(path, (file.Controls, file.Layout, list));
        return removed;
    }

    private static (JsonObject? Controls, SurfaceLayoutState? Layout, List<MetaSurfaceSpec> Surfaces) LoadFile(string path)
    {
        if (!File.Exists(path)) return (null, null, []);
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root is null) return (null, null, []);
            var controls = root["controls"] as JsonObject;
            var layout = root["layout"] is JsonObject lo
                ? lo.Deserialize<SurfaceLayoutState>(JsonOptions)
                : null;
            var surfaces = root["surfaces"] is JsonArray sa
                ? sa.Deserialize<List<MetaSurfaceSpec>>(JsonOptions) ?? []
                : [];
            return (controls, layout, surfaces);
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return (null, null, []);
        }
    }

    private static void SaveFile(string path, (JsonObject? Controls, SurfaceLayoutState? Layout, List<MetaSurfaceSpec> Surfaces) data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var root = new JsonObject
        {
            ["version"] = 1,
        };
        if (data.Controls is not null) root["controls"] = data.Controls.DeepClone();
        if (data.Layout is not null) root["layout"] = JsonSerializer.SerializeToNode(data.Layout, JsonOptions);
        root["surfaces"] = JsonSerializer.SerializeToNode(data.Surfaces, JsonOptions);

        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, root.ToJsonString(JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    private sealed class SurfaceEntrySource(
        SurfaceStore store,
        Func<string?> projectRoot,
        Func<string?> sessionId) : IEntrySource
    {
        public string Prefix => "ui.surface.";

        public RegistryEntry? TryResolve(string canonicalKey)
        {
            if (!canonicalKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || canonicalKey.Length <= Prefix.Length)
                return null;
            var id = canonicalKey[Prefix.Length..].Trim();
            var spec = store.FindSurface(id, projectRoot(), sessionId());
            return spec is null ? null : Project(spec);
        }

        public IEnumerable<RegistryEntry> List() =>
            store.ListSurfaces(projectRoot(), sessionId()).Select(Project);

        private static RegistryEntry Project(MetaSurfaceSpec spec) => new(
            Key: "ui.surface." + spec.Id,
            Aliases: [],
            Kind: EntryKind.Surface,
            Category: "ui",
            Title: $"动态界面：{spec.Title}",
            Description: $"目标={spec.Target} · 作用域={spec.Scope} · 语言={spec.Language} · 来源={spec.CreatedBy}",
            Owner: "surface:" + spec.Id,
            Schema: EntrySchema.Object(readOnly: false),
            Default: JsonSerializer.SerializeToElement(new { target = spec.Target.ToString(), scope = spec.Scope.ToString() }),
            Store: CapabilityRegistry.StoreSurface,
            Apply: ApplyMode.Live,
            ModelExposed: true,
            PromptVisible: false,
            Lockable: true,
            Advisory: spec.Scope == SurfaceScope.Global ? PolicyAdvisory.Risky : PolicyAdvisory.Safe,
            Ui: new EntryUiBinding(SettingsSections.Advanced, "已挂载动态表面", spec.Order, Icon: spec.AppIconKey, UiOwner: "surface"),
            Ref: spec.Id);
    }
}
