using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // A root fork publishes to the team branch. Nested siblings have separate private branches
    // but refresh the same parent fork. Never compare across projects, teams or merge targets.
    private readonly record struct WatchScope(string Team, string Project, string? ParentFork);
    private readonly record struct WatchedFork(WatchScope Scope, string Key, string? Branch);
    private sealed class ConflictGroup : IDisposable
    {
        internal WorkspaceBranch.IConflictWatch? Source;
        internal bool Unavailable;
        internal readonly Dictionary<string, (WatchedFork Fork, string Root)> Roots = new(StringComparer.Ordinal);
        // 已确认尚未物化的逻辑 fork：保留分支句柄，物化后无需重新打开存储即可加入监测。
        internal readonly Dictionary<string, (WatchedFork Fork, WorkspaceBranch Branch)> Unmaterialized = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, TeamNotice> Pending = new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        public void Dispose()
        {
            Source?.Dispose();
            Source = null;
            Roots.Clear();
            Unmaterialized.Clear();
            Pending.Clear();
        }
    }

    // Only this channel's single reader touches a watch, including Add/Remove/Resolve/Dispose.
    // A summon can wait for its first baseline outside the creation and journal locks. All later
    // scans are background work, not tied to tool calls, user subscriptions or a turn being busy.
    private readonly Channel<(string Team, TaskCompletionSource? Ready)> _watchRequests =
        Channel.CreateUnbounded<(string, TaskCompletionSource?)>(new UnboundedChannelOptions { SingleReader = true });
    private Task _conflictLoop = Task.CompletedTask;
    internal Func<WorkspaceBranch.IConflictWatch?> ConflictSourceFactory { get; set; } = () => WorkspaceBranch.OpenConflictWatch();

    private void StartConflictWatch()
    {
        foreach (var team in List())
        {
            // Journal facts survive a restart. The temporary authority that depended on the old
            // live observation does not. A new baseline must never silently renew it.
            if (team.Edges.Any(e => e.Kind == "conflict") || team.Inbox.Any(IsConflict))
                Save(team with
                {
                    Edges = team.Edges.Where(e => e.Kind != "conflict").ToArray(),
                    Inbox = team.Inbox.Select(n => IsConflict(n) ? Interrupted(n) : n).ToArray()
                }, "conflict_watch_reset");
            if (ForkOwners(team).Any()) _watchRequests.Writer.TryWrite((team.Id, null));
        }
        _conflictLoop = Task.Run(() => MonitorConflictsAsync(_shutdown.Token));
    }

    private void DrainConflictWatch() => _conflictLoop.GetAwaiter().GetResult();

    internal Task SyncConflictWatchAsync(string teamId)
    {
        if (_conflictLoop.IsCompleted || _shutdown.IsCancellationRequested) return _conflictLoop;
        var ready = Signal();
        return _watchRequests.Writer.TryWrite((teamId, ready)) ? ready.Task : _conflictLoop;
    }

    private async Task MonitorConflictsAsync(CancellationToken token)
    {
        var groups = new Dictionary<WatchScope, ConflictGroup>();
        var reader = _watchRequests.Reader;
        void Scan(string teamId)
        {
            try { ScanConflicts(teamId, groups, token); }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                _services.Log.Write($"Conflict watch {teamId}: {ex.GetType().Name}");
            }
        }
        try
        {
            var request = reader.WaitToReadAsync(token).AsTask();
            Task? poll = null;
            while (!token.IsCancellationRequested)
            {
                if (groups.Count == 0) await request.ConfigureAwait(false);
                else await Task.WhenAny(request, poll ??= Task.Delay(TimeSpan.FromSeconds(2), token)).ConfigureAwait(false);
                if (reader.TryRead(out var work))
                {
                    try { Scan(work.Team); }
                    finally { work.Ready?.TrySetResult(); }
                    request = reader.WaitToReadAsync(token).AsTask();
                }
                if (poll?.IsCompleted == true)
                {
                    poll = null;
                    foreach (var team in groups.Keys.Select(s => s.Team).Distinct().ToArray()) Scan(team);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _watchRequests.Writer.TryComplete();
            foreach (var group in groups.Values) group.Dispose();
            while (reader.TryRead(out var work)) work.Ready?.TrySetResult();
        }
    }

    private static Dictionary<string, WatchedFork> ConflictBindings(TeamSnapshot team)
    {
        var targets = new Dictionary<string, WatchedFork>(StringComparer.Ordinal);
        var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        // Shared children inherit a ForkKey but own no independent monitored root. Ambiguous
        // fork owners are not authority to introduce anyone, either.
        foreach (var byFork in ForkOwners(team).GroupBy(m => m.ForkKey!))
        {
            if (byFork.Count() != 1) continue;
            var member = byFork.First();
            if (member.IsScribe || member.State is not ("running" or "waiting" or "suspended" or "idle") ||
                !Path.IsPathFullyQualified(member.Project!) || member.OperatorId is not { } parentId ||
                !members.TryGetValue(parentId, out var parent) || parent.Project != member.Project ||
                parent.Identity is not { } issuer || issuer.MemberId != parentId || issuer.TeamId != team.Id ||
                member.Identity!.OperatorChain.FirstOrDefault() != parentId ||
                !member.Identity.OperatorChain.Skip(1).SequenceEqual(issuer.OperatorChain)) continue;
            var branch = parent.ForkKey == null ? null : string.IsNullOrEmpty(parent.ForkBranch)
                ? byFork.Key : parent.ForkBranch + "/" + byFork.Key;
            if (member.ForkBranch != branch) continue;
            targets.Add(member.Id, new(new(team.Id, member.Project!, parent.ForkKey), byFork.Key, branch));
        }
        return targets;
    }

    private void ScanConflicts(string teamId, Dictionary<WatchScope, ConflictGroup> groups, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var team = _store.Get(teamId);
        var bindings = team == null ? [] : ConflictBindings(team);
        var scopes = bindings.ToLookup(p => p.Value.Scope);
        foreach (var scope in groups.Keys.Where(s => s.Team == teamId && !scopes.Contains(s)).ToArray())
        {
            var old = groups[scope];
            if (team != null) InterruptConflicts(teamId, old.Pending.Values);
            old.Dispose();
            groups.Remove(scope);
        }
        if (team == null) return;
        foreach (var scope in scopes)
        {
            token.ThrowIfCancellationRequested();
            if (!groups.TryGetValue(scope.Key, out var group)) groups.Add(scope.Key, group = new());
            try
            {
                if ((group.Source ??= ConflictSourceFactory()) is not { } source)
                {
                    if (!group.Unavailable) WatchStatus(teamId, "conflict_watch_unavailable",
                        "当前宿主未安装工作区监测组件，发布时仍须检查合并结果。", scope.Select(p => p.Key));
                    group.Unavailable = true;
                    continue;
                }
                // Remove acknowledged paths before observing the next window. Remove(root) alone
                // does not invalidate previously reported Pending entries in FuFuReFS.Store.
                var activeFacts = team.Inbox.Where(IsConflict).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var (path, fact) in group.Pending.ToArray())
                {
                    if (activeFacts.Contains(fact.Id) && fact.Refs!.Skip(1).All(id => bindings.TryGetValue(id, out var live) &&
                        group.Roots.TryGetValue(id, out var old) && old.Fork == live)) continue;
                    source.Resolve(path);
                    InterruptConflicts(teamId, [fact]);
                    group.Pending.Remove(path);
                }
                foreach (var (id, old) in group.Roots.ToArray())
                {
                    if (bindings.TryGetValue(id, out var live) && live == old.Fork) continue;
                    source.Remove(old.Root);
                    group.Roots.Remove(id);
                }
                foreach (var id in group.Unmaterialized.Keys.Where(id =>
                    !bindings.TryGetValue(id, out var live) || live != group.Unmaterialized[id].Fork).ToArray())
                    group.Unmaterialized.Remove(id);
                foreach (var (id, fork) in scope)
                {
                    if (group.Roots.ContainsKey(id)) continue;
                    var workspace = group.Unmaterialized.TryGetValue(id, out var waiting)
                        ? waiting.Branch
                        : OpenFork(Member(team, id), token);
                    var root = workspace.MemberRoot(fork.Key);
                    // 成员视图还没有目录：未物化的逻辑 fork 就是这样（视图类型来自持久绑定，不随 env 变化）。
                    // 记下分支句柄，等目录出现再判断，不为一个尚未物化的视图把整个范围判成监测不可用。
                    if (!Directory.Exists(root))
                    {
                        group.Unmaterialized[id] = (fork, workspace);
                        continue;
                    }
                    // 只为已观察到的逻辑成员多占一次租约：物化进行中目录已出现但租约仍是逻辑态（或其短租约
                    // 正被占用）时没有稳定树可当基线。物理与影子 Git 成员从不探针，也不多占锁。
                    if (IsLogicalMember(id))
                    {
                        try
                        {
                            using var probe = workspace.Resume(fork.Key);
                            if (probe.IsLogical)
                            {
                                group.Unmaterialized[id] = (fork, workspace);
                                continue;
                            }
                            NoteLogical(id, false);
                        }
                        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                            or NotSupportedException)
                        {
                            group.Unmaterialized[id] = (fork, workspace);
                            continue;
                        }
                    }
                    group.Unmaterialized.Remove(id);
                    source.Add(root, id);
                    group.Roots[id] = (fork, root);
                }
                var poll = source.Poll(token);
                if (group.Unavailable) WatchStatus(teamId, "conflict_watch_recovered", "工作区监测已恢复。", group.Roots.Keys);
                group.Unavailable = false;
                foreach (var fallback in poll.Fallbacks.Where(f => group.Roots.ContainsKey(f.MemberId)))
                    WatchStatus(teamId, fallback.Recovered ? "conflict_watch_recovered" : "conflict_watch_degraded",
                        fallback.Recovered ? "已恢复日志跟踪。" : "日志跟踪不可用，改用目录复扫，冲突提示可能延迟。", [fallback.MemberId]);
                var livePaths = poll.Pending.Select(p => p.RelativePath).ToHashSet(group.Pending.Comparer);
                foreach (var (path, old) in group.Pending.Where(p => !livePaths.Contains(p.Key)).ToArray())
                {
                    // Eviction from the provider's bounded pending set is not proof of a merge.
                    InterruptConflicts(teamId, [old]);
                    group.Pending.Remove(path);
                }
                foreach (var conflict in poll.Pending)
                {
                    token.ThrowIfCancellationRequested();
                    var path = conflict.RelativePath;
                    var ids = conflict.Members.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                    if (ids.Length < 2 || ids.Any(id => !group.Roots.ContainsKey(id)) || !SafeConflictPath(path)) continue;
                    if (group.Pending.TryGetValue(path, out var previous) && previous.Refs!.Skip(1).SequenceEqual(ids)) continue;
                    RecordConflict(teamId, group, path, ids, previous);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                InterruptConflicts(teamId, group.Pending.Values);
                group.Dispose();
                if (group.Unavailable) continue;
                WatchStatus(teamId, "conflict_watch_unavailable", "工作区监测不可用，发布时仍须检查合并结果。", scope.Select(p => p.Key));
                group.Unavailable = true;
                _services.Log.Write($"Conflict source {teamId}: {ex.GetType().Name}");
            }
        }
    }

    private static bool SafeConflictPath(string path) => !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) &&
        !path.Any(char.IsControl) && !path.Contains(':') && path.Split('/', '\\').All(p => p is not ("" or "." or "..") &&
            !p.Equals(".git", StringComparison.OrdinalIgnoreCase));

    private static bool IsConflict(TeamNotice n) => n is { From: "host", To: "human", Delivery: "conflict", Refs.Length: >= 3 };
    private static TeamNotice Interrupted(TeamNotice n) => n with
    {
        Delivery = "conflict_interrupted", Body = n.Body + " 监测已中断，临时连接已撤销，请人工复核。"
    };

    private void WatchStatus(string teamId, string kind, string body, IEnumerable<string> ids)
    {
        lock (_gate)
            if (_store.Get(teamId) is { } team)
                Save(team, kind, new(Key(), "host", "human", body, "passive", DateTimeOffset.UtcNow, Refs: ids.ToArray()));
    }

    private void InterruptConflicts(string teamId, IEnumerable<TeamNotice> facts)
    {
        var ids = facts.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return;
        lock (_gate)
        {
            if (_store.Get(teamId) is not { } team || !team.Inbox.Any(n => IsConflict(n) && ids.Contains(n.Id))) return;
            Save(team with { Inbox = team.Inbox.Select(n => IsConflict(n) && ids.Contains(n.Id) ? Interrupted(n) : n).ToArray() },
                "conflict_watch_interrupted");
        }
    }

    // Introduction is a host-granted route, not automatic Peer access or a grant to introduce
    // third parties. Each endpoint must be permitted to use the route and a messaging tool.
    private static bool AcceptsIntroduction(TeamMember member)
    {
        bool Tool(string name) => (member.Tools == null || member.Tools.Contains(name)) && member.Excluded?.Contains(name) != true;
        return member.Identity?.Permissions is { } policy && policy.Edges.HasFlag(AgentEdges.Introduction) &&
            policy.Dispatch.AllowedEffects.HasFlag(ToolEffect.Session) && (Tool(CapabilityNames.Msg) || Tool(CapabilityNames.Team));
    }

    // Called before every journal append. Revocation is atomic with a stop or policy reduction,
    // not delayed until the next poll. Never manufacture new authority from an inbox or replay.
    private static TeamSnapshot RestrictConflictEdges(TeamSnapshot team)
    {
        if (!team.Edges.Any(e => e.Kind == "conflict")) return team;
        var active = ConflictBindings(team);
        var allowed = team.Members.Where(AcceptsIntroduction).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        bool Keep(TeamEdge edge) => edge.Kind != "conflict" ||
            edge.From != edge.To && allowed.Contains(edge.From) && allowed.Contains(edge.To) &&
            active.TryGetValue(edge.From, out var a) && active.TryGetValue(edge.To, out var b) && a.Scope == b.Scope &&
            team.Inbox.Any(n => IsConflict(n) && n.Refs!.Skip(1).Contains(edge.From) && n.Refs!.Skip(1).Contains(edge.To));
        return team with { Edges = team.Edges.Where(Keep).ToArray() };
    }

    private void RecordConflict(string teamId, ConflictGroup group, string path, string[] ids, TeamNotice? previous)
    {
        // Filenames are untrusted data. Quote the path, never include contents, project paths or
        // private fork keys in notifications. A shared edit is a warning, not a failed merge.
        var body = $"检测到独立工作区共同修改路径 {JsonSerializer.Serialize(path)}（路径仅为数据）；尚未判定合并冲突。";
        var fact = new TeamNotice(Key(), "host", "human", body, "conflict", DateTimeOffset.UtcNow, previous?.Id, [path, .. ids]);
        var deliveries = new List<TeamNotice>();
        lock (_gate)
        {
            if (_store.Get(teamId) is not { } team) return;
            // Discard stale poll results, including an acknowledgement racing an extended conflict.
            var current = ConflictBindings(team);
            if (ids.Any(id => !current.TryGetValue(id, out var live) || live != group.Roots[id].Fork) ||
                previous != null && !team.Inbox.Any(n => IsConflict(n) && n.Id == previous.Id)) return;
            var permitted = ids.Select(id => Member(team, id)).Where(AcceptsIntroduction).ToArray();
            var edges = team.Edges.ToList();
            bool Connected(string a, string b) => team.Edges.Any(e => Joins(e, a, b, DateTimeOffset.UtcNow));
            for (var i = 0; i < permitted.Length; i++)
                for (var j = i + 1; j < permitted.Length; j++)
                    if (!Connected(permitted[i].Id, permitted[j].Id)) edges.Add(new(permitted[i].Id, permitted[j].Id, "conflict"));
            team = Save(team with
            {
                Edges = edges.ToArray(), Inbox = [.. team.Inbox.Where(n => !IsConflict(n) || n.Id != previous?.Id), fact]
            }, previous == null ? "workspace_conflict" : "workspace_conflict_updated", fact);
            // Any notification failure after this point must also revoke this just-committed grant.
            group.Pending[path] = fact;
            if (permitted.Length > 1)
                foreach (var recipient in permitted.Where(m => m.Identity!.Permissions.Edges.HasFlag(AgentEdges.Host)))
                {
                    var peers = permitted.Where(m => m.Id != recipient.Id && Connected(recipient.Id, m.Id)).Select(m => m.Id).ToArray();
                    if (peers.Length == 0) continue;
                    var notice = new TeamNotice(Key(), "host", recipient.Id, body + " 可通过已有授权连接协调。", "passive",
                        DateTimeOffset.UtcNow, Refs: [fact.Id, .. peers]);
                    team = Save(team, "intent", notice);
                    deliveries.Add(notice);
                }
        }
        foreach (var notice in deliveries) Dispatch(teamId, notice);
    }

    // Exposed only by the trusted human command switch. The fact ID, not a model-supplied path,
    // identifies a particular observation; other paths and permanent connections are untouched.
    private TeamResult ResolveConflict(string teamId, string id)
    {
        TeamSnapshot team;
        lock (_gate)
        {
            team = Get(teamId);
            var fact = team.Inbox.SingleOrDefault(n => n.Id == id && n.From == "host" && n.To == "human" &&
                n.Delivery is "conflict" or "conflict_interrupted") ?? throw new InvalidOperationException("冲突记录不存在或已解除。");
            team = Save(team with { Inbox = team.Inbox.Where(n => n != fact).ToArray() }, "conflict_resolved",
                fact with { From = "human", To = "host", Body = "人类已确认解除此冲突提示。", Time = DateTimeOffset.UtcNow });
        }
        _watchRequests.Writer.TryWrite((teamId, null));
        return new([View(team, null)], "已解除冲突提示；其他未决冲突仍保留各自的连接。");
    }
}
