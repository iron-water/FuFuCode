using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarInfo;

/// <summary>会话信息与环境健康侧栏扩展（跨 FUI / App / 无头宿主共用）。</summary>
public sealed class SidebarInfoExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "info",
            Title: "信息",
            BuildSnapshot: () => BuildSnapshot(provider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "ⓘ",
                AppIconKey: "Info",
                ShortTitle: "信",
                DefaultZone: SidebarZone.Left,
                Order: 10,
                FullscreenCommand: "info",
                Aliases: ["session-info"])));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISidebarSessionStateProvider? provider)
    {
        var snap = provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
        var lines = new List<SidebarPanelLine>();
        var metrics = new List<ExtensionPanelMetric>();
        var actions = new List<ExtensionPanelAction>();

        void Line(string text, SidebarPanelTone tone = SidebarPanelTone.Plain, string? action = null) =>
            lines.Add(new SidebarPanelLine(text, tone, action));

        var shortId = string.IsNullOrEmpty(snap.SessionId)
            ? "-"
            : (snap.SessionId.Length <= 12 ? snap.SessionId : snap.SessionId[..12]);
        var title = string.IsNullOrWhiteSpace(snap.SessionTitle) ? "(未命名)" : snap.SessionTitle;
        var dirName = string.IsNullOrWhiteSpace(snap.ProjectPath)
            ? "-"
            : Path.GetFileName(snap.ProjectPath.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(dirName)) dirName = snap.ProjectPath;
        var model = string.IsNullOrWhiteSpace(snap.Model) ? "未配置" : snap.Model;
        var effort = string.IsNullOrWhiteSpace(snap.ThinkingLevel) ? "" : " · " + snap.ThinkingLevel;

        Line("会话", SidebarPanelTone.Header);
        Line($"标题：{title}", SidebarPanelTone.Plain, "rename");
        Line($"ID：{shortId}", SidebarPanelTone.Quiet, "resume");
        Line($"目录：{dirName}", SidebarPanelTone.Info, "move");
        Line($"模型：{model}{effort}", SidebarPanelTone.Accent, "model");
        Line($"权限：{snap.ExecutionMode}", SidebarPanelTone.Warning, "mode");
        Line($"运行：{(snap.IsBusy ? "运行中" : (string.IsNullOrWhiteSpace(snap.StatusText) ? "就绪" : snap.StatusText))}",
            snap.IsBusy ? SidebarPanelTone.Warning : SidebarPanelTone.Info,
            snap.IsBusy ? "stop" : "stats");

        metrics.Add(new("会话", title));
        metrics.Add(new("模型", model + effort));
        metrics.Add(new("权限", snap.ExecutionMode));

        var compactionPoint = snap.ContextWindow is > 0
            ? (long)Math.Round(snap.ContextWindow.Value * Math.Clamp(snap.CompactionThreshold, 0.1, 1.0))
            : (long?)null;
        if (snap.ContextWindow is > 0 || snap.ContextTokens is >= 0)
        {
            var usedText = snap.ContextTokens is >= 0 ? FormatTokens(snap.ContextTokens.Value) : "-";
            var limitText = compactionPoint is > 0 ? FormatTokens(compactionPoint.Value)
                : snap.ContextWindow is > 0 ? FormatTokens(snap.ContextWindow.Value) : "?";
            var pctText = snap.ContextTokens is >= 0 && snap.ContextWindow is > 0
                ? $" ({snap.ContextTokens.Value * 100.0 / snap.ContextWindow.Value:0.1}%)"
                : "";
            Line($"上下文：{usedText}/{limitText}{pctText}", SidebarPanelTone.Info, "context");
            metrics.Add(new("上下文", $"{usedText}/{limitText}{pctText}"));
        }

        if (snap.Usage is { Total: > 0 } liveUsage)
        {
            var cacheNote = liveUsage.CacheRead is > 0 ? $" · 缓读 {FormatTokens(liveUsage.CacheRead.Value)}" : "";
            Line($"累计：总 {FormatTokens(liveUsage.Total.Value)}{cacheNote}", SidebarPanelTone.Quiet, "usage");
        }
        else if (!string.IsNullOrWhiteSpace(snap.Usage?.Summary))
        {
            Line($"用量：{snap.Usage.Summary}", SidebarPanelTone.Quiet, "usage");
        }

        if (snap.BackgroundCommands.Count > 0)
            Line($"后台命令：{snap.BackgroundCommands.Count} 个运行中", SidebarPanelTone.Warning, "bg");

        Line("");
        Line("环境与健康", SidebarPanelTone.Header, "doctor");
        if (!string.IsNullOrWhiteSpace(snap.BuildLabel))
            Line($"当前版本：{snap.BuildLabel}", SidebarPanelTone.Plain, "doctor");
        if (!string.IsNullOrWhiteSpace(snap.LatestBuildLabel))
            Line($"最新版本：{snap.LatestBuildLabel}", snap.UpdateAvailable ? SidebarPanelTone.Warning : SidebarPanelTone.Quiet, "update-check");
        if (!string.IsNullOrWhiteSpace(snap.TerminalLabel))
            Line($"终端：{snap.TerminalLabel}", SidebarPanelTone.Plain, "doctor");
        if (!string.IsNullOrWhiteSpace(snap.ShellLabel))
            Line($"Shell：{snap.ShellLabel}", SidebarPanelTone.Plain, "doctor");
        if (!string.IsNullOrWhiteSpace(snap.WorkspaceLabel))
            Line($"工作区：{snap.WorkspaceLabel}", snap.WorkspaceIsReFS ? SidebarPanelTone.Success : SidebarPanelTone.Quiet, "doctor");
        if (snap.TotalExtensionCount > 0)
        {
            var extText = snap.FailedExtensionCount > 0
                ? $"扩展：{snap.ActiveExtensionCount}/{snap.TotalExtensionCount} · {snap.FailedExtensionCount} 异常"
                : $"扩展：{snap.ActiveExtensionCount}/{snap.TotalExtensionCount} 已启用";
            Line(extText, snap.FailedExtensionCount > 0 ? SidebarPanelTone.Error : SidebarPanelTone.Success, "doctor");
        }
        if (!string.IsNullOrWhiteSpace(snap.SettingsLoadIssue))
            Line("配置告警：设置文件异常", SidebarPanelTone.Error, "doctor");
        Line("✚ 完整实时诊断 (/doctor)", SidebarPanelTone.Info, "doctor");

        if (provider is not null)
        {
            actions.Add(new("doctor", "完整诊断", ct => provider.ExecuteActionAsync("doctor", ct)));
            actions.Add(new("update-check", "检查更新", ct => provider.ExecuteActionAsync("update-check", ct)));
        }

        var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
        return new ExtensionPanelSnapshot("信息", metrics, rows, actions, Badge: null, Lines: lines);
    }

    private static string FormatTokens(long value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };
}
