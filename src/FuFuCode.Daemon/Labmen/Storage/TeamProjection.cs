using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

// Preserve array order, including deletions and replacements. A normal append stores only the new item.
internal sealed record TeamChanges<T>(int Length, Dictionary<int, T> Items)
{
    public static TeamChanges<T>? Diff(T[] before, T[] after, Func<T, T, bool>? equal = null)
    {
        Dictionary<int, T>? items = null;
        for (int i = 0; i < after.Length; i++)
            if (i >= before.Length || !(equal?.Invoke(before[i], after[i]) ?? EqualityComparer<T>.Default.Equals(before[i], after[i])))
                (items ??= [])[i] = after[i];
        return items is null && before.Length == after.Length ? null : new(after.Length, items ?? []);
    }

    public T[] Apply(T[] previous)
    {
        if (Length < 0 || Length > (long)previous.Length + Items.Count)
            throw new InvalidDataException("Invalid Labmen collection length.");
        var result = new T[Length];
        Array.Copy(previous, result, Math.Min(previous.Length, Length));
        foreach (var (index, value) in Items)
        {
            if ((uint)index >= Length || value is null) throw new InvalidDataException("Invalid Labmen item.");
            result[index] = value;
        }
        for (var i = previous.Length; i < Length; i++)
            if (result[i] is null) throw new InvalidDataException("Missing Labmen item.");
        return result;
    }
}

internal sealed record TeamEvent(int Version, long Seq, string TeamId, string Kind, DateTimeOffset Time,
    string? Goal, string? DoneWhen, bool DoneWhenChanged, TeamChanges<TeamMember>? Members,
    TeamChanges<TeamEdge>? Edges, TeamChanges<TeamNotice>? Inbox, TeamChanges<BoardEntry>? Board,
    TeamNotice? Notice, bool AfterRestart, bool? Headless = null, string? KeepAlive = null, TeamNotice[]? Intents = null);

internal sealed class TeamProjection
{
    private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TeamNotice> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _summoned = new(StringComparer.Ordinal);
    public bool WasSummoned(string member) => _summoned.Contains(member);
    private readonly TeamActivity _activity = new();
    private DateTimeOffset _start;
    public TeamSnapshot? Current { get; private set; }
    public long Sequence { get; private set; }
    public long Bytes { get; set; }
    public bool AfterRestart { get; set; }
    public bool IsPending(string deliveryId) => _pending.ContainsKey(deliveryId);
    public TeamNotice[] Pending() => _pending.Values.Select(CloneNotice).ToArray();

    // Callers build new snapshots by editing arrays. Never share those arrays with the replay baseline.
    private static TeamNotice CloneNotice(TeamNotice n) => n with { Refs = n.Refs?.ToArray() };
    private static BoardEntry CloneEntry(BoardEntry b) => b with
    {
        Refs = b.Refs?.ToArray(), Tags = b.Tags?.ToArray(), Supersedes = b.Supersedes?.ToArray()
    };
    private static TeamMember FreezeIdentity(TeamMember m, string teamId)
    {
        if (m.Identity is not { } identity) return m;
        var permissions = identity.Permissions;
        var dispatch = permissions.Dispatch;
        return m with { Identity = identity with
        {
            TeamId = string.IsNullOrWhiteSpace(identity.TeamId) ? teamId : identity.TeamId,
            OperatorChain = Array.AsReadOnly(identity.OperatorChain.ToArray()),
            Scope = Array.AsReadOnly(identity.Scope.ToArray()),
            Permissions = permissions with { Dispatch = dispatch with
            {
                AllowedModels = Array.AsReadOnly(dispatch.AllowedModels.ToArray())
            } }
        } };
    }
    public static TeamSnapshot Copy(TeamSnapshot s) => s with
    {
        Members = s.Members.Select(m => m with { Tools = m.Tools?.ToArray(), Excluded = m.Excluded?.ToArray() }).ToArray(),
        Edges = [.. s.Edges], Inbox = s.Inbox.Select(CloneNotice).ToArray(),
        Board = s.Board.Select(CloneEntry).ToArray()
    };

    private static bool Same(string[]? a, string[]? b) => a == b || (a != null && b != null && a.SequenceEqual(b));
    private static bool SameMember(TeamMember a, TeamMember b) => a == b ||
        (a with { Tools = b.Tools, Excluded = b.Excluded } == b && Same(a.Tools, b.Tools) && Same(a.Excluded, b.Excluded));
    private static bool SameNotice(TeamNotice a, TeamNotice b) => a == b ||
        (a with { Refs = b.Refs } == b && Same(a.Refs, b.Refs));
    private static bool SameEntry(BoardEntry a, BoardEntry b) => a == b ||
        (a with { Refs = b.Refs, Tags = b.Tags, Supersedes = b.Supersedes } == b &&
         Same(a.Refs, b.Refs) && Same(a.Tags, b.Tags) && Same(a.Supersedes, b.Supersedes));

    public TeamEvent Diff(string kind, TeamSnapshot next, TeamNotice? notice, TeamNotice[]? intents = null)
    {
        // A batch is a single journal commit: no child can outlive the delivery intent that names
        // its actual prompt, even if the daemon loses power while writing the next record.
        if (intents != null && (kind is not ("summon" or "settled") || notice != null ||
            intents.Select(n => n.DeliveryId).Distinct(StringComparer.Ordinal).Count() != intents.Length ||
            intents.Any(n => string.IsNullOrWhiteSpace(n.DeliveryId) || IsPending(n.DeliveryId) || _delivered.Contains(n.DeliveryId))))
            throw new ArgumentException("Invalid batched delivery intents.", nameof(intents));
        if (kind is "intent" or "delivered")
        {
            if (string.IsNullOrWhiteSpace(notice?.Id)) throw new ArgumentException("Missing delivery ID.", nameof(notice));
            if (kind == "intent" && _pending.TryGetValue(notice.DeliveryId, out var existing) && !SameNotice(existing, notice))
                throw new InvalidOperationException("A pending message ID cannot be reassigned.");
        }
        var before = Current;
        // Never import transient phase labels back into a journal through a client snapshot.
        var members = next.Members;
        if (members.Any(m => m.Activity != null)) members = members.Select(m => m with { Activity = null }).ToArray();
        var at = next.Updated == default ? DateTimeOffset.UtcNow : next.Updated;
        if (before != null && at < before.Updated) at = before.Updated;
        return new(1, Sequence + 1, next.Id, kind, at, before?.Goal == next.Goal ? null : next.Goal,
            before?.DoneWhen == next.DoneWhen ? null : next.DoneWhen, before?.DoneWhen != next.DoneWhen,
            TeamChanges<TeamMember>.Diff(before?.Members ?? [], members, SameMember),
            TeamChanges<TeamEdge>.Diff(before?.Edges ?? [], next.Edges),
            TeamChanges<TeamNotice>.Diff(before?.Inbox ?? [], next.Inbox, SameNotice),
            TeamChanges<BoardEntry>.Diff(before?.Board ?? [], next.Board, SameEntry),
            notice is null ? null : CloneNotice(notice), AfterRestart,
            before is null ? (next.Headless ? true : null) : before.Headless == next.Headless ? null : next.Headless,
            (before?.KeepAlive ?? "auto") == next.KeepAlive ? null : next.KeepAlive, intents?.Select(CloneNotice).ToArray());
    }

    public void Apply(TeamEvent e)
    {
        var old = Current;
        if (e.Version != 1 || e.Seq != Sequence + 1 || (old != null && old.Id != e.TeamId))
            throw new InvalidDataException($"Invalid Labmen log version, team or sequence at {e.TeamId}/{e.Seq}.");
        if (old is null) _start = e.Time;
        var members = e.Members?.Apply(old?.Members ?? []) ?? old?.Members ?? [];
        if (e.Members is { } changes)
            foreach (int i in changes.Items.Keys) members[i] = FreezeIdentity(members[i], e.TeamId);
        var prior = old?.Members ?? [];
        if (e.Kind == "summon")
            foreach (var member in members.Skip(prior.Length))
                if (member.OperatorId != null && member.Identity?.TeamId == e.TeamId && member.Identity.MemberId == member.Id)
                    _summoned.Add(member.Id);
        var b = old?.Bill ?? new TeamBill(0, 0, 0, 0, 0, 0, 0, 0, 0);
        var elapsed = old is null ? 0 : Math.Max(0, (e.Time - old.Updated).TotalSeconds);
        var wall = Math.Max(0, (e.Time - _start).TotalSeconds);
        // A restarted process cannot charge the gap since the last durable observation as active work.
        var active = b.ActiveSeconds + (e.AfterRestart ? 0 : elapsed * prior.Count(m => m.State == "running"));
        var waiting = b.WaitSeconds + (e.AfterRestart ? 0 : elapsed * prior.Count(m => m.State is "suspended" or "waiting" || m.WaitingFor != null));
        var previousStates = prior.ToDictionary(m => m.Id, m => m.State, StringComparer.Ordinal);
        int Entered(string state) => members.Count(m => m.State == state && previousStates.GetValueOrDefault(m.Id) != state);
        int messages = b.Messages, questions = b.Questions;
        if (e.Intents != null)
            foreach (var intent in e.Intents)
                if (!_delivered.Contains(intent.DeliveryId)) _pending.TryAdd(intent.DeliveryId, intent);
        if (e.Notice is { } n)
        {
            if (e.Kind == "intent" && !_delivered.Contains(n.DeliveryId)) _pending.TryAdd(n.DeliveryId, n);
            if (e.Kind == "delivered" && _delivered.Add(n.DeliveryId))
            {
                _pending.Remove(n.DeliveryId);
                messages++;
                if (n.Delivery == "ask") questions++;
            }
        }
        // A canceled or failed receiver (or an explicitly stopped root / canceled wait) no longer has a deliverable intent.
        // Derive this from the same transition on replay, without inventing a successful receipt or incrementing Messages.
        if ((e.Members != null || e.Kind is "root-stopped" or "wait-canceled") && _pending.Count > 0)
        {
            var terminal = members.Where(m => m.State is "ended" or "canceled" or "failed" ||
                e.Kind == "root-stopped" && m.OperatorId == null).Select(m => m.Id).ToHashSet();
            var waitCanceledMember = e.Kind == "wait-canceled" ? e.Notice?.To : null;
            foreach (var item in _pending.Values.Where(n => terminal.Contains(n.To) ||
                         n.Delivery == "ask" && terminal.Contains(n.From) ||
                         waitCanceledMember != null && (n.Delivery == "reply" && n.To == waitCanceledMember ||
                             n.Delivery == "ask" && n.From == waitCanceledMember)).ToArray()) _pending.Remove(item.DeliveryId);
        }
        var bill = new TeamBill(wall, active, wall == 0 ? 0 : active / wall, members.Sum(m => m.Tokens),
            messages, questions, b.Failures + Entered("failed"), b.Cancellations + Entered("canceled"), waiting);
        var inbox = e.Inbox?.Apply(old?.Inbox ?? []) ?? old?.Inbox ?? [];
        // If the host closed a question before the original handoff (e.g. the sole response
        // route expired), replay must not dispatch the stale ask or manufacture a receipt.
        if (e.Inbox != null && old != null && _pending.Values.Any(item => item.Delivery == "ask"))
        {
            var open = inbox.Where(item => item.Delivery == "ask").Select(item => item.DeliveryId).ToHashSet(StringComparer.Ordinal);
            foreach (var question in old.Inbox.Where(item => item.Delivery == "ask" && !open.Contains(item.DeliveryId)))
                _pending.Remove(question.DeliveryId);
        }
        bill = _activity.Advance(b, bill, old, members, inbox, e, e.AfterRestart ? 0 : elapsed, messages != b.Messages);
        Current = new(e.TeamId, e.Goal ?? old?.Goal ?? throw new InvalidDataException("Missing team goal."), e.Time,
            members, e.Edges?.Apply(old?.Edges ?? []) ?? old?.Edges ?? [],
            inbox, e.Board?.Apply(old?.Board ?? []) ?? old?.Board ?? [],
            bill, e.DoneWhenChanged ? e.DoneWhen : old?.DoneWhen, e.Headless ?? old?.Headless ?? false, e.KeepAlive ?? old?.KeepAlive ?? "auto");
        Sequence = e.Seq;
        AfterRestart = false;
    }
}
