using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.Core.Surfaces;

/// <summary>
/// <c>ui.*</c> 表面総控设置持久化模型（落在 <c>&lt;dataRoot&gt;/surfaces.json</c> 的 <c>controls</c> 节点，
/// 与动态表面清单同文件共存，互不覆写）。
/// </summary>
public sealed record SurfaceControlConfig
{
    public const string SidebarFull = "full";
    public const string SidebarManageModelTabs = "manage-model-tabs";
    public const string SidebarToggleOnly = "toggle-only";
    public const string SidebarReadOnly = "readonly";

    public const string ScriptsAll = "all";
    public const string ScriptsSession = "session";
    public const string ScriptsOff = "off";

    public const string IslandFull = "full";
    public const string IslandCards = "cards";
    public const string IslandChipsOnly = "chips-only";
    public const string IslandOff = "off";

    public string SidebarControl { get; init; } = SidebarFull;
    public string SidebarScripts { get; init; } = ScriptsAll;
    public string[] ProtectedTabs { get; init; } = [];
    public string IslandControl { get; init; } = IslandFull;
    public bool IslandChip { get; init; } = true;
    public bool NativeCompile { get; init; } = false;

    public static SurfaceControlConfig Default { get; } = new();

    public SurfaceControlConfig Normalize() => this with
    {
        SidebarControl = NormalizeSidebarControl(SidebarControl),
        SidebarScripts = NormalizeSidebarScripts(SidebarScripts),
        ProtectedTabs = NormalizeProtectedTabs(ProtectedTabs),
        IslandControl = NormalizeIslandControl(IslandControl),
    };

    public static string NormalizeSidebarControl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SidebarFull;
        return raw.Trim().ToLowerInvariant() switch
        {
            SidebarFull => SidebarFull,
            SidebarManageModelTabs or "manage" => SidebarManageModelTabs,
            SidebarToggleOnly or "toggle" => SidebarToggleOnly,
            SidebarReadOnly or "read-only" => SidebarReadOnly,
            _ => throw new ArgumentException($"ui.sidebar.control 无效值：'{raw}'（可选：full / manage-model-tabs / toggle-only / readonly）。")
        };
    }

    public static string NormalizeSidebarScripts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ScriptsAll;
        return raw.Trim().ToLowerInvariant() switch
        {
            ScriptsAll or "true" or "1" or "on" or "yes" => ScriptsAll,
            ScriptsSession => ScriptsSession,
            ScriptsOff or "false" or "0" or "no" => ScriptsOff,
            _ => throw new ArgumentException($"ui.sidebar.scripts 无效值：'{raw}'（可选：all / session / off，或 true/false）。")
        };
    }

    public static string NormalizeIslandControl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return IslandFull;
        return raw.Trim().ToLowerInvariant() switch
        {
            IslandFull or "true" or "1" or "on" or "yes" => IslandFull,
            IslandCards => IslandCards,
            IslandChipsOnly or "chips" => IslandChipsOnly,
            IslandOff or "false" or "0" or "no" => IslandOff,
            _ => throw new ArgumentException($"ui.island.control 无效值：'{raw}'（可选：full / cards / chips-only / off，或 true/false）。")
        };
    }

    public static string[] NormalizeProtectedTabs(IEnumerable<string>? tabs)
    {
        if (tabs is null) return [];
        return tabs
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();
    }

    public object? Read(string key) => key.ToLowerInvariant() switch
    {
        CapabilityRegistry.UiSidebarControl => SidebarControl,
        CapabilityRegistry.UiSidebarScripts => SidebarScripts,
        CapabilityRegistry.UiSidebarProtectedTabs => ProtectedTabs,
        CapabilityRegistry.UiIslandControl => IslandControl,
        CapabilityRegistry.UiIslandChip => IslandChip,
        CapabilityRegistry.UiSurfaceNativeCompile => NativeCompile,
        _ => null,
    };

    public SurfaceControlConfig Apply(string canonicalKey, JsonElement value)
    {
        switch (canonicalKey.ToLowerInvariant())
        {
            case CapabilityRegistry.UiSidebarControl:
                return this with { SidebarControl = NormalizeSidebarControl(ReadScalarString(value, canonicalKey)) };
            case CapabilityRegistry.UiSidebarScripts:
                return this with { SidebarScripts = NormalizeSidebarScripts(ReadScalarString(value, canonicalKey)) };
            case CapabilityRegistry.UiSidebarProtectedTabs:
                return this with { ProtectedTabs = ReadStringArray(value, canonicalKey) };
            case CapabilityRegistry.UiIslandControl:
                return this with { IslandControl = NormalizeIslandControl(ReadScalarString(value, canonicalKey)) };
            case CapabilityRegistry.UiIslandChip:
                return this with { IslandChip = ReadBool(value, canonicalKey) };
            case CapabilityRegistry.UiSurfaceNativeCompile:
                return this with { NativeCompile = ReadBool(value, canonicalKey) };
            default:
                throw new ArgumentException($"未知 Surface 总控键：'{canonicalKey}'。");
        }
    }

    private static string ReadScalarString(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => throw new ArgumentException($"{key} 需要字符串或布尔值。")
    };

    private static bool ReadBool(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => SecurityPolicyKeys.ParseBool(value.GetString()!, key),
        _ => throw new ArgumentException($"{key} 需要布尔值（true/false）。")
    };

    private static string[] ReadStringArray(JsonElement value, string key)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (var elem in value.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"{key} 数组元素必须为字符串。");
                var text = elem.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                    items.Add(text.Trim());
            }
            return NormalizeProtectedTabs(items);
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var raw = value.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase))
                return [];
            return NormalizeProtectedTabs(raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries));
        }
        if (value.ValueKind == JsonValueKind.Null) return [];
        throw new ArgumentException($"{key} 需要字符串数组或逗号分隔字符串。");
    }
}

/// <summary><c>&lt;dataRoot&gt;/surfaces.json</c> 的 <c>controls</c> 原子读写器。</summary>
public static class SurfaceControlsFile
{
    public const string FileName = "surfaces.json";
    private static readonly Lock Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static SurfaceControlConfig Load(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return SurfaceControlConfig.Default;
        var path = Path.Combine(dataRoot, FileName);
        lock (Gate)
        {
            try
            {
                if (!File.Exists(path)) return SurfaceControlConfig.Default;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return SurfaceControlConfig.Default;
                if (!doc.RootElement.TryGetProperty("controls", out var ctrl) || ctrl.ValueKind != JsonValueKind.Object)
                    return SurfaceControlConfig.Default;
                var parsed = ctrl.Deserialize<SurfaceControlConfig>(JsonOptions);
                return parsed?.Normalize() ?? SurfaceControlConfig.Default;
            }
            catch (Exception error) when (error is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                return SurfaceControlConfig.Default;
            }
        }
    }

    public static SurfaceControlConfig Update(string dataRoot, Func<SurfaceControlConfig, SurfaceControlConfig> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentNullException.ThrowIfNull(change);
        Directory.CreateDirectory(dataRoot);
        var path = Path.Combine(dataRoot, FileName);
        lock (Gate)
        {
            JsonObject root;
            if (File.Exists(path))
            {
                try
                {
                    root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
                }
                catch (Exception error) when (error is JsonException or IOException)
                {
                    root = new JsonObject();
                }
            }
            else
            {
                root = new JsonObject();
            }

            SurfaceControlConfig current;
            try
            {
                current = root["controls"] is JsonObject ctrlObj
                    ? ctrlObj.Deserialize<SurfaceControlConfig>(JsonOptions)?.Normalize() ?? SurfaceControlConfig.Default
                    : SurfaceControlConfig.Default;
            }
            catch (Exception error) when (error is JsonException or ArgumentException)
            {
                current = SurfaceControlConfig.Default;
            }

            var updated = change(current).Normalize();
            root["version"] = 1;
            root["controls"] = JsonSerializer.SerializeToNode(updated, JsonOptions);

            var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, root.ToJsonString(JsonOptions));
            File.Move(tmp, path, overwrite: true);
            return updated;
        }
    }
}
