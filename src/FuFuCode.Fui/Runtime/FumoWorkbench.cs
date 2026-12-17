using System.Collections.Concurrent;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    public async Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        return action switch
        {
            "resume" => await SessionChoicesAsync(includeMissing: false, ct),
            "resume-all" => await SessionChoicesAsync(includeMissing: true, ct),
            "fork" => (await FuiHostCalls.Run(() => _remote.ForkPointsAsync(ct)))
                .Select(p => new FuiChoice(p.EntryId, p.Text, p.EntryId)).ToArray(),
            "skills" => (await ReadRuntimeCatalogAsync(ct)).SkillChoices(),
            "capabilities" => (await ReadRuntimeCatalogAsync(ct)).CapabilityChoices(),
            "model" => (await ModelsAsync(ct))
                .OrderByDescending(m => string.Equals(m.Id, Model, StringComparison.Ordinal))
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(m =>
            {
                var currentEffort = m.Id == Model
                    ? ThinkingLevel
                    : ResolvePreferredEffort(m);
                IReadOnlyList<string> efforts = m.Reasoning.Count == 0
                    ? FuiThinkingLevels.All
                    : FuiThinkingLevels.OrderWithOff(m.Reasoning);
                var effortLines = efforts.Select(level =>
                    (string.Equals(level, currentEffort, StringComparison.OrdinalIgnoreCase) ? "● " : "○ ") +
                    FuiThinkingLevels.Format(level));
                var facts = new[]
                {
                    m.Id == Model ? "当前模型" : null,
                    m.ContextLength is > 0 ? FuiProviderSetup.CompactTokens(m.ContextLength.Value) + " context" : null,
                    m.Reasoning.Count == 0 ? "端点未声明；FUMO 支持低/中/高/很高/最高" : null
                }.Where(value => value is not null);
                return new FuiChoice(
                    m.Id,
                    m.Name,
                    "EFFORT\n" + string.Join("\n", effortLines) + "\n\n" + m.Id +
                    (facts.Any() ? "\n" + string.Join(" · ", facts) : ""),
                    SearchText: m.Id + "\n" + m.Name,
                    Efforts: m.Reasoning,
                    CurrentEffort: currentEffort,
                    ContextLength: m.ContextLength);
            }).ToArray(),
            "thinking" => await ThinkingChoicesAsync(ct),
            "mode" => ModeChoices(),
            _ => throw new ArgumentException($"没有选择器：{action}")
        };
    }

    public async Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        if (action is "queue" or "steer") return await DeliverAsync(action, argument, ct);
        if (action == "usage")
        {
            Empty(argument, action);
            // 回合进行中只统计已落盘的历史，不拿流式内容拼凑计数。
            var saved = ReadOnlySessionReport.Load(_runtime.Layout, Project, Id);
            return new(FuiTranscript.Usage(saved.History, _workerPending));
        }
        switch (action)
        {
            case "new":
                Empty(argument, action);
                EnsureIdleForSwitch();
                return new(Replacement: await OpenSelectedAsync(_runtime, Project, null, ct, clientId: _remote.ClientId));
            case "resume":
            {
                var id = Required(argument, "会话 ID");
                EnsureIdleForSwitch();
                if (id == Id) return new("已在当前会话。");
                var target = SelectSession(_runtime, Project, id, false, allowOtherProjects: true)!;
                var targetProject = _runtime.Metadata.GetProject(target.ProjectId).Path;
                if (!SameProject(targetProject, Project)) await _runtime.Extensions.SetProjectAsync(targetProject);
                return new(Replacement: await OpenSelectedAsync(_runtime, targetProject, target, ct, clientId: _remote.ClientId));
            }
            case "fork":
            {
                var entry = Required(argument, "分叉点 ID");
                var fork = await FuiHostCalls.Run(() => _remote.ForkAsync(entry, ct));
                return new(Replacement: await OpenByIdAsync(fork.Session.Id, ct));
            }
            case "rename":
            {
                var name = Required(argument, "名称");
                var info = await FuiHostCalls.Run(() => _remote.RenameAsync(name, userSet: true, ct));
                return new($"会话名称：{info.Name}");
            }
            case "export":
            {
                var history = await FuiHostCalls.Run(() => _remote.HistoryAsync(ct));
                var title = SessionTitle;
                return new(await FuiTranscript.ExportAsync(history, Id, title, Project, _runtime.Layout, argument, ct));
            }
            case "model":
            {
                var rawArg = Required(argument, "模型 ID");
                var catalog = await ModelsAsync(ct);
                var catalogModel = catalog.FirstOrDefault(m => string.Equals(m.Id, rawArg, StringComparison.Ordinal));
                string? explicitEffort = null;
                if (catalogModel is null)
                {
                    var parts = rawArg.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                    var modelId = parts[0];
                    explicitEffort = parts.Length > 1 ? parts[1].Trim() : null;
                    catalogModel = catalog.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal))
                        ?? catalog.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"端点目录没有模型：{modelId}");
                }
                string effort;
                if (!string.IsNullOrWhiteSpace(explicitEffort))
                {
                    effort = FuiThinkingLevels.Normalize(explicitEffort);
                    var allowed = catalogModel.Reasoning.Count > 0
                        ? FuiThinkingLevels.OrderWithOff(catalogModel.Reasoning)
                        : ThinkingLevels.KnownOrder;
                    if (!allowed.Contains(effort, StringComparer.OrdinalIgnoreCase))
                        throw new ArgumentException($"此模型不可选的思考等级：{explicitEffort}；可选：{string.Join(" / ", allowed)}");
                }
                else
                {
                    effort = ResolvePreferredEffort(catalogModel);
                }
                await FuiHostCalls.Run(() => _remote.SetModelAsync(catalogModel.Id, effort, ct));
                await PersistDefaultModelAndEffortAsync(catalogModel.Id, effort, ct);
                return new($"模型：{catalogModel.Id} · effort {FuiThinkingLevels.Format(effort)}");
            }
            case "model-effort":
            {
                var modelEffort = Required(argument, "模型 ID 与 effort").Split('\n', 2, StringSplitOptions.None);
                if (modelEffort.Length != 2 || string.IsNullOrWhiteSpace(modelEffort[1]))
                    throw new ArgumentException("模型与 effort 参数不完整。");
                var model = modelEffort[0].Trim();
                var effort = FuiThinkingLevels.Normalize(modelEffort[1]);
                if (!(await ModelsAsync(ct)).Any(m => m.Id == model))
                    throw new ArgumentException($"端点目录没有模型：{model}");
                await FuiHostCalls.Run(() => _remote.SetModelAsync(model, effort, ct));
                await PersistDefaultModelAndEffortAsync(model, effort, ct);
                return new($"模型：{model} · effort {FuiThinkingLevels.Format(effort)}");
            }
            case "thinking":
            {
                var thinking = FuiThinkingLevels.Normalize(Required(argument, "思考等级"));
                if (!(await ThinkingChoicesAsync(ct)).Any(c => c.Value == thinking))
                    throw new ArgumentException($"此模型不可选的思考等级：{thinking}");
                await FuiHostCalls.Run(() => _remote.SetThinkingAsync(thinking, ct));
                if (!string.IsNullOrWhiteSpace(Model)) await PersistDefaultModelAndEffortAsync(Model, thinking, ct);
                return new($"思考等级：{FuiThinkingLevels.Format(thinking)}");
            }
            case "reload":
            case "kernel":
            {
                var kernelArg = argument.Trim();
                var reload = action == "reload" || kernelArg.Length == 0 ||
                             kernelArg.Equals("reload", StringComparison.OrdinalIgnoreCase);
                if (!reload && !kernelArg.Equals("rollback", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"未知 /kernel 子命令：{kernelArg}。可选：reload、rollback。");
                await FuiHostCalls.Run(() => _remote.KernelAsync(reload ? "reload" : "rollback", ct));
                return new("已提交内核指令");
            }
            case "compact":
            {
                var aggressive = argument.Contains("force", StringComparison.OrdinalIgnoreCase) ||
                                 argument.Contains("aggressive", StringComparison.OrdinalIgnoreCase);
                return new(await FuiHostCalls.Run(() => _remote.CompactAsync(aggressive, ct)));
            }
            case "mode":
            {
                var mode = Required(argument, "执行模式").ToLowerInvariant();
                if (ModeChoices().All(choice => choice.Value != mode))
                    throw new ArgumentException($"未知执行模式：{mode}");
                await FuiHostCalls.Run(() => _remote.SetModeAsync(mode, ct));
                return new($"执行模式：{ModeChoices().First(choice => choice.Value == mode).Label}");
            }
            default: throw new ArgumentException($"未知工作台操作：{action}");
        }
    }

    /// <summary>切换到别的会话前要求本会话空闲，与改模型等工作台操作一致。</summary>
    private void EnsureIdleForSwitch()
    {
        lock (_gate)
            if (_workerPending || _remote.State.Busy)
                throw new InvalidOperationException("会话仍在运行；请等待结束或先停止。");
    }

    /// <summary>订阅宿主里已有的会话（分叉出的子会话），本窗口沿用同一份客户端运行时。</summary>
    private async Task<FumoTuiSession> OpenByIdAsync(string sessionId, CancellationToken ct)
    {
        var remote = await FuiHostCalls.Run(() => RemoteSession.OpenAsync(_runtime.RemoteForTab(_remote.ClientId), sessionId, ct));
        try { return new FumoTuiSession(remote, _runtime); }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }
    }

    private static bool SameProject(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private async Task<IReadOnlyList<FuiChoice>> SessionChoicesAsync(bool includeMissing, CancellationToken ct)
    {
        // 宿主里正在跑的会话，以及仍由其他端（桌面端）按回合锁持有的会话，都标成「其他端运行中」。
        var liveTask = LiveSessionsAsync(_runtime, ct);
        var teamsTask = _runtime.Teams.TeamAsync(new("list"), ct);
        await Task.WhenAll(liveTask, teamsTask);
        var hostBusy = liveTask.Result.Where(s => s.Busy).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var teamChildren = CollectTeamChildIds(teamsTask.Result);
        return SessionChoices(includeMissing, hostBusy, teamChildren);
    }

    internal static HashSet<string> CollectTeamChildIds(TeamResult snapshot)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var team in snapshot.Teams)
        {
            foreach (var member in team.Members)
            {
                if (!string.IsNullOrWhiteSpace(member.OperatorId))
                    ids.Add(member.Id);
            }
        }
        return ids;
    }

    private sealed record UncachedSessionInspect(int CandidateIndex, string SessionId, string FilePath, long Length, long LastWriteTicksUtc);

    // Cache valid & invalid .jsonl summaries by (Length, LastWriteTimeUtc.Ticks) in RAM and desktop.db so /resume avoids re-scanning unchanged multi-MB logs.
    private static readonly ConcurrentDictionary<string, SessionSummaryEntry> SummaryCache = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<FuiChoice> SessionChoices(bool includeMissing, IReadOnlySet<string> hostBusy,
        IReadOnlySet<string> teamChildren)
    {
        var metadata = _runtime.Metadata;
        var projects = metadata.ListProjects().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var all = metadata.ListAllSessions();
        var byId = all.ToDictionary(s => s.Id, StringComparer.Ordinal);

        var projectExists = new Dictionary<string, bool>(projects.Count, StringComparer.Ordinal);
        bool ProjectDirectoryExists(ProjectRecord proj)
        {
            if (!projectExists.TryGetValue(proj.Id, out var exists))
            {
                exists = Directory.Exists(proj.Path);
                projectExists[proj.Id] = exists;
            }
            return exists;
        }

        var candidates = new List<(SessionRecord Record, ProjectRecord Proj, bool SameProject, bool Exists,
            SessionSummaryEntry Summary)>();
        var uncached = new List<UncachedSessionInspect>();
        Dictionary<string, SessionSummaryEntry>? persistedSummaries = null;
        var persistedDirty = false;

        foreach (var record in all)
        {
            if (record.Backend != BackendId.NativeCSharp) continue;
            var sameProject = string.Equals(record.ProjectId, _remote.Info.ProjectId, StringComparison.Ordinal);
            // ListProjects 只列根项目；分叉会话归属独立工作区，按实际项目 ID 补查并在本轮复用。
            if (!projects.TryGetValue(record.ProjectId, out var proj))
            {
                try { proj = metadata.GetProject(record.ProjectId); }
                catch (KeyNotFoundException) { continue; } // 列举会话后项目已移除。
                projects.Add(proj.Id, proj);
            }
            if (!ProjectDirectoryExists(proj)) continue;
            var jsonlPath = NativeSessionFactory.SessionFilePath(_runtime.Layout, record.ProjectId, record.Id);
            var info = new FileInfo(jsonlPath);
            var exists = info.Exists;
            SessionSummaryEntry summary = new(0, 0, false, 0, null);
            if (exists)
            {
                var length = info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (SummaryCache.TryGetValue(jsonlPath, out var memCached) &&
                    memCached.Length == length && memCached.LastWriteTicksUtc == ticks)
                {
                    summary = memCached;
                }
                else
                {
                    persistedSummaries ??= SessionSummaryCache.Load(metadata);
                    if (persistedSummaries.TryGetValue(record.Id, out var diskCached) &&
                        diskCached.Length == length && diskCached.LastWriteTicksUtc == ticks)
                    {
                        summary = diskCached;
                        SummaryCache[jsonlPath] = diskCached;
                    }
                    else
                    {
                        uncached.Add(new(candidates.Count, record.Id, jsonlPath, length, ticks));
                    }
                }
            }
            else
            {
                SummaryCache.TryRemove(jsonlPath, out _);
            }

            candidates.Add((record, proj, sameProject, exists, summary));
        }

        if (uncached.Count == 1)
        {
            var u = uncached[0];
            var inspected = InspectSessionSummaryFile(u.FilePath, u.Length, u.LastWriteTicksUtc);
            candidates[u.CandidateIndex] = candidates[u.CandidateIndex] with { Summary = inspected };
            (persistedSummaries ??= SessionSummaryCache.Load(metadata))[u.SessionId] = inspected;
            persistedDirty = true;
        }
        else if (uncached.Count > 1)
        {
            var inspectedResults = new SessionSummaryEntry[uncached.Count];
            Parallel.For(0, uncached.Count, i =>
            {
                var u = uncached[i];
                inspectedResults[i] = InspectSessionSummaryFile(u.FilePath, u.Length, u.LastWriteTicksUtc);
            });
            persistedSummaries ??= SessionSummaryCache.Load(metadata);
            for (var i = 0; i < uncached.Count; i++)
            {
                var idx = uncached[i].CandidateIndex;
                candidates[idx] = candidates[idx] with { Summary = inspectedResults[i] };
                persistedSummaries[uncached[i].SessionId] = inspectedResults[i];
            }
            persistedDirty = true;
        }

        if (persistedDirty && persistedSummaries is not null)
        {
            var pruned = new Dictionary<string, SessionSummaryEntry>(persistedSummaries.Count, StringComparer.Ordinal);
            foreach (var (id, entry) in persistedSummaries)
                if (byId.ContainsKey(id)) pruned[id] = entry;
            SessionSummaryCache.Save(metadata, pruned);
        }

        // 支持跨项目搜索；当前会话在首位，其次优先显示可恢复的同项目会话。
        var choices = new List<FuiChoice>(candidates.Count);
        foreach (var item in candidates.OrderByDescending(c => c.Record.Id == Id)
                     .ThenByDescending(c => c.Exists && c.Summary.Readable)
                     .ThenByDescending(c => c.SameProject)
                     .ThenByDescending(c => c.Record.LastOpened))
        {
            var record = item.Record;
            var summary = item.Summary;
            var isTeamChild = teamChildren.Contains(record.Id);
            // 未与人类直接对话过的团队子成员（含刚创建尚未落盘消息的成员，以及仅由操作者/宿主/成员入站驱动的会话）
            // 默认不占用 /resume 列表，以免淹没用户自己的对话；仍可通过 /resume all（Tab）或 /team 拓扑打开。
            var isUntouchedTeamMember = !summary.HasHumanMessage &&
                (isTeamChild || (item.Exists && summary.Readable && summary.HasNonHumanInbound));
            if (!includeMissing && record.Id != Id && (!item.Exists || !summary.Readable ||
                (summary.Count == 0 && string.IsNullOrWhiteSpace(record.Name)) ||
                isUntouchedTeamMember)) continue;

            var shortId = record.Id[..Math.Min(8, record.Id.Length)];
            var name = string.IsNullOrWhiteSpace(record.Name)
                ? summary.Preview ?? (item.Exists && summary.Readable ? $"空会话 · {shortId}" : $"未命名 · {shortId}")
                : record.Name;
            var project = Path.GetFileName(Path.TrimEndingDirectorySeparator(item.Proj.Path));
            var label = item.SameProject ? name : $"{name}  [{project}]";
            var fumoDir = Path.Combine(_runtime.Layout.ProjectSessionsDirectory(record.ProjectId), "fumo");
            var state = record.Id == Id ? (_workerPending ? "当前 · 运行中" : "当前")
                : hostBusy.Contains(record.Id) || SessionTurnLock.IsBusy(fumoDir, record.Id, out _) ? "其他端运行中"
                : !item.Exists && record.FilePath?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) == true && File.Exists(record.FilePath) ? "旧快照(不可恢复)"
                : !item.Exists ? "空会话"
                : !summary.Readable ? "历史不可读"
                : $"{summary.Count} 条消息";
            if (record.Id != Id && (isTeamChild || isUntouchedTeamMember))
                state = $"团队成员 · {state}";
            var detail = $"{state} · {record.LastOpened.ToLocalTime():g} · {shortId} · {item.Proj.Path}";
            var search = $"{record.Name} {summary.Preview} {project} {item.Proj.Path} {record.Id}";
            choices.Add(new(record.Id, label, detail, SearchText: search));
        }
        return choices;
    }

    private static SessionSummaryEntry InspectSessionSummaryFile(string path, long length, long lastWriteTicksUtc)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            var parsed = KernelEventLog.InspectSummary(stream, IsPreviewContentCandidate);
            string? preview = null;
            if (parsed.FirstUserText is { Length: > 0 } rawPreview)
            {
                if (BackgroundCommandNotificationParser.TrySplit(rawPreview, out var segments) &&
                    segments.FirstOrDefault(s => s.Kind == "user").Text is { Length: > 0 } unwrapped)
                {
                    rawPreview = unwrapped;
                }
                var line = TerminalText.SingleLine(rawPreview).Trim();
                if (line.Length > 0) preview = line.Length <= 42 ? line : line[..42] + "…";
            }
            var summary = new SessionSummaryEntry(length, lastWriteTicksUtc, Readable: true, parsed.MessageCount, preview,
                parsed.HasHumanMessage, parsed.HasNonHumanInbound);
            SummaryCache[path] = summary;
            return summary;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            var invalid = new SessionSummaryEntry(length, lastWriteTicksUtc, Readable: false, 0, null);
            SummaryCache[path] = invalid;
            return invalid;
        }
    }

    private static bool IsPreviewContentCandidate(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        if (content.StartsWith("[预算提示]", StringComparison.Ordinal)) return false;
        if (NativeCSharpChatSession.IsBackgroundNotificationNote(content)) return false;
        if (NativeCSharpChatSession.IsContextDeltaNote(content)) return false;
        return TerminalText.SingleLine(content).Trim().Length > 0;
    }

    private async Task<IReadOnlyList<HostModel>> ModelsAsync(CancellationToken ct) =>
        await FuiHostCalls.Run(() => _remote.ModelsAsync(ct));

    private string ResolvePreferredEffort(HostModel catalogModel)
    {
        var saved = _runtime.Settings.Current;
        if (string.Equals(saved.SelectedModel, catalogModel.Id, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(saved.ThinkingLevel))
        {
            var remembered = FuiThinkingLevels.Normalize(saved.ThinkingLevel);
            if (remembered == "off" ||
                catalogModel.Reasoning.Count == 0 ||
                catalogModel.Reasoning.Any(r => string.Equals(FuiThinkingLevels.Normalize(r), remembered, StringComparison.OrdinalIgnoreCase)))
            {
                return remembered;
            }
        }
        return FuiThinkingLevels.ResolveDefault(catalogModel.Reasoning, catalogModel.DefaultReasoning);
    }

    internal static bool IsTeamMember(TeamResult snapshot, string sessionId) =>
        snapshot.Teams.Any(team => team.Members.Any(member => member.Id == sessionId));

    private async Task PersistDefaultModelAndEffortAsync(string modelId, string effort, CancellationToken ct)
    {
        // 含操作者在内的成员只换本会话；写盘前以宿主当前归属为准，不依赖是否打开过拓扑或推送缓存。
        var snapshot = await _runtime.Teams.TeamAsync(new("list"), ct);
        if (IsTeamMember(snapshot, Id)) return;
        var normalized = FuiThinkingLevels.Normalize(effort);
        _runtime.Settings.Update(settings => settings with
        {
            SelectedModel = modelId,
            Endpoint = settings.Endpoint is { } endpoint ? endpoint with { ModelId = modelId } : settings.Endpoint,
            ThinkingLevel = normalized
        });
    }

    private async Task<IReadOnlyList<FuiChoice>> ThinkingChoicesAsync(CancellationToken ct)
    {
        var selected = (await ModelsAsync(ct)).FirstOrDefault(m => m.Id == Model)
            ?? throw new InvalidOperationException("当前模型不在端点目录中，无法核对思考等级。");
        var levels = await FuiHostCalls.Run(() => _remote.ThinkingLevelsAsync(ct));
        var ordered = selected.Reasoning.Count > 0
            ? FuiThinkingLevels.OrderWithOff(selected.Reasoning)
            : FuiThinkingLevels.OrderWithOff(levels.Levels);
        var current = FuiThinkingLevels.Normalize(levels.CurrentLevel);
        return ordered
            .Select(l => new FuiChoice(
                l,
                FuiThinkingLevels.Format(l),
                string.Equals(l, current, StringComparison.OrdinalIgnoreCase)
                    ? "当前"
                    : selected.Reasoning.Count == 0 && l != "off" ? "端点未声明；FUMO 可请求" : null,
                SearchText: l + " " + FuiThinkingLevels.ChineseLabel(l))).ToArray();
    }

    private IReadOnlyList<FuiChoice> ModeChoices()
    {
        var current = _remote.State.ExecutionMode ?? "manual";
        return
        [
            new("plan", "只读规划 · Plan", current == "plan" ? "当前 · 只允许只读工具和 update_plan" : "只读探索与计划；禁止写入和执行命令"),
            new("manual", "请求编辑 · 逐项确认", current == "manual" ? "当前 · 变更工具逐项确认" : "所有变更工具执行前确认"),
            new("auto", "自动批准 · Shell 确认", current == "auto" ? "当前 · 文件变更自动，Shell 确认" : "文件变更自动执行；命令仍需确认"),
            new("full", "完全访问 · 不弹确认", current == "full" ? "当前 · 不受工具确认阻挡" : "不弹工具确认；安全中心显式拒绝仍生效")
        ];
    }

    private async Task<FuiActionResult> DeliverAsync(string action, string argument, CancellationToken ct)
    {
        if (action == "queue" && string.IsNullOrWhiteSpace(argument))
        {
            var state = _remote.State;
            var lines = state.Queue.Select(q => $"{(q.Steering ? "插话" : "排队")}：{q.Text}")
                .Concat(state.RecoverableQueue.Select(text => "已取消：" + text)).ToArray();
            return new(lines.Length == 0 ? "队列为空" : string.Join('\n', lines));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(argument);
        await SubmitAsync(argument, action == "steer" ? HostDelivery.Steer : HostDelivery.FollowUp, null, null, null, ct);
        return new(action == "steer" ? "已提交插话" : "已提交后续消息");
    }

    private static string Required(string argument, string what) => !string.IsNullOrWhiteSpace(argument)
        ? argument.Trim() : throw new ArgumentException($"缺少{what}。");

    private static void Empty(string argument, string action)
    {
        if (!string.IsNullOrWhiteSpace(argument)) throw new ArgumentException($"/{action} 不接受参数。");
    }
}
