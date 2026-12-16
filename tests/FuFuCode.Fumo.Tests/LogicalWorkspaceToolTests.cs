using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;

namespace FuFuCode.Fumo.Tests;

internal static class LogicalWorkspaceToolTests
{
    public static async Task RunAsync(Checks checks)
    {
        var home = Directory.CreateTempSubdirectory("fl");
        try
        {
            var source = home.CreateSubdirectory("p").FullName;
            var storage = Path.Combine(home.FullName, "s");
            var seed = Path.Combine(source, "seed.txt");
            File.WriteAllText(seed, "first\r\nsecond\r\n");
            File.WriteAllText(Path.Combine(source, ".gitignore"), "ignore.txt\n");
            File.WriteAllText(Path.Combine(source, "ignore.txt"), "first\n");
            var sub = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
            File.WriteAllText(Path.Combine(sub, ".gitignore"), "local.txt\n");
            File.WriteAllText(Path.Combine(sub, "local.txt"), "first\n");
            File.WriteAllText(Path.Combine(sub, "b.txt"), "first\nsecond\n");
            var branch = WorkspaceBranch.Open(storage, source, "logical");
            if (branch.Backend != CheckpointBackends.Refs) { Console.WriteLine("SKIP logical-workspace needs Store"); return; }
            var basis = branch.Head;
            var a = Create("writer");
            var b = Create("peer");
            var c = Create("conflict");
            ProductionToolDispatcher Create(string member)
            {
                using var lease = branch.ForkLogical(member);
                var root = lease.Root;
                checks.Check(lease.IsLogical && !Path.Exists(root) && lease.Base == basis && lease.Current == basis,
                    "no placeholder directory for " + member);
                checks.Throws<IOException>(() => branch.Resume(member).Dispose(), "one active lease per logical member");
                return new ProductionToolDispatcher(root)
                {
                    LogicalLeaseFactory = () => WorkspaceBranch.Open(storage, source, "logical", initialize: false).Resume(member),
                    SecurityEvaluator = new SecurityPolicyEvaluator(new(Path.Combine(home.FullName, "data")), root)
                        { ManagedWorkspaceRoot = root }
                };
            }
            checks.Throws<IOException>(() => branch.RetireStorage(), "no retirement while logical branches remain");
            checks.Throws<IOException>(() => branch.Fork("writer").Dispose(), "ordinary fork cannot steal a logical root");
            var expectLogical = true;
            async Task<PureToolResult> Call(ProductionToolDispatcher tools, string name, object args, bool ok = true)
            {
                var call = new PureToolCall(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args));
                var result = await tools.DispatchAsync(call);
                checks.Check(result.Success == ok, $"{name}: {result.Content}");
                if (expectLogical) checks.Check(!Path.Exists(tools.WorkspaceRoot), name + " kept the fork logical");
                return result;
            }
            var read = await Call(a, "read_file", new { path = "seed.txt:2-2" });
            checks.Check(read.Content.Contains("second") && !read.Content.Contains("first"), "logical selected lines");
            checks.Check((await Call(a, "list_dir", new { path = "." })).Content.Contains("nested"), "logical directory");
            var glob = await Call(a, "glob_files", new { pattern = "**/*.txt" });
            var grep = await Call(a, "grep_search", new { pattern = "first", glob = "**/*.txt", literal = true });
            foreach (var output in new[] { glob.Content, grep.Content })
                checks.Check(output.Contains("seed.txt") && output.Contains("nested/b.txt") && !output.Contains("ignore.txt") &&
                    !output.Contains("local.txt"), "root and nested ignore rules: " + output);
            a.Mode = PermissionMode.Plan;
            await Call(a, "write_file", new { path = "seed.txt", content = "not allowed" }, false);
            a.Mode = PermissionMode.Default;
            await Call(a, "write_file", new { path = seed, content = "outside" }, false);
            await Call(a, "edit_file", new { files = new[] {
                new { path = "seed.txt", old_string = "first", new_string = "bad" },
                new { path = "nested/b.txt", old_string = "missing", new_string = "bad" } } }, false);
            using (var viewed = branch.Resume("writer"))
                checks.Check(viewed.IsLogical && viewed.Current == basis, "rejected edits are atomic and never materialize");
            await Call(a, "write_file", new { path = "new/deep.txt", content = "one" });
            await Call(a, "write_file", new { path = "new/deep.txt", content = " two", append = true });
            await Call(a, "edit_file", new { files = new[] {
                new { path = "seed.txt", old_string = "first", new_string = "writer" },
                new { path = "new/deep.txt", old_string = "one two", new_string = "done" } } });
            await Call(b, "write_file", new { path = "peer.txt", content = "parallel" });
            await Call(c, "write_file", new { path = "seed.txt", content = "conflict" });
            checks.Check(!Path.Exists(a.WorkspaceRoot) && !Path.Exists(b.WorkspaceRoot) && !Path.Exists(c.WorkspaceRoot) &&
                branch.Head == basis && File.ReadAllText(seed).StartsWith("first"), "six tools without execution trees or publication");
            using (var peer = branch.Resume("peer"))
            {
                var published = branch.Publish(peer, basis);
                checks.Check(published.Published && published.WorkspaceUpdateError == null && peer.Base == peer.Current,
                    "logical fast-forward advances the reviewed marker");
                peer.Destroy();
            }
            using (var writer = branch.Resume("writer"))
            {
                checks.Check(!branch.Publish(writer, basis).Published, "stale target refused");
                var merged = branch.Publish(writer, branch.Head);
                checks.Check(merged.Published && merged.WorkspaceUpdateError == null && writer.IsLogical &&
                    writer.Current == writer.Base && !Path.Exists(writer.Root), "disjoint logical publication without a directory");
                checks.Check(!writer.RefreshFrom(merged.Head).HasConflicts && writer.IsLogical && writer.Current == merged.Head,
                    "refresh a nested result without materialization");
            }
            using (var conflict = branch.Resume("conflict"))
            {
                var expected = branch.Head;
                var failed = branch.Publish(conflict, expected);
                checks.Check(!failed.Published && failed.Plan is { HasConflicts: true } && branch.Head == expected &&
                    !Path.Exists(conflict.Root), "competing path leaves both heads untouched");
                conflict.Destroy();
            }
            using (var copy = branch.Fork("ordinary"))
            {
                checks.Check(File.ReadAllText(Path.Combine(copy.Root, "seed.txt")) == "writer\r\nsecond\r\n" &&
                    File.ReadAllText(Path.Combine(copy.Root, "new", "deep.txt")) == "done" &&
                    File.ReadAllText(Path.Combine(copy.Root, "peer.txt")) == "parallel", "writable sibling sees the merged tree");
                copy.Destroy();
            }
            await Call(a, "write_file", new { path = "pending.txt", content = "ready" });
            expectLogical = false;
            if (OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Pwsh) != null)
            {
                var command = await Call(a, "run_command", new { shell = "pwsh",
                    command = "if ((Get-Content pending.txt) -ne 'ready') { throw 'incomplete' }; Set-Content from-command.txt live" });
                checks.Check(command.ExitCode == 0 && File.Exists(Path.Combine(a.WorkspaceRoot, "from-command.txt")),
                    "first external command sees the complete latest tree: " + command.Content);
                checks.Check((await Call(a, "read_file", new { path = "from-command.txt" })).Content.Contains("live"),
                    "file tools switch to live files");
            }
            using (var writer = branch.Resume("writer"))
            {
                await writer.GetExecutionRootAsync();
                checks.Check(!writer.IsLogical && writer.Current != writer.Base, "materialization does not mark pending work published");
                File.WriteAllText(Path.Combine(writer.Root, "checkpoint.txt"), "sealed");
                var sealedHead = writer.Checkpoint();
                File.WriteAllText(Path.Combine(writer.Root, "checkpoint.txt"), "unsealed");
                var published = branch.Publish(writer, branch.Head);
                checks.Check(published.Published && published.WorkspaceUpdateError == null && published.Head == sealedHead,
                    "publish only the reviewed physical checkpoint");
            }
            using (var writer = branch.Resume("writer"))
            {
                checks.Check(writer.Base == writer.Current && !writer.IsLogical, "durable publication marker on reopen");
                writer.Destroy();
            }
            using (var verify = branch.Fork("verify"))
            {
                checks.Check(File.ReadAllText(Path.Combine(verify.Root, "checkpoint.txt")) == "sealed", "no unsealed publication");
                verify.Destroy();
            }
            using (var orphan = branch.ForkLogical("orphan")) { }
            var unknown = Directory.CreateDirectory(branch.MemberRoot("orphan")).FullName;
            File.WriteAllText(Path.Combine(unknown, "keep"), "untouched");
            checks.Throws<IOException>(() => branch.Resume("orphan").Dispose(), "directory without binding refused");
            checks.Check(File.ReadAllText(Path.Combine(unknown, "keep")) == "untouched", "preserve unowned files");
            Directory.Delete(unknown, true);
            using (var orphan = branch.Resume("orphan")) orphan.Destroy();
            branch.RetireStorage();
        }
        finally
        {
            foreach (var path in Directory.EnumerateFiles(home.FullName, "*", SearchOption.AllDirectories))
                File.SetAttributes(path, FileAttributes.Normal);
            home.Delete(true);
        }
    }
}
