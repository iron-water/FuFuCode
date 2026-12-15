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
    private readonly Dictionary<string, string> _membership = new(StringComparer.Ordinal);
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
            foreach (var member in s.Members)
                if (!_membership.TryAdd(member.Id, s.Id)) throw new InvalidDataException("Ambiguous team member binding.");
        }
        try { _index = new(Path.Combine(_root, "index.sqlite"), _teams.Values.Select(p => p.Current!)); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) { DisableIndex(ex); }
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

    public TeamSnapshot[] List()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_index != null)
            {
                try { return _index.List().Select(id => TeamProjection.Copy(_teams[id].Current!)).ToArray(); }
                catch (SqliteException ex) { DisableIndex(ex); }
            }
            return _teams.Values.Select(t => TeamProjection.Copy(t.Current!)).OrderByDescending(s => s.Updated)
                .ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        }
    }

    public TeamSnapshot? Get(string id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _teams.TryGetValue(id, out var team) ? TeamProjection.Copy(team.Current!) : null;
        }
    }

    public TeamSnapshot? ForMember(string id)
    {
        lock (_gate) return _membership.TryGetValue(id, out var teamId) ? Get(teamId) : null;
    }

    // Resolving the current identity is on every permission check. Do not copy every teammate,
    // inbox and board entry just to return one member. Never expose mutable baseline arrays.
    public TeamMember? Binding(string id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_membership.TryGetValue(id, out var teamId)) return null;
            var member = _teams[teamId].Current!.Members.First(m => m.Id == id);
            return member with { Tools = member.Tools?.ToArray(), Excluded = member.Excluded?.ToArray() };
        }
    }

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
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var team = _teams.GetValueOrDefault(teamId) ?? new TeamProjection();
            var next = TeamProjection.Copy(snapshot);
            if (next.Members.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != next.Members.Length)
                throw new ArgumentException("Duplicate member ID.", nameof(snapshot));
            foreach (var m in next.Members)
                if (_membership.TryGetValue(m.Id, out var owner) && owner != teamId)
                    throw new InvalidOperationException("会话已绑定其他团队。");
            var change = team.Diff(kind, next, notice, intents);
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
            if (change.Members != null && team.Current is { } old)
                foreach (var m in old.Members) _membership.Remove(m.Id);
            team.Apply(change);
            _teams[teamId] = team;
            if (change.Members != null)
                foreach (var m in team.Current!.Members) _membership[m.Id] = teamId;
            // A failed cache update must never make a committed command appear to have failed.
            try { _index?.Update(team.Current!, change); }
            catch (SqliteException ex) { DisableIndex(ex); }
            return TeamProjection.Copy(team.Current!);
        }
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
