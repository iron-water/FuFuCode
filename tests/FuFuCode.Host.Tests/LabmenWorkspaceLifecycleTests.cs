using System.Text.Json.Nodes;
using FuFuCode.Core.Backend;
using FuFuCode.Daemon;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

internal static class LabmenWorkspaceLifecycleTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        var temp = Directory.CreateTempSubdirectory("lab-life-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName;
            var data = Path.Combine(temp, "data");
            var file = Path.Combine(source, "base");
            File.WriteAllText(file, "old");
            File.WriteAllText(Path.Combine(source, "delete-me"), "delete");
            await Git(source, "init", "--quiet", "--template=", "--initial-branch=main");
            await Git(source, "add", "--", "base", "delete-me");
            await Git(source, "commit", "--quiet", "-m", "fixture");
            var seed = await Git(source, "rev-parse", "HEAD");
            var index = File.ReadAllBytes(Path.Combine(source, ".git", "index"));
            var team = LabmenWorkspace.Open(data, source, "shadow", storeAvailable: false);
            checks.Equal(CheckpointBackends.ShadowGit, team.Backend, "missing Store selects shadow Git");
            checks.Throws<InvalidDataException>(() => LabmenWorkspace.Open(data, source, "missing", initialize: false),
                "resume never recreates a missing team from the source");
            using (var parent = team.Fork("parent"))
            {
                checks.Check(!Path.Exists(Path.Combine(parent.Root, ".git")) && !Directory.Exists(Path.Combine(source, ".git", "worktrees")),
                    "no user worktree registration or private Git metadata in the view");
                var parentFile = Path.Combine(parent.Root, "base");
                File.WriteAllText(parentFile, "parent");
                var branch = team.Child("child", parent.Checkpoint());
                using var nested = branch.Fork("child");
                checks.Equal("parent", File.ReadAllText(Path.Combine(nested.Root, "base")), "nested fork sees the parent's sealed edit");
                File.WriteAllText(Path.Combine(nested.Root, "base"), "child");
                nested.Checkpoint();
                checks.Check(branch.Publish(nested, branch.Head).Published && !parent.RefreshFrom(branch.Head).HasConflicts,
                    "nested publication updates the isolated parent");
                checks.Equal("child", File.ReadAllText(parentFile), "child edit is applied without touching source");
                checks.Check(team.PublishRetained(parent, team.Head).Published, "refreshed parent can publish to root");
                nested.Destroy();
                branch.RetireChild();
            }
            var restarted = LabmenWorkspace.Open(data, source, "shadow", initialize: false);
            checks.Equal(CheckpointBackends.ShadowGit, restarted.Backend, "reopen preserves the backend and object namespace");
            using (var resumed = restarted.Resume("parent"))
            {
                checks.Equal(restarted.Head, resumed.Current, "shadow binding and head survive restart");
                resumed.Destroy();
            }
            checks.Check(File.ReadAllText(file) == "old" && index.SequenceEqual(File.ReadAllBytes(Path.Combine(source, ".git", "index"))) &&
                await Git(source, "rev-parse", "HEAD") == seed, "private checkpoints/publications never touch checkout, HEAD or index");

            Directory.CreateDirectory(Path.Combine(source, ".git", "info"));
            File.WriteAllText(Path.Combine(source, ".git", "info", "exclude"), "/private.tmp\n");
            var root = LabmenWorkspace.Open(data, source, "export");
            using var member = root.Fork("writer");
            checks.Throws<IOException>(() => root.RetireStorage(), "live member directory prevents storage deletion");
            var initial = root.Head;
            string? older = null;
            if (root.Backend == CheckpointBackends.Refs)
            {
                File.WriteAllText(Path.Combine(member.Root, "base"), "published-before-export");
                older = member.Checkpoint();
                checks.Check(root.PublishRetained(member, initial).Published && root.Head == older,
                    "first published checkpoint starts as a protected branch tip");
                // Stand well outside Store's normal KeepLast window, without a board or child pin.
                File.WriteAllText(Path.Combine(member.Root, "base"), "intermediate");
                for (var i = 0; i < 33; i++) member.Checkpoint();
            }
            File.WriteAllText(Path.Combine(member.Root, "base"), "parent");
            var child = root.Child("child", member.Checkpoint());
            using (var view = child.Fork("worker"))
            {
                File.WriteAllText(Path.Combine(view.Root, "base"), "sealed");
                view.Checkpoint();
                checks.Check(child.Publish(view, child.Head).Published && !member.RefreshFrom(child.Head).HasConflicts,
                    "nested merge uses the parent checkpoint instead of the original team baseline");
                view.Destroy();
            }
            child.RetireChild();
            File.WriteAllText(Path.Combine(member.Root, "new file.txt"), "new");
            File.WriteAllText(Path.Combine(member.Root, "private.tmp"), "do not export");
            File.Delete(Path.Combine(member.Root, "delete-me"));
            member.Checkpoint();
            checks.Check(root.PublishRetained(member, root.Head).Published, "publish seals an exportable team revision");
            File.WriteAllText(Path.Combine(member.Root, "base"), "not published");
            var generation = root.Head;
            var stray = Path.Combine(source, "parallel");
            File.WriteAllText(stray, "user");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "untracked user changes block export");
            await Git(source, "add", "--", "parallel");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "staged user changes block export");
            checks.Check(await Git(source, "rev-parse", "HEAD") == seed && await Git(source, "diff", "--cached", "--name-only") == "parallel",
                "rejected export leaves the user index untouched");
            await Git(source, "restore", "--staged", "--", "parallel");
            File.Delete(stray);
            File.WriteAllText(file, "unstaged");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "unstaged user changes block export");
            File.WriteAllText(file, "old");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, initial), "stale team generation rejected");
            var reopened = LabmenWorkspace.Open(data, source, "export", initialize: false);
            if (older != null)
            {
                reopened.ReleaseExportedPublications(generation); // failed export, no durable matching binding
                reopened.CollectGarbage();
                var historical = reopened.Child("history", older);
                using (var inspect = historical.Fork("inspect"))
                {
                    checks.Equal("published-before-export", File.ReadAllText(Path.Combine(inspect.Root, "base")),
                        "an older published tree survives restart, failed export and GC past KeepLast");
                    inspect.Destroy();
                }
                historical.RetireChild();
                checks.Check(reopened.TryPinReference("keep-after-export", older), "the board independently references that same published tip");
            }
            var commit = await root.ExportAsync(source, generation);
            checks.Check(await Git(source, "rev-parse", "HEAD") == commit && await Git(source, "rev-parse", "HEAD^") == seed &&
                await Git(source, "status", "--porcelain") == "" && File.ReadAllText(file) == "sealed" &&
                File.ReadAllText(Path.Combine(source, "new file.txt")) == "new" && !File.Exists(Path.Combine(source, "delete-me")),
                "export fast-forwards exactly the published change set, not live edits");
            checks.Check(!Path.Exists(Path.Combine(source, "private.tmp")), "destination's private excludes survive export");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "no duplicate export commit");
            await checks.ThrowsAsync<InvalidOperationException>(() => restarted.ExportAsync(source, restarted.Head), "drifted user HEAD rejected");

            if (older != null)
            {
                var unmerged = reopened.Child("unmerged", generation);
                using (var draft = unmerged.Fork("draft"))
                {
                    var nestedPath = Path.Combine(draft.Root, "base");
                    File.WriteAllText(nestedPath, "nested sealed");
                    var sealedDraft = draft.Checkpoint();
                    File.WriteAllText(nestedPath, "nested unpublished");
                    reopened.ReleaseExportedPublications(generation);
                    reopened.ReleaseExportedPublications(generation); // a retry must not release a different owner
                    reopened.CollectGarbage();
                    var stillPinned = reopened.Child("board-pinned", older);
                    checks.Equal(older, stillPinned.Head, "successful export releases no board-owned reference");
                    stillPinned.RetireChild();
                    reopened.ReleaseReference("keep-after-export", older);
                    reopened.CollectGarbage();
                    checks.Throws<InvalidOperationException>(() => reopened.Child("expired", older),
                        "once exported and unpinned the older tip is eligible for ordinary Store expiration");
                    checks.Check(reopened.Head == generation && unmerged.Head == generation && draft.Current == sealedDraft &&
                        File.ReadAllText(nestedPath) == "nested unpublished" && File.ReadAllText(Path.Combine(member.Root, "base")) == "not published",
                        "export cleanup preserves both branches, nested checkpoints and unsealed working files");
                    draft.Destroy();
                }
                unmerged.RetireChild();
            }
            using var transient = root.Fork("transient");
            var orphan = transient.Checkpoint();
            checks.Check(root.TryPinReference("first", orphan) && root.TryPinReference("second", orphan), "board pins use independent owners");
            transient.Destroy();
            root.ReleaseReference("first", orphan);
            root.CollectGarbage();
            var retained = root.Child("retained", orphan);
            checks.Equal(orphan, retained.Head, "second board pin preserves the retired generation");
            retained.RetireChild();
            root.ReleaseReference("second", orphan);
            root.CollectGarbage();
            if (root.Backend == CheckpointBackends.Refs)
                checks.Check(!root.TryPinReference("gone", orphan), "last release allows Store garbage collection");
            member.Destroy();
            root.RetireStorage();
            restarted.RetireStorage();
            checks.Throws<InvalidDataException>(() => LabmenWorkspace.Open(data, source, "export", initialize: false),
                "retirement drops private storage instead of recreating a checkout");
            checks.Equal(commit, await Git(source, "rev-parse", "HEAD"), "retirement does not touch the real repository");
        }
        finally { FuFuReFS.ReFS.DeleteDirectory(temp); }
    }

    // Independent Git fixtures: keep the original lifecycle case and each backend within
    // the normal daemon test budget, even when several solution suites run concurrently.
    public static async Task InterruptedExportAsync(bool storeAvailable)
    {
        var temp = Directory.CreateTempSubdirectory("lab-retry-").FullName;
        try { await InterruptedExportAsync(new Checks(), temp, storeAvailable); }
        finally { FuFuReFS.ReFS.DeleteDirectory(temp); }
    }

    private static async Task InterruptedExportAsync(Checks checks, string temp, bool storeAvailable)
    {
        var suffix = storeAvailable ? "a" : "b";
        var source = Directory.CreateDirectory(Path.Combine(temp, "git-" + suffix)).FullName;
        var data = Path.Combine(temp, "data-" + suffix);
        var file = Path.Combine(source, "base");
        File.WriteAllText(file, "seed");
        await Git(source, "init", "--quiet", "--template=", "--initial-branch=main");
        await Git(source, "add", "base");
        await Git(source, "commit", "--quiet", "-m", "fixture");
        var seed = await Git(source, "rev-parse", "HEAD");
        WorkspaceBranch Open(bool initialize = false) => LabmenWorkspace.Open(data, source, "retry",
            initialize: initialize, storeAvailable: storeAvailable);
        var root = Open(initialize: true);
        var binding = Directory.GetFiles(data, "*.export.json", SearchOption.AllDirectories).Single();
        var location = binding[..^".export.json".Length];
        var journal = Path.Combine(location, "export-intent.json");
        var legacy = JsonNode.Parse(File.ReadAllText(binding))!.AsObject();
        legacy.Remove("attempt");
        File.WriteAllText(binding, legacy.ToJsonString());
        using var member = root.Fork("writer");
        string Publish(string content)
        {
            File.WriteAllText(Path.Combine(member.Root, "base"), content);
            member.Checkpoint();
            checks.Check(root.PublishRetained(member, root.Head).Published, "publish interrupted export fixture");
            return root.Head;
        }
        async Task<string> BlockFastForward(string previous, string generation)
        {
            // A foreign index lock stops native merge, not our private index or read-only status.
            var indexLock = Path.Combine(source, ".git", "index.lock");
            var before = File.ReadAllText(binding);
            File.WriteAllText(indexLock, "other writer");
            try
            {
                await checks.ThrowsAsync<IOException>(() => root.ExportAsync(source, generation), "Git refuses the final fast-forward");
                checks.Check(File.ReadAllText(indexLock) == "other writer" && File.ReadAllText(binding) == before &&
                    await Git(source, "rev-parse", "HEAD") == previous, "failed merge preserves foreign lock, HEAD and binding");
            }
            finally { File.Delete(indexLock); }
            var intent = JsonNode.Parse(File.ReadAllText(journal))!["intent"]!;
            checks.Check((string?)intent["previous"]!["target"]!["commit"] == previous && (string?)intent["generation"] == generation &&
                (string?)intent["branch"] == root.Branch && !File.Exists(Path.Combine(location, "export-" + (string?)intent["attempt"] + ".index")),
                "durable prepared intent identifies this team, exact baseline and sealed generation after scratch disposal");
            return intent["commit"]!.GetValue<string>();
        }

        File.WriteAllText(Path.Combine(member.Root, "omit"), "private");
        var first = Publish("one");
        var info = Directory.CreateDirectory(Path.Combine(source, ".git", "info")).FullName;
        if (root.Backend == CheckpointBackends.ShadowGit)
        {
            // A required filter without a driver fails private git add before commit-tree.
            var attributes = Path.Combine(info, "attributes");
            File.WriteAllText(attributes, "omit filter=labmenMissing\n");
            await Git(source, "config", "filter.labmenMissing.required", "true");
            await checks.ThrowsAsync<IOException>(() => root.ExportAsync(source, first), "interruption before preparing a commit");
            File.Delete(attributes);
            var preparing = JsonNode.Parse(File.ReadAllText(journal))!["intent"]!;
            var scratch = "export-" + preparing["attempt"]!.GetValue<string>();
            var index = Path.Combine(location, scratch + ".index");
            using (var abandoned = root.Fork(scratch))
                checks.Check(preparing["commit"] == null && abandoned.Current == first, "reproduce crash before scratch disposal");
            File.WriteAllText(index, "index");
            File.WriteAllText(index + ".lock", "lock");
            await BlockFastForward(seed, first);
            checks.Check(!Directory.Exists(root.MemberRoot(scratch)) && !File.Exists(index) && !File.Exists(index + ".lock"),
                "retry retires only the attempt's leased view and temporary index pair");
        }
        else await BlockFastForward(seed, first);
        File.WriteAllText(Path.Combine(info, "exclude"), "/omit\n");
        var previous = await Open().ExportAsync(source, first);
        checks.Check(!File.Exists(journal) && await Git(source, "rev-parse", "HEAD^") == seed && !File.Exists(Path.Combine(source, "omit")),
            "legacy binding and clean old HEAD retry re-evaluate destination excludes");

        var second = Publish("two");
        var commit = await BlockFastForward(previous, second);
        var pending = File.ReadAllText(journal);
        var before = File.ReadAllText(binding);
        if (storeAvailable)
        {
            // Even the same parent, tree and message are not the prepared commit.
            var tree = await Git(source, "rev-parse", commit + "^{tree}");
            var other = await Git(source, "commit-tree", tree, "-p", previous, "-m", "Labmen: export " + second);
            await Git(source, "merge", "--ff-only", other);
            await checks.ThrowsAsync<InvalidOperationException>(() => Open().ExportAsync(source, second), "unrelated direct successor rejected");
            checks.Equal(other, await Git(source, "rev-parse", "HEAD"), "refused recovery leaves unrelated commit alone");
            await Git(source, "branch", "-m", "unrelated");
            await Git(source, "switch", "-c", "main", previous);
        }

        // Reproduce process loss immediately after fast-forward, before any binding replacement.
        await Git(source, "merge", "--ff-only", commit);
        var reopened = Open();
        reopened.ReleaseExportedPublications(second);
        checks.Check(File.ReadAllText(binding) == before && File.ReadAllText(journal) == pending,
            "reopen and retention do not treat intent as an exported binding");
        await Git(source, "switch", "-c", "other");
        await checks.ThrowsAsync<InvalidOperationException>(() => reopened.ExportAsync(source, second), "same commit on another branch rejected");
        await Git(source, "switch", "main");
        File.WriteAllText(file, "user edit");
        await checks.ThrowsAsync<InvalidOperationException>(() => reopened.ExportAsync(source, second), "dirty prepared HEAD rejected");
        checks.Check(File.ReadAllText(file) == "user edit" && File.ReadAllText(binding) == before && File.ReadAllText(journal) == pending,
            "failed reconciliation preserves edits, old binding and evidence");
        File.WriteAllText(file, "two");
        await checks.ThrowsAsync<InvalidOperationException>(() => reopened.ExportAsync(source, first), "stale requested generation cannot replay");
        var wrong = JsonNode.Parse(before)!;
        wrong["target"]!["dirty"] = new JsonArray("different initial edits");
        File.WriteAllText(binding, wrong.ToJsonString());
        await checks.ThrowsAsync<InvalidDataException>(() => reopened.ExportAsync(source, second), "intent cannot borrow a different old binding");
        File.WriteAllText(binding, before);
        var corrupt = JsonNode.Parse(pending)!;
        corrupt["intent"]!["attempt"] = "../other";
        File.WriteAllText(journal, corrupt.ToJsonString());
        await checks.ThrowsAsync<InvalidDataException>(() => reopened.ExportAsync(source, second), "invalid scratch identity rejected");
        File.WriteAllText(journal, pending);

        var decoy = Directory.CreateDirectory(Path.Combine(location + ".views", "export-" + Guid.NewGuid().ToString("N"))).FullName;
        var foreign = location + "." + Guid.NewGuid().ToString("N") + ".index";
        File.WriteAllText(foreign, "not our index");
        checks.Equal(commit, await reopened.ExportAsync(source, second), "explicit retry returns the exact already-applied commit");
        checks.Check(await Git(source, "rev-parse", "HEAD") == commit && await Git(source, "rev-parse", "HEAD^") == previous &&
            !File.Exists(journal) && (string?)JsonNode.Parse(File.ReadAllText(binding))!["generation"] == second &&
            Directory.Exists(decoy) && File.ReadAllText(foreign) == "not our index", "rebind is durable and never sweeps lookalike scratch paths");
        File.WriteAllText(journal, pending); // crash after replacing the binding but before deleting the intent
        checks.Equal(commit, await Open().ExportAsync(source, second), "post-binding cleanup can be replayed once");
        await checks.ThrowsAsync<InvalidOperationException>(() => Open().ExportAsync(source, second), "completed export is not duplicated");
        member.Destroy();
        checks.Throws<IOException>(root.RetireStorage, "an unknown view still blocks retirement");
        Directory.Delete(decoy);
        File.Delete(foreign);
        root.RetireStorage();
    }
}
