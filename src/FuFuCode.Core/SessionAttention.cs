using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

/// <summary>
/// 会话串（会话注意力）口径的唯一真源：
/// 默认窗口（resume / 启动恢复 / 上一·下一 / CLI list）只看“已经交流过的人类对话串”。
/// 规则：FUMO 原生会话 + 日志存在且可读 + 至少 1 条真实人类输入 + 非“未继续的 fork 副本”。
/// 空会话（ghost）、无人类输入的团队成员会话、未继续的 fork 副本都不算可恢复会话串。
/// </summary>
public static class SessionAttention
{
    /// <summary>是否属于该项目自身文件夹的会话串：source_id 子工作区（worktree / 托管视图）不算。</summary>
    public static bool IsOwnProject(SessionRecord record, ProjectRecord project)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(project);
        return string.Equals(record.ProjectId, project.Id, StringComparison.Ordinal);
    }

    /// <summary>
    /// 分叉副本尚未被人类继续对话：fork 建行时 LastOpened == ForkedAt，
    /// 只有人类发送消息（HubSession.Commands → TouchSession）才推进 LastOpened。
    /// </summary>
    public static bool IsPendingFork(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.ParentSessionId is not null && record.ForkedAt is { } forkedAt && record.LastOpened <= forkedAt;
    }

    /// <summary>该会话是否是一条默认可恢复（resume 可见）的会话串。</summary>
    public static bool IsResumable(SessionRecord record, SessionSummaryEntry summary, bool fileExists)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(summary);
        if (record.Backend != BackendId.NativeCSharp) return false;
        if (!fileExists || !summary.Readable) return false;
        if (!summary.HasHumanMessage) return false;
        if (IsPendingFork(record)) return false;
        return true;
    }
}

/// <summary>Attention catalog 的一行：会话记录 + 项目 + 日志摘要 + 可恢复/同项目标记。</summary>
public sealed record SessionAttentionCard(
    SessionRecord Record,
    ProjectRecord Project,
    bool FileExists,
    bool Readable,
    bool SameProject,
    SessionSummaryEntry Summary,
    bool Resumable);

/// <summary>
/// 共享的会话串目录读取（App / FUI / CLI 共用）：
/// 解析项目（含 source_id 子项目）、按文件长度+mtime 复用 <see cref="SessionSummaryCache"/> 摘要。
/// 不在此层按项目/可恢复性硬过滤——调用方按 <see cref="SessionAttentionCard.Resumable"/> /
/// <see cref="SessionAttention.IsOwnProject"/> 自行筛选（例如 CLI --all 需要全量）。
/// </summary>
public static class SessionAttentionCatalog
{
    private static readonly ConcurrentDictionary<string, SessionSummaryEntry> MemoryCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>读取本机原生会话的注意力卡片（按 last_opened 降序输入；排序用 <see cref="OrderForAttention"/>）。</summary>
    /// <param name="ownProjectId">可选：只读取该项目的会话（不扫其他项目日志；source_id 子工作区也不在内）。</param>
    public static IReadOnlyList<SessionAttentionCard> Load(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        string? currentProjectId = null,
        string? currentSessionId = null,
        string? ownProjectId = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);

        var projects = metadata.ListProjects().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var all = metadata.ListAllSessions();
        var byId = new HashSet<string>(all.Select(s => s.Id), StringComparer.Ordinal);
        var candidates = new List<(SessionRecord Record, ProjectRecord Project, bool SameProject, bool Exists, SessionSummaryEntry Summary)>();
        var uncached = new List<(int Index, string SessionId, string FilePath, long Length, long LastWriteTicksUtc)>();
        Dictionary<string, SessionSummaryEntry>? persisted = null;
        var persistedDirty = false;
        var projectExists = new Dictionary<string, bool>(StringComparer.Ordinal);

        bool DirectoryExists(ProjectRecord project)
        {
            if (!projectExists.TryGetValue(project.Id, out var exists))
            {
                exists = Directory.Exists(project.Path);
                projectExists[project.Id] = exists;
            }
            return exists;
        }

        foreach (var record in all)
        {
            if (record.Backend != BackendId.NativeCSharp) continue;
            if (ownProjectId is not null && !string.Equals(record.ProjectId, ownProjectId, StringComparison.Ordinal)) continue;
            if (!projects.TryGetValue(record.ProjectId, out var project))
            {
                try { project = metadata.GetProject(record.ProjectId); }
                catch (KeyNotFoundException) { continue; }
                projects.Add(project.Id, project);
            }
            if (!DirectoryExists(project)) continue;

            var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
            var info = new FileInfo(path);
            var exists = info.Exists;
            var summary = new SessionSummaryEntry(0, 0, false, 0, null);
            if (exists)
            {
                var length = info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (MemoryCache.TryGetValue(path, out var memCached) &&
                    memCached.Length == length && memCached.LastWriteTicksUtc == ticks)
                {
                    summary = memCached;
                }
                else
                {
                    persisted ??= SessionSummaryCache.Load(metadata);
                    if (persisted.TryGetValue(record.Id, out var diskCached) &&
                        diskCached.Length == length && diskCached.LastWriteTicksUtc == ticks)
                    {
                        summary = diskCached;
                        MemoryCache[path] = diskCached;
                    }
                    else
                    {
                        uncached.Add((candidates.Count, record.Id, path, length, ticks));
                    }
                }
            }
            else
            {
                MemoryCache.TryRemove(path, out _);
            }

            candidates.Add((record, project,
                currentProjectId is not null && string.Equals(record.ProjectId, currentProjectId, StringComparison.Ordinal),
                exists, summary));
        }

        if (uncached.Count == 1)
        {
            var item = uncached[0];
            var inspected = InspectSummaryFile(item.FilePath, item.Length, item.LastWriteTicksUtc);
            candidates[item.Index] = candidates[item.Index] with { Summary = inspected };
            (persisted ??= SessionSummaryCache.Load(metadata))[item.SessionId] = inspected;
            persistedDirty = true;
        }
        else if (uncached.Count > 1)
        {
            var results = new SessionSummaryEntry[uncached.Count];
            System.Threading.Tasks.Parallel.For(0, uncached.Count,
                i => results[i] = InspectSummaryFile(uncached[i].FilePath, uncached[i].Length, uncached[i].LastWriteTicksUtc));
            persisted ??= SessionSummaryCache.Load(metadata);
            for (var i = 0; i < uncached.Count; i++)
            {
                candidates[uncached[i].Index] = candidates[uncached[i].Index] with { Summary = results[i] };
                persisted[uncached[i].SessionId] = results[i];
            }
            persistedDirty = true;
        }

        if (persistedDirty && persisted is not null)
        {
            var pruned = new Dictionary<string, SessionSummaryEntry>(persisted.Count, StringComparer.Ordinal);
            foreach (var (id, entry) in persisted)
                if (byId.Contains(id)) pruned[id] = entry;
            SessionSummaryCache.Save(metadata, pruned);
        }

        return candidates.Select(item => new SessionAttentionCard(
                item.Record,
                item.Project,
                item.Exists,
                item.Exists && item.Summary.Readable,
                item.SameProject,
                item.Summary,
                SessionAttention.IsResumable(item.Record, item.Summary, item.Exists)))
            .ToArray();
    }

    /// <summary>注意力排序：当前会话置顶 → 可恢复 → 本项目优先 → 最近活动（LastOpened/TouchSession）降序。</summary>
    public static IReadOnlyList<SessionAttentionCard> OrderForAttention(
        IEnumerable<SessionAttentionCard> cards, string? currentSessionId)
    {
        ArgumentNullException.ThrowIfNull(cards);
        return cards
            .OrderByDescending(card => currentSessionId is not null &&
                string.Equals(card.Record.Id, currentSessionId, StringComparison.Ordinal))
            .ThenByDescending(card => card.Resumable)
            .ThenByDescending(card => card.SameProject)
            .ThenByDescending(card => card.Record.LastOpened)
            .ToArray();
    }

    /// <summary>预览文本候选：与 /resume 的列表首条预览口径一致。</summary>
    public static bool IsPreviewContentCandidate(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        if (content.StartsWith("[预算提示]", StringComparison.Ordinal)) return false;
        if (NativeCSharpChatSession.IsBackgroundNotificationNote(content)) return false;
        if (NativeCSharpChatSession.IsContextDeltaNote(content)) return false;
        return content.Any(c => !char.IsWhiteSpace(c));
    }

    /// <summary>读取一份会话日志摘要（KernelEventLog 轻量扫描），校验失败按不可读缓存。</summary>
    public static SessionSummaryEntry InspectSummaryFile(string path, long length, long lastWriteTicksUtc)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            var parsed = KernelEventLog.InspectSummary(stream, IsPreviewContentCandidate);
            var entry = new SessionSummaryEntry(length, lastWriteTicksUtc, Readable: true, parsed.MessageCount,
                NormalizePreview(parsed.FirstUserText), parsed.HasHumanMessage, parsed.HasNonHumanInbound);
            MemoryCache[path] = entry;
            return entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            var invalid = new SessionSummaryEntry(length, lastWriteTicksUtc, Readable: false, 0, null);
            MemoryCache[path] = invalid;
            return invalid;
        }
    }

    private static string? NormalizePreview(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var line = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (line.Length == 0) return null;
        return line.Length <= 42 ? line : line[..42] + "…";
    }
}

/// <summary>
/// 启动期 ghost 清理：删除“无消息 + 无名称 + 非 fork + 无草稿 + 非受保护成员 + 超出最小留存窗口”的空会话行（以及磁盘上空日志），
/// 只应由单写者入口（FumoHost 启动）调用，避免与其他客户端正在新建或团队绑定的会话竞争。
/// </summary>
public static class SessionGhostPruner
{
    /// <summary>返回实际删除的空会话数量；任何单条失败都跳过，绝不阻断调用方启动。</summary>
    public static int Prune(AppDataLayout layout, DesktopMetadataStore metadata,
        IReadOnlySet<string>? protectedSessionIds = null, TimeSpan? minimumAge = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);
        DateTimeOffset? cutoff = minimumAge is { } minAge && minAge > TimeSpan.Zero
            ? DateTimeOffset.UtcNow - minAge
            : null;
        var removed = 0;
        foreach (var record in metadata.ListAllSessions())
        {
            try
            {
                if (record.Backend != BackendId.NativeCSharp) continue;
                if (protectedSessionIds is not null && protectedSessionIds.Contains(record.Id)) continue;
                if (!string.IsNullOrWhiteSpace(record.Name)) continue;
                if (record.ParentSessionId is not null) continue;
                if (!string.IsNullOrWhiteSpace(metadata.GetDraft(record.Id))) continue;
                if (cutoff is { } cut && record.LastOpened > cut) continue;

                var project = metadata.GetProject(record.ProjectId);
                var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    if (cutoff is { } fileCut && info.LastWriteTimeUtc > fileCut.UtcDateTime) continue;
                    var summary = ReadSummary(path);
                    if (summary is null) continue; // 损坏或不可读：保留原件，不猜
                    if (summary.MessageCount > 0 || summary.HasHumanMessage || summary.HasNonHumanInbound) continue;
                }

                SessionDeletion.Delete(layout, metadata, project.Path, record.Id);
                if (File.Exists(path))
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) == 0) File.Delete(path);
                }
                removed++;
            }
            catch
            {
                // 启动清理是维护性动作：单条失败（并发改动、权限、链接保护）静默跳过。
            }
        }
        return removed;
    }

    private static KernelLogSummary? ReadSummary(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            return KernelEventLog.InspectSummary(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }
}
