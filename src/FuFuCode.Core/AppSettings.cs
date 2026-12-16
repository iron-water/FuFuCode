using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core;

public static class SettingKeys
{
    public const string Model = "selectedModel";
    public const string ThinkingLevel = "thinkingLevel";
    public const string Theme = "theme";
    public const string ProxyUrl = "proxyUrl";
    public const string Endpoint = "endpoint";
    public const string UpdateFeedUrl = "updateFeedUrl";
    public const string AutoCheckUpdates = "autoCheckUpdates";
    public const string GitHubRepository = "githubRepository";
    public const string Performance = "performance";
    public const string FumoCheckpoints = "fumo.checkpoints";
    public const string TeamCompletionDelivery = "team.completion-delivery";
    public const string TeamBusyOperatorSend = "team.busy-operator-send";
    public const string TeamIdleRootSend = "team.idle-root-send";
}

/// <summary>
/// 可选的内存优化开关。默认全部关闭 = 高性能模式；
/// 每项都可独立开启，开启后由各子系统在运行时读取。
/// </summary>
public sealed record PerformanceSettings(
    // 软件渲染：不加载 ANGLE/D3D/显卡驱动，工作集可降 130 MB 以上；需要重启。
    bool SoftwareRendering = false,
    // 关闭玻璃/模糊等重特效采样；立即生效。
    bool DisableVisualEffects = false,
    // 终端回滚从 1500 行降到 500 行；对新终端生效。
    bool ReduceTerminalScrollback = false,
    // 浏览器后台页签降内存：非活动页签设 MemoryUsageTargetLevel.Low，且不提前创建 controller。
    bool ReduceBackgroundBrowserMemory = false);

/// <summary>
/// 一个 OpenAI 兼容端点。ModelId 是当前选中的模型；Models 是该端点可用的模型清单
/// （设置页保存的快照；聊天选择器刷新时仍以端点实时 /models 为准）。
/// </summary>
public sealed record CompatibleEndpoint(string ProviderName, string BaseUrl, string ModelId,
    string ApiKeyEnvironmentVariable,
    // 端点下可用的全部模型 id；旧配置没有该字段时为空，回退到 ModelId。
    IReadOnlyList<string>? Models = null,
    // 线协议（与 Pi models.json 的 api 同名）：openai-completions / openai-responses / anthropic-messages；
    // 旧配置没有该字段时按 Chat Completions。
    string? Api = null)
{
    /// <summary>生效的线协议 id。</summary>
    public string EffectiveApi => Backend.ModelApi.Normalize(Api);

    /// <summary>可用于选择的模型：保存的清单，缺失时回退到当前模型。</summary>
    public IReadOnlyList<string> AvailableModels =>
        Models is { Count: > 0 } models ? models :
        string.IsNullOrWhiteSpace(ModelId) ? [] : [ModelId];

    /// <summary>
    /// 生效的默认模型：优先端点 <see cref="ModelId"/>，其次 <paramref name="selectedModel"/>，
    /// 最后回退到 <see cref="AvailableModels"/> 首个非空模型（connect-only 网关如 Magpie 未锁定单模型时开箱可用）。
    /// </summary>
    public string? ResolveModelId(string? selectedModel = null) =>
        !string.IsNullOrWhiteSpace(ModelId) ? ModelId :
        !string.IsNullOrWhiteSpace(selectedModel) ? selectedModel :
        AvailableModels.FirstOrDefault(static id => !string.IsNullOrWhiteSpace(id));
}

/// <summary>
/// 后台常驻行为。默认关闭：关闭窗口即退出，不隐式常驻。
/// <see cref="ExitWhileRunning"/> 控制关窗/退出时对运行中任务的处理（ask / background / stop）。
/// </summary>
public sealed record BackgroundSettings(bool CloseToTray = false, string ExitWhileRunning = "ask")
{
    public string EffectiveExitWhileRunning => ExitWhileRunning switch
    {
        "background" => "background",
        "stop" => "stop",
        _ => "ask",
    };
}

/// <summary>批次准入、完成复查、结果唤醒分别可选；同一组策略共用 js 或 lua 解释器类型。</summary>
public sealed record TeamScheduleSettings(string Language, string? Source = null,
    string? CompletionSource = null, string? WakeSource = null);
public sealed record BoardScribeSettings(int Threshold, string Model);

/// <summary>
/// 团队上行汇报与提醒策略（settings.json → teamReports）。
/// 默认遵循 Labmen 哲学：子成员结果按游标拉取去重、忙碌上级回合内安全点可见、空闲根对话默认不被打扰。
/// </summary>
public sealed record TeamReportSettings(
    string CompletionDelivery = TeamReportSettings.DeliveryPull,
    string BusyOperatorSend = TeamReportSettings.SendInTurn,
    string IdleRootSend = TeamReportSettings.IdleRootPassive,
    IReadOnlyList<string>? LockedKeys = null)
{
    public const string DeliveryPull = "pull";
    public const string DeliveryPassive = "passive";
    public const string DeliveryFollowup = "followup";

    public const string SendInTurn = "in_turn";
    public const string SendFollowup = "followup";

    public const string IdleRootPassive = "passive";
    public const string IdleRootWake = "wake";

    public bool IsLocked(string key) =>
        !string.IsNullOrWhiteSpace(key) && LockedKeys is { Count: > 0 } &&
        LockedKeys.Any(k => string.Equals(k, key.Trim(), StringComparison.OrdinalIgnoreCase));

    public TeamReportSettings WithLocked(string key, bool locked)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var trimmed = key.Trim();
        var set = new HashSet<string>(LockedKeys ?? [], StringComparer.OrdinalIgnoreCase);
        if (locked) set.Add(trimmed);
        else set.Remove(trimmed);
        return this with { LockedKeys = set.Count == 0 ? null : set.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    public static IReadOnlyList<string> CompletionDeliveryModes { get; } =
        [DeliveryPull, DeliveryPassive, DeliveryFollowup];
    public static IReadOnlyList<string> BusyOperatorSendModes { get; } =
        [SendInTurn, SendFollowup];
    public static IReadOnlyList<string> IdleRootSendModes { get; } =
        [IdleRootPassive, IdleRootWake];

    public string EffectiveCompletionDelivery =>
        string.IsNullOrWhiteSpace(CompletionDelivery) ? DeliveryPull : CompletionDelivery;
    public string EffectiveBusyOperatorSend =>
        string.IsNullOrWhiteSpace(BusyOperatorSend) ? SendInTurn : BusyOperatorSend;
    public string EffectiveIdleRootSend =>
        string.IsNullOrWhiteSpace(IdleRootSend) ? IdleRootPassive : IdleRootSend;

    public static bool IsValidCompletionDelivery(string? value) =>
        value is DeliveryPull or DeliveryPassive or DeliveryFollowup;
    public static bool IsValidBusyOperatorSend(string? value) =>
        value is SendInTurn or SendFollowup;
    public static bool IsValidIdleRootSend(string? value) =>
        value is IdleRootPassive or IdleRootWake;

    public static string NormalizeCompletionDelivery(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DeliveryPull;
        var normalized = value.Trim().ToLowerInvariant();
        if (!IsValidCompletionDelivery(normalized))
            throw new ArgumentException($"不支持的子成员完成汇报模式：{value}。可选：pull、passive、followup。");
        return normalized;
    }

    public static string NormalizeBusyOperatorSend(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return SendInTurn;
        var normalized = value.Trim().ToLowerInvariant().Replace('-', '_');
        if (!IsValidBusyOperatorSend(normalized))
            throw new ArgumentException($"不支持的忙碌上级收件模式：{value}。可选：in_turn、followup。");
        return normalized;
    }

    public static string NormalizeIdleRootSend(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return IdleRootPassive;
        var normalized = value.Trim().ToLowerInvariant();
        if (!IsValidIdleRootSend(normalized))
            throw new ArgumentException($"不支持的空闲根对话收件模式：{value}。可选：passive、wake。");
        return normalized;
    }
}

public sealed record AppSettings(int Version = 1, string? SelectedModel = null,
    string? ThinkingLevel = null, string Theme = "system", string? ProxyUrl = null,
    CompatibleEndpoint? Endpoint = null,
    string? UpdateFeedUrl = null,
    // 发布渠道构建启动时自动检查更新并提示下载；本地开发构建因 IsReleaseBuild=false 不会联网。
    bool AutoCheckUpdates = true,
    // 双渠道更新：开发构建默认只扫描本地；正式发布版在构建时写入 GitHub 仓库坐标，
    // 使其自动对齐 GitHub Release。设置页不暴露这个字段。
    string? GitHubRepository = null,
    // 模型选择器里置顶的模型 id（可跨多个提供商）。
    IReadOnlyList<string>? PinnedModels = null,
    // 用户在模型选择器里关闭掉的关键字快捷项。
    IReadOnlyList<string>? DismissedModelKeywords = null,
    // 后台常驻（托盘）行为；旧配置没有该字段时按默认“关窗即退出”。
    BackgroundSettings? Background = null,
    // 内存优化开关；null 视为全部关闭（高性能模式）。
    PerformanceSettings? Performance = null,
    BoardScribeSettings? BoardScribe = null,
    TeamScheduleSettings? TeamSchedule = null,
    TeamReportSettings? TeamReports = null,
    // FUMO 内核高级设置；旧配置没有该字段时全部跟随默认。
    FumoSettings? Fumo = null)
{
    [JsonIgnore]
    public TeamReportSettings EffectiveTeamReports => TeamReports ?? new TeamReportSettings();

    /// <summary>生效的模型 id：优先端点 modelId，其次 selectedModel，最后回退端点首个可用模型。</summary>
    public string? ResolveEffectiveModelId() =>
        Endpoint is { } endpoint ? endpoint.ResolveModelId(SelectedModel) :
        string.IsNullOrWhiteSpace(SelectedModel) ? null : SelectedModel;
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJsonContext : JsonSerializerContext;

/// <summary>Atomic JSON settings with a change event. Invalid files are preserved for diagnosis.</summary>
public sealed class AppSettingsStore
{
    /// <summary>
    /// 最近一次成功读取的设置快照。settings.json 被占用或损坏时用它兜底，
    /// 避免把“这次没读到”当成“用户没配置端点”，让整轮会话都拿不到模型端点。
    /// </summary>
    private const string LastGoodFileName = "settings.last-good.json";

    /// <summary>settings.json 可能被扫描器/备份/其它进程短暂独占：读失败先重试，不要立刻退回默认值。</summary>
    private const int ReadAttempts = 4;

    private readonly string _path;
    private readonly string _lastGoodPath;
    private readonly object _gate = new();
    private AppSettings _current;
    private bool _newerVersion;
    private (long Length, long LastWriteUtcTicks)? _diskStamp;

    public AppSettingsStore(AppDataLayout layout)
    {
        layout.EnsureCreated();
        _path = Path.Combine(layout.Root, "settings.json");
        _lastGoodPath = Path.Combine(layout.Root, LastGoodFileName);
        _current = Load();
    }

    public event Action<AppSettings>? Changed;
    public string DataRoot => Path.GetDirectoryName(_path)!;
    public string? LastLoadError { get; private set; }

    /// <summary>本次加载是否退回了上次成功读取的快照（主文件读不到时）；正常读取为 false。</summary>
    public bool UsedLastGood { get; private set; }
    public AppSettings Current { get { lock (_gate) return _current; } }

    private AppSettings Load()
    {
        LastLoadError = null;
        UsedLastGood = false;
        if (!File.Exists(_path))
        {
            _diskStamp = null;
            return new AppSettings();
        }
        try
        {
            var stamp = ReadDiskStamp();
            var settings = Parse(ReadJson(), trackNewerVersion: true);
            _diskStamp = stamp;
            WriteLastGood(settings);
            return settings;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            LastLoadError = error.GetType().Name;
            if (ReadLastGood() is { } lastGood)
            {
                UsedLastGood = true;
                return lastGood;
            }
            return new AppSettings();
        }
    }

    /// <summary>读取主文件；只对占用这类瞬时失败重试，内容错误直接抛出。</summary>
    private string ReadJson()
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return File.ReadAllText(_path); }
            catch (Exception error) when (attempt < ReadAttempts &&
                                          error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(40 * attempt);
            }
        }
    }

    private AppSettings Parse(string json, bool trackNewerVersion)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Settings root must be an object.");
        var version = document.RootElement.TryGetProperty("version", out var value) ? value.GetInt32() : 0;
        if (version > 1)
        {
            if (trackNewerVersion) _newerVersion = true;
            throw new InvalidOperationException("Settings were written by a newer app version.");
        }
        if (version == 0)
        {
            // Migrate the early flat model/thinking names without rewriting the file until the next edit.
            var root = document.RootElement;
            return Validate(new AppSettings(SelectedModel: ReadString(root, "model"),
                ThinkingLevel: ReadString(root, "thinking"), Theme: ReadString(root, "theme") ?? "system"));
        }
        return Validate(JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings)
            ?? throw new JsonException("Settings are empty."));
    }

    /// <summary>上次成功读取的快照；不存在或同样读不到时返回 null（不影响主文件的诊断记录）。</summary>
    private AppSettings? ReadLastGood()
    {
        try
        {
            if (!File.Exists(_lastGoodPath)) return null;
            return Parse(File.ReadAllText(_lastGoodPath), trackNewerVersion: false);
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteLastGood(AppSettings settings)
    {
        var temp = _lastGoodPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings));
            File.Move(temp, _lastGoodPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 快照只是兜底：写不进磁盘不影响本次读取。
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 读取失败过的设置重读一次：主文件恢复可读时用它替换当前内存快照。
    /// 已经正常读取、或仍然读不到时什么都不做。返回是否恢复。
    /// </summary>
    public bool ReloadIfFailed()
    {
        AppSettings next;
        bool changed;
        lock (_gate)
        {
            if (LastLoadError is null) return false;
            next = Load();
            if (LastLoadError is not null) return false;
            changed = next != _current;
            _current = next;
        }
        if (changed) Changed?.Invoke(next);
        return true;
    }

    /// <summary>
    /// 磁盘文件已被外部进程（如 Magpie 或另一端 App/FUI）修改时重读最新配置。
    /// 解析失败或文件未变化时保留内存快照，返回是否更新。
    /// </summary>
    public bool ReloadIfChanged()
    {
        AppSettings next;
        lock (_gate)
        {
            if (!SyncFromDiskIfChangedLocked()) return false;
            next = _current;
        }
        Changed?.Invoke(next);
        return true;
    }

    private (long Length, long LastWriteUtcTicks)? ReadDiskStamp()
    {
        try
        {
            var info = new FileInfo(_path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool SyncFromDiskIfChangedLocked()
    {
        var stamp = ReadDiskStamp();
        if (stamp is null || stamp == _diskStamp) return false;
        try
        {
            var json = ReadJson();
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var version = document.RootElement.TryGetProperty("version", out var value) && value.TryGetInt32(out var v) ? v : 0;
            if (version > 1)
            {
                _newerVersion = true;
                return false;
            }
            // 仅同步显式 v1 的外部写入（如 Magpie 或另一端 App/FUI）；不让旧版 v0 覆盖当前 v1 内存态。
            if (version != 1) return false;
            var disk = Validate(JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings)
                ?? throw new JsonException("Settings are empty."));
            _diskStamp = ReadDiskStamp() ?? stamp;
            LastLoadError = null;
            UsedLastGood = false;
            if (disk == _current) return false;
            _current = disk;
            WriteLastGood(disk);
            return true;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        AppSettings next;
        lock (_gate)
        {
            SyncFromDiskIfChangedLocked();
            if (_newerVersion) throw new InvalidOperationException("A newer settings file cannot be overwritten.");
            next = Validate(change(_current) with { Version = 1 });
            if (next == _current) return _current;
            var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(next, AppSettingsJsonContext.Default.AppSettings));
                if (LastLoadError is not null && File.Exists(_path))
                    File.Copy(_path, _path + ".before-repair-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
                ReplaceSettings(temp);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            _current = next;
            _diskStamp = ReadDiskStamp();
            LastLoadError = null;
            UsedLastGood = false;
            // 每次成功落盘都刷新兜底快照，下一次读取失败时才能拿回真实配置。
            WriteLastGood(next);
        }
        Changed?.Invoke(next);
        return next;
    }

    private void ReplaceSettings(string temp)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(temp, _path, overwrite: true); return; }
            catch (IOException error) when (OperatingSystem.IsWindows() && attempt < 4 &&
                (error.HResult & 0xffff) is 32 or 33)
            { Thread.Sleep(50 * (attempt + 1)); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && attempt < 4 &&
                File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReadOnly) == 0)
            { Thread.Sleep(50 * (attempt + 1)); }
        }
    }

    private static AppSettings Validate(AppSettings settings)
    {
        if (settings.Version != 1) throw new ArgumentException("Unsupported settings version.");
        if (settings.Theme is not ("system" or "light" or "dark")) throw new ArgumentException("Invalid theme.");
        // 档位由各引擎与端点目录动态声明；这里只挡住明显的脏值，
        // 不再维护固定白名单，否则 Magpie / 扩展新增档位会被设置层提前拒绝。
        if (settings.ThinkingLevel is { } level && !Backend.ThinkingLevels.IsValidToken(level))
            throw new ArgumentException("Invalid thinking level.");
        if (settings.ProxyUrl is { } proxy && (!Uri.TryCreate(proxy, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0))
            throw new ArgumentException("Invalid proxy URL.");
        if (settings.Endpoint is { } endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint.ProviderName) ||
                !endpoint.ProviderName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
                (string.IsNullOrWhiteSpace(endpoint.ModelId) && (endpoint.Models is not { Count: > 0 })) ||
                !Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var endpointUri) ||
                endpointUri.Scheme is not ("http" or "https") || endpointUri.UserInfo.Length > 0 || endpointUri.Query.Length > 0 ||
                string.IsNullOrWhiteSpace(endpoint.ApiKeyEnvironmentVariable) ||
                !(char.IsAsciiLetter(endpoint.ApiKeyEnvironmentVariable[0]) || endpoint.ApiKeyEnvironmentVariable[0] == '_') ||
                !endpoint.ApiKeyEnvironmentVariable.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                (endpoint.Api is { } api && Backend.ModelApi.Find(api) is null))
                throw new ArgumentException("Invalid compatible endpoint.");
        }
        if (settings.TeamSchedule is { } scheduling)
        {
            string?[] scripts = [scheduling.Source, scheduling.CompletionSource, scheduling.WakeSource];
            if (scheduling.Language is not ("js" or "lua") || scripts.All(s => s == null) ||
                scripts.Any(s => s != null && string.IsNullOrWhiteSpace(s)))
                throw new ArgumentException("团队调度策略须使用 js 或 lua，至少配置一种策略且正文不得为空白。");
        }
        if (settings.BoardScribe is { } scribe && (scribe.Threshold < 2 || string.IsNullOrWhiteSpace(scribe.Model)))
            throw new ArgumentException("事实板自动合并必须指定至少两项的阈值和书记模型。");
        if (settings.TeamReports is { } reports)
        {
            if (reports.CompletionDelivery is not null && !TeamReportSettings.IsValidCompletionDelivery(reports.CompletionDelivery))
                throw new ArgumentException("Invalid team completion delivery mode.");
            if (reports.BusyOperatorSend is not null && !TeamReportSettings.IsValidBusyOperatorSend(reports.BusyOperatorSend))
                throw new ArgumentException("Invalid team busy operator send mode.");
            if (reports.IdleRootSend is not null && !TeamReportSettings.IsValidIdleRootSend(reports.IdleRootSend))
                throw new ArgumentException("Invalid team idle root send mode.");
            if (reports.LockedKeys is { Count: > 0 } reportLocks)
            {
                var normalized = reportLocks.Where(k => !string.IsNullOrWhiteSpace(k))
                    .Select(k => k.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                settings = settings with { TeamReports = reports with { LockedKeys = normalized.Length == 0 ? null : normalized } };
            }
        }
        if (settings.Fumo is { } fumo)
        {
            // 只挡脏值；跨平台或未来新增的 shell id 由运行时如实报告不可用，不让整份设置读不出来。
            if (fumo.Shell is { } shell &&
                (shell.Length is 0 or > 32 || !shell.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new ArgumentException("Invalid FUMO shell.");
            if (fumo.CommandTimeoutSeconds is < 1 or > FumoSettings.MaxCommandTimeoutSeconds)
                throw new ArgumentException("Invalid FUMO command timeout.");
            if (fumo.Checkpoints is not null && !FumoSettings.IsValidCheckpointsMode(fumo.Checkpoints))
                throw new ArgumentException("Invalid FUMO checkpoints mode.");
            if (fumo.LockedKeys is { Count: > 0 } fumoLocks)
            {
                var normalized = fumoLocks.Where(k => !string.IsNullOrWhiteSpace(k))
                    .Select(k => k.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                settings = settings with { Fumo = fumo with { LockedKeys = normalized.Length == 0 ? null : normalized } };
            }
        }
        if (settings.UpdateFeedUrl is { Length: > 0 } feed &&
            (!Uri.TryCreate(feed, UriKind.Absolute, out var feedUri) ||
             feedUri.Scheme is not ("http" or "https" or "file")))
            throw new ArgumentException("Invalid update feed URL.");
        return settings;
    }

    /// <summary>Builds Pi's models.json shape; no secret values enter settings or this export.</summary>
    public string? BuildPiModelsJson()
    {
        var endpoint = Current.Endpoint;
        if (endpoint is null) return null;
        var model = new { providers = new Dictionary<string, object>
        {
            [endpoint.ProviderName] = new { baseUrl = endpoint.BaseUrl, api = endpoint.EffectiveApi,
                apiKey = "$" + endpoint.ApiKeyEnvironmentVariable,
                models = endpoint.AvailableModels.Select(id => new { id }).ToArray() }
        } };
        return JsonSerializer.Serialize(model);
    }
}

public interface ICredentialResolver
{
    ValueTask<string?> ResolveAsync(string environmentVariable, CancellationToken cancellationToken = default);
}

/// <summary>Optional credential mutation capability; secret values never enter AppSettings.</summary>
public interface ICredentialStore : ICredentialResolver
{
    void Save(string environmentVariable, string password);
    void Delete(string environmentVariable);
}

/// <summary>环境变量凭据解析（进程环境优先）。</summary>
public sealed class EnvironmentCredentialResolver : ICredentialResolver
{
    public ValueTask<string?> ResolveAsync(string environmentVariable, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Environment.GetEnvironmentVariable(environmentVariable));
    }
}
