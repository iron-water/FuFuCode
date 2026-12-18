using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

/// <summary>写入锁存储时的请求规格（只接受 Locked 或 Bounded；解锁请调用 ClearHuman/ClearProject）。</summary>
public sealed record LockSpec(
    PermissionLockState State,
    JsonElement? Bound = null,
    string SetBy = "human",
    JsonElement? CurrentValue = null);

/// <summary>单条活动锁条目投影。</summary>
public sealed record LockEntry(string Key, PermissionLockRecord Record);

/// <summary>多层级（global ⊕ project ⊕ session）合并后的最终裁决结果。</summary>
public sealed record PermissionLockResolution(
    string Key,
    PermissionLockState State,
    JsonElement? Bound,
    string? Layer,
    string? SetBy,
    DateTimeOffset? At = null)
{
    public bool IsLocked => State == PermissionLockState.Locked;
    public bool IsBounded => State == PermissionLockState.Bounded;
    public bool IsFree => State == PermissionLockState.Free;

    public bool Allows(JsonElement value) => State switch
    {
        PermissionLockState.Free => true,
        PermissionLockState.Locked => false,
        PermissionLockState.Bounded => Bound is { } bound && PermissionLockBound.Allows(bound, value),
        _ => false
    };
}

/// <summary>锁变更操作结果。</summary>
public sealed record PermissionLockResult(
    bool Success,
    string Message,
    PermissionLockResolution? Resolution = null);

/// <summary>统一权限锁存储抽象（global + project + session 合并裁决）。</summary>
public interface IPermissionLocks
{
    PermissionLockResolution Resolve(string key, PermissionLockRecord? sessionLock = null);
    IReadOnlyList<LockEntry> All(IReadOnlyDictionary<string, PermissionLockRecord>? sessionLocks = null);
    PermissionLockResult SetHuman(string key, LockSpec spec, Func<string, bool>? isKnownExtension = null);
    PermissionLockResult ClearHuman(string key, Func<string, bool>? isKnownExtension = null);
    PermissionLockResult SetProject(string key, LockSpec spec, Func<string, bool>? isKnownExtension = null);
    PermissionLockResult ClearProject(string key, Func<string, bool>? isKnownExtension = null);
}

/// <summary>范围锁 bound 的最小 JSON Schema 子集：仅支持 minimum、maximum、enum，且交集只能收窄。</summary>
public static class PermissionLockBound
{
    public static JsonElement Validate(JsonElement bound) => Intersect(null, bound)
        ?? throw new ArgumentException("无效的范围锁边界。");

    /// <summary>计算两个 bound 的交集；若交集为空返回 null（调用方按 Locked 处理）。</summary>
    public static JsonElement? Intersect(JsonElement? previous, JsonElement incoming)
    {
        if (incoming.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("bound 必须是包含 minimum、maximum 或 enum 的 JSON 对象。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        decimal? min = null, max = null;
        JsonElement[]? allowed = null;

        if (previous is { } prior)
        {
            if (prior.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("已有 bound 必须是 JSON 对象。");
            foreach (var p in prior.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "minimum": min = ReadFiniteDecimal(p.Value, "minimum"); break;
                    case "maximum": max = ReadFiniteDecimal(p.Value, "maximum"); break;
                    case "enum": allowed = ReadNonEmptyEnum(p.Value); break;
                    default: throw new ArgumentException($"bound 不支持字段 '{p.Name}'，仅支持 minimum、maximum、enum。");
                }
            }
        }

        foreach (var p in incoming.EnumerateObject())
        {
            if (!seen.Add(p.Name))
                throw new ArgumentException($"bound 包含重复字段 '{p.Name}'。");
            switch (p.Name)
            {
                case "minimum":
                {
                    var d = ReadFiniteDecimal(p.Value, "minimum");
                    min = min is { } oldMin ? Math.Max(oldMin, d) : d;
                    break;
                }
                case "maximum":
                {
                    var d = ReadFiniteDecimal(p.Value, "maximum");
                    max = max is { } oldMax ? Math.Min(oldMax, d) : d;
                    break;
                }
                case "enum":
                {
                    var next = ReadNonEmptyEnum(p.Value);
                    allowed = allowed is null
                        ? next
                        : next.Where(v => allowed.Any(x => ValuesEqual(x, v))).ToArray();
                    break;
                }
                default:
                    throw new ArgumentException($"bound 不支持字段 '{p.Name}'，仅支持 minimum、maximum、enum。");
            }
        }

        if (seen.Count == 0)
            throw new ArgumentException("bound 不能为空对象，至少需要 minimum、maximum 或 enum 之一。");
        if (min is { } lo && max is { } hi && lo > hi)
            return null;
        if (allowed is not null)
        {
            if (min is not null || max is not null)
            {
                allowed = allowed.Where(v => TryReadDecimal(v, out var n) &&
                    (min is null || n >= min.Value) && (max is null || n <= max.Value)).ToArray();
            }
            if (allowed.Length == 0)
                return null;
        }

        var result = new Dictionary<string, object?>(3, StringComparer.Ordinal);
        if (min is { } minVal) result["minimum"] = minVal;
        if (max is { } maxVal) result["maximum"] = maxVal;
        if (allowed is not null) result["enum"] = allowed;
        return JsonSerializer.SerializeToElement(result);
    }

    /// <summary>校验 <paramref name="incoming"/> 未突破 <paramref name="prior"/> 的已有边界（仅允许收窄，拒绝放宽）。</summary>
    public static void EnsureNotWidening(JsonElement prior, JsonElement incoming)
    {
        var validated = Validate(incoming);
        if (prior.TryGetProperty("minimum", out var pMinElem))
        {
            var pMin = ReadFiniteDecimal(pMinElem, "minimum");
            if (validated.TryGetProperty("minimum", out var iMinElem) && ReadFiniteDecimal(iMinElem, "minimum") < pMin)
                throw new ArgumentException($"不能放宽已有下限（minimum {iMinElem.GetRawText()} < {pMinElem.GetRawText()}）。");
        }
        if (prior.TryGetProperty("maximum", out var pMaxElem))
        {
            var pMax = ReadFiniteDecimal(pMaxElem, "maximum");
            if (validated.TryGetProperty("maximum", out var iMaxElem) && ReadFiniteDecimal(iMaxElem, "maximum") > pMax)
                throw new ArgumentException($"不能放宽已有上限（maximum {iMaxElem.GetRawText()} > {pMaxElem.GetRawText()}）。");
        }
        if (prior.TryGetProperty("enum", out var pEnumElem) && pEnumElem.ValueKind == JsonValueKind.Array &&
            validated.TryGetProperty("enum", out var iEnumElem) && iEnumElem.ValueKind == JsonValueKind.Array)
        {
            var allowed = pEnumElem.EnumerateArray().ToArray();
            foreach (var item in iEnumElem.EnumerateArray())
            {
                if (!allowed.Any(a => ValuesEqual(a, item)))
                    throw new ArgumentException($"范围锁枚举值 {item.GetRawText()} 超出已有边界。");
            }
        }
    }

    public static bool Allows(JsonElement bound, JsonElement value)
    {
        if (bound.ValueKind != JsonValueKind.Object || value.ValueKind == JsonValueKind.Undefined)
            return false;
        if (bound.TryGetProperty("enum", out var choices))
        {
            if (choices.ValueKind != JsonValueKind.Array ||
                !choices.EnumerateArray().Any(choice => ValuesEqual(choice, value)))
                return false;
        }
        if (bound.TryGetProperty("minimum", out var minElem))
        {
            if (!TryReadDecimal(value, out var number) || number < ReadFiniteDecimal(minElem, "minimum"))
                return false;
        }
        if (bound.TryGetProperty("maximum", out var maxElem))
        {
            if (!TryReadDecimal(value, out var number) || number > ReadFiniteDecimal(maxElem, "maximum"))
                return false;
        }
        return true;
    }

    public static string Format(JsonElement bound)
    {
        if (bound.ValueKind != JsonValueKind.Object) return bound.GetRawText();
        var parts = new List<string>(3);
        if (bound.TryGetProperty("enum", out var choices) && choices.ValueKind == JsonValueKind.Array)
        {
            var items = choices.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText()).ToArray();
            if (items.Length > 0) parts.Add(string.Join(", ", items));
        }
        var hasMin = bound.TryGetProperty("minimum", out var minElem);
        var hasMax = bound.TryGetProperty("maximum", out var maxElem);
        if (hasMin && hasMax) parts.Add($"{minElem.GetRawText()}..{maxElem.GetRawText()}");
        else if (hasMin) parts.Add($">={minElem.GetRawText()}");
        else if (hasMax) parts.Add($"<={maxElem.GetRawText()}");
        return parts.Count > 0 ? string.Join(" · ", parts) : bound.GetRawText();
    }

    private static decimal ReadFiniteDecimal(JsonElement elem, string field)
    {
        if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDecimal(out var d))
            throw new ArgumentException($"bound.{field} 必须是有限数值。");
        return d;
    }

    private static JsonElement[] ReadNonEmptyEnum(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Array || elem.GetArrayLength() == 0)
            throw new ArgumentException("bound.enum 必须是非空数组。");
        var list = new List<JsonElement>(elem.GetArrayLength());
        foreach (var item in elem.EnumerateArray())
        {
            if (!list.Any(existing => ValuesEqual(existing, item)))
                list.Add(item.Clone());
        }
        return list.ToArray();
    }

    private static bool TryReadDecimal(JsonElement value, out decimal number)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out number))
            return true;
        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString()?.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out number))
            return true;
        number = 0;
        return false;
    }

    internal static bool ValuesEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.String && b.ValueKind == JsonValueKind.String)
            return string.Equals(a.GetString(), b.GetString(), StringComparison.OrdinalIgnoreCase);
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number &&
            a.TryGetDecimal(out var da) && b.TryGetDecimal(out var db))
            return da == db;
        return JsonElement.DeepEquals(a, b);
    }

    /// <summary>
    /// 解析人类输入的范围锁规格（支持 null/free、locked、JSON、enum:a,b、逗号分隔枚举值、min..max、&gt;=min、&lt;=max）。
    /// </summary>
    public static bool TryParseHumanSpec(string raw, JsonElement? schema,
        out PermissionLockState state, out JsonElement? bound, out string error)
    {
        state = PermissionLockState.Free;
        bound = null;
        error = "";
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0 ||
            trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("free", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            state = PermissionLockState.Free;
            bound = null;
            return true;
        }
        if (trimmed.Equals("locked", StringComparison.OrdinalIgnoreCase))
        {
            state = PermissionLockState.Locked;
            bound = null;
            return true;
        }

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                bound = Validate(doc.RootElement.Clone());
                state = PermissionLockState.Bounded;
                return true;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                error = "范围锁 JSON 无效：" + ex.Message;
                return false;
            }
        }

        if (trimmed.StartsWith("enum:", StringComparison.OrdinalIgnoreCase))
        {
            var items = ParseEnumItems(trimmed["enum:".Length..], schema, out error);
            if (items is null) return false;
            bound = JsonSerializer.SerializeToElement(new { @enum = items });
            state = PermissionLockState.Bounded;
            return true;
        }

        var schemaHasEnum = schema is { ValueKind: JsonValueKind.Object } sEnum &&
                            sEnum.TryGetProperty("enum", out var eArr) && eArr.ValueKind == JsonValueKind.Array;
        var primaryType = ReadPrimaryType(schema);

        if (trimmed.StartsWith(">=", StringComparison.Ordinal) || trimmed.StartsWith("<=", StringComparison.Ordinal))
        {
            var isMin = trimmed[0] == '>';
            if (!decimal.TryParse(trimmed[2..].Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
            {
                error = $"无效数值范围：{trimmed}";
                return false;
            }
            if (primaryType == "integer" && num != Math.Truncate(num))
            {
                error = "整数设置项的范围边界必须为整数。";
                return false;
            }
            bound = isMin
                ? JsonSerializer.SerializeToElement(new { minimum = num })
                : JsonSerializer.SerializeToElement(new { maximum = num });
            state = PermissionLockState.Bounded;
            return true;
        }

        var dots = trimmed.IndexOf("..", StringComparison.Ordinal);
        if (dots >= 0)
        {
            var left = trimmed[..dots].Trim();
            var right = trimmed[(dots + 2)..].Trim();
            var dict = new Dictionary<string, object?>();
            if (left.Length > 0)
            {
                if (!decimal.TryParse(left, NumberStyles.Number, CultureInfo.InvariantCulture, out var lo))
                {
                    error = $"无效最小值：{left}";
                    return false;
                }
                if (primaryType == "integer" && lo != Math.Truncate(lo))
                {
                    error = "整数设置项的最小值必须为整数。";
                    return false;
                }
                dict["minimum"] = primaryType == "integer" ? (long)lo : lo;
            }
            if (right.Length > 0)
            {
                if (!decimal.TryParse(right, NumberStyles.Number, CultureInfo.InvariantCulture, out var hi))
                {
                    error = $"无效最大值：{right}";
                    return false;
                }
                if (primaryType == "integer" && hi != Math.Truncate(hi))
                {
                    error = "整数设置项的最大值必须为整数。";
                    return false;
                }
                dict["maximum"] = primaryType == "integer" ? (long)hi : hi;
            }
            if (dict.Count == 0)
            {
                error = "请至少输入最小值或最大值（如 10..60）。";
                return false;
            }
            try
            {
                bound = Validate(JsonSerializer.SerializeToElement(dict));
                state = PermissionLockState.Bounded;
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        if (schemaHasEnum || trimmed.Contains(',', StringComparison.Ordinal) || trimmed.Contains(';', StringComparison.Ordinal))
        {
            var items = ParseEnumItems(trimmed, schema, out error);
            if (items is null) return false;
            bound = JsonSerializer.SerializeToElement(new { @enum = items });
            state = PermissionLockState.Bounded;
            return true;
        }

        error = $"无法识别的范围锁格式：'{trimmed}'。可用：null / locked / enum:a,b / min..max / {{\"enum\":[...]}}。";
        return false;
    }

    private static string[]? ParseEnumItems(string rawList, JsonElement? schema, out string error)
    {
        error = "";
        var items = rawList.Split([',', ';', '，', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (items.Length == 0)
        {
            error = "枚举范围锁至少需要 1 个允许值。";
            return null;
        }
        if (schema is { ValueKind: JsonValueKind.Object } s &&
            s.TryGetProperty("enum", out var allowedEl) && allowedEl.ValueKind == JsonValueKind.Array)
        {
            var canonical = allowedEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
            var mapped = new List<string>(items.Length);
            foreach (var item in items)
            {
                var found = canonical.FirstOrDefault(c => string.Equals(c, item, StringComparison.OrdinalIgnoreCase));
                if (found is null)
                {
                    error = $"值 '{item}' 不在允许枚举列表内（可选：{string.Join(", ", canonical)}）。";
                    return null;
                }
                if (!mapped.Contains(found, StringComparer.OrdinalIgnoreCase))
                    mapped.Add(found);
            }
            return mapped.ToArray();
        }
        return items;
    }

    private static string? ReadPrimaryType(JsonElement? schema)
    {
        if (schema is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("type", out var t))
            return null;
        if (t.ValueKind == JsonValueKind.String) return t.GetString();
        if (t.ValueKind == JsonValueKind.Array)
            return t.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.String && e.GetString() != "null").GetString();
        return null;
    }
}

/// <summary>
/// 统一权限锁文件存储：
/// 全局层 <c>&lt;dataRoot&gt;/locks.json</c> + 可选项目层 <c>&lt;projectRoot&gt;/.fumo/locks.json</c> + 可选会话层。
/// 读路径按文件戳（exists + length + lastWriteUtc）缓存；写路径通过跨进程命名互斥 + 原子落盘保护；
/// 锁文件损坏或版本不受支持时严格 fail-closed（所有可锁键均视为 Locked 并记录错误原因）。
/// </summary>
public sealed class PermissionLockStore : IPermissionLocks
{
    public const int CurrentVersion = 1;
    private const int MaxHistoryEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record LockFilePayload(
        int Version,
        Dictionary<string, LockFileEntry> Locks,
        List<LockHistoryEntry>? History = null);

    private sealed record LockFileEntry(
        string State,
        JsonElement? Bound = null,
        string? SetBy = null,
        DateTimeOffset? At = null);

    private sealed record LockHistoryEntry(
        DateTimeOffset At,
        string Key,
        LockFileEntry? Before,
        LockFileEntry? After,
        string SetBy);

    private readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);

    private sealed class LayerCache(string path, string layer, bool allowUnlockInFile)
    {
        public string Path { get; } = path;
        public string Layer { get; } = layer;
        public bool AllowUnlockInFile { get; } = allowUnlockInFile;
        public FileStamp Stamp;
        public Dictionary<string, PermissionLockRecord> Records = new(StringComparer.OrdinalIgnoreCase);
        public List<LockHistoryEntry> History = [];
        public bool Corrupt;
        public string? Error;
        public int DiskReads;
    }

    private readonly Lock _gate = new();
    private readonly LayerCache _global;
    private readonly LayerCache? _project;

    public PermissionLockStore(string dataRoot, string? projectRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var fullDataRoot = Path.GetFullPath(dataRoot);
        _global = new LayerCache(System.IO.Path.Combine(fullDataRoot, "locks.json"), "global", allowUnlockInFile: true);
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            var fullProjectRoot = Path.GetFullPath(projectRoot);
            _project = new LayerCache(System.IO.Path.Combine(fullProjectRoot, ".fumo", "locks.json"), "project", allowUnlockInFile: false);
        }
    }

    public string GlobalFilePath => _global.Path;
    public string? ProjectFilePath => _project?.Path;

    /// <summary>最近一次读取的错误信息（非 null 表示锁文件损坏，此时读取一律 fail-closed 视为全部锁定）。</summary>
    public string? LoadError
    {
        get
        {
            lock (_gate)
            {
                RefreshLocked(_global);
                if (_project is not null) RefreshLocked(_project);
                return _global.Error ?? _project?.Error;
            }
        }
    }

    internal int GlobalDiskReadCount { get { lock (_gate) return _global.DiskReads; } }

    public bool IsLocked(string key, PermissionLockRecord? sessionLock = null) =>
        Resolve(key, sessionLock).IsLocked;

    public PermissionLockResolution Resolve(string key, PermissionLockRecord? sessionLock = null)
    {
        var canonical = PermissionKeyRegistry.TryCanonicalize(key) ?? key.Trim().ToLowerInvariant();
        PermissionLockRecord? globalRecord;
        PermissionLockRecord? projectRecord = null;
        string? corruptLayer = null;
        string? corruptReason = null;

        lock (_gate)
        {
            RefreshLocked(_global);
            if (_global.Corrupt)
            {
                corruptLayer = _global.Layer;
                corruptReason = _global.Error;
            }
            _global.Records.TryGetValue(canonical, out globalRecord);

            if (_project is not null)
            {
                RefreshLocked(_project);
                if (_project.Corrupt && corruptLayer is null)
                {
                    corruptLayer = _project.Layer;
                    corruptReason = _project.Error;
                }
                _project.Records.TryGetValue(canonical, out projectRecord);
            }
        }

        if (corruptLayer is not null)
            return new(canonical, PermissionLockState.Locked, null, corruptLayer, "corrupt-locks-file:" + corruptReason);

        return Merge(canonical, globalRecord, projectRecord, sessionLock);
    }

    public IReadOnlyList<LockEntry> All(IReadOnlyDictionary<string, PermissionLockRecord>? sessionLocks = null)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, PermissionLockRecord> globalSnap;
        Dictionary<string, PermissionLockRecord>? projectSnap = null;
        string? corruptLayer = null;
        string? corruptReason = null;

        lock (_gate)
        {
            RefreshLocked(_global);
            if (_global.Corrupt) { corruptLayer = _global.Layer; corruptReason = _global.Error; }
            globalSnap = new Dictionary<string, PermissionLockRecord>(_global.Records, StringComparer.OrdinalIgnoreCase);
            foreach (var k in globalSnap.Keys) keys.Add(k);

            if (_project is not null)
            {
                RefreshLocked(_project);
                if (_project.Corrupt && corruptLayer is null) { corruptLayer = _project.Layer; corruptReason = _project.Error; }
                projectSnap = new Dictionary<string, PermissionLockRecord>(_project.Records, StringComparer.OrdinalIgnoreCase);
                foreach (var k in projectSnap.Keys) keys.Add(k);
            }
        }

        if (sessionLocks is not null)
        {
            foreach (var k in sessionLocks.Keys) keys.Add(k);
        }

        var result = new List<LockEntry>(keys.Count);
        foreach (var key in keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (corruptLayer is not null)
            {
                result.Add(new(key, new(PermissionLockState.Locked, null, corruptLayer, "corrupt-locks-file:" + corruptReason)));
                continue;
            }
            globalSnap.TryGetValue(key, out var g);
            PermissionLockRecord? p = null;
            projectSnap?.TryGetValue(key, out p);
            PermissionLockRecord? s = null;
            sessionLocks?.TryGetValue(key, out s);
            var merged = Merge(key, g, p, s);
            if (!merged.IsFree)
                result.Add(new(key, new(merged.State, merged.Bound, merged.Layer ?? "global", merged.SetBy ?? "human", merged.At)));
        }
        return result;
    }

    public PermissionLockResult SetHumanLocked(string key, bool locked, Func<string, bool>? isKnownExtension = null) =>
        locked
            ? SetHuman(key, new LockSpec(PermissionLockState.Locked, SetBy: "human"), isKnownExtension)
            : ClearHuman(key, isKnownExtension);

    public PermissionLockResult SetProjectLocked(string key, bool locked, Func<string, bool>? isKnownExtension = null) =>
        locked
            ? SetProject(key, new LockSpec(PermissionLockState.Locked, SetBy: "human"), isKnownExtension)
            : ClearProject(key, isKnownExtension);

    public PermissionLockResult SetHuman(string key, LockSpec spec, Func<string, bool>? isKnownExtension = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.State == PermissionLockState.Free)
            return ClearHuman(key, isKnownExtension);
        return MutateLayer(_global, key, spec, isKnownExtension);
    }

    public PermissionLockResult ClearHuman(string key, Func<string, bool>? isKnownExtension = null) =>
        ClearLayer(_global, key, isKnownExtension);

    public PermissionLockResult SetProject(string key, LockSpec spec, Func<string, bool>? isKnownExtension = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (_project is null)
            throw new InvalidOperationException("未配置项目根目录，无法写入项目层锁文件。");
        if (spec.State == PermissionLockState.Free)
            throw new ArgumentException("项目层锁文件只能表达 locked 或 bounded，清除项目锁请使用 ClearProject。");
        return MutateLayer(_project, key, spec, isKnownExtension);
    }

    public PermissionLockResult ClearProject(string key, Func<string, bool>? isKnownExtension = null)
    {
        if (_project is null)
            throw new InvalidOperationException("未配置项目根目录，无法清除项目层锁。");
        return ClearLayer(_project, key, isKnownExtension);
    }

    /// <summary>人类撤回任何 ModelGrant 位时，同一动作内自动对被撤回位逐一上锁（D3）。</summary>
    public static void LockRevokedModelGrants(IPermissionLocks locks, ModelGrant before, ModelGrant after)
    {
        ArgumentNullException.ThrowIfNull(locks);
        var revoked = before & ~after;
        if (revoked == ModelGrant.None) return;
        foreach (var flag in ModelAuthority.Labels.Keys)
        {
            if (revoked.HasFlag(flag))
            {
                var key = "fumo.model-grant." + flag.ToString().ToLowerInvariant();
                locks.SetHuman(key, new LockSpec(PermissionLockState.Locked, SetBy: "human"));
            }
        }
    }

    /// <summary>三层合并：约束取并集（global &gt; project &gt; session）；任一 Locked → Locked；多 Bounded 求交，空交 → Locked。</summary>
    public static PermissionLockResolution Merge(
        string canonicalKey,
        PermissionLockRecord? globalRecord,
        PermissionLockRecord? projectRecord,
        PermissionLockRecord? sessionRecord)
    {
        ReadOnlySpan<PermissionLockRecord?> ordered = [globalRecord, projectRecord, sessionRecord];

        foreach (var rec in ordered)
        {
            if (rec is { State: PermissionLockState.Locked })
                return new(canonicalKey, PermissionLockState.Locked, null, rec.Layer, rec.SetBy, rec.At);
        }

        JsonElement? bound = null;
        PermissionLockRecord? primaryBounded = null;
        foreach (var rec in ordered)
        {
            if (rec is not { State: PermissionLockState.Bounded }) continue;
            if (rec.Bound is not { } incoming)
                return new(canonicalKey, PermissionLockState.Locked, null, rec.Layer, "invalid-bound", rec.At);
            primaryBounded ??= rec;
            try
            {
                bound = PermissionLockBound.Intersect(bound, incoming);
            }
            catch (ArgumentException)
            {
                return new(canonicalKey, PermissionLockState.Locked, null, rec.Layer, "invalid-bound", rec.At);
            }
            if (bound is null)
                return new(canonicalKey, PermissionLockState.Locked, null, primaryBounded.Layer, "empty-intersection", primaryBounded.At);
        }

        if (primaryBounded is not null && bound is not null)
            return new(canonicalKey, PermissionLockState.Bounded, bound, primaryBounded.Layer, primaryBounded.SetBy, primaryBounded.At);

        return new(canonicalKey, PermissionLockState.Free, null, null, null, null);
    }

    private PermissionLockResult MutateLayer(LayerCache cache, string rawKey, LockSpec spec, Func<string, bool>? isKnownExtension)
    {
        var def = PermissionKeyRegistry.RequireLockable(rawKey, isKnownExtension);
        JsonElement? normalizedBound = null;
        if (spec.State == PermissionLockState.Bounded)
        {
            if (spec.Bound is not { } rawBound)
                throw new ArgumentException("Bounded 锁必须提供 bound 对象。");
            normalizedBound = PermissionLockBound.Validate(rawBound);
            if (spec.CurrentValue is { } current && !PermissionLockBound.Allows(normalizedBound.Value, current))
                return new(false, $"范围锁边界必须包含当前值（{def.Key}）。", Resolve(def.Key));
        }
        else if (spec.State != PermissionLockState.Locked)
        {
            throw new ArgumentException($"无效的锁状态：{spec.State}。");
        }

        var setBy = string.IsNullOrWhiteSpace(spec.SetBy) ? "human" : spec.SetBy.Trim();
        var now = DateTimeOffset.UtcNow;
        var nextRecord = new PermissionLockRecord(spec.State, normalizedBound, cache.Layer, setBy, now);

        WithFileMutex(cache.Path, () =>
        {
            lock (_gate)
            {
                RefreshLocked(cache, force: true);
                if (cache.Corrupt)
                    throw new InvalidDataException($"锁文件已损坏，拒绝覆写：{cache.Path}（{cache.Error}）");
                cache.Records.TryGetValue(def.Key, out var previous);
                var beforeEntry = previous is null ? null : ToFileEntry(previous);
                var afterEntry = ToFileEntry(nextRecord);
                cache.Records[def.Key] = nextRecord;
                AppendHistory(cache.History, new LockHistoryEntry(now, def.Key, beforeEntry, afterEntry, setBy));
                WriteLocked(cache);
            }
        });

        var resolved = Resolve(def.Key);
        return new(true, spec.State == PermissionLockState.Locked ? $"已锁定 {def.Key}。" : $"已为 {def.Key} 设置范围锁。", resolved);
    }

    private PermissionLockResult ClearLayer(LayerCache cache, string rawKey, Func<string, bool>? isKnownExtension)
    {
        var def = PermissionKeyRegistry.RequireLockable(rawKey, isKnownExtension);
        var now = DateTimeOffset.UtcNow;

        WithFileMutex(cache.Path, () =>
        {
            lock (_gate)
            {
                RefreshLocked(cache, force: true);
                if (cache.Corrupt)
                    throw new InvalidDataException($"锁文件已损坏，拒绝覆写：{cache.Path}（{cache.Error}）");
                if (!cache.Records.Remove(def.Key, out var previous))
                    return;
                AppendHistory(cache.History, new LockHistoryEntry(now, def.Key, ToFileEntry(previous), null, "human"));
                WriteLocked(cache);
            }
        });

        var resolved = Resolve(def.Key);
        return new(true, $"已解除 {def.Key} 的 {cache.Layer} 层锁。", resolved);
    }

    private static void AppendHistory(List<LockHistoryEntry> history, LockHistoryEntry entry)
    {
        history.Add(entry);
        if (history.Count > MaxHistoryEntries)
            history.RemoveRange(0, history.Count - MaxHistoryEntries);
    }

    private static LockFileEntry ToFileEntry(PermissionLockRecord rec) =>
        new(rec.State.ToString().ToLowerInvariant(), rec.Bound?.Clone(), rec.SetBy, rec.At);

    private void RefreshLocked(LayerCache cache, bool force = false)
    {
        var stamp = ReadStamp(cache.Path);
        if (!force && stamp == cache.Stamp && (cache.DiskReads > 0 || !stamp.Exists))
            return;

        cache.Stamp = stamp;
        if (!stamp.Exists)
        {
            cache.Records = new(StringComparer.OrdinalIgnoreCase);
            cache.History = [];
            cache.Corrupt = false;
            cache.Error = null;
            return;
        }

        cache.DiskReads++;
        try
        {
            byte[] bytes;
            using (var stream = new FileStream(cache.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                bytes = memory.ToArray();
            }
            if (bytes.Length == 0)
                throw new InvalidDataException("锁文件为空。");

            var payload = JsonSerializer.Deserialize<LockFilePayload>(bytes, JsonOptions)
                ?? throw new InvalidDataException("锁文件解析结果为空。");
            if (payload.Version != CurrentVersion)
                throw new InvalidDataException($"不支持的锁文件版本：{payload.Version}（期望 {CurrentVersion}）。");

            var parsed = new Dictionary<string, PermissionLockRecord>(StringComparer.OrdinalIgnoreCase);
            if (payload.Locks is not null)
            {
                foreach (var (rawKey, entry) in payload.Locks)
                {
                    if (entry is null)
                        throw new InvalidDataException($"锁条目 '{rawKey}' 为空。");
                    var def = PermissionKeyRegistry.RequireLockable(rawKey);
                    if (!Enum.TryParse<PermissionLockState>(entry.State, ignoreCase: true, out var state) ||
                        !Enum.IsDefined(state))
                        throw new InvalidDataException($"锁条目 '{def.Key}' 的状态 '{entry.State}' 无效。");
                    if (state == PermissionLockState.Free)
                    {
                        if (!cache.AllowUnlockInFile)
                            throw new InvalidDataException($"项目层锁文件不允许包含 free/unlock 状态（'{def.Key}'）。");
                        continue;
                    }
                    JsonElement? bound = null;
                    if (state == PermissionLockState.Bounded)
                    {
                        if (entry.Bound is not { } b)
                            throw new InvalidDataException($"范围锁 '{def.Key}' 缺少 bound。");
                        bound = PermissionLockBound.Validate(b);
                    }
                    var setBy = string.IsNullOrWhiteSpace(entry.SetBy) ? "human" : entry.SetBy.Trim();
                    parsed[def.Key] = new PermissionLockRecord(state, bound, cache.Layer, setBy, entry.At);
                }
            }

            cache.Records = parsed;
            cache.History = payload.History is null ? [] : [.. payload.History];
            cache.Corrupt = false;
            cache.Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            cache.Records = new(StringComparer.OrdinalIgnoreCase);
            cache.History = [];
            cache.Corrupt = true;
            cache.Error = ex.Message;
        }
    }

    private static void WriteLocked(LayerCache cache)
    {
        var dir = Path.GetDirectoryName(cache.Path);
        if (!string.IsNullOrEmpty(dir)) PlatformFs.EnsurePrivateDirectory(dir);
        var locksMap = new Dictionary<string, LockFileEntry>(StringComparer.Ordinal);
        foreach (var pair in cache.Records.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            locksMap[pair.Key] = ToFileEntry(pair.Value);
        var payload = new LockFilePayload(CurrentVersion, locksMap, cache.History.Count == 0 ? null : cache.History);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                PlatformFs.WritePrivateBytesAtomic(cache.Path, bytes);
                break;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(15);
            }
        }
        cache.Stamp = ReadStamp(cache.Path);
        cache.Corrupt = false;
        cache.Error = null;
    }

    private static FileStamp ReadStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks)
                : new FileStamp(false, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileStamp(true, -1, -1);
        }
    }

    private static void WithFileMutex(string path, Action action)
    {
        var normalized = OperatingSystem.IsWindows()
            ? Path.GetFullPath(path).ToLowerInvariant()
            : Path.GetFullPath(path);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        var name = OperatingSystem.IsWindows() ? $"Local\\FuFuCode.Locks.{hash}" : $"FuFuCode.Locks.{hash}";
        using var mutex = new Mutex(false, name);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException($"等待锁文件互斥超时：{path}");
            action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); }
                catch (ApplicationException) { }
            }
        }
    }
}

/// <summary>
/// 会话层模型自锁投影（不落独立文件，仅追加至 <see cref="KernelEventLog"/> 的 <c>lock</c> 事件并支持幂等回放）。
/// 模型只能收紧（Free → Bounded/Locked、Bounded → 更窄 Bounded/Locked），绝无解锁或放宽入口。
/// </summary>
public sealed class SessionLockTracker
{
    public const string EventKind = "lock";

    private sealed record LockEventPayload(
        string Key,
        string State,
        JsonElement? Bound = null);

    private readonly Lock _gate = new();
    private readonly KernelEventLog _log;
    private readonly Dictionary<string, (PermissionLockRecord Record, long Sequence)> _locks = new(StringComparer.OrdinalIgnoreCase);
    private long _replayedSequence;

    public SessionLockTracker(KernelEventLog log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Replay();
    }

    public PermissionLockRecord? Get(string key) => GetWithSequence(key)?.Record;

    public (PermissionLockRecord Record, long Sequence)? GetWithSequence(string key)
    {
        var canonical = PermissionKeyRegistry.TryCanonicalize(key) ?? key.Trim().ToLowerInvariant();
        lock (_gate)
        {
            ReplayLocked();
            return _locks.TryGetValue(canonical, out var rec) ? rec : null;
        }
    }

    public IReadOnlyDictionary<string, PermissionLockRecord> Snapshot()
    {
        lock (_gate)
        {
            ReplayLocked();
            return _locks.ToDictionary(kv => kv.Key, kv => kv.Value.Record, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Replay()
    {
        lock (_gate) ReplayLocked();
    }

    public PermissionLockRecord AppendModelLock(string canonicalKey, PermissionLockState state, JsonElement? bound)
    {
        if (state == PermissionLockState.Free)
            throw new InvalidOperationException("模型不能解除锁。");
        if (state == PermissionLockState.Bounded && bound is null)
            throw new ArgumentException("Bounded 锁必须提供 bound。");

        var payload = new LockEventPayload(canonicalKey, state.ToString().ToLowerInvariant(), bound?.Clone());
        var detail = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

        lock (_gate)
        {
            ReplayLocked();
            var entry = _log.Append(new KernelEvent(EventKind, Detail: detail));
            _replayedSequence = Math.Max(_replayedSequence, entry.Sequence);
            var record = new PermissionLockRecord(state, bound?.Clone(), "session", "model", entry.Timestamp);
            _locks[canonicalKey] = (record, entry.Sequence);
            return record;
        }
    }

    private void ReplayLocked()
    {
        foreach (var entry in _log.ReadFull(_replayedSequence))
        {
            _replayedSequence = entry.Sequence;
            if (!string.Equals(entry.Kind, EventKind, StringComparison.Ordinal)) continue;
            if (string.IsNullOrWhiteSpace(entry.Detail)) continue;
            LockEventPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<LockEventPayload>(entry.Detail, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            catch (JsonException)
            {
                continue;
            }
            if (payload is null || string.IsNullOrWhiteSpace(payload.Key)) continue;
            var canonical = PermissionKeyRegistry.TryCanonicalize(payload.Key) ?? payload.Key.Trim().ToLowerInvariant();
            if (!Enum.TryParse<PermissionLockState>(payload.State, ignoreCase: true, out var state) || !Enum.IsDefined(state))
                continue;
            if (state == PermissionLockState.Free)
                throw new InvalidDataException($"会话事件日志包含非法的模型解锁记录（{canonical}）。");

            _locks.TryGetValue(canonical, out var priorEntry);
            var prior = priorEntry.Record;
            if (prior?.State == PermissionLockState.Locked)
                continue;

            if (state == PermissionLockState.Locked)
            {
                _locks[canonical] = (new PermissionLockRecord(PermissionLockState.Locked, null, "session", "model", entry.Timestamp), entry.Sequence);
            }
            else if (state == PermissionLockState.Bounded && payload.Bound is { } b)
            {
                JsonElement? narrowed;
                try { narrowed = PermissionLockBound.Intersect(prior?.Bound, b); }
                catch (ArgumentException) { continue; }
                _locks[canonical] = narrowed is null
                    ? (new PermissionLockRecord(PermissionLockState.Locked, null, "session", "empty-intersection", entry.Timestamp), entry.Sequence)
                    : (new PermissionLockRecord(PermissionLockState.Bounded, narrowed, "session", "model", entry.Timestamp), entry.Sequence);
            }
        }
    }
}

/// <summary>单条经人类确认的会话级提权记录（不写全局 locks.json / security.json，仅在本会话事件日志内生效与回放）。</summary>
public sealed record SessionElevationRecord(
    string Key,
    string Action,
    JsonElement? Value = null,
    JsonElement? Bound = null,
    DateTimeOffset? At = null);

/// <summary>
/// 会话层人类提权投影（仅在受信宿主收到人类明确 <c>ask_user</c> 确认后写入 <see cref="KernelEventLog"/> 的
/// <c>human-elevation</c> 事件）。人类权威高于各层静态锁，但绝不允许突破上级团队成员天花板。
/// </summary>
public sealed class SessionElevationTracker
{
    public const string EventKind = "human-elevation";

    private sealed record ElevationEventPayload(
        string Key,
        string Action,
        JsonElement? Value = null,
        JsonElement? Bound = null);

    private readonly Lock _gate = new();
    private readonly KernelEventLog _log;
    private readonly Dictionary<string, (SessionElevationRecord Record, long Sequence)> _entries = new(StringComparer.OrdinalIgnoreCase);
    private long _replayedSequence;

    public SessionElevationTracker(KernelEventLog log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Replay();
    }

    public SessionElevationRecord? Get(string key) => GetWithSequence(key)?.Record;

    public (SessionElevationRecord Record, long Sequence)? GetWithSequence(string key)
    {
        var canonical = CapabilityRegistry.TryCanonicalize(key) ?? key.Trim().ToLowerInvariant();
        lock (_gate)
        {
            ReplayLocked();
            return _entries.TryGetValue(canonical, out var rec) ? rec : null;
        }
    }

    public ModelGrant GetElevatedModelGrants()
    {
        lock (_gate)
        {
            ReplayLocked();
            var grants = ModelGrant.None;
            foreach (var (key, item) in _entries)
            {
                if (!FuFuCode.Core.Security.SecurityPolicyKeys.TryParseModelGrantKey(key, out var flag)) continue;
                var rec = item.Record;
                var granted = rec.Action is "unlock" or "widen"
                    || rec.Value is null
                    || rec.Value.Value.ValueKind == JsonValueKind.True
                    || (rec.Value.Value.ValueKind == JsonValueKind.String &&
                        string.Equals(rec.Value.Value.GetString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
                if (granted) grants |= flag;
            }
            return grants;
        }
    }

    public void Replay()
    {
        lock (_gate) ReplayLocked();
    }

    public SessionElevationRecord AppendHumanElevation(
        string canonicalKey, string action, JsonElement? value = null, JsonElement? bound = null)
    {
        var normAction = action.Trim().ToLowerInvariant();
        if (normAction is not ("grant" or "unlock" or "widen"))
            throw new ArgumentException($"无效的会话提权动作：{action}。");
        var payload = new ElevationEventPayload(canonicalKey, normAction, value?.Clone(), bound?.Clone());
        var detail = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

        lock (_gate)
        {
            ReplayLocked();
            var entry = _log.Append(new KernelEvent(EventKind, Detail: detail));
            _replayedSequence = Math.Max(_replayedSequence, entry.Sequence);
            var record = new SessionElevationRecord(canonicalKey, normAction, value?.Clone(), bound?.Clone(), entry.Timestamp);
            _entries[canonicalKey] = (record, entry.Sequence);
            return record;
        }
    }

    private void ReplayLocked()
    {
        foreach (var entry in _log.ReadFull(_replayedSequence))
        {
            _replayedSequence = entry.Sequence;
            if (!string.Equals(entry.Kind, EventKind, StringComparison.Ordinal)) continue;
            if (string.IsNullOrWhiteSpace(entry.Detail)) continue;
            ElevationEventPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<ElevationEventPayload>(entry.Detail, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            catch (JsonException)
            {
                continue;
            }
            if (payload is null || string.IsNullOrWhiteSpace(payload.Key)) continue;
            var canonical = CapabilityRegistry.TryCanonicalize(payload.Key) ?? payload.Key.Trim().ToLowerInvariant();
            var action = (payload.Action ?? "grant").Trim().ToLowerInvariant();
            if (action is not ("grant" or "unlock" or "widen")) continue;
            _entries[canonical] = (
                new SessionElevationRecord(canonical, action, payload.Value?.Clone(), payload.Bound?.Clone(), entry.Timestamp),
                entry.Sequence);
        }
    }
}
