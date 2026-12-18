using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

[Flags]
public enum ToolEffect { None = 0, Read = 1, Write = 2, Execute = 4, Network = 8, Device = 16, Session = 32, Unknown = 64, All = 127 }
public enum TrustTier { Kernel, External }
public enum ToolSource { Meta, Primitive, Script, Extension }
public enum ResourceAccess { Read, Write, Exclusive, Barrier }
public sealed record ResourceClaim(string Key, ResourceAccess Access);

/// <summary>受保护的内核元工具与保留集合入口名（单一事实源）；动态脚本与外部插件均不得同名覆盖。</summary>
public static class CapabilityNames
{
    public const string Kernel = "kernel";
    public const string Script = "script";
    public const string Workspace = "workspace";
    public const string Recall = "recall";
    public const string KernelRollback = "kernel_rollback";
    public const string Skill = "skill";
    public const string Mcp = "mcp";
    public const string Team = "team";
    public const string Msg = "msg";
    public const string Board = "board";
    public const string Surface = "surface";
    public static bool IsLabmen(string name) => name is Team or Msg or Board;

    public static IReadOnlySet<string> Meta { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Kernel,
        Script,
        Workspace,
        Recall,
        KernelRollback,
        Skill,
        Mcp,
        Team,
        Msg,
        Board,
        Surface,
    };

    public static bool IsMeta(string? name) => !string.IsNullOrEmpty(name) && Meta.Contains(name);
}

/// <summary>名字只作路由键；授权、并发和检查点都读同一份元数据。</summary>
public sealed record CapabilityDescriptor(PureToolDefinition Definition, ToolEffect Effects, TrustTier Trust = TrustTier.Kernel,
    string? PathArgument = null, bool LineSelector = false)
{
    /// <summary>工具自身能否请求挂起，与审批前等待、调度器在插话时挂起在途任务相互独立。</summary>
    public bool Suspendable { get; init; }
    /// <summary>有实时插话时把在途任务作为非阻塞挂起，最终结果由同批次的 resumed 事件交付。</summary>
    public ToolSuspension? SuspendOnSteer { get; init; }
    public string Name => Definition.Name;
    public ToolSource Source { get; init; } = ToolSource.Primitive;
    public string? Origin { get; init; }
    /// <summary>集合入口工具（如 skill/mcp）按具体调用参数判断本次调用是否严格只读；null 表示仅按 <see cref="PlanSafe"/> 判断。</summary>
    public Func<PureToolCall, bool>? IsReadOnlyCall { get; init; }
    public bool PlanSafe => (Effects & ~(ToolEffect.Read | ToolEffect.Session)) == 0;
    public bool PlanSafeFor(PureToolCall call) => IsReadOnlyCall?.Invoke(call) ?? PlanSafe;
    public bool ChangesWorkspace => (Effects & (ToolEffect.Write | ToolEffect.Execute | ToolEffect.Unknown)) != 0;
    public bool ExternalEffects => (Effects & (ToolEffect.Execute | ToolEffect.Network | ToolEffect.Device | ToolEffect.Unknown)) != 0;
    public IReadOnlyList<ResourceClaim> Resources { get; init; } = [];
    public IReadOnlyList<CapacityClaim> Pools { get; init; } = [];
    /// <summary>工具级结果字符上限；null 表示沿用内核全局 ToolHeadChars + ToolTailChars。</summary>
    public int? MaxResultChars { get; init; }
    /// <summary>按单次调用参数动态声明资源锁。</summary>
    public Func<PureToolCall, string, ResourceClaim>? CustomClaim { get; init; }
    /// <summary>按单次调用参数动态声明多个资源锁（如多文件 edit_file / write_file）；null 时退回单数 <see cref="Claim"/>。</summary>
    public Func<PureToolCall, string, IReadOnlyList<ResourceClaim>>? CustomClaims { get; init; }
    /// <summary>为 true 时表示能力内部自行编排父工作区检查点，外层 WorkspaceTimeline.Track 不重复套锁拍照。</summary>
    public bool TracksOwnCheckpoints { get; init; }
    /// <summary>按单次调用参数解析调度器默认超时（在容量池、检查点锁与启动流程之前即武装；null 表示不设默认超时）。</summary>
    public Func<PureToolCall, TimeSpan?>? DefaultTimeout { get; init; }
    private bool AllowsCustomClaims => Source != ToolSource.Extension;
    public IReadOnlyList<ResourceClaim> Claims(PureToolCall call, string root) =>
        CustomClaims is { } customClaims && AllowsCustomClaims
            ? customClaims(call, root)
            : CustomClaim is { } custom && AllowsCustomClaims
                ? [custom(call, root)]
                : Effects.HasFlag(ToolEffect.Unknown) || Resources.Count == 0 ? [Claim(call, root)] : Resources;
    public static CapabilityDescriptor External(PureToolDefinition definition, ToolSource source = ToolSource.Extension, string? origin = null) =>
        new(definition, ToolEffect.Unknown, TrustTier.External) { Source = source, Origin = origin };
    public static CapabilityDescriptor Meta(PureToolDefinition definition, ToolEffect effects, TrustTier trust = TrustTier.Kernel, string origin = "kernel") =>
        new(definition, effects, trust) { Source = ToolSource.Meta, Origin = origin };

    public ResourceClaim Claim(PureToolCall call, string root)
    {
        if (CustomClaim is { } custom && AllowsCustomClaims) return custom(call, root);
        if (AllowsCustomClaims && IsReadOnlyCall?.Invoke(call) == true && PathArgument is null)
            return new(Name, ResourceAccess.Read);
        if (Effects == ToolEffect.Session) return new("session", ResourceAccess.Exclusive);
        if (ExternalEffects || (ChangesWorkspace && PathArgument is null)) return new("*", ResourceAccess.Barrier);
        if (PathArgument is null) return new(Name, ResourceAccess.Read);
        try
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var path = ResolveClaimPath(args.RootElement, PathArgument);
            if (LineSelector) path = KernelPathResolver.SplitReadSelector(path).Path;
            return new(KernelPathResolver.ResolveRealPath(KernelPathResolver.ResolvePath(path, root)),
                ChangesWorkspace ? ResourceAccess.Write : ResourceAccess.Read);
        }
        catch (Exception e) when (e is IOException or ArgumentException or JsonException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        { return new("*", ResourceAccess.Barrier); }
    }

    private static string ResolveClaimPath(JsonElement obj, string pathKey)
    {
        if (obj.TryGetProperty(pathKey, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.String) throw new InvalidOperationException();
            var raw = value.GetString();
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }
        if (string.Equals(pathKey, "path", StringComparison.Ordinal) &&
            obj.TryGetProperty("file_path", out var alias) && alias.ValueKind != JsonValueKind.Null)
        {
            if (alias.ValueKind != JsonValueKind.String) throw new InvalidOperationException();
            var raw = alias.GetString();
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }
        return ".";
    }
}

public sealed record Capability(CapabilityDescriptor Descriptor, Func<PureToolCall, CancellationToken, Task<PureToolResult>> Execute);
public interface ICapabilityProvider { IEnumerable<Capability> Capabilities { get; } }
public interface ICapabilityBus : IPureToolDispatcher { IReadOnlyList<CapabilityDescriptor> Catalog(); CapabilityDescriptor? Find(string name); }

/// <summary>实际执行时重新取路由，已撤回的工具不能靠旧 schema 继续使用。</summary>
public sealed class CapabilityBus(Func<IEnumerable<Capability>> routes, KernelHost host) : ICapabilityBus
{
    private static readonly AsyncLocal<string?> CurrentAgentIdSlot = new();

    /// <summary>当前正在派发工具调用的会话/成员标识（异步局部上下文，供进程级共享宿主服务按调用方路由）。</summary>
    public static string? CurrentAgentId => CurrentAgentIdSlot.Value;

    private IEnumerable<Capability> Available() => routes().Where(c => host.Allows(c.Descriptor)).DistinctBy(c => c.Descriptor.Name, StringComparer.Ordinal);
    public IReadOnlyList<CapabilityDescriptor> Catalog() => Available().Select(c => c.Descriptor).OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
    public CapabilityDescriptor? Find(string name) => Available().FirstOrDefault(c => c.Descriptor.Name == name)?.Descriptor;
    public CapabilityDescriptor? DescribeTool(string name) => Find(name);
    public Action<KernelEvent>? Observe { get; init; }
    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        var capability = Available().FirstOrDefault(c => c.Descriptor.Name == call.Name);
        if (capability is null) return new(call.Id, false, $"工具未注册或不在当前角色授权内：{call.Name}");
        var markerCall = SlimCall(call);
        Observe?.Invoke(new("dispatched", Call: markerCall, ExternalEffects: capability.Descriptor.ExternalEffects) { Effects=capability.Descriptor.Effects });
        KernelScheduler.MarkDispatched(call);
        var previousAgentId = CurrentAgentIdSlot.Value;
        CurrentAgentIdSlot.Value = host.Agent?.MemberId ?? host.Identity;
        try
        {
            var result = await capability.Execute(call, cancellationToken).ConfigureAwait(false);
            // 挂起不是完成；插话移交的在途任务也只能由 resumed 宣告终态。
            if (KernelScheduler.TryFinishDispatch(call) && result.Suspension is null)
                Observe?.Invoke(new("executed", Call: markerCall, Result: SlimResult(result), ExternalEffects: capability.Descriptor.ExternalEffects));
            return result;
        }
        catch
        {
            if (KernelScheduler.TryFinishDispatch(call))
                Observe?.Invoke(new("interrupted", Call: markerCall, ExternalEffects: capability.Descriptor.ExternalEffects));
            throw;
        }
        finally
        {
            CurrentAgentIdSlot.Value = previousAgentId;
        }
    }

    private static PureToolCall SlimCall(PureToolCall call) =>
        string.IsNullOrEmpty(call.ArgumentsJson) ? call : new(call.Id, call.Name, "");

    private static PureToolResult SlimResult(PureToolResult result) =>
        string.IsNullOrEmpty(result.Content) && result.Images is not { Count: > 0 }
            ? result
            : new(result.Id, result.Success, "")
            {
                Cancelled = result.Cancelled,
                ExitCode = result.ExitCode
            };
}

public interface IToolScheduler { bool Conflicts(ResourceClaim left, ResourceClaim right); }

/// <summary>阶段 1 的保序批次仅合并相容的相邻资源；未知副作用是双向屏障。</summary>
public sealed class ResourceScheduler : IToolScheduler
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public bool Conflicts(ResourceClaim left, ResourceClaim right)
    {
        if (left.Access == ResourceAccess.Barrier || right.Access == ResourceAccess.Barrier) return true;
        if (left.Access == ResourceAccess.Read && right.Access == ResourceAccess.Read) return false;
        return string.Equals(left.Key, right.Key, Comparison) || Within(left.Key, right.Key) || Within(right.Key, left.Key);
    }
    private static bool Within(string path, string parent) => path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, Comparison);
}

/// <summary>内核资源锁与工具路径共用的纯 BCL 路径规范化、选区剥离与逐级符号链接解析。</summary>
public static class KernelPathResolver
{
    private static readonly Regex ReadSelectorPattern = new(
        @"^(?<path>.+):(?<sel>-?\d+(?:[-+]\d+)?(?:,-?\d+(?:[-+]\d+)?)*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static (string Path, string? Selector) SplitReadSelector(string raw)
    {
        var candidate = UnwrapPathDelimiters(raw, out _);
        var match = ReadSelectorPattern.Match(candidate);
        if (!match.Success) return (raw, null);
        var path = match.Groups["path"].Value;
        return string.IsNullOrWhiteSpace(path) ? (raw, null) : (path, match.Groups["sel"].Value);
    }

    /// <summary>
    /// 将工具/用户输入路径规范化为工作区或系统绝对路径：
    /// 剥离外层成对引号/尖括号与 PowerShell <c>&amp;</c> 前缀、展开 <c>file://</c> URI 与 <c>~</c> 主目录、
    /// 在 Windows 上转换 WSL <c>/mnt/c/</c> 与 MSYS <c>/c/</c> 路径，并规范裸盘符（<c>C:</c> → <c>C:\</c>）。
    /// </summary>
    public static bool TryResolvePath(string rawPath, string workspaceRoot, out string resolvedPath, out string error) =>
        TryResolvePath(rawPath, workspaceRoot, out resolvedPath, out _, out error);

    public static bool TryResolvePath(string rawPath, string workspaceRoot,
        out string resolvedPath, out bool wasTransformed, out string error)
    {
        resolvedPath = string.Empty;
        wasTransformed = false;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "路径不能为空。";
            return false;
        }

        var trimmed = rawPath.Trim();
        var candidate = UnwrapPathDelimiters(trimmed, out wasTransformed);
        if (candidate.Length == 0 || candidate.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            error = $"路径无效：'{rawPath}'。";
            return false;
        }

        if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || !uri.IsFile || string.IsNullOrWhiteSpace(uri.LocalPath))
            {
                error = $"无效的 file:// 路径：'{rawPath}'。";
                return false;
            }
            candidate = uri.LocalPath;
            wasTransformed = true;
        }
        else if (candidate == "~" || candidate.StartsWith("~/", StringComparison.Ordinal) || candidate.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
            {
                error = $"无法解析用户主目录：'{rawPath}'。";
                return false;
            }
            candidate = candidate.Length == 1
                ? home
                : Path.Combine(home, candidate[2..]
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar));
            wasTransformed = true;
        }
        else if (OperatingSystem.IsWindows())
        {
            var converted = ConvertWindowsForeignPath(candidate, workspaceRoot);
            if (!string.Equals(converted, candidate, StringComparison.Ordinal))
            {
                candidate = converted;
                wasTransformed = true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            if (candidate.Length == 2 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':')
            {
                candidate = $"{char.ToUpperInvariant(candidate[0])}:\\";
                wasTransformed = true;
            }
            else if (candidate.Length >= 3 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':' &&
                     candidate[2] is not ('\\' or '/'))
            {
                error = $"路径 '{rawPath}' 缺少盘符后的目录分隔符（请使用 '{char.ToUpperInvariant(candidate[0])}:\\...'）。";
                return false;
            }
        }

        try
        {
            var root = Path.GetFullPath(workspaceRoot);
            resolvedPath = Path.GetFullPath(Path.Combine(root, candidate));
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"路径无法解析：'{rawPath}'（{ex.Message}）";
            return false;
        }
    }

    public static string ResolvePath(string rawPath, string workspaceRoot) =>
        TryResolvePath(rawPath, workspaceRoot, out var resolved, out _, out var error)
            ? resolved
            : throw new ArgumentException(error, nameof(rawPath));

    public static string ConvertWindowsForeignPath(string value, string? workspaceRoot = null)
    {
        if (string.IsNullOrEmpty(value)) return value;
        // WSL: /mnt/c 或 /mnt/c/Users/... -> C:\ 或 C:\Users\...
        if (value.Length >= 6 && value.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase) &&
            char.IsAsciiLetter(value[5]) && (value.Length == 6 || value[6] == '/'))
        {
            var drive = char.ToUpperInvariant(value[5]);
            var rest = value.Length <= 7 ? string.Empty : value[7..].Replace('/', '\\');
            return $"{drive}:\\{rest}";
        }
        // Git Bash / MSYS2: /c 或 /c/Users/... -> C:\ 或 C:\Users\...
        if (value.Length >= 2 && value[0] == '/' && char.IsAsciiLetter(value[1]) && (value.Length == 2 || value[2] == '/'))
        {
            // 若调用方恰好真在当前盘根建了单字母目录（如 C:\t\a.txt）且对应盘并不存在，则尊重当前盘根相对路径。
            var drive = char.ToUpperInvariant(value[1]);
            if (!string.IsNullOrWhiteSpace(workspaceRoot) && !Directory.Exists($"{drive}:\\"))
            {
                try
                {
                    var driveRelative = Path.GetFullPath(Path.Combine(Path.GetFullPath(workspaceRoot), value));
                    if (Path.Exists(driveRelative))
                        return value;
                }
                catch { }
            }
            var rest = value.Length <= 3 ? string.Empty : value[3..].Replace('/', '\\');
            return $"{drive}:\\{rest}";
        }
        return value;
    }

    private static string UnwrapPathDelimiters(string raw, out bool stripped)
    {
        stripped = false;
        var current = raw.Trim();
        for (var pass = 0; pass < 2 && current.Length > 0; pass++)
        {
            var changed = false;
            if (current.StartsWith("& ", StringComparison.Ordinal) ||
                (current.StartsWith('&') && current.Length > 1 &&
                 current[1] is '\'' or '"' or '\u2018' or '\u201c'))
            {
                current = current[1..].TrimStart();
                changed = true;
            }
            if (current.Length >= 2 &&
                ((current[0] == '"' && current[^1] == '"') ||
                 (current[0] == '\'' && current[^1] == '\'') ||
                 (current[0] == '<' && current[^1] == '>') ||
                 (current[0] == '`' && current[^1] == '`') ||
                 (current[0] == '\u201c' && current[^1] == '\u201d') ||
                 (current[0] == '\u2018' && current[^1] == '\u2019')))
            {
                current = current[1..^1].Trim();
                changed = true;
            }
            if (!changed) break;
            stripped = true;
        }
        return current;
    }

    public static string ResolveRealPath(string path) => PlatformFs.ResolveRealPath(path);
}

/// <summary>
/// 工具 Schema 解析缓存与可选默认工具回退表：
/// 裸内核 SDK 模式下默认为空（未知工具按 <see cref="ToolEffect.Unknown"/> 与宽松对象 Schema 处理）；
/// 加载标准编码底座程序集时由其模块初始化器注入内置原语描述符，零反向依赖。
/// </summary>
public static class KernelToolDefaults
{
    private static readonly IReadOnlyDictionary<string, PureToolDefinition> EmptyDefinitions =
        new Dictionary<string, PureToolDefinition>(StringComparer.Ordinal);
    private static volatile Func<string, CapabilityDescriptor?>? _fallbackDescribe;
    private static volatile IReadOnlyDictionary<string, PureToolDefinition> _builtinDefinitions = EmptyDefinitions;

    private static readonly ConcurrentDictionary<string, JsonElement> SchemaCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> InvalidSchemaWarned = new(StringComparer.Ordinal);
    private static readonly JsonElement LooseSchema = ParseLooseSchema();

    private static JsonElement ParseLooseSchema()
    {
        using var document = JsonDocument.Parse("""{"type":"object"}""");
        return document.RootElement.Clone();
    }

    public static IReadOnlyDictionary<string, PureToolDefinition> BuiltinDefinitions => _builtinDefinitions;

    public static void RegisterDefaults(
        Func<string, CapabilityDescriptor?> describe,
        IReadOnlyList<PureToolDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(describe);
        ArgumentNullException.ThrowIfNull(definitions);
        _fallbackDescribe = describe;
        _builtinDefinitions = definitions
            .GroupBy(d => d.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    public static CapabilityDescriptor Describe(string name) =>
        _fallbackDescribe?.Invoke(name) ??
        CapabilityDescriptor.External(new PureToolDefinition(name, $"未知工具 {name}", """{"type":"object"}"""));

    public static JsonElement ParseToolSchema(string toolName, string schemaText)
    {
        if (string.IsNullOrWhiteSpace(schemaText)) return LooseSchema;
        if (SchemaCache.TryGetValue(schemaText, out var cached)) return cached;

        JsonElement parsed;
        try
        {
            using var document = JsonDocument.Parse(schemaText);
            parsed = document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            if (InvalidSchemaWarned.TryAdd(toolName, 0))
                System.Diagnostics.Trace.TraceWarning(
                    "Tool '{0}' 的参数 Schema 不是合法 JSON，已回退为宽松对象：{1}", toolName, error.Message);
            return LooseSchema;
        }

        if (SchemaCache.Count > 1024) SchemaCache.Clear();
        return SchemaCache.GetOrAdd(schemaText, parsed);
    }
}
