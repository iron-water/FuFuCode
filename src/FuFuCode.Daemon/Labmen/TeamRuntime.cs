using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Only state transitions run under the journal lock. Never wait for an agent, a tool or a turn slot there.</summary>
internal sealed partial class TeamRuntime : IDisposable
{
    private readonly SessionHub _hub;
    private readonly HostServices _services;
    private readonly TeamStore _store;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _creation = new(1);
    private readonly AsyncLocal<TeamMember?> _creating = new();
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _changed = Signal();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TeamHooks Hooks { get; }
    internal TeamRuntime(SessionHub hub, HostServices services)
    {
        _hub = hub;
        _services = services;
        _store = new(services.Manager.Layout.Root);
        Hooks = new(this);
        services.Teams = this;
        foreach (var team in List())
            if (team.Members.Any(m => m.State == "running"))
                Save(team with { Members = team.Members.Select(m => m.State == "running" ? m with { State = "suspended" } : m).ToArray() }, "suspended");
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        lock (_gate) { _changed.TrySetCanceled(); _store.Dispose(); }
    }

    internal TeamSnapshot[] List() => _store.List();
    private TeamSnapshot Get(string id) => _store.Get(id) ?? throw new KeyNotFoundException("未知团队。");
    private static TeamMember Member(TeamSnapshot team, string? id) => team.Members.FirstOrDefault(m => m.Id == id)
        ?? throw new UnauthorizedAccessException("目标不在团队内。");
    private static TeamSnapshot Replace(TeamSnapshot team, TeamMember member) =>
        team with { Members = team.Members.Select(m => m.Id == member.Id ? member : m).ToArray() };
    private static string Key() => Guid.NewGuid().ToString("N");
    private static string Require(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException("缺少必要参数。");
    private TeamSnapshot Save(TeamSnapshot team, string kind, TeamNotice? notice = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        _store.Append(team.Id, kind, team with { Updated = DateTimeOffset.UtcNow }, notice);
        _changed.TrySetResult();
        _changed = Signal();
        return Get(team.Id);
    }
    private TeamSnapshot Resolve(string? id, string? actor)
    {
        var team = id is not null ? Get(id) : List().FirstOrDefault(t => t.Members.Any(m => m.Id == actor))
            ?? throw new InvalidOperationException("请先调集团队或指定 teamId。");
        if (actor != null) Member(team, actor);
        return team;
    }

    internal async Task<TeamResult> ExecuteAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (command.Action == "list") return new(List().Where(t => actor == null || t.Members.Any(m => m.Id == actor)).Select(t => View(t, actor)).ToArray());
        if (command.Action == "summon") return await SummonAsync(command, actor, token);
        if (command.Action == "policy") return await PolicyAsync(command, actor, token);
        if (command.Action == "attach") return await AttachAsync(command, actor, token);
        var team = Resolve(command.TeamId, actor);
        switch (command.Action)
        {
            case "status": case "observe": case "bill": case "read_result": case "board_list":
                if (command.MemberId != null) Member(team, command.MemberId);
                return new([View(team, actor)]);
            case "read": return new([], Entry: team.Board.Single(e => e.Id == Require(command.Id)));
            case "wait": return await WaitAsync(team.Id, command, actor, token);
            case "send": case "steer": case "ask": case "reply": return await RouteAsync(team.Id, command, actor, token);
            case "stop": return await StopAsync(team.Id, Require(command.MemberId), actor, token);
            case "publish": return Publish(team, Require(command.MemberId), actor, token);
        }
        lock (_gate)
        {
            team = Get(team.Id);
            if (command.Action == "post")
            {
                var title = Require(command.Title);
                var body = Require(command.Body);
                if (title.Length > 256 || title.Contains('\n') || title.Contains('\r') || body.Length > 8192)
                    throw new ArgumentException("标题限一行 256 字，正文限 8192 字。");
                if (command.Supersedes?.Any(id => !team.Board.Any(e => e.Id == id)) == true) throw new ArgumentException("未知的被替代条目。");
                var entry = new BoardEntry(Key(), actor ?? "human", DateTimeOffset.UtcNow, title, body, command.Refs, command.Tags, command.Supersedes);
                PinBoardRefs(team, entry);
                team = Save(team with { Board = [.. team.Board, entry] }, "post");
                return new([View(team, actor)], Entry: entry);
            }
            if (command.Action == "connect")
            {
                var a = Member(team, command.MemberId);
                var b = Member(team, command.OtherId);
                if (a == b || actor != null && (!Linked(team, actor, a.Id) || !Linked(team, actor, b.Id) ||
                    !Allowed(Member(team, actor), AgentGrants.Introduce))) throw new UnauthorizedAccessException("无权引介。");
                if (!Linked(team, a.Id, b.Id))
                    team = Save(team with { Edges = [.. team.Edges, new(a.Id, b.Id, "introduction",
                        command.TimeoutSeconds is > 0 ? DateTimeOffset.UtcNow.AddSeconds(command.TimeoutSeconds.Value) : null)] }, "connect");
                return new([View(team, actor)]);
            }
            throw new ArgumentException("未知团队命令。");
        }
    }

    private static bool Allowed(TeamMember m, AgentGrants grant) => (m.Identity?.Permissions.Grants ?? AgentGrants.Default).HasFlag(grant);
    private static bool Linked(TeamSnapshot team, string from, string to) => team.Edges.Any(e =>
        (e.From == from && e.To == to || e.From == to && e.To == from) && (e.Expires == null || e.Expires > DateTimeOffset.UtcNow));
    private static TeamSnapshot View(TeamSnapshot t, string? actor)
    {
        var hidden = t.Board.SelectMany(e => e.Supersedes ?? []).ToHashSet();
        return t with
        {
            Board = t.Board.Where(e => !hidden.Contains(e.Id)).Select(e => e with { Body = null }).ToArray(),
            Inbox = t.Inbox.Where(n => actor == null || n.To == actor || n.From == actor).ToArray(),
            Members = t.Members.Select(m => m with { Project = null, ForkKey = null, Identity = null,
                Result = actor == null || actor == m.Id || Linked(t, actor, m.Id) ? m.Result : null }).ToArray()
        };
    }
}
