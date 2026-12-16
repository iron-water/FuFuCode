using FuFuCode.Extensions.CronSchedules;

namespace FuFuCode.Extensions.Tests;

internal static class ScheduleStoreTests
{
    public static void Run(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("cron-store-").FullName;
        try
        {
            var path = Path.Combine(root, "scheduled-tasks.json");
            File.WriteAllText(path, """
                [
                  {"Id":"old","SessionId":"one","DueAt":"2026-01-01T12:00:00Z","Prompt":"ordinary","AutoRun":true},
                  {"id":"batch","sessionId":"two","dueAt":"2026-01-01T12:00:00Z","prompt":"review","autoRun":true,
                   "tasks":[{"prompt":"read","workspace":"shared_ro","schemaMode":"strict"}],"doneWhen":"report"}
                ]
                """);
            var first = new WorkbenchScheduleStore(root);
            var second = new WorkbenchScheduleStore(root);
            checks.Check(first.LoadError == null && first.Tasks[0] is { Tasks: null, State: "pending" } &&
                first.Tasks[1] is { Tasks: [{ Workspace: "shared_ro", SchemaMode: Core.Backend.MemberSchemaMode.Strict }], DoneWhen: "report" },
                "cron accepts legacy tasks and explicit camelCase member definitions together");
            var claimed = 0;
            Parallel.ForEach(new[] { first, second }, store =>
            {
                if (store.TryClaim("batch", "dispatching")) Interlocked.Increment(ref claimed);
            });
            checks.Equal(1, claimed, "cron stores cannot concurrently claim the same team batch");
            first.Update("batch", task => task with { State = "accepted", TeamId = "team", CreatedMemberIds = ["child"] });
            second.Reload();
            checks.Check(second.Tasks[1] is { State: "accepted", TeamId: "team", CreatedMemberIds: ["child"], Tasks: [{ Prompt: "read" }] } &&
                !second.TryClaim("batch", "dispatching"), "cron persists a non-repeatable receipt and keeps the batch");
            const string duplicate = """[{"Id":"old"},{"Id":"old"}]""";
            File.WriteAllText(path, duplicate);
            checks.Check(!first.TryClaim("old", "dispatching") && first.LoadError != null && first.Tasks.Count == 0,
                "ambiguous IDs invalidate old schedule snapshots");
            try { first.Save([]); throw new CheckFailed("invalid schedule was overwritten"); }
            catch (InvalidOperationException) { checks.Equal(duplicate, File.ReadAllText(path), "invalid schedules stay untouched"); }
            File.Delete(path);
            second.Reload();
            checks.Check(second.LoadError == null && second.Tasks.Count == 0, "a deleted schedule file cannot dispatch stale work");
        }
        finally { Directory.Delete(root, true); }
    }
}
