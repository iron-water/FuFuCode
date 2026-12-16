using System.Text.Json;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Daemon;

// A disposable, queryable projection. The host owns the data-root lock. Recreate on startup
// so stale schemas, missing rows and the log-flush/index-commit crash window have one recovery path.
internal sealed class TeamIndex : IDisposable
{
    internal const int SchemaVersion = 1;
    private readonly SqliteConnection _db;

    public TeamIndex(string path, IEnumerable<TeamSnapshot> snapshots)
    {
        File.Delete(path);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            // A busy cache must not hold the journal lock indefinitely (zero means no timeout).
            DataSource = path, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try
        {
            _db.Open();
            using var init = _db.CreateCommand();
            init.CommandText = $"""
                PRAGMA user_version={SchemaVersion};
                PRAGMA journal_mode=MEMORY;
                PRAGMA synchronous=OFF;
                CREATE TABLE teams(id TEXT PRIMARY KEY, updated INTEGER NOT NULL, goal TEXT NOT NULL, bill TEXT NOT NULL);
                CREATE INDEX recent ON teams(updated DESC,id);
                CREATE TABLE items(team TEXT, kind TEXT, position INTEGER, data TEXT NOT NULL,
                    PRIMARY KEY(team,kind,position)) WITHOUT ROWID;
                CREATE VIEW members AS SELECT team,json_extract(data,'$.Id') id,json_extract(data,'$.WaitingFor') waiting_for,data FROM items WHERE kind='member';
                CREATE VIEW edges AS SELECT team,data FROM items WHERE kind='edge';
                CREATE VIEW inbox AS SELECT team,data FROM items WHERE kind='notice';
                CREATE VIEW board AS SELECT team,json_extract(data,'$.Id') id,json_extract(data,'$.Title') title FROM items WHERE kind='board';
                """;
            init.ExecuteNonQuery();
            foreach (var snapshot in snapshots) Update(snapshot, null, null);
        }
        catch { _db.Dispose(); throw; }
    }

    public TeamSnapshot[] List(IReadOnlyDictionary<string, TeamProjection> teams)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id,updated FROM teams ORDER BY updated DESC,id";
        using var reader = cmd.ExecuteReader();
        var ordered = new TeamSnapshot[teams.Count];
        int count = 0;
        while (reader.Read())
        {
            if (count == ordered.Length || reader.IsDBNull(0) || !teams.TryGetValue(reader.GetString(0), out var team) ||
                team.Current is not { } snapshot || snapshot.Updated.UtcTicks != reader.GetInt64(1))
                throw new InvalidDataException("Stale Labmen index row.");
            ordered[count++] = snapshot;
        }
        if (count != ordered.Length) throw new InvalidDataException("Missing Labmen index row.");
        return ordered;
    }

    public void Remove(string id)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM items WHERE team=$id; DELETE FROM teams WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void Update(TeamSnapshot s, TeamEvent? delta, TeamSnapshot? previous)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        if (previous is null || delta?.Goal != null)
        {
            cmd.CommandText = "INSERT OR REPLACE INTO teams VALUES ($id,$updated,$goal,$bill)";
            cmd.Parameters.AddWithValue("$goal", s.Goal);
        }
        else cmd.CommandText = "UPDATE teams SET updated=$updated,bill=$bill WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", s.Id);
        cmd.Parameters.AddWithValue("$updated", s.Updated.UtcTicks);
        cmd.Parameters.AddWithValue("$bill", JsonSerializer.Serialize(s.Bill));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing Labmen index row.");
        UpdateRows("member", s.Members, delta?.Members, previous?.Members.Length);
        UpdateRows("edge", s.Edges, delta?.Edges, previous?.Edges.Length);
        UpdateRows("notice", s.Inbox, delta?.Inbox, previous?.Inbox.Length);
        UpdateRows("board", s.Board, delta?.Board, previous?.Board.Length);
        tx.Commit();

        void UpdateRows<T>(string kind, T[] values, TeamChanges<T>? changes, int? oldLength)
        {
            if (delta != null && changes is null) return;
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$position", values.Length);
            if (oldLength > values.Length)
            {
                cmd.CommandText = "DELETE FROM items WHERE team=$id AND kind=$kind AND position >= $position";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "INSERT OR REPLACE INTO items VALUES ($id,$kind,$position,$data)";
            var data = cmd.Parameters.Add("$data", SqliteType.Text);
            IEnumerable<int> indices = changes is null ? Enumerable.Range(0, values.Length) : changes.Items.Keys;
            foreach (int i in indices)
            {
                cmd.Parameters["$position"].Value = i;
                data.Value = values[i] is BoardEntry entry ? JsonSerializer.Serialize(new { entry.Id, entry.Title }) : JsonSerializer.Serialize(values[i]);
                cmd.ExecuteNonQuery();
            }
        }
    }

    public void Dispose() => _db.Dispose();
}
