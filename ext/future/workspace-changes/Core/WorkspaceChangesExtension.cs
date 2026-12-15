using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.WorkspaceChanges;

/// <summary>工作区 Git 变更侧栏的无头/声明式部件（FUI 与无头端直接渲染，App 由 faces.app 富视图覆写）。</summary>
public sealed class WorkspaceChangesExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var project = scope.Context.Project;
        var provider = scope.Get<ISidebarSessionStateProvider>();
        var gate = new Lock();
        ChangeRangeReport? cached = null;
        string? cachedProject = null;
        Task? inflight = null;

        string? ResolveProject() =>
            provider?.ReadSnapshot().ProjectPath is { Length: > 0 } p ? p : project.Path;

        void TriggerRefresh(bool force)
        {
            var currentProject = ResolveProject();
            if (string.IsNullOrWhiteSpace(currentProject)) return;
            lock (gate)
            {
                if (inflight is { IsCompleted: false }) return;
                if (!force && cached is not null && string.Equals(cachedProject, currentProject, StringComparison.OrdinalIgnoreCase))
                    return;
                cachedProject = currentProject;
                inflight = Task.Run(async () =>
                {
                    try
                    {
                        var report = await ChangeRangeQuery.WorkspaceAsync(currentProject, scope.Stopping).ConfigureAwait(false);
                        lock (gate) cached = report;
                    }
                    catch
                    {
                        // 临时目录或无 git 环境保持静默降级
                    }
                }, scope.Stopping);
            }
        }

        void OnProjectChanged(string? _) => TriggerRefresh(force: true);
        project.Changed += OnProjectChanged;
        scope.OnDispose(() => project.Changed -= OnProjectChanged);

        scope.AddPanel(new ExtensionPanel(
            PanelId: "changes",
            Title: "变更",
            BuildSnapshot: () =>
            {
                var currentProject = ResolveProject();
                ChangeRangeReport? report;
                bool loading;
                lock (gate)
                {
                    if (!string.Equals(cachedProject, currentProject, StringComparison.OrdinalIgnoreCase))
                        cached = null;
                    report = cached;
                    loading = inflight is { IsCompleted: false };
                }

                if (report is null && !loading && !string.IsNullOrWhiteSpace(currentProject))
                {
                    TriggerRefresh(force: false);
                    loading = true;
                }

                var lines = new List<SidebarPanelLine>();
                var metrics = new List<ExtensionPanelMetric>();
                var actions = new List<ExtensionPanelAction>
                {
                    new("refresh", "刷新变更", async ct =>
                    {
                        var target = ResolveProject();
                        if (string.IsNullOrWhiteSpace(target)) return "尚未打开项目目录。";
                        var next = await ChangeRangeQuery.WorkspaceAsync(target, ct).ConfigureAwait(false);
                        lock (gate)
                        {
                            cachedProject = target;
                            cached = next;
                        }
                        return next.Available ? $"已刷新：共 {next.Files.Count} 个变更文件" : (next.Error ?? "工作区不可用");
                    }),
                };

                if (report is null)
                {
                    lines.Add(new(loading ? "正在检查 Git 变更…" : "尚未打开项目目录", SidebarPanelTone.Quiet));
                    metrics.Add(new("状态", loading ? "检查中" : "未打开项目"));
                    return new ExtensionPanelSnapshot("变更", metrics, [lines[0].Text], actions, Badge: null, Lines: lines);
                }

                if (!report.Available)
                {
                    var diag = string.IsNullOrWhiteSpace(report.Error) ? "当前目录不是 Git 仓库" : report.Error;
                    lines.Add(new("工作区不可用", SidebarPanelTone.Quiet, "refresh"));
                    lines.Add(new(diag, SidebarPanelTone.Quiet));
                    metrics.Add(new("状态", "不可用"));
                    return new ExtensionPanelSnapshot("变更", metrics, [diag], actions, Badge: null, Lines: lines);
                }

                if (report.Files.Count == 0)
                {
                    lines.Add(new("工作区干净（点击刷新）", SidebarPanelTone.Success, "refresh"));
                    lines.Add(new(""));
                    lines.Add(new("按 r 刷新，Enter 打开 /diff。", SidebarPanelTone.Quiet, "changes"));
                    metrics.Add(new("变更文件", "0"));
                    return new ExtensionPanelSnapshot("变更", metrics, ["工作区干净"], actions, Badge: null, Lines: lines);
                }

                metrics.Add(new("变更文件", report.Files.Count.ToString(CultureInfo.InvariantCulture)));
                foreach (var file in report.Files.Take(40))
                {
                    var glyph = file.Kind switch
                    {
                        "added" or "untracked" or "written" => "+",
                        "deleted" or "missing" => "-",
                        "renamed" => "R",
                        "unmerged" => "!",
                        _ => "~",
                    };
                    var tone = glyph switch
                    {
                        "+" => SidebarPanelTone.Success,
                        "-" or "!" => SidebarPanelTone.Error,
                        _ => SidebarPanelTone.Plain,
                    };
                    lines.Add(new($"{glyph} {file.Path}", tone, "diff:" + file.Path));
                }

                var badge = report.Files.Count.ToString(CultureInfo.InvariantCulture);
                var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
                return new ExtensionPanelSnapshot("变更", metrics, rows, actions, Badge: badge, Lines: lines);
            },
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "⌗",
                AppIconKey: "Branch",
                ShortTitle: "变",
                DefaultZone: SidebarZone.Right,
                Order: 60,
                FullscreenCommand: "changes",
                Aliases: ["workspace", "diff"])));

        return Task.CompletedTask;
    }
}
