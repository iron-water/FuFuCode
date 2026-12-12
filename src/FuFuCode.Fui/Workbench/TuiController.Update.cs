using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Updates;

namespace FuFuCode.Fui;

internal sealed record FuiVersionSnapshot(
    string CurrentVersion,
    string? ShortCommit,
    string? LatestRemoteVersion,
    string? PendingLocalVersion,
    bool? UpdateAvailable,
    string Summary,
    DateTimeOffset CheckedAt);

internal static class FuiVersionChecker
{
    private const int CacheMinutes = 10;
    private static readonly Lock Gate = new();
    private static FuiVersionSnapshot? Cached;
    private static Task<FuiVersionSnapshot>? Inflight;

    internal static FuiVersionSnapshot GetQuickSnapshot(BuildInfo? build = null)
    {
        build ??= BuildInfo.ResolveCurrent();
        var pending = SafeDetectPending(build);
        lock (Gate)
        {
            if (Cached is { } cached)
                return cached with { PendingLocalVersion = pending?.TargetVersion };
        }
        return BuildSnapshot(build, pending, latestRemote: null, updateAvailable: null,
            pending is not null
                ? $"本机待切入 v{pending.TargetVersion ?? "新版"}（/update relaunch）"
                : "检查中…（/doctor 实时核对）");
    }

    internal static async Task<FuiVersionSnapshot> CheckLatestAsync(
        BuildInfo? build = null,
        bool force = false,
        int timeoutMs = 4000,
        CancellationToken ct = default)
    {
        build ??= BuildInfo.ResolveCurrent();
        var pending = SafeDetectPending(build);
        Task<FuiVersionSnapshot>? taskToAwait = null;
        lock (Gate)
        {
            if (!force && Cached is { } cached &&
                DateTimeOffset.UtcNow - cached.CheckedAt < TimeSpan.FromMinutes(CacheMinutes))
            {
                return cached with { PendingLocalVersion = pending?.TargetVersion };
            }
            if (!force && Inflight is { IsCompleted: false } running)
                taskToAwait = running;
            else
                taskToAwait = Inflight = RunCheckAsync(build, timeoutMs, ct);
        }
        var result = await taskToAwait.ConfigureAwait(false);
        return result with { PendingLocalVersion = SafeDetectPending(build)?.TargetVersion };
    }

    private static async Task<FuiVersionSnapshot> RunCheckAsync(BuildInfo build, int timeoutMs, CancellationToken ct)
    {
        var pending = SafeDetectPending(build);
        var repository = build.ResolveGitHubRepository();
        var includePre = build.IsTestChannel;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Max(1000, timeoutMs));
            using var updater = new UpdateService();
            var check = await updater.CheckPackageAsync(
                build.Version, repository, includePre, force: false, cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);
            var latest = check.LatestReleaseVersion ?? check.TargetVersion;
            var updateAvail = check.Status == UpdateCheckStatus.UpdateAvailable;
            var summary = FormatSummary(build, pending, latest, check.Status, check.Message);
            var snapshot = BuildSnapshot(build, pending, latest, updateAvail, summary);
            if (check.Status != UpdateCheckStatus.Failed)
            {
                lock (Gate) Cached = snapshot;
            }
            return snapshot;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var summary = pending is not null
                ? $"本机待切入 v{pending.TargetVersion ?? "新版"} · GitHub 超时（>{timeoutMs}ms）"
                : $"GitHub 查询超时（>{timeoutMs}ms）";
            return BuildSnapshot(build, pending, null, null, summary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = TerminalText.SingleLine(ex.GetBaseException().Message);
            var summary = pending is not null
                ? $"本机待切入 v{pending.TargetVersion ?? "新版"} · GitHub 离线（{msg}）"
                : $"未连接 GitHub（{msg}）";
            return BuildSnapshot(build, pending, null, null, summary);
        }
    }

    private static FuiVersionSnapshot BuildSnapshot(
        BuildInfo build,
        PendingFuiUpdateInfo? pending,
        string? latestRemote,
        bool? updateAvailable,
        string summary)
    {
        var cur = string.IsNullOrWhiteSpace(build.Version) ? "0.0.0" : build.Version.TrimStart('v', 'V');
        var sha = string.IsNullOrWhiteSpace(build.Commit)
            ? null
            : build.Commit.Length <= 8 ? build.Commit : build.Commit[..8];
        return new FuiVersionSnapshot(cur, sha, latestRemote, pending?.TargetVersion, updateAvailable, summary, DateTimeOffset.UtcNow);
    }

    private static string FormatSummary(
        BuildInfo build,
        PendingFuiUpdateInfo? pending,
        string? latest,
        UpdateCheckStatus status,
        string fallbackMessage)
    {
        var parts = new List<string>(2);
        if (pending is not null)
            parts.Add($"本机待切入 v{pending.TargetVersion ?? "新版"}（/update relaunch）");
        if (status == UpdateCheckStatus.Failed)
            parts.Add(TerminalText.SingleLine(fallbackMessage));
        else if (!string.IsNullOrWhiteSpace(latest))
        {
            var normCur = build.Version.TrimStart('v', 'V');
            var normLatest = latest.TrimStart('v', 'V');
            var cmp = UpdateVersion.Compare(normLatest, normCur);
            if (cmp > 0)
                parts.Add($"GitHub 最新 v{normLatest}（可更新 /update）");
            else if (cmp == 0)
                parts.Add($"GitHub 最新 v{normLatest}（已是最新）");
            else
                parts.Add($"GitHub 最新 v{normLatest}（本机 v{normCur} 已超前）");
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : TerminalText.SingleLine(fallbackMessage);
    }

    private static PendingFuiUpdateInfo? SafeDetectPending(BuildInfo build)
    {
        try { return SelfUpdateInstaller.DetectPendingFuiRelaunch(runningBuild: build); }
        catch { return null; }
    }
}

internal sealed record FuiRelaunchRequest(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? TargetVersion);

internal sealed record FuiUpdateCommandArgs(
    string Action,
    string? From,
    string? Sha256,
    string? Repository,
    UpdateComponentScope Scope,
    bool PreRelease,
    bool Force);

internal sealed record FuiUpdateOutcome(
    string? Notice = null,
    string? Error = null,
    string? RelaunchExecutable = null,
    string? TargetVersion = null);

internal sealed partial class TuiController
{
    private static readonly BuildInfo RunningFuiBuild = BuildInfo.ResolveCurrent();

    internal Func<FuiUpdateCommandArgs, CancellationToken, Task<FuiUpdateOutcome>>? UpdateExecutorForTests { get; set; }
    internal Func<PendingFuiUpdateInfo?>? PendingRelaunchDetectorForTests { get; set; }

    private void RunUpdateCommand(string argument)
    {
        FuiUpdateCommandArgs parsed;
        try
        {
            parsed = ParseUpdateCommandArgs(argument);
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return;
        }

        if (parsed.Action == "relaunch")
        {
            var pending = DetectPendingFuiRelaunch();
            var launcher = pending?.LauncherPath ?? ResolveCurrentFuiLauncherPath();
            if (string.IsNullOrWhiteSpace(launcher))
            {
                Error("未找到 FUI 启动入口，无法执行原地重附着。");
                return;
            }
            var targetVer = pending?.TargetVersion;
            var label = string.IsNullOrWhiteSpace(targetVer) ? "磁盘当前版本" : $"v{targetVer}";
            Info($"正在原地重附着到 {label}（会话 {_active.Id} 将自动恢复，后台 FumoHost 回合不中断）...");
            RequestInPlaceRelaunch(BuildRelaunchRequest(launcher, targetVer));
            return;
        }

        if (parsed.Action == "apply" &&
            string.IsNullOrWhiteSpace(parsed.From) &&
            !parsed.Force &&
            parsed.Scope == UpdateComponentScope.All)
        {
            var pending = DetectPendingFuiRelaunch();
            if (pending is not null)
            {
                var label = string.IsNullOrWhiteSpace(pending.TargetVersion)
                    ? pending.CurrentTargetDirectory
                    : $"v{pending.TargetVersion}";
                Info($"检测到已就绪的新版 FUI（{label}），正在原地热切换并恢复当前会话...");
                RequestInPlaceRelaunch(BuildRelaunchRequest(pending.LauncherPath, pending.TargetVersion));
                return;
            }
        }

        Begin("update", async ct =>
        {
            var outcome = UpdateExecutorForTests is not null
                ? await UpdateExecutorForTests(parsed, ct).ConfigureAwait(false)
                : await ExecuteUpdateAsync(parsed, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(outcome.Error))
                return new Result(Error: outcome.Error);
            if (!string.IsNullOrWhiteSpace(outcome.RelaunchExecutable))
            {
                var req = BuildRelaunchRequest(outcome.RelaunchExecutable, outcome.TargetVersion);
                return new Result(
                    Action: string.IsNullOrWhiteSpace(outcome.Notice) ? null : new FuiActionResult(Notice: outcome.Notice),
                    Relaunch: req);
            }
            return new Result(Action: new FuiActionResult(Notice: outcome.Notice ?? "更新检查完成。"));
        }, cancellable: true);
    }

    private PendingFuiUpdateInfo? DetectPendingFuiRelaunch() =>
        PendingRelaunchDetectorForTests is not null
            ? PendingRelaunchDetectorForTests()
            : SelfUpdateInstaller.DetectPendingFuiRelaunch(runningBuild: RunningFuiBuild);

    private static string? ResolveCurrentFuiLauncherPath()
    {
        var installRoot = SelfUpdateInstaller.ResolveInstallRoot();
        if (installRoot is not null)
        {
            var launcher = SelfUpdateInstaller.ResolveFuiLauncherPath(installRoot);
            if (!string.IsNullOrWhiteSpace(launcher)) return launcher;
        }
        return !string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath)
            ? Environment.ProcessPath
            : null;
    }

    private FuiRelaunchRequest BuildRelaunchRequest(string executablePath, string? targetVersion)
    {
        var args = new List<string> { "--project", _active.Project };
        if (!string.IsNullOrWhiteSpace(_dataRoot))
        {
            args.Add("--app-data");
            args.Add(_dataRoot);
        }
        if (!string.IsNullOrWhiteSpace(_active.Id))
        {
            args.Add("--session");
            args.Add(_active.Id);
        }
        else
        {
            args.Add("--continue");
        }
        if (!string.IsNullOrWhiteSpace(_checkpointsMode))
        {
            args.Add("--checkpoints");
            args.Add(_checkpointsMode);
        }
        return new FuiRelaunchRequest(executablePath, args, targetVersion);
    }

    private void RequestInPlaceRelaunch(FuiRelaunchRequest request)
    {
        PendingRelaunch = request;
        _stopOnExit = false;
        Exiting = true;
    }

    private async Task<FuiUpdateOutcome> ExecuteUpdateAsync(FuiUpdateCommandArgs parsed, CancellationToken ct)
    {
        var layout = new AppDataLayout(_dataRoot);
        var build = RunningFuiBuild;
        var installRoot = SelfUpdateInstaller.ResolveInstallRoot();
        var pending = DetectPendingFuiRelaunch();
        var includePre = parsed.PreRelease || build.IsTestChannel;
        var repository = !string.IsNullOrWhiteSpace(parsed.Repository)
            ? parsed.Repository.Trim()
            : build.GitHubRepository;

        if (parsed.Action == "check")
        {
            var sb = new StringBuilder();
            sb.AppendLine($"当前 FUI 版本：{build.Version}（channel={build.Channel}）");
            sb.AppendLine($"安装根目录：{installRoot ?? "(非安装拓扑)"}");
            if (pending is not null)
                sb.AppendLine($"已就绪热切换：{pending.TargetVersion ?? pending.CurrentTargetDirectory}（运行 /update relaunch 立即切入）");

            if (string.IsNullOrWhiteSpace(repository))
            {
                sb.Append(build.IsLocalChannel
                    ? "本地开发构建未绑定 GitHub 仓库；本机部署新版本后可运行 /update relaunch，或传 --repo owner/repo 检查远端版本。"
                    : "当前构建缺少 githubRepository 坐标，无法查询远端版本。");
                return new FuiUpdateOutcome(Notice: sb.ToString().TrimEnd());
            }

            using var service = new UpdateService();
            var check = await service.CheckPackageAsync(build.Version, repository, includePre, force: parsed.Force, cancellationToken: ct)
                .ConfigureAwait(false);
            sb.AppendLine(check.Message);
            if (check.Status == UpdateCheckStatus.UpdateAvailable && check.Archive is not null)
                sb.Append($"可用归档：{check.Archive.Name} ({check.Archive.SizeBytes / 1024d / 1024d:F1} MB)；运行 /update 即可校验安装并热切换。");
            return check.Status == UpdateCheckStatus.Failed
                ? new FuiUpdateOutcome(Error: sb.ToString().TrimEnd())
                : new FuiUpdateOutcome(Notice: sb.ToString().TrimEnd());
        }

        if (!string.IsNullOrWhiteSpace(parsed.From))
        {
            if (string.IsNullOrWhiteSpace(installRoot))
                return new FuiUpdateOutcome(Error: "当前并非已安装目录（可能通过 dotnet run 启动），无法原地更新安装目录。");

            var downloadDir = Path.Combine(layout.UpdatesDirectory, "fui-download");
            var archivePath = await SelfUpdateInstaller.DownloadArchiveAsync(
                parsed.From, downloadDir, parsed.Sha256, httpClient: null, progress: null, ct).ConfigureAwait(false);
            var applied = SelfUpdateInstaller.ApplyArchive(
                archivePath, installRoot, targetVersionOverride: null, parsed.Scope, layout.UpdatesDirectory);
            return FormatApplyOutcome(applied);
        }

        if (string.IsNullOrWhiteSpace(repository))
        {
            return new FuiUpdateOutcome(Error: build.IsLocalChannel
                ? "当前为本地开发构建（channel=local）。本机请用部署脚本更新后再运行 /update relaunch，或用 /update --from <归档>。"
                : "当前构建缺少 githubRepository 坐标，无法执行在线更新。");
        }
        if (string.IsNullOrWhiteSpace(installRoot))
            return new FuiUpdateOutcome(Error: "当前并非已安装目录（可能通过 dotnet run 启动），请先安装正式发布包。");

        using var updater = new UpdateService();
        var release = await updater.CheckPackageAsync(build.Version, repository, includePre, force: parsed.Force, cancellationToken: ct)
            .ConfigureAwait(false);
        if (release.Status == UpdateCheckStatus.Failed)
            return new FuiUpdateOutcome(Error: release.Message);
        if (release.Status == UpdateCheckStatus.UpToDate && !parsed.Force)
            return new FuiUpdateOutcome(Notice: release.Message);
        if (release.Archive is null)
            return new FuiUpdateOutcome(Error: $"Release v{release.TargetVersion} 未包含当前平台的便携归档，Windows 可在命令行运行 fufucode update --installer。");

        var dlDir = layout.UpdateStagingDirectory(release.TargetVersion!);
        var localArchive = await SelfUpdateInstaller.DownloadArchiveAsync(
            release.Archive.DownloadUrl, dlDir, release.Archive.Sha256, httpClient: null, progress: null, ct).ConfigureAwait(false);
        try
        {
            var applied = SelfUpdateInstaller.ApplyArchive(
                localArchive, installRoot, release.TargetVersion, parsed.Scope, layout.UpdatesDirectory);
            return FormatApplyOutcome(applied);
        }
        finally
        {
            try { File.Delete(localArchive); } catch { }
        }
    }

    private static FuiUpdateOutcome FormatApplyOutcome(SelfUpdateResult applied)
    {
        var sb = new StringBuilder();
        sb.AppendLine(applied.Message);
        foreach (var comp in applied.Components)
            sb.AppendLine($"  {comp.Component}: [{comp.State}] {comp.Detail}");

        if (applied.FuiRelaunchAvailable && !string.IsNullOrWhiteSpace(applied.FuiLauncherPath))
        {
            sb.Append($"正在原地重附着到新版 FUI v{applied.TargetVersion}...");
            return new FuiUpdateOutcome(
                Notice: sb.ToString().TrimEnd(),
                RelaunchExecutable: applied.FuiLauncherPath,
                TargetVersion: applied.TargetVersion);
        }
        return new FuiUpdateOutcome(Notice: sb.ToString().TrimEnd());
    }

    internal static FuiUpdateCommandArgs ParseUpdateCommandArgs(string raw)
    {
        var tokens = SplitCommandTokens(raw);
        var action = "apply";
        string? from = null, sha256 = null, repo = null;
        var scope = UpdateComponentScope.All;
        bool preRelease = false, force = false;
        var i = 0;

        if (tokens.Count > 0 && !tokens[0].StartsWith('-'))
        {
            action = tokens[0].ToLowerInvariant() switch
            {
                "check" or "status" => "check",
                "apply" or "install" => "apply",
                "relaunch" or "reload" or "restart" => "relaunch",
                _ => throw new ArgumentException($"未知的 /update 子命令：{tokens[0]}（可用：check | apply | relaunch）"),
            };
            i = 1;
        }

        string Require(string flag) =>
            ++i < tokens.Count && !string.IsNullOrWhiteSpace(tokens[i])
                ? tokens[i]
                : throw new ArgumentException($"/update 参数 {flag} 缺少值。");

        for (; i < tokens.Count; i++)
        {
            switch (tokens[i].ToLowerInvariant())
            {
                case "--check": action = "check"; break;
                case "--from": from = StripQuotes(Require("--from")); break;
                case "--sha256": sha256 = Require("--sha256"); break;
                case "--repo": repo = Require("--repo"); break;
                case "--component":
                    var comp = Require("--component").ToLowerInvariant();
                    scope = comp switch
                    {
                        "all" => UpdateComponentScope.All,
                        "fui" => UpdateComponentScope.Fui,
                        "host" => UpdateComponentScope.Host,
                        "cli" => UpdateComponentScope.Cli,
                        "app" => UpdateComponentScope.App,
                        _ => throw new ArgumentException($"无效的 --component 值：{comp}（可选：all|fui|host|cli|app）"),
                    };
                    break;
                case "--prerelease": preRelease = true; break;
                case "--force": force = true; break;
                default:
                    throw new ArgumentException($"未知的 /update 参数：{tokens[i]}");
            }
        }
        return new FuiUpdateCommandArgs(action, from, sha256, repo, scope, preRelease, force);
    }

    private static List<string> SplitCommandTokens(string text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        var sb = new StringBuilder();
        char quote = '\0';
        foreach (var ch in text)
        {
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                else sb.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0)
                {
                    list.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                sb.Append(ch);
            }
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }
}
