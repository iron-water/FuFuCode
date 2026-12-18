using System.Globalization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarSessions;

/// <summary>
/// 当前项目会话侧栏扩展（FUI / 无头宿主共用；零 UI 框架依赖，跨 Windows / Linux 原生运行）。
/// 只展示当前项目文件夹自身的可恢复对话串，支持新建、切换、重命名、分叉与安全删除。
/// </summary>
public sealed class SidebarSessionsExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISessionHostService), typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var sessionHost = scope.Get<ISessionHostService>();
        var stateProvider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "sessions",
            Title: "会话",
            BuildSnapshot: () => BuildSnapshot(sessionHost, stateProvider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "☰",
                AppIconKey: "Chat",
                ShortTitle: "会",
                DefaultZone: SidebarZone.Left,
                Order: 5,
                Aliases: ["session", "history"])));
        return Task.CompletedTask;
    }

    public static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes}分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours}小时前";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays}天前";
        return timestamp.ToLocalTime().ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private static ExtensionPanelSnapshot BuildSnapshot(
        ISessionHostService? sessionHost,
        ISidebarSessionStateProvider? stateProvider)
    {
        var snap = sessionHost?.ReadSnapshot() ?? SessionHostSnapshot.Empty;
        var state = stateProvider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
        var lines = new List<SidebarPanelLine>();
        var metrics = new List<ExtensionPanelMetric>();
        var actions = new List<ExtensionPanelAction>();

        var projectName = string.IsNullOrWhiteSpace(snap.ProjectPath)
            ? "-"
            : Path.GetFileName(snap.ProjectPath.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(projectName)) projectName = snap.ProjectPath ?? "-";

        metrics.Add(new("项目", projectName));
        metrics.Add(new("对话数", snap.Sessions.Count.ToString(CultureInfo.InvariantCulture)));

        lines.Add(new($"当前项目：{projectName} ({snap.Sessions.Count})", SidebarPanelTone.Header));
        if (sessionHost is not null)
        {
            lines.Add(new("[+ 新建空白会话]   [⑂ 分叉当前会话]", SidebarPanelTone.Accent));
            lines.Add(new("  + 新建会话", SidebarPanelTone.Accent, "new"));
            lines.Add(new("  ⑂ 分叉当前", SidebarPanelTone.Info, "fork"));
            lines.Add(new("  ✎ 重命名当前", SidebarPanelTone.Plain, "rename"));
            lines.Add(new("  ↻ 刷新列表", SidebarPanelTone.Quiet, "refresh"));

            actions.Add(new("new", "新建空白会话", async ct =>
            {
                await sessionHost.NewSessionAsync(cancellationToken: ct).ConfigureAwait(false);
                return "已请求新建空白会话。";
            }));
            actions.Add(new("fork", "分叉当前会话", async ct =>
            {
                await sessionHost.ForkCurrentAsync(ct).ConfigureAwait(false);
                return "已发起会话分叉。";
            }));
            actions.Add(new("refresh", "刷新会话列表", _ => ValueTask.FromResult("已刷新会话列表。")));
        }

        lines.Add(new(""));
        if (snap.Sessions.Count == 0)
        {
            lines.Add(new("当前项目暂无可恢复会话。", SidebarPanelTone.Quiet));
            lines.Add(new("发送首条消息或点击上方新建。"));
            var emptyBadge = snap.Sessions.Count > 0 ? snap.Sessions.Count.ToString(CultureInfo.InvariantCulture) : null;
            return new ExtensionPanelSnapshot(
                "会话",
                metrics,
                lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray(),
                actions,
                Badge: emptyBadge,
                Lines: lines);
        }

        foreach (var entry in snap.Sessions)
        {
            var mark = entry.IsCurrent ? "●" : "○";
            var tag = entry.IsCurrent ? " · 当前" : "";
            var forkMark = string.IsNullOrEmpty(entry.ParentSessionId) ? "" : " ⑂";
            var timeText = FormatRelativeTime(entry.LastOpened);
            var tone = entry.IsCurrent ? SidebarPanelTone.Accent : SidebarPanelTone.Plain;
            var switchAction = sessionHost is not null && !entry.IsCurrent ? $"switch:{entry.Id}" : null;

            lines.Add(new($"{mark} {entry.Title}{forkMark} ({timeText}{tag})", tone, switchAction));
            if (!string.IsNullOrWhiteSpace(entry.Preview))
            {
                var snippet = entry.Preview!.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (snippet.Length > 42) snippet = snippet[..42] + "…";
                lines.Add(new($"   {snippet}", SidebarPanelTone.Quiet, switchAction));
            }

            if (sessionHost is not null && !entry.IsCurrent)
            {
                var id = entry.Id;
                var title = entry.Title;
                actions.Add(new($"switch:{id}", $"切换到 {title}", async ct =>
                {
                    await sessionHost.SwitchSessionAsync(id, ct).ConfigureAwait(false);
                    return $"已切换到会话：{title}";
                }));
                lines.Add(new($"   [✕ 删除]", SidebarPanelTone.Error, $"delete:{id}"));
                actions.Add(new($"delete:{id}", $"删除 {title}", async ct =>
                {
                    await sessionHost.DeleteSessionAsync(id, ct).ConfigureAwait(false);
                    return $"已删除会话：{title}";
                }));
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SessionTitle))
            metrics.Add(new("当前", state.SessionTitle!));

        var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
        return new ExtensionPanelSnapshot(
            "会话",
            metrics,
            rows,
            actions,
            Badge: snap.Sessions.Count.ToString(CultureInfo.InvariantCulture),
            Lines: lines);
    }
}
