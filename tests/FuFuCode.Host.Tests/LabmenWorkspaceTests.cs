using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmenWorkspaceTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        var temp = Directory.CreateTempSubdirectory("labmen-ws-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName;
            var data = Path.Combine(temp, "data");
            File.WriteAllText(Path.Combine(source, "base"), "base");
            File.WriteAllText(Path.Combine(source, ".git"), "private metadata");
            checks.Throws<IOException>(() => LabmenWorkspace.Open(source, source, "invalid"), "refuse recursive store");
            var team = LabmenWorkspace.Open(data, source, "root");
            var expected = team.Head;
            using var first = team.Fork("one");
            using var second = team.Fork("../../two", deferred: true);
            await second.EnsureMaterializedAsync("base");
            checks.Equal("base", File.ReadAllText(Path.Combine(second.Root, "base")), "deferred member read");
            checks.Equal(second.Root, await second.GetExecutionRootAsync(), "barrier before external tools");
            checks.Check(!File.Exists(Path.Combine(second.Root, ".git")) && Path.GetDirectoryName(first.Root) == Path.GetDirectoryName(second.Root),
                "member id cannot change destination or inherit Git metadata");
            File.WriteAllText(Path.Combine(first.Root, "one"), "one");
            File.WriteAllText(Path.Combine(second.Root, "two"), "two");
            first.Checkpoint();
            second.Checkpoint();
            var results = await Task.WhenAll(Task.Run(() => team.Publish(first, expected)), Task.Run(() => team.Publish(second, expected)));
            checks.Equal(1, results.Count(r => r.Published), "only one concurrent CAS winner");
            var loser = results[0].Published ? second : first;
            var winner = results.Single(r => !r.Published).Head;
            checks.Equal(team.Head, winner, "CAS loser observes the winning generation");
            checks.Check(!team.PlanMerge(loser.Current, winner).HasConflicts && team.Publish(loser, winner).Published,
                "explicit three-way retry merges independent edits");
            using var merged = team.Fork("merged");
            checks.Check(File.Exists(Path.Combine(merged.Root, "one")) && File.Exists(Path.Combine(merged.Root, "two")), "merged tree retains both edits");
            var child = team.Child("nested", merged.Current);
            using var nested = child.Fork("n");
            File.WriteAllText(Path.Combine(nested.Root, "base"), "nested");
            nested.Checkpoint();
            checks.Throws<ArgumentException>(() => team.Publish(nested, team.Head), "child cannot publish to parent branch");
            checks.Check(child.Publish(nested, child.Head).Published && merged.RefreshFrom(child.Head).Conflicts.Count == 0,
                "nested branch refreshes explicitly");
            checks.Equal("nested", File.ReadAllText(Path.Combine(merged.Root, "base")), "child delta imported into member");
            checks.Equal("base", File.ReadAllText(Path.Combine(source, "base")), "user checkout unchanged");
            using var competing = team.Fork("competing");
            File.WriteAllText(Path.Combine(competing.Root, "base"), "competing");
            competing.Checkpoint();
            checks.Check(team.Publish(competing, team.Head).Published, "competing edit committed to team branch");
            var head = team.Head;
            var blocked = team.Publish(merged, head);
            checks.Check(!blocked.Published && blocked.Plan?.HasConflicts == true && team.Head == head, "same-path conflict leaves branch intact");
            var checkpoint = merged.Current;
            merged.Dispose();
            var reopened = LabmenWorkspace.Open(data, source, "root");
            using var restored = reopened.Resume("merged");
            checks.Equal(checkpoint, restored.Current, "resume member from durable binding");
            restored.Destroy();
            checks.Check(!Directory.Exists(restored.Root), "explicit retirement removes only owned fork");
        }
        finally { FuFuReFS.ReFS.DeleteDirectory(temp); }
    }
}
