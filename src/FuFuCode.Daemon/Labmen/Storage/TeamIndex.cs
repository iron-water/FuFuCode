using System.Text.Json;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Daemon;

// A disposable, queryable projection. The host owns the data-root lock. Recreate on startup
// so stale schemas, missing rows and the log-flush/index-commit crash window have one recovery path.
internal sealed class TeamIndex : IDisposable
{
    private readonly SqliteConnection _db;

    public TeamIndex(string path, IEnumerable<TeamSnapshot> snapshots)
    {
        File.Delete(path);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 0
        }.ToString());
        try
        {
            _db.Open();
            using var init = _db.CreateCommand();
            init.CommandText = """
                PRAGMA user_version=1;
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
            foreach (var snapshot in snapshots) Update(snapshot, null);
        }
        catch { _db.Dispose(); throw; }
    }

    public string[] List()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id FROM teams ORDER BY updated DESC,id";
        using var reader = cmd.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids.ToArray();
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

    public void Update(TeamSnapshot s, TeamEvent? delta)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO teams VALUES ($id,$updated,$goal,$bill)";
        cmd.Parameters.AddWithValue("$id", s.Id);
        cmd.Parameters.AddWithValue("$updated", s.Updated.UtcTicks);
        cmd.Parameters.AddWithValue("$goal", s.Goal);
        cmd.Parameters.AddWithValue("$bill", JsonSerializer.Serialize(s.Bill));
        cmd.ExecuteNonQuery();
        UpdateRows("member", s.Members, delta?.Members);
        UpdateRows("edge", s.Edges, delta?.Edges);
        UpdateRows("notice", s.Inbox, delta?.Inbox);
        UpdateRows("board", s.Board, delta?.Board);
        tx.Commit();

        void UpdateRows<T>(string kind, T[] values, TeamChanges<T>? changes)
        {
            if (delta != null && changes is null) return;
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$position", values.Length);
            cmd.CommandText = "DELETE FROM items WHERE team=$id AND kind=$kind AND position >= $position";
            cmd.ExecuteNonQuery();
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
