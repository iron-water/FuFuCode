using FuFuCode.Core;
using FuFuCode.Core.Backend;

/// <summary>
/// 会话注意力模型：可恢复会话串的共享谓词、目录摘要与启动期 ghost 清理。
/// </summary>
internal static class SessionAttentionTests
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }

    private static AppDataLayout Scratch(string root, string tag) =>
        new(Path.Combine(root, "tmp", "attention-" + tag + "-" + Guid.NewGuid().ToString("N")));

    private static string WriteSessionLog(AppDataLayout layout, string projectId, string sessionId,
        params (PureAgentRole Role, string Content)[] messages)
    {
        var directory = Path.Combine(layout.ProjectSessionsDirectory(projectId), "fumo");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, sessionId + ".jsonl");
        var journal = new KernelEventLog();
        journal.Bind(path);
        foreach (var (role, content) in messages)
            journal.Append(new("message", Message: new(role, content)));
        journal.Append(new("selection") { Selection = new("m", "off", "manual", ApprovalLevel.Human) });
        return path;
    }

    public static void Run(string root)
    {
        // ── 1) 注意力谓词 / 目录：只有聊过的人类会话串可恢复 ──
        var layout = Scratch(root, "catalog");
        var projectDir = Path.Combine(layout.Root, "project-a");
        Directory.CreateDirectory(projectDir);
        var metadata = new DesktopMetadataStore(layout);
        var project = metadata.GetOrCreateProject(projectDir);

        var talked = metadata.CreateSession(project);
        WriteSessionLog(layout, project.Id, talked.Id, (PureAgentRole.User, "请问如何部署项目"));

        var ghost = metadata.CreateSession(project);
        var namedEmpty = metadata.CreateSession(project, "已命名但没聊");
        var assistantOnly = metadata.CreateSession(project);
        WriteSessionLog(layout, project.Id, assistantOnly.Id, (PureAgentRole.Assistant, "只有助手输出"));

        // 未继续的 fork 副本：日志里带着继承来的人类消息，但分叉后没有任何新的人类输入。
        var fork = metadata.CreateForkSession(project, talked.Id, "entry-1");
        WriteSessionLog(layout, project.Id, fork.Id, (PureAgentRole.User, "继承的人类消息"));

        SessionAttentionCard Card(IReadOnlyList<SessionAttentionCard> list, string id) =>
            list.Single(c => c.Record.Id == id);

        var cards = SessionAttentionCatalog.Load(layout, metadata, project.Id);
        Check(Card(cards, talked.Id).Resumable, "有人类发言的会话是可恢复会话串");
        Check(!Card(cards, ghost.Id).Resumable, "空会话（ghost）不是可恢复会话串");
        Check(!Card(cards, namedEmpty.Id).Resumable, "无消息会话（即使有名称）不进默认 resume");
        Check(!Card(cards, assistantOnly.Id).Resumable, "没有任何人类输入的会话不进默认 resume");
        Check(!Card(cards, fork.Id).Resumable, "未继续的 fork 副本不进默认 resume");

        // 分叉后人类再发消息：TouchSession 推进 LastOpened，fork 才成为可恢复串。
        Thread.Sleep(30);
        metadata.TouchSession(fork.Id);
        cards = SessionAttentionCatalog.Load(layout, metadata, project.Id);
        Check(Card(cards, fork.Id).Resumable, "fork 在分叉后出现人类输入后才成为可恢复串");

        var ordered = SessionAttentionCatalog.OrderForAttention(cards.Where(c => c.Resumable), fork.Id);
        Check(ordered.Count > 0 && ordered[0].Record.Id == fork.Id, "当前会话排在可恢复列表最前");

        // ── 2) 其他项目（含 source_id 子工作区）不算本项目会话串 ──
        var otherDir = Path.Combine(layout.Root, "project-b");
        Directory.CreateDirectory(otherDir);
        var other = metadata.GetOrCreateProject(otherDir);
        var otherSession = metadata.CreateSession(other);
        WriteSessionLog(layout, other.Id, otherSession.Id, (PureAgentRole.User, "另一个项目的对话"));
        var mixed = SessionAttentionCatalog.Load(layout, metadata, project.Id);
        var otherCard = Card(mixed, otherSession.Id);
        Check(otherCard.Resumable && !otherCard.SameProject, "其他项目的会话串可恢复但不属于当前项目");
        Check(!SessionAttention.IsOwnProject(otherSession, project), "IsOwnProject 只认当前项目自身的会话");

        // ── 3) 启动期 ghost 清理：无消息 + 无名称 + 非 fork + 无草稿 ──
        var layout2 = Scratch(root, "prune");
        var projectDir2 = Path.Combine(layout2.Root, "project-c");
        Directory.CreateDirectory(projectDir2);
        var metadata2 = new DesktopMetadataStore(layout2);
        var project2 = metadata2.GetOrCreateProject(projectDir2);

        var ghostNoFile = metadata2.CreateSession(project2);
        var ghostEmptyLog = metadata2.CreateSession(project2);
        var emptyPath = Path.Combine(layout2.ProjectSessionsDirectory(project2.Id), "fumo", ghostEmptyLog.Id + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(emptyPath)!);
        var emptyJournal = new KernelEventLog();
        emptyJournal.Bind(emptyPath);
        emptyJournal.Append(new("selection") { Selection = new("m", "off", "manual", ApprovalLevel.Human) });
        metadata2.UpdateSessionFile(ghostEmptyLog.Id, emptyPath);

        var named = metadata2.CreateSession(project2, "保留名字的空会话");
        var draftGhost = metadata2.CreateSession(project2);
        metadata2.SetDraft(draftGhost.Id, "还没发送的草稿");
        var kept = metadata2.CreateSession(project2);
        WriteSessionLog(layout2, project2.Id, kept.Id, (PureAgentRole.User, "真正聊过的会话"));
        var forkKept = metadata2.CreateForkSession(project2, kept.Id, "entry-2");

        var freshProtected = metadata2.CreateSession(project2);
        var teamProtected = metadata2.CreateSession(project2);
        var agedGhost = metadata2.CreateSession(project2);
        Check(SessionGhostPruner.Prune(layout2, metadata2,
                protectedSessionIds: new HashSet<string>(StringComparer.Ordinal) { teamProtected.Id },
                minimumAge: TimeSpan.FromMinutes(15)) == 0,
            "受团队保护或未超过留存窗口的新建空会话不会被提前清理");
        var removed = SessionGhostPruner.Prune(layout2, metadata2,
            protectedSessionIds: new HashSet<string>(StringComparer.Ordinal) { teamProtected.Id });
        Check(removed == 4, "ghost 清理只删无消息+无名称+非fork+无草稿且不受保护的空会话");
        Check(metadata2.TryGetSession(ghostNoFile.Id) is null && metadata2.TryGetSession(ghostEmptyLog.Id) is null &&
              metadata2.TryGetSession(freshProtected.Id) is null && metadata2.TryGetSession(agedGhost.Id) is null,
            "ghost 行已从索引删除");
        Check(metadata2.TryGetSession(teamProtected.Id) is not null, "受团队保护的空会话不被清理");
        Check(!File.Exists(emptyPath), "ghost 的空日志文件一并删除，避免被收养重新拉回");
        Check(metadata2.TryGetSession(named.Id) is not null, "有名字的空会话不被清理");
        Check(metadata2.TryGetSession(draftGhost.Id) is not null, "带草稿的空会话不被清理");
        Check(metadata2.TryGetSession(kept.Id) is not null && metadata2.TryGetSession(forkKept.Id) is not null,
            "聊过的会话与 fork 不被清理");
    }
}
