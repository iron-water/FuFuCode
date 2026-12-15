using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    public async Task<FuiSessionDirectorySnapshot> LoadSessionDirectoryAsync(CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var token = operation.Token;

        var busyIds = new HashSet<string>(StringComparer.Ordinal);
        var approvalIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var live = await LiveSessionsAsync(_runtime, token).ConfigureAwait(false);
            foreach (var item in live)
                if (item.Busy) busyIds.Add(item.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep session tree browsable even when live host query temporarily fails.
        }
        try
        {
            var pending = await _runtime.Host.ListApprovalsAsync(sessionId: null, token).ConfigureAwait(false);
            foreach (var a in pending.Approvals) approvalIds.Add(a.SessionId);
            foreach (var d in pending.Dialogs) approvalIds.Add(d.SessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return BuildSessionDirectorySnapshot(busyIds, approvalIds);
    }

    private FuiSessionDirectorySnapshot BuildSessionDirectorySnapshot(
        HashSet<string> busyIds, HashSet<string> approvalIds)
    {
        var metadata = _runtime.Metadata;
        var layout = _runtime.Layout;
        var org = SessionOrganizationBridge.Load(metadata, out var corrupt);
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        var presentations = SessionPresentation.LoadAll(metadata);
        var currentProjectId = _remote.Info.ProjectId;
        var currentSessionId = Id;

        var rawProjects = metadata.ListProjects();
        var projectById = rawProjects.ToDictionary(p => p.Id, StringComparer.Ordinal);
        string? scratchProjectId = null;
        foreach (var p in rawProjects)
        {
            if (SessionOrganizationBridge.IsScratchWorkspace(layout, p.Path))
            {
                scratchProjectId = p.Id;
                break;
            }
        }

        // Visible projects match Desktop App SessionOverview.Projects():
        // exclude scratch workspace & archived projects (except current project), ordered by ProjectOrder.
        var visibleRawProjects = rawProjects
            .Where(p => !string.Equals(p.Id, scratchProjectId, StringComparison.Ordinal))
            .Where(p => string.Equals(p.Id, currentProjectId, StringComparison.Ordinal) ||
                        !archivedProjects.Contains(p.Id))
            .Where(p => Directory.Exists(p.Path))
            .ToArray();
        var orderedProjects = SessionOrganizationBridge.OrderProjects(metadata, visibleRawProjects);
        var projectInfoById = new Dictionary<string, ProjectDisplayInfo>(rawProjects.Count, StringComparer.Ordinal);
        foreach (var p in rawProjects)
            projectInfoById[p.Id] = SessionOrganizationBridge.DescribeProject(org, p);

        var allSessions = metadata.ListAllSessions()
            .Where(s => s.Backend == BackendId.NativeCSharp)
            .Where(s => string.Equals(s.Id, currentSessionId, StringComparison.Ordinal) ||
                        SessionPresence.IsEstablished(metadata, s))
            .ToArray();

        SessionPlacementRecord PlacementOf(SessionRecord s) =>
            org.Sessions.TryGetValue(s.Id, out var placed) ? placed : new(s.ProjectId, null);

        var activeRecords = new List<SessionRecord>(allSessions.Length);
        var archivedRecords = new List<SessionRecord>();
        foreach (var s in allSessions)
        {
            var pres = presentations.GetValueOrDefault(s.Id) ?? new();
            var isCurrent = string.Equals(s.Id, currentSessionId, StringComparison.Ordinal);
            var isArchived = pres.Archived || archivedProjects.Contains(s.ProjectId);
            if (!isCurrent && isArchived)
                archivedRecords.Add(s);
            else
                activeRecords.Add(s);
        }

        FuiSessionEntry ToEntry(SessionRecord s, int depth)
        {
            var pres = presentations.GetValueOrDefault(s.Id) ?? new();
            var placement = PlacementOf(s);
            projectById.TryGetValue(s.ProjectId, out var proj);
            projectInfoById.TryGetValue(s.ProjectId, out var projInfo);
            var isCurrent = string.Equals(s.Id, currentSessionId, StringComparison.Ordinal);
            var title = isCurrent && !string.IsNullOrWhiteSpace(SessionTitle)
                ? SessionTitle!
                : SessionTitles.Display(s);
            var isBusy = busyIds.Contains(s.Id) || (isCurrent && _workerPending);
            var hasApproval = approvalIds.Contains(s.Id);
            return new FuiSessionEntry(
                Id: s.Id,
                ProjectId: s.ProjectId,
                ProjectPath: projInfo?.Folder ?? proj?.Path ?? Project,
                ProjectName: projInfo?.Name ?? Path.GetFileName((proj?.Path ?? Project).TrimEnd('\\', '/')),
                SectionId: placement.SectionId ?? projInfo?.SectionId,
                ParentSessionId: s.ParentSessionId,
                Depth: depth,
                Title: title,
                LastActivityUtc: SessionActivityAt(s),
                Pinned: pres.Pinned,
                Unread: pres.Unread,
                Archived: pres.Archived || archivedProjects.Contains(s.ProjectId),
                IsCurrent: isCurrent,
                IsBusy: isBusy,
                HasPendingApproval: hasApproval);
        }

        IReadOnlyList<FuiSessionEntry> BuildTree(IEnumerable<SessionRecord> group)
        {
            var list = group.ToArray();
            if (list.Length == 0) return [];
            var ids = list.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var children = list
                .Where(s => s.ParentSessionId is { Length: > 0 } p && ids.Contains(p))
                .GroupBy(s => s.ParentSessionId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(SessionActivityAt).ToArray(), StringComparer.Ordinal);
            var roots = list
                .Where(s => s.ParentSessionId is not { Length: > 0 } p || !ids.Contains(p))
                .OrderByDescending(SessionActivityAt);
            var result = new List<FuiSessionEntry>(list.Length);
            var guard = 0;
            void Visit(SessionRecord s, int depth)
            {
                if (guard++ > 400) return;
                result.Add(ToEntry(s, depth));
                if (depth >= 8 || !children.TryGetValue(s.Id, out var kids)) return;
                foreach (var child in kids) Visit(child, depth + 1);
            }
            foreach (var root in roots) Visit(root, 0);
            return result;
        }

        var byProject = activeRecords.ToLookup(s => PlacementOf(s).ProjectId, StringComparer.Ordinal);
        var projectNodes = new List<FuiSessionProjectNode>(orderedProjects.Count);
        var projectNodeById = new Dictionary<string, FuiSessionProjectNode>(orderedProjects.Count, StringComparer.Ordinal);
        foreach (var p in orderedProjects)
        {
            var info = projectInfoById[p.Id];
            var node = new FuiSessionProjectNode(p.Id, info.Name, info.Folder, info.SectionId, BuildTree(byProject[p.Id]));
            projectNodes.Add(node);
            projectNodeById[p.Id] = node;
        }

        var sectionNodes = new List<FuiSessionSectionNode>(org.Sections.Count);
        var placedProjectIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sec in org.Sections)
        {
            var secProjects = projectNodes
                .Where(p => string.Equals(p.SectionId, sec.Id, StringComparison.Ordinal))
                .ToArray();
            foreach (var p in secProjects) placedProjectIds.Add(p.Id);
            var secLoose = BuildTree(byProject[null].Where(s =>
                string.Equals(PlacementOf(s).SectionId, sec.Id, StringComparison.Ordinal)));
            sectionNodes.Add(new FuiSessionSectionNode(sec.Id, sec.Name, secProjects, secLoose));
        }

        var unsectionedProjects = projectNodes
            .Where(p => !placedProjectIds.Contains(p.Id))
            .ToArray();

        var pinnedSessions = BuildTree(activeRecords.Where(s =>
            (presentations.GetValueOrDefault(s.Id) ?? new()).Pinned));

        var visibleProjectIds = projectNodeById.Keys.ToHashSet(StringComparer.Ordinal);
        var looseSessions = BuildTree(activeRecords.Where(s =>
        {
            var pl = PlacementOf(s);
            if (pl.ProjectId is null) return pl.SectionId is null;
            if (scratchProjectId is not null && string.Equals(pl.ProjectId, scratchProjectId, StringComparison.Ordinal))
                return true;
            return !visibleProjectIds.Contains(pl.ProjectId);
        }));

        var archivedSessions = archivedRecords
            .OrderByDescending(SessionActivityAt)
            .Select(s => ToEntry(s, 0))
            .ToArray();

        return new FuiSessionDirectorySnapshot(
            PinnedSessions: pinnedSessions,
            Sections: sectionNodes,
            UnsectionedProjects: unsectionedProjects,
            LooseSessions: looseSessions,
            ArchivedSessions: archivedSessions,
            AllProjects: projectNodes,
            AllSections: org.Sections.ToArray(),
            DataRoot: layout.Root,
            CheckpointsMode: _runtime.Remote.CheckpointsMode,
            RestoreError: corrupt ? "会话分组配置损坏，已临时按默认视图展示（原配置未覆盖）。" : null);
    }

    private static DateTimeOffset SessionActivityAt(SessionRecord session)
    {
        if (session.FilePath is { Length: > 0 } path)
        {
            try
            {
                if (File.Exists(path))
                    return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            }
            catch { }
        }
        return session.LastOpened;
    }

    public async Task RenameAnySessionAsync(string sessionId, string newName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var clean = Required(newName, "名称");
        using var operation = BeginOperation(ct);
        if (string.Equals(sessionId, Id, StringComparison.Ordinal))
            await FuiHostCalls.Run(() => _remote.RenameAsync(clean, userSet: true, operation.Token)).ConfigureAwait(false);
        else
            await FuiHostCalls.Run(() => _runtime.Host.RenameSessionAsync(sessionId, clean, userSet: true, operation.Token)).ConfigureAwait(false);
    }

    public void ToggleSessionPinned(string sessionId)
    {
        var cur = SessionPresentation.Load(_runtime.Metadata, sessionId);
        SessionPresentation.Save(_runtime.Metadata, sessionId, cur with { Pinned = !cur.Pinned });
    }

    public void ToggleSessionUnread(string sessionId)
    {
        var cur = SessionPresentation.Load(_runtime.Metadata, sessionId);
        SessionPresentation.Save(_runtime.Metadata, sessionId, cur with { Unread = !cur.Unread });
    }

    public void MarkSessionRead(string sessionId)
    {
        var cur = SessionPresentation.Load(_runtime.Metadata, sessionId);
        if (!cur.Unread) return;
        SessionPresentation.Save(_runtime.Metadata, sessionId, cur with { Unread = false });
    }

    public void SetSessionArchived(string sessionId, bool archived)
    {
        var cur = SessionPresentation.Load(_runtime.Metadata, sessionId);
        SessionPresentation.Save(_runtime.Metadata, sessionId, cur with { Archived = archived });
    }

    public async Task<IReadOnlyList<SessionForkPoint>> ForkPointsForSessionAsync(string sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        using var operation = BeginOperation(ct);
        if (string.Equals(sessionId, Id, StringComparison.Ordinal))
            return await FuiHostCalls.Run(() => _remote.ForkPointsAsync(operation.Token)).ConfigureAwait(false);
        return await FuiHostCalls.Run(() => _runtime.Host.ForkPointsAsync(sessionId, operation.Token)).ConfigureAwait(false);
    }

    public async Task<string> ForkAnySessionAsync(string sessionId, string entryId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        using var operation = BeginOperation(ct);
        var result = string.Equals(sessionId, Id, StringComparison.Ordinal)
            ? await FuiHostCalls.Run(() => _remote.ForkAsync(entryId, operation.Token)).ConfigureAwait(false)
            : await FuiHostCalls.Run(() => _runtime.Host.ForkSessionAsync(sessionId, entryId, operation.Token)).ConfigureAwait(false);
        return result.Session.Id;
    }

    public async Task<string> MoveAnySessionToProjectAsync(string sessionId, string? targetProjectId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        using var operation = BeginOperation(ct);
        if (string.IsNullOrWhiteSpace(targetProjectId))
        {
            SessionOrganizationBridge.PlaceSession(_runtime.Metadata, sessionId, projectId: null, sectionId: null);
            return "已将展示归属改为「无项目」";
        }
        var record = _runtime.Metadata.GetSession(sessionId);
        if (string.Equals(record.ProjectId, targetProjectId, StringComparison.Ordinal))
        {
            SessionOrganizationBridge.PlaceSession(_runtime.Metadata, sessionId, targetProjectId, sectionId: null);
            var info = SessionOrganizationBridge.DescribeProject(_runtime.Metadata, _runtime.Metadata.GetProject(targetProjectId));
            return $"已归入项目「{info.Name}」";
        }
        var moved = await FuiHostCalls.Run(() =>
            _runtime.Host.MoveSessionAsync(sessionId, targetProjectId, targetPath: null, createDirectory: false, operation.Token)).ConfigureAwait(false);
        var loc = moved.TargetSectionName is { Length: > 0 } sec
            ? $"项目「{moved.TargetProjectName}」（分区：{sec}）"
            : $"项目「{moved.TargetProjectName}」";
        return $"已迁移会话至{loc}";
    }

    public void PlaceSessionInSection(string sessionId, string? sectionId) =>
        SessionOrganizationBridge.PlaceSession(_runtime.Metadata, sessionId, projectId: null, sectionId: sectionId);

    public SessionSectionRecord CreateSection(string name) =>
        SessionOrganizationBridge.AddSection(_runtime.Metadata, name);

    public void RenameSection(string sectionId, string name) =>
        SessionOrganizationBridge.RenameSection(_runtime.Metadata, sectionId, name);

    public void SetProjectSection(string projectId, string? sectionId)
    {
        var project = _runtime.Metadata.GetProject(projectId);
        SessionOrganizationBridge.SetProjectSection(_runtime.Metadata, project, sectionId);
    }

    public void DeleteSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (string.Equals(sessionId, Id, StringComparison.Ordinal))
            throw new InvalidOperationException("不能删除当前打开的会话；请先切换到其他会话。");
        var session = _runtime.Metadata.GetSession(sessionId);
        var project = _runtime.Metadata.GetProject(session.ProjectId);
        SessionDeletion.Delete(_runtime.Layout, _runtime.Metadata, project.Path, sessionId);
    }

    public async Task<ITuiSession> OpenNewSessionInProjectAsync(string tabId, string projectPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        using var operation = BeginOperation(ct);
        var normalized = AppDataLayout.NormalizeProjectPath(projectPath);
        return await OpenSelectedAsync(_runtime, normalized, null, operation.Token, clientId: tabId).ConfigureAwait(false);
    }

    public async Task<ITuiSession> SwitchToNewSessionInProjectAsync(string projectPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        using var operation = BeginOperation(ct);
        EnsureIdleForSwitch();
        var normalized = AppDataLayout.NormalizeProjectPath(projectPath);
        if (!SameProject(normalized, Project))
            await _runtime.Extensions.SetProjectAsync(normalized).ConfigureAwait(false);
        return await OpenSelectedAsync(_runtime, normalized, null, operation.Token, clientId: _remote.ClientId).ConfigureAwait(false);
    }
}
