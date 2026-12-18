using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Daemon;

/// <summary>One durable append per transition. The daemon's data-root lock excludes other writers.</summary>
internal sealed class TeamStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TeamProjection> _teams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TeamProjection Team, int Position)> _membership = new(StringComparer.Ordinal);
    private readonly string _root;
    private TeamIndex? _index;
    private bool _disposed;

    public TeamStore(string root)
    {
        _root = Directory.CreateDirectory(Path.Combine(root, "teams")).FullName;
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            var path = Path.Combine(dir, "team.jsonl");
            if (!File.Exists(path)) continue;
            var team = Replay(path);
            if (team.Current is not { } s) continue;
            if (LogPath(s.Id) != path || !_teams.TryAdd(s.Id, team))
                throw new InvalidDataException($"Mismatched Labmen log: {path}");
            for (int i = 0; i < s.Members.Length; i++)
                if (!_membership.TryAdd(s.Members[i].Id, (team, i))) throw new InvalidDataException("Ambiguous team member binding.");
        }
        try { _index = new(Path.Combine(_root, "index.sqlite"), _teams.Values.Select(p => p.Current!)); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException) { DisableIndex(ex); }
    }

    private void DisableIndex(Exception ex)
    {
        Trace.TraceWarning("Labmen index unavailable. Using replayed teams until restart. {0}", ex.Message);
        _index?.Dispose();
        _index = null;
    }

    // IDs can originate in client requests. They never become path components verbatim.
    private string LogPath(string id) => Path.Combine(_root,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))), "team.jsonl");

    // Apply replaces snapshots instead of mutating prior arrays. Capture references under the
    // writer lock and detach them outside it, including the potentially large inbox and board.
    public TeamSnapshot[] List()
    {
        TeamSnapshot[]? ordered = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_index != null)
            {
                try { ordered = _index.List(_teams); }
                catch (Exception ex) when (ex is SqliteException or InvalidDataException) { DisableIndex(ex); }
            }
            ordered ??= _teams.Values.Select(t => t.Current!).OrderByDescending(s => s.Updated)
                .ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        }
        for (int i = 0; i < ordered.Length; i++) ordered[i] = TeamProjection.Copy(ordered[i]);
        return ordered;
    }

    public TeamSnapshot? Get(string id)
    {
        TeamSnapshot? snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            snapshot = _teams.GetValueOrDefault(id)?.Current;
        }
        return snapshot is null ? null : TeamProjection.Copy(snapshot);
    }

    public TeamSnapshot? ForMember(string id)
    {
        TeamSnapshot? snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            snapshot = _membership.TryGetValue(id, out var binding) ? binding.Team.Current : null;
        }
        return snapshot is null ? null : TeamProjection.Copy(snapshot);
    }

    // Resolving the current identity is on every permission check. Do not copy every teammate,
    // inbox and board entry just to return one member. Never expose mutable baseline arrays.
    public TeamMember? Binding(string id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_membership.TryGetValue(id, out var binding)) return null;
            return Detach(binding.Team.Current!.Members[binding.Position]);
        }
    }

    internal HashSet<string> AllMemberIds()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new HashSet<string>(_membership.Keys, StringComparer.Ordinal);
        }
    }

    private static TeamMember Detach(TeamMember m) => m.Tools is { Length: > 0 } || m.Excluded is { Length: > 0 }
        ? m with { Tools = m.Tools?.ToArray(), Excluded = m.Excluded?.ToArray() } : m;

    public bool WasSummoned(string id, string member)
    {
        lock (_gate) return _teams.TryGetValue(id, out var team) && team.WasSummoned(member);
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_teams.TryGetValue(id, out var existing)) throw new KeyNotFoundException("未知团队。");
            var log = LogPath(id);
            var folder = Path.GetDirectoryName(log)!;
            var tools = Path.Combine(folder, "tools");
            // Only team-scoped manifests belong to us. Never recurse through a redirect, touch
            // project/global tools or delete unrecognized sibling files. Keep the binding on error.
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("团队目录不允许重定向。");
            if (Directory.Exists(tools))
            {
                if ((File.GetAttributes(tools) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("团队脚本目录不允许重定向。");
                foreach (var file in Directory.EnumerateFiles(tools, "*.json", SearchOption.TopDirectoryOnly)) File.Delete(file);
            }
            File.Delete(log);
            _teams.Remove(id);
            foreach (var member in existing.Current!.Members) _membership.Remove(member.Id);
            try { _index?.Remove(id); }
            catch (SqliteException ex) { DisableIndex(ex); }
        }
    }

    public bool IsPending(string teamId, string deliveryId)
    {
        lock (_gate) return _teams.TryGetValue(teamId, out var projection) && projection.IsPending(deliveryId);
    }

    public TeamNotice[] Pending(string teamId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _teams.TryGetValue(teamId, out var team) ? team.Pending() : [];
        }
    }

    public TeamSnapshot Append(string teamId, string kind, TeamSnapshot snapshot, TeamNotice? notice = null, TeamNotice[]? intents = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (teamId != snapshot.Id || snapshot.Goal is null) throw new ArgumentException("Invalid team snapshot.", nameof(snapshot));
        TeamSnapshot committed;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var team = _teams.GetValueOrDefault(teamId) ?? new TeamProjection();
            var previous = team.Current;
            // Diff owns the change dictionaries; Apply builds new outer arrays from them. Detach
            // only changed records with mutable arrays, not every notice and board entry in history.
            var change = team.Diff(kind, snapshot, notice, intents);
            if (change.Members is { } edits)
            {
                // A member may move from another changed slot or from the truncated tail, but
                // must not collide with an unchanged slot, another replacement, or another team.
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (i, member) in edits.Items)
                {
                    bool known = _membership.TryGetValue(member.Id, out var binding);
                    if (known && binding.Team != team) throw new InvalidOperationException("会话已绑定其他团队。");
                    if (!seen.Add(member.Id) || known && binding.Position < edits.Length && !edits.Items.ContainsKey(binding.Position))
                        throw new ArgumentException("Duplicate member ID.", nameof(snapshot));
                    edits.Items[i] = Detach(member);
                }
            }
            if (change.Inbox is { } inbox)
                foreach (var (i, n) in inbox.Items)
                    if (n.Refs is { Length: > 0 }) inbox.Items[i] = n with { Refs = n.Refs.ToArray() };
            if (change.Board is { } board)
                foreach (var (i, b) in board.Items)
                    if (b.Refs is { Length: > 0 } || b.Tags is { Length: > 0 } || b.Supersedes is { Length: > 0 })
                        board.Items[i] = b with { Refs = b.Refs?.ToArray(), Tags = b.Tags?.ToArray(), Supersedes = b.Supersedes?.ToArray() };
            var path = LogPath(teamId);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(change, Json);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                if (stream.Length != team.Bytes) throw new IOException("Labmen log changed outside its writer.");
                stream.Position = team.Bytes;
                try
                {
                    stream.Write(bytes);
                    stream.WriteByte((byte)'\n');
                    stream.Flush(flushToDisk: true);
                }
                catch (IOException)
                {
                    stream.SetLength(team.Bytes);
                    throw;
                }
                team.Bytes = stream.Position;
            }
            team.Apply(change);
            committed = team.Current!;
            _teams[teamId] = team;
            if (change.Members is { } members)
            {
                // Remove all overwritten positions before adding any, including on a swap.
                var prior = previous?.Members ?? [];
                for (int i = members.Length; i < prior.Length; i++) _membership.Remove(prior[i].Id);
                foreach (int i in members.Items.Keys)
                    if (i < prior.Length) _membership.Remove(prior[i].Id);
                foreach (int i in members.Items.Keys) _membership[committed.Members[i].Id] = (team, i);
            }
            // A failed cache update must never make a committed command appear to have failed.
            try { _index?.Update(committed, change, previous); }
            catch (Exception ex) when (ex is SqliteException or InvalidDataException) { DisableIndex(ex); }
        }
        return TeamProjection.Copy(committed);
    }

    private static TeamProjection Replay(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        // Newline is the commit marker. Drop only an incomplete suffix, never skip malformed committed events.
        Span<byte> block = stackalloc byte[4096];
        for (long end = stream.Length; end > 0;)
        {
            var size = (int)Math.Min(end, block.Length);
            end -= size;
            stream.Position = end;
            stream.ReadExactly(block[..size]);
            var newline = block[..size].LastIndexOf((byte)'\n');
            if (newline < 0 && end != 0) continue;
            var committed = end + newline + 1;
            if (stream.Length != committed) stream.SetLength(committed);
            break;
        }
        stream.Position = 0;
        var result = new TeamProjection { Bytes = stream.Length };
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            try { result.Apply(JsonSerializer.Deserialize<TeamEvent>(line, Json) ?? throw new JsonException()); }
            catch (JsonException ex) { throw new InvalidDataException($"Corrupt Labmen log {path} at {result.Sequence + 1}.", ex); }
        }
        result.AfterRestart = true;
        return result;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _index?.Dispose();
        }
    }
}
