using System.Diagnostics;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>工作区检查点后端。新会话优先使用 FuFuReFS.Store；<c>dual</c> 仅显式启用。</summary>
public enum CheckpointBackend
{
    ShadowGit,
    Refs,
    Dual
}

/// <summary>
/// 检查点后端选择：显式参数 &gt; 进程环境变量 <c>FUFUCODE_CHECKPOINT_BACKEND</c> &gt; 项目
/// <c>.fumo/workspace.json</c> 的 <c>history</c>（兼容 <c>checkpointBackend</c>）&gt; 默认 refs。
/// 未知取值仍回退影子 Git 并给出说明；已有时间线保留原检查点格式。
/// </summary>
public static class CheckpointBackends
{
    public const string ShadowGit = "shadow-git";
    public const string Refs = "refs";
    public const string Dual = "dual";

    public const string EnvironmentVariable = "FUFUCODE_CHECKPOINT_BACKEND";
    public const string ProjectKey = "history";
    internal static string StorePathFor(string root, string dataRoot) => Path.Combine(
        Path.GetFullPath(dataRoot), "workspace-history-refs", WorkspaceFiles.Hash(WorkspaceFiles.Key(root)));

    /// <summary>FuFuReFS 检查点后端当前仅支持 Windows；Linux 3.0 暂时仅标记支持影子 Git。</summary>
    public static bool IsRefsSupported => OperatingSystem.IsWindows();

    private static CheckpointBackend DefaultBackend => IsRefsSupported ? CheckpointBackend.Refs : CheckpointBackend.ShadowGit;
    public static string Default => Name(DefaultBackend);
    public static IReadOnlyList<string> Modes { get; } = IsRefsSupported ? [ShadowGit, Refs, Dual] : [ShadowGit];

    public static bool TryParse(string? value, out CheckpointBackend backend, out string? error)
    {
        backend = DefaultBackend;
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        switch (value.Trim().ToLowerInvariant())
        {
            case ShadowGit or "shadowgit" or "git":
                backend = CheckpointBackend.ShadowGit;
                return true;
            case Refs or "fufurefs" or "store" or "checkpoints":
                backend = CheckpointBackend.Refs;
                return true;
            case Dual or "both" or "compare":
                backend = CheckpointBackend.Dual;
                return true;
            default:
                backend = CheckpointBackend.ShadowGit;
                error = $"未知的检查点后端 '{value.Trim()}'；可选 shadow-git、refs、dual。";
                return false;
        }
    }

    public static string Name(CheckpointBackend backend) => backend switch
    {
        CheckpointBackend.Refs => Refs,
        CheckpointBackend.Dual => Dual,
        _ => ShadowGit
    };

    /// <summary>解析本次会话使用的后端；显式参数由宿主/测试传入，正常会话读环境变量与项目配置。</summary>
    public static CheckpointBackend Resolve(string workspaceRoot, string projectRoot, string? explicitValue, out string? notice) =>
        ResolveConfigured(workspaceRoot, projectRoot, explicitValue, out notice) ?? DefaultBackend;

    private static CheckpointBackend? ResolveConfigured(string workspaceRoot, string projectRoot, string? explicitValue, out string? notice)
    {
        notice = null;
        if (!string.IsNullOrWhiteSpace(explicitValue))
            return ParseOrFallback(explicitValue, "启动参数", ref notice);
        var environment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(environment))
            return ParseOrFallback(environment, "环境变量 " + EnvironmentVariable, ref notice);
        if (ProjectValue(workspaceRoot, projectRoot) is { } project && !string.IsNullOrWhiteSpace(project))
            return ParseOrFallback(project, "项目 " + ProjectKey, ref notice);
        return null;
    }

    private static CheckpointBackend ParseOrFallback(string value, string source, ref string? notice)
    {
        if (TryParse(value, out var backend, out var error)) return backend;
        notice = $"{source}：{error} 已回退 {ShadowGit}。";
        return CheckpointBackend.ShadowGit;
    }

    /// <summary>读项目原始 JSON 的单个键；与 <see cref="WorkspaceConfiguration"/> 的其它键互不影响。</summary>
    private static string? ProjectValue(string workspaceRoot, string projectRoot)
    {
        var seen = new HashSet<string>(WorkspaceFiles.Comparer);
        foreach (var directory in new[] { workspaceRoot, projectRoot })
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            var file = Path.Combine(directory, ".fumo", "workspace.json");
            if (!File.Exists(file) || !seen.Add(WorkspaceFiles.Full(file))) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    (document.RootElement.TryGetProperty(ProjectKey, out var value) || document.RootElement.TryGetProperty("checkpointBackend", out value)) &&
                    value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return null; }
            // 与 WorkspaceConfiguration 相同：工作区自己的配置优先，没有该键才继续看项目根。
        }
        return null;
    }

    /// <summary>检查点后端、影子 Git 句柄（分叉等专属能力）、不可用原因与需要如实告知的降级说明。</summary>
    public sealed record HistorySetup(IWorkspaceHistory? History, ShadowGitHistory? Shadow, string Backend,
        string? UnavailableReason, string? Notice);

    /// <summary>按开关与体量上限构建检查点后端。只有新时间线可在 Store 不可用时回退到影子 Git。</summary>
    public static HistorySetup Create(string workspaceRoot, string projectRoot, string dataRoot,
        string? globalMode, string? hostOverrideMode, WorkspaceService? workspaces,
        Action<string>? report = null, string? backendOverride = null, string? currentCheckpoint = null)
    {
        var configured = ResolveConfigured(workspaceRoot, projectRoot, backendOverride, out var notice);
        var mode = configured ?? DefaultBackend;

        // Keep a persisted timeline in its original ID space when settings change between launches.
        bool needsStore = Guid.TryParseExact(currentCheckpoint, "N", out _) || workspaces?.Lookup(workspaceRoot)?.HistoryStoreKey != null;
        if (needsStore) mode = CheckpointBackend.Refs;
        else if (currentCheckpoint?.Length is 40 or 64 && mode == CheckpointBackend.Refs)
        {
            mode = CheckpointBackend.ShadowGit;
            // 正常重开旧 Git 会话不应每次向日志追加一次“配置冲突”。
            if (configured.HasValue) notice = Join(notice, "已有会话使用 Git 检查点，保留影子 Git。新会话可使用 refs。");
        }

        // 关闭检查点时也应报告原时间线的后端，不初始化任何存储。
        if (!ShadowGitHistory.TryResolveConfiguredLimits(workspaceRoot, projectRoot, globalMode, hostOverrideMode,
            out var limits, out var unavailableReason))
            return new(null, null, Name(mode), unavailableReason, notice);
        if (!IsRefsSupported)
        {
            if (needsStore)
                return new(null, null, Refs, "Linux 3.0 暂不支持 FuFuReFS 检查点后端（仅支持 shadow-git）。", notice);
            if (mode != CheckpointBackend.ShadowGit)
            {
                mode = CheckpointBackend.ShadowGit;
                notice = Join(notice, "Linux 3.0 暂不支持 FuFuReFS 检查点后端，已使用 shadow-git。");
            }
        }
#if !FUFUREFS_STORE
        if (needsStore) return new(null, null, Refs, "恢复已有分代历史需要包含 FuFuReFS.Store 的构建。", notice);
        if (mode != CheckpointBackend.ShadowGit) notice = Join(notice, "当前构建未包含 FuFuReFS.Store，使用影子 Git。");
#endif
        switch (mode)
        {
#if FUFUREFS_STORE
            case CheckpointBackend.Refs:
            {
                if (RefsCheckpointHistory.TryCreate(workspaceRoot, dataRoot, out var refs, out var refsReason, workspaces, limits))
                    return new(refs, null, Refs, null, notice);
                if (needsStore) return new(null, null, Refs, refsReason, notice);
                // Only a new history is allowed to fall back to another ID format.
                var fallbackNotice = $"refs 检查点不可用，已回退 {ShadowGit}：{refsReason}";
                if (ShadowGitHistory.TryCreate(workspaceRoot, dataRoot, out var fallback, out var fallbackReason, workspaces, limits))
                    return new(fallback, fallback, ShadowGit, null, Join(notice, fallbackNotice));
                return new(null, null, Refs,
                    $"refs 检查点不可用：{refsReason}；回退 {ShadowGit} 也失败：{fallbackReason}", notice);
            }
            case CheckpointBackend.Dual:
            {
                ShadowGitHistory? shadow = ShadowGitHistory.TryCreate(workspaceRoot, dataRoot, out var created,
                    out var shadowReason, workspaces, limits) ? created : null;
                RefsCheckpointHistory? refs = RefsCheckpointHistory.TryCreate(workspaceRoot, dataRoot,
                    out var createdRefs, out var refsReason, workspaces, limits) ? createdRefs : null;
                if (shadow is null && refs is null)
                    return new(null, null, Dual,
                        $"dual 对照两侧都不可用：{ShadowGit}：{shadowReason}；{Refs}：{refsReason}", notice);
                if (shadow is null)
                    return new(null, null, Dual, shadowReason, Join(notice, "dual 模式要求可用的影子 Git。"));
                if (refs is null)
                    return new(shadow, shadow, ShadowGit, null,
                        Join(notice, $"dual 的 {Refs} 侧不可用，改为纯 {ShadowGit}：{refsReason}"));
                return new(new DualCheckpointHistory(shadow, refs, report), shadow, Dual, null, notice);
            }
#endif
            default:
            {
                if (!ShadowGitHistory.TryCreate(workspaceRoot, dataRoot, out var shadow, out var reason, workspaces, limits))
                    return new(null, null, ShadowGit, reason, notice);
                return new(shadow, shadow, ShadowGit, null, notice);
            }
        }
    }

    private static string Join(string? notice, string next) =>
        string.IsNullOrWhiteSpace(notice) ? next : notice + "；" + next;
}

/// <summary>
/// 对照模式：影子 Git 仍是权威来源（拍照、diff、还原与分叉都走它），refs 只平行留证。
/// 两套代/对象标识互不相认，绝不跨后端混合还原；refs 侧任何失败只记录一次状态迁移，不影响会话。
/// </summary>
public sealed class DualCheckpointHistory : IWorkspaceHistory
{
    private readonly IWorkspaceHistory _primary;
    private readonly IWorkspaceHistory _mirror;
    private readonly Action<string>? _report;
    private int _mirrorDown;
    private int _mirrorCheckpoints;
    private int _mirrorFailures;
    private string? _lastMirrorCheckpoint;

    public DualCheckpointHistory(IWorkspaceHistory primary, IWorkspaceHistory mirror, Action<string>? report = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _mirror = mirror ?? throw new ArgumentNullException(nameof(mirror));
        _report = report;
    }

    public WorkspaceCaps Caps => _primary.Caps;
    public string? LastMirrorCheckpoint => Volatile.Read(ref _lastMirrorCheckpoint);
    public int MirrorCheckpoints => Volatile.Read(ref _mirrorCheckpoints);
    public int MirrorFailures => Volatile.Read(ref _mirrorFailures);
    public bool MirrorUnavailable => Volatile.Read(ref _mirrorDown) != 0;

    public async Task<string> CheckpointAsync(CancellationToken ct)
    {
        var id = await _primary.CheckpointAsync(ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var mirror = await _mirror.CheckpointAsync(ct).ConfigureAwait(false);
#if FUFUREFS_STORE
            if (_primary is ShadowGitHistory shadow && _mirror is RefsCheckpointHistory refs)
            {
                int mismatched = await refs.CompareShadowAsync(shadow, id, mirror, ct).ConfigureAwait(false);
                _report?.Invoke($"shadow-git={id} refs={mirror} 不一致路径数={mismatched}");
            }
#endif
            Volatile.Write(ref _lastMirrorCheckpoint, mirror);
            Interlocked.Increment(ref _mirrorCheckpoints);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (Interlocked.Exchange(ref _mirrorDown, 0) == 1)
                _report?.Invoke($"{CheckpointBackends.Refs} 对照侧恢复：{mirror}");
            else if (MirrorCheckpoints == 1)
                _report?.Invoke($"{CheckpointBackends.ShadowGit}={id} {CheckpointBackends.Refs}={mirror}（{elapsed:0} ms）");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Interlocked.Increment(ref _mirrorFailures);
            if (Interlocked.Exchange(ref _mirrorDown, 1) == 0)
                _report?.Invoke($"{CheckpointBackends.Refs} 对照侧失败（不影响 {CheckpointBackends.ShadowGit}）：{error.Message}");
        }
        return id;
    }

    public Task RestoreAsync(string id, CancellationToken ct) => _primary.RestoreAsync(id, ct);
    public Task<string> DiffAsync(string from, string to, CancellationToken ct) => _primary.DiffAsync(from, to, ct);
}
