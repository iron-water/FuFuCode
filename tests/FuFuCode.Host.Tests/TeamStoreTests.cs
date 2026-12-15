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
            File.AppendAllText(log, "broken\n");
            check.Throws<InvalidDataException>(() => new TeamStore(root).Dispose(), "Labmen refuses to skip malformed committed events");
        }
        finally { Directory.Delete(root, true); }
    }
}
