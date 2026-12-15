using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>旧展示偏好不再参与会话索引，原有偏好、草稿和历史仍应原样保留。</summary>
internal static class CoreSessionIndexTests
{
    public static Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("core-session-index");
        try
        {
            var layout = new AppDataLayout(Path.Combine(root, "data"));
            var store = new DesktopMetadataStore(layout);
            var project = store.GetOrCreateProject(Directory.CreateDirectory(Path.Combine(root, "work")).FullName);
            var first = store.CreateSession(project);
            store.SetDraft(first.Id, "原草稿");
            var legacy = new Dictionary<string, string>
            {
                ["sessions:organization:v1"] = "{broken",
                ["projects:order:v1"] = "[]",
                ["project:archive:v1"] = $"[\"{project.Id}\"]",
                ["session:presentation:v1:" + first.Id] = """{"Archived":true,"Pinned":true,"Unread":true}"""
            };
            foreach (var (key, value) in legacy) store.SetPreference(key, value);

            var second = store.CreateSession(project);
            checks.Check(first.Id != second.Id && store.GetDraft(first.Id) == "原草稿" && store.GetDraft(second.Id) is null,
                "同项目连续新建空会话不复用旧 ID 或草稿");
            checks.Check(SessionTitles.Display(second) == SessionTitles.NewSession && store.GetSession(second.Id).Name is null,
                "未命名会话的展示占位不写入索引");
            checks.Check(SessionTitles.Mechanical("  历史   检索  ") == "历史 检索" &&
                SessionTitles.SanitizeGenerated("「历史检索」\n说明") == "历史检索" && SessionTitles.SanitizeGenerated("123") is null,
                "机械标题与生成标题清洗不依赖展示偏好");
            store.SetSessionName(first.Id, "已有名称");
            var naming = SessionNamingState.Load(store, first.Id);
            checks.Check(naming.NameUserSet && naming.NameAutoAttempted,
                "既有名称缺少新命名来源标记时禁止自动覆盖");
            SessionNamingState.Save(store, first.Id, naming with { NameUserSet = false });

            var file = NativeSessionFactory.SessionFilePath(layout, project.Id, first.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var log = new KernelEventLog();
            log.Bind(file);
            log.Append(new("message", Message: new(PureAgentRole.User, "历史检索样本")));
            store.UpdateSessionFile(first.Id, file);
            var original = File.ReadAllBytes(file);
            var summary = new SessionSummaryEntry(original.Length, File.GetLastWriteTimeUtc(file).Ticks, true, 1, "历史检索样本");
            SessionSummaryCache.Save(store, new Dictionary<string, SessionSummaryEntry> { [first.Id] = summary });

            var reopened = new DesktopMetadataStore(layout);
            checks.Check(SessionNamingState.Load(reopened, first.Id) is { NameUserSet: false, NameAutoAttempted: true } &&
                SessionNamingState.Load(reopened, second.Id) == new SessionNamingState(),
                "新命名标记可独立持久化，不影响同项目的其他会话");
            checks.Check(reopened.TryGetProject(project.Path) == project && reopened.ListProjects().Contains(project) &&
                reopened.ListSessions(project.Id).Select(s => s.Id).ToHashSet().SetEquals([first.Id, second.Id]),
                "旧项目归档和展示标记不隐藏索引中的项目或会话");
            checks.Equal(summary, SessionSummaryCache.Load(reopened)[first.Id], "历史检索摘要可独立读写");
            var report = ReadOnlySessionReport.Load(layout, project.Path, first.Id);
            checks.Check(report.History.CurrentBranchMessages.Single().Content.OfType<PiTextBlock>().Single().Text == "历史检索样本" &&
                File.ReadAllBytes(file).SequenceEqual(original), "按项目和会话 ID 恢复原始历史，不改写事件日志");
            checks.Check(legacy.All(pair => reopened.GetPreference(pair.Key) == pair.Value),
                "索引、命名和历史检索不清除、修复或重写任何旧组织偏好");
        }
        finally { TestTemp.Delete(root); }
        return Task.CompletedTask;
    }
}
