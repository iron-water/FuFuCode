using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Host.Tests;

internal static class TeamStoreTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("labmen-store-").FullName;
        try
        {
            var check = new Checks();
            var start = DateTimeOffset.UnixEpoch;
            var initial = new TeamSnapshot("t", "review", start,
                [new("a", "A", "read", "running", null, "shared_ro", Identity: new AgentIdentity("a")), new("b", "B", "read", "running", "a", "shared_ro",
                    Identity: new AgentIdentity("a", "t").Delegate("b", "t", "reviewer", new AgentPermissions { Grants = AgentGrants.None }), Tools: ["read_file"])],
                [new("a", "b", "summon")], [], [new("p", "a", start, "facts", "original body", ["foo.cs"])],
                new(0, 0, 0, 999, 0, 0, 0, 0, 0), "finish");
            var question = new TeamNotice("q", "a", "b", "done?", "ask", start.AddSeconds(3), Refs: ["p"]);
            using (var store = new TeamStore(root))
            {
                store.Append("t", "created", initial);
                var next = store.Get("t")!;
                next.Members[0] = next.Members[0] with { State = "suspended", WaitingFor = "b" };
                check.Equal("running", store.Get("t")!.Members[0].State, "Labmen returns detached snapshots");
                store.Append("t", "intent", next with { Updated = question.Time, Inbox = [question], DoneWhen = null }, question);
                store.Append("t", "completed", store.Get("t")! with
                {
                    Updated = start.AddSeconds(5), Members = [next.Members[0], next.Members[1] with { State = "idle", Tokens = 7 }]
                });
                var bill = store.Get("t")!.Bill;
                check.Equal(new TeamBill(5, 8, 1.6, 7, 0, 0, 0, 0, 2, CriticalSeconds: 5, InboxItems: 1), bill, "Labmen bills active intervals and wait without trusting supplied totals");
                check.Throws<InvalidOperationException>(() => store.Append("t", "intent", next, question with { Body = "changed" }),
                    "Labmen rejects reassigning pending message IDs");
            }
            var log = Directory.GetFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
            var index = Path.Combine(root, "teams", "index.sqlite");
            check.Equal(1, File.ReadLines(log).Count(l => l.Contains("original body")), "Labmen writes unchanged board bodies once");
            File.AppendAllText(log, "{\"Version\":1,");
            File.WriteAllText(index, "corrupt");
            TeamBill final;
            using (var store = new TeamStore(root))
            {
                check.Equal("q", store.Pending("t").Single().Id, "Labmen replays intent after torn tail and corrupt index");
                var snapshot = store.Get("t")!;
                check.Equal("t", snapshot.Members[0].Identity?.TeamId, "Labmen replay backfills missing TeamId on legacy root member identities");
                check.Check(snapshot.Members[1].Identity is { OperatorChain: ["a"], Template: "reviewer", Permissions.Grants: AgentGrants.None } &&
                    snapshot.Members[1].Tools is ["read_file"], "Labmen replays delegated identity and tool scope");
                check.Check(snapshot.DoneWhen == null && snapshot.Board.Single().Refs!.Single() == "foo.cs", "Labmen preserves null resets and references");
                var completed = snapshot with
                {
                    Updated = start.AddSeconds(6), Members = [snapshot.Members[0] with { State = "failed", WaitingFor = null },
                        snapshot.Members[1] with { State = "canceled" }], Inbox = [], Edges = []
                };
                store.Append("t", "delivered", completed, question);
                store.Append("t", "delivered", completed, question);
                final = store.Get("t")!.Bill;
                check.Equal(new TeamBill(6, 8, 8d / 6, 7, 1, 1, 1, 1, 2, CriticalSeconds: 5, InboxItems: 1), final, "Labmen deduplicates receipts and terminal states");
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = index, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT title FROM board WHERE id='p' AND NOT EXISTS(SELECT 1 FROM inbox) AND NOT EXISTS(SELECT 1 FROM edges)";
                check.Equal("facts", cmd.ExecuteScalar() as string, "Labmen rebuilt index includes titles and reflects removals");
            }
            File.Delete(index);
            using (var store = new TeamStore(root))
            {
                check.Check(store.Pending("t").Length == 0 && store.List().Single().Bill == final, "Labmen replay stable after deleting index");
                check.Equal("t", store.ForMember("b")?.Id, "Labmen restores membership after index rebuild");
                check.Throws<InvalidOperationException>(() => store.Append("duplicate", "created", initial with { Id = "duplicate" }),
                    "Labmen rejects an existing session bound to a second team");
                Parallel.For(0, 10, i =>
                {
                    var id = $"team{i}";
                    var rootIdentity = new AgentIdentity($"a{i}", id);
                    var childIdentity = rootIdentity.Delegate($"b{i}", id, "reviewer", new AgentPermissions());
                    store.Append(id, "created", initial with
                    {
                        Id = id, Updated = start.AddSeconds(10 + i), Board = [],
                        Members = [initial.Members[0] with { Id = $"a{i}", Identity = rootIdentity },
                            initial.Members[1] with { Id = $"b{i}", OperatorId = $"a{i}", Identity = childIdentity }],
                        Edges = [new($"a{i}", $"b{i}", "operator")]
                    });
                });
                check.Equal("team9", store.List()[0].Id, "Labmen concurrent team writes list newest first");
            }
            using (var store = new TeamStore(root))
            {
                var teamLog = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories)
                    .Single(path => File.ReadLines(path).First().Contains("\"TeamId\":\"team9\""));
                var tools = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(teamLog)!, "tools")).FullName;
                var manifest = Path.Combine(tools, "shared.json");
                var other = Path.Combine(tools, "keep.txt");
                File.WriteAllText(manifest, "{}");
                File.WriteAllText(other, "unrelated");
                store.Delete("team9");
                check.Check(!File.Exists(manifest) && File.Exists(other), "only team tool manifests retire with their journal");
                check.Check(store.ForMember("b9") == null && store.Get("team9") == null, "Labmen delete unbinds members and removes index row");
            }
            using (var store = new TeamStore(root))
                check.Check(store.List().All(t => t.Id != "team9"), "Labmen deleted team stays deleted after restart");
            CheckDelegation(check, Path.Combine(root, "delegation"), initial);
            CheckRootStoppedPurgesPendingIntents(check, Path.Combine(root, "root-stopped"), initial);
            CheckIndex(check, Path.Combine(root, "projection"), initial);
            File.AppendAllText(log, "broken\n");
            check.Throws<InvalidDataException>(() => new TeamStore(root).Dispose(), "Labmen refuses to skip malformed committed events");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckDelegation(Checks check, string root, TeamSnapshot initial)
    {
        var start = initial.Updated;
        var owner = initial.Members[0];
        var child = initial.Members[1];
        var idle = child with { State = "idle" };
        var request = new TeamNotice("delegate", owner.Id, child.Id, "part two", "send", start.AddSeconds(4));
        var question = new TeamNotice("provider-id", owner.Id, child.Id, "question", "ask", start.AddSeconds(7), ReceiptId: "ask-id");
        using (var store = new TeamStore(root))
        {
            store.Append("t", "created", initial with { Members = [owner, idle] });
            var active = store.Append("t", "intent", initial with { Updated = request.Time,
                Members = [owner with { State = "idle" }, child with { Activity = "display only" }] }, request);
            check.Check(active.Members.All(m => m.Activity == null), "activity is never a durable member attribute");
            store.Append("t", "delivered", active, request);
            var done = store.Append("t", "settled", active with { Updated = question.Time, Members = [active.Members[0], idle] });
            check.Check(done.Bill is { CriticalSeconds: 7, WallSeconds: 7, ActiveSeconds: 7, LossSeconds: 0 },
                "an existing idle worker inherits four seconds of operator work before its own three seconds");
            var waiting = store.Append("t", "intent", done with { Inbox = [question] }, question);
            var reply = new TeamNotice("response", "host", owner.Id, "reply path gone", "reply", question.Time, question.Id);
            store.Append("t", "intent", waiting with { Inbox = [] }, reply);
        }
        using var reopened = new TeamStore(root);
        check.Check(reopened.Pending("t") is [{ Id: "response" }] && reopened.Get("t")!.Bill is
            { CriticalSeconds: 7, Messages: 1, Questions: 0 }, "closed undelivered ask stays closed on replay, without a false receipt");
    }

    private static void CheckRootStoppedPurgesPendingIntents(Checks check, string root, TeamSnapshot initial)
    {
        var start = initial.Updated;
        var idleTeam = initial with
        {
            Members = [initial.Members[0] with { State = "idle" }, initial.Members[1] with { State = "canceled" }],
            Inbox = [],
            Edges = [new("a", "b", "operator")]
        };
        var toRoot = new TeamNotice("to-root", "b", "a", "late followup", "followup", start.AddSeconds(1));
        var fromRoot = new TeamNotice("from-root", "a", "human", "pending ask", "ask", start.AddSeconds(2));
        using (var store = new TeamStore(root))
        {
            var created = store.Append("t", "created", idleTeam);
            created = store.Append("t", "intent", created with { Updated = toRoot.Time }, toRoot);
            created = store.Append("t", "intent", created with { Updated = fromRoot.Time, Inbox = [fromRoot] }, fromRoot);
            check.Equal(2, store.Pending("t").Length, "pending intents to and from idle root exist before root-stopped");
            // Root is already idle and child is already canceled: Members diff is null, yet root-stopped must still purge root intents.
            store.Append("t", "root-stopped", created with { Updated = start.AddSeconds(3), Inbox = [] });
            check.Equal(0, store.Pending("t").Length, "root-stopped immediately purges pending intents for root even when Members did not change");
        }
        using (var replay = new TeamStore(root))
            check.Equal(0, replay.Pending("t").Length, "replaying root-stopped keeps root intents purged across restart");
    }

    private static void CheckIndex(Checks check, string root, TeamSnapshot initial)
    {
        var path = Path.Combine(root, "teams", "index.sqlite");
        object? Sql(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
        string Dump() => (string)Sql("""
            SELECT json_array(
                (SELECT json_group_array(json_array(id,updated,goal,bill)) FROM (SELECT * FROM teams ORDER BY id)),
                (SELECT json_group_array(json_array(team,kind,position,data)) FROM (SELECT * FROM items ORDER BY team,kind,position)))
            """)!;

        string expected, indexed;
        using (var store = new TeamStore(root))
        {
            var start = initial.Updated;
            var prior = store.Append("t", "created", initial with
            {
                Members = [.. initial.Members, .. Enumerable.Range(0, 64).Select(i => new TeamMember($"m{i}", "M", "read", "idle", "a", "shared_ro"))],
                Board = Enumerable.Range(0, 128).Select(i => new BoardEntry($"p{i}", "a", start, $"title{i}", $"body{i}")).ToArray(),
                Inbox = Enumerable.Range(0, 64).Select(i => new TeamNotice($"n{i}", "a", "b", "msg", "passive", start)).ToArray()
            });
            // Observe actual row writes rather than asserting a timing threshold on a shared machine.
            Sql("""
                CREATE TABLE touched(kind TEXT);
                CREATE TRIGGER inserted AFTER INSERT ON items BEGIN INSERT INTO touched VALUES(NEW.kind); END;
                CREATE TRIGGER updated AFTER UPDATE ON items BEGIN INSERT INTO touched VALUES(NEW.kind); END;
                """);
            var last = prior.Members[^1] with { State = "waiting", WaitingFor = "a", Tools = ["read_file"], Excluded = ["write_file"] };
            prior.Members[^1] = last;
            var note = new TeamNotice("x", "b", "a", "see", "passive", start, Refs: ["link"]);
            var entry = new BoardEntry("p", "b", start, "new title", "not indexed", ["link"], ["tag"], ["p0"]);
            var saved = store.Append("t", "board", prior with
            {
                Updated = start.AddSeconds(1), Inbox = [.. prior.Inbox, note], Board = [.. prior.Board, entry]
            });
            check.Equal("board,member,notice", Sql("SELECT group_concat(kind) FROM (SELECT kind FROM touched ORDER BY kind)") as string,
                "Labmen incrementally indexes only changed positions across a large snapshot");
            check.Equal("a", Sql("SELECT waiting_for FROM members WHERE team='t' AND id='m63'") as string,
                "Labmen member index exposes the latest wait graph");
            last.Tools![0] = "changed";
            store.Binding("m63")!.Tools![0] = "changed";
            saved.Members[^1].Excluded![0] = "changed";
            note.Refs![0] = entry.Refs![0] = saved.Board[^1].Tags![0] = entry.Supersedes![0] = "changed";
            var next = store.Get("t")!;
            check.Check(next.Members[^1] is { Tools: ["read_file"], Excluded: ["write_file"] } && next.Inbox[^1].Refs is ["link"] &&
                next.Board[^1] is { Refs: ["link"], Tags: ["tag"], Supersedes: ["p0"] }, "Labmen detaches changed arrays in both directions");
            check.Throws<ArgumentException>(() => store.Append("t", "attach", next with { Members = [.. next.Members, next.Members[0]] }),
                "Labmen incremental member validation rejects a duplicate of a retained slot");
            check.Throws<ArgumentException>(() => store.Append("t", "attach", next with { Members = [next.Members[^1], next.Members[^1]] }),
                "Labmen incremental member validation rejects duplicate replacements");
            var compact = store.Append("t", "policy", next with
            {
                Updated = start.AddSeconds(2), Goal = "changed goal", Members = [next.Members[1], next.Members[0], next.Members[^1]],
                Inbox = [next.Inbox[^1]], Board = [next.Board[1], next.Board[^1]], Edges = []
            });
            check.Check(store.Binding("a")?.Name == "A" && store.Binding("b")?.Name == "B" && store.Binding("m63")?.WaitingFor == "a" &&
                store.ForMember("m62") == null, "Labmen swaps, moves and trims member bindings atomically");
            check.Equal(0L, (long)Sql("SELECT count(*) FROM items WHERE kind='board' AND data LIKE '%not indexed%'")!,
                "Labmen board index does not store bodies");
            expected = JsonSerializer.Serialize(compact);
            indexed = Dump();
        }

        foreach (var fault in new[] { "missing", "old", "corrupt", "stale" })
        {
            switch (fault)
            {
                case "missing": File.Delete(path); break;
                case "old": Sql("PRAGMA user_version=0; DROP TABLE items; CREATE TABLE items(legacy TEXT);"); break;
                case "corrupt": File.WriteAllText(path, "not SQLite"); break;
                case "stale": Sql("DELETE FROM items; UPDATE teams SET goal='stale',updated=0;"); break;
            }
            using var store = new TeamStore(root);
            check.Equal((long)TeamIndex.SchemaVersion, (long)Sql("PRAGMA user_version")!, $"Labmen restores the {fault} index schema");
            check.Equal(indexed, Dump(), $"Labmen rebuilt {fault} index equals incremental projection, including all item positions and bill");
            check.Equal(expected, JsonSerializer.Serialize(store.List().Single()), $"Labmen replays the same team with a {fault} index");
        }

        using (var store = new TeamStore(root))
        {
            Sql("UPDATE teams SET id='orphan'");
            check.Equal("t", store.List().Single().Id, "Labmen falls back to replay when a live index points at an unknown team");
            var log = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
            File.AppendAllText(log, "incomplete");
            check.Throws<IOException>(() => store.Append("t", "lifetime", store.Get("t")! with { KeepAlive = "cancel" }),
                "Labmen refuses an external journal length change even without an index");
        }
        using (var store = new TeamStore(root))
        {
            check.Equal(expected, JsonSerializer.Serialize(store.Get("t")), "Labmen removes only the uncommitted suffix on restart");
            Sql("DELETE FROM teams");
            var saved = store.Append("t", "lifetime", store.Get("t")! with { KeepAlive = "finish" });
            check.Equal("finish", store.List().Single().KeepAlive, "Labmen index failure after log commit cannot hide the team or reject the command");
            expected = JsonSerializer.Serialize(saved);
        }
        using var replay = new TeamStore(root);
        check.Equal(expected, JsonSerializer.Serialize(replay.ForMember("m63")), "Labmen replays a committed transition after index failure");
    }
}
