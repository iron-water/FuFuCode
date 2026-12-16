using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>read_file / list_dir：页预算、越界回退、编码错误、共享读、选区钳制、空结果口径。</summary>
internal static class ReadToolTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("read-tools");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            Task<PureToolResult> Read(object args) =>
                dispatcher.DispatchAsync(new("read-test", "read_file", JsonSerializer.Serialize(args)));

            // 分页有字符预算：一页不会大到被循环层折叠中段，并给出可续读的 offset。
            var wide = Path.Combine(root, "wide.txt");
            await File.WriteAllLinesAsync(wide, Enumerable.Range(1, 3000).Select(i => $"row {i:D5} " + new string('w', 80)));
            var page = await Read(new { path = "wide.txt", offset = 1, limit = 2000 });
            checks.Check(page.Success && page.Content == NativeAgentLoop.PruneForTest(page.Content),
                "a paged read fits the loop budget without middle folding");
            var hint = System.Text.RegularExpressions.Regex.Match(page.Content, @"本页已达输出上限，读取至第 (\d+) 行。使用 offset: (\d+)");
            checks.Check(hint.Success && int.Parse(hint.Groups[2].Value) == int.Parse(hint.Groups[1].Value) + 1 &&
                         page.Content.Contains($"{hint.Groups[1].Value}\trow {int.Parse(hint.Groups[1].Value):D5}"),
                "the budget stop names the last emitted line and the next offset");

            // 跟着续读提示走完整个文件，行不丢不重。
            var seen = new List<int>();
            var offset = 1;
            for (var guard = 0; guard < 20; guard++)
            {
                var next = await Read(new { path = "wide.txt", offset, limit = 5000 });
                foreach (var line in next.Content.Split('\n'))
                {
                    var tab = line.IndexOf('\t');
                    if (tab > 0 && int.TryParse(line.AsSpan(0, tab), out var n)) seen.Add(n);
                }
                var more = System.Text.RegularExpressions.Regex.Match(next.Content, @"使用 offset: (\d+)");
                if (!more.Success) break;
                offset = int.Parse(more.Groups[1].Value);
            }
            checks.Check(seen.SequenceEqual(Enumerable.Range(1, 3000)), "following continuation hints reads every line exactly once");

            // 越界回退：末尾长行也要截断，总量受页预算约束。
            var longTail = Path.Combine(root, "long-tail.txt");
            await File.WriteAllLinesAsync(longTail, Enumerable.Range(1, 300).Select(i => $"T{i} " + new string('t', 20_000)));
            var past = await Read(new { path = "long-tail.txt", offset = 9999 });
            checks.Check(past.Success && past.Content.Contains("超出文件总行数（共 300 行）") && past.Content.Contains("300\tT300") &&
                         past.Content.Contains("已截断") && past.Content == NativeAgentLoop.PruneForTest(past.Content),
                "out-of-range offset returns a bounded tail with capped long lines");
            var shortTail = await Read(new { path = "wide.txt", offset = 9999 });
            checks.Check(shortTail.Content.Contains("最后 200 行") && shortTail.Content.Contains("2801\trow 02801") &&
                         !shortTail.Content.Contains("2800\trow"), "short-line tail still returns the last 200 lines");

            // 非 UTF-8 兼容编码（GBK/GB18030 等）在每条读取路径上都能无损解码并标注编码；真正损坏的编码仍报错。
            var gbk = Path.Combine(root, "gbk.txt");
            await File.WriteAllBytesAsync(gbk, [(byte)'a', 0xC4, 0xE3, 0xBA, 0xC3, (byte)'\n']);
            foreach (var args in new object[] { new { path = "gbk.txt" }, new { path = "gbk.txt", offset = 1 }, new { path = "gbk.txt:1" } })
            {
                var result = await Read(args);
                checks.Check(result.Success && result.Content.Contains("a你好") && result.Content.Contains("[编码："),
                    "non UTF-8 compatible text decodes cleanly: " + JsonSerializer.Serialize(args));
            }
            var badUtf16 = Path.Combine(root, "bad-utf16.txt");
            await File.WriteAllBytesAsync(badUtf16, [0xFF, 0xFE, 0x00, 0xD8]);
            var badResult = await Read(new { path = "bad-utf16.txt" });
            checks.Check(!badResult.Success && badResult.Content.Contains("无法作为"),
                "genuinely undecodable UTF-16 sequence fails cleanly");

            // 正被其它进程写入（写句柄共享读写）的日志可以读取。
            var log = Path.Combine(root, "live.log");
            await using (var writer = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                writer.Write("first\nsecond\n"u8);
                writer.Flush();
                var paged = await Read(new { path = "live.log", offset = 1, limit = 10 });
                var selected = await Read(new { path = "live.log:2" });
                var whole = await Read(new { path = "live.log" });
                checks.Check(paged.Success && paged.Content.Contains("2\tsecond") && selected.Success &&
                             selected.Content.Contains("2\tsecond") && whole.Success && whole.Content.Contains("second"),
                    "files held open by a writer remain readable on every path");
            }

            // 选区终点越界钳到末行，起点越界才报错；选区输出同样受预算约束。
            var select = Path.Combine(root, "select.txt");
            await File.WriteAllLinesAsync(select, Enumerable.Range(1, 50).Select(i => $"line{i}"));
            var clamped = await Read(new { path = "select.txt:48-60" });
            checks.Check(clamped.Success && clamped.Content.Contains("50\tline50") && !clamped.Content.Contains("超出"),
                "a selection end beyond EOF is clamped");
            checks.Check(!(await Read(new { path = "select.txt:60-70" })).Success, "a selection start beyond EOF is rejected");
            var bigSelect = await Read(new { path = "wide.txt:1-3000" });
            checks.Check(bigSelect.Success && bigSelect.Content.Contains("选区输出已达上限") &&
                         bigSelect.Content.Contains("wide.txt:") && bigSelect.Content == NativeAgentLoop.PruneForTest(bigSelect.Content),
                "a large selection stops at the page budget and names the remaining range");

            // 空结果有明确文字，不返回空串。
            await File.WriteAllTextAsync(Path.Combine(root, "empty.txt"), "");
            checks.Check((await Read(new { path = "empty.txt" })).Content == "（文件为空）", "whole-read of an empty file says so");
            Directory.CreateDirectory(Path.Combine(root, "empty-dir"));
            var emptyDir = await dispatcher.DispatchAsync(new("ls-empty", "list_dir", """{"path":"empty-dir"}"""));
            checks.Check(emptyDir.Success && emptyDir.Content == "（空目录）", "list_dir of an empty directory says so");

            // 逐行整读分支不把 LF 改写成 CRLF。
            var lf = Path.Combine(root, "lf.txt");
            await File.WriteAllTextAsync(lf, string.Concat(Enumerable.Range(1, 9000).Select(i => $"lf line {i}\n")));
            var lfRead = await Read(new { path = "lf.txt" });
            checks.Check(lfRead.Success && lfRead.Content.Contains("lf line 1\nlf line 2\n") && !lfRead.Content.Contains('\r'),
                "line-bounded whole reads keep LF line endings");

            var listed = await dispatcher.DispatchAsync(new("ls", "list_dir", "{}"));
            checks.Check(listed.Success && listed.Content.Contains("[DIR]  empty-dir") && listed.Content.Contains("[FILE] wide.txt"),
                "list_dir keeps the [DIR]/[FILE] contract");

            await CheckPathNormalizationAndDirectoryEdgesAsync(checks, root, dispatcher);
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task CheckPathNormalizationAndDirectoryEdgesAsync(Checks checks, string root, ProductionToolDispatcher dispatcher)
    {
        var extBase = TestTemp.Create("read-path-norm");
        try
        {
            var kubai = Directory.CreateDirectory(Path.Combine(extBase, "Great-notes", "Design (v2)", "Kubai")).FullName;
            await File.WriteAllTextAsync(Path.Combine(kubai, "spec.md"), "KUBAI_OK\n");

            // 1. list_dir / glob_files / grep_search / read_file handle quoted paths & file:// URIs outside workspace.
            var quotedList = await dispatcher.DispatchAsync(new("ls-q", "list_dir",
                JsonSerializer.Serialize(new { path = $"\"{kubai}\"" })));
            checks.Check(quotedList.Success && quotedList.Content.Contains("spec.md"),
                "list_dir strips outer quotes on external path");

            var uri = new Uri(kubai).AbsoluteUri;
            var uriList = await dispatcher.DispatchAsync(new("ls-uri", "list_dir",
                JsonSerializer.Serialize(new { path = uri })));
            checks.Check(uriList.Success && uriList.Content.Contains("spec.md"),
                "list_dir resolves file:// URI on external directory");

            var globQuoted = await dispatcher.DispatchAsync(new("glob-q", "glob_files",
                JsonSerializer.Serialize(new { path = $"'{kubai}'", pattern = "*.md" })));
            checks.Check(globQuoted.Success && globQuoted.Content.Contains("spec.md"),
                "glob_files strips quotes and finds files in external dir");

            var grepQuoted = await dispatcher.DispatchAsync(new("grep-q", "grep_search",
                JsonSerializer.Serialize(new { path = $"& \"{kubai}\"", pattern = "KUBAI_OK" })));
            checks.Check(grepQuoted.Success && grepQuoted.Content.Contains("KUBAI_OK"),
                "grep_search handles PowerShell-quoted external dir");

            // 2. list_dir / glob_files report clearer diagnostic when path points to a file.
            var fileAsDir = await dispatcher.DispatchAsync(new("ls-file", "list_dir",
                JsonSerializer.Serialize(new { path = Path.Combine(kubai, "spec.md") })));
            checks.Check(!fileAsDir.Success && fileAsDir.Content.Contains("文件而非目录", StringComparison.Ordinal),
                "list_dir clarifies when target is a file instead of a directory");

            var globFile = await dispatcher.DispatchAsync(new("glob-file", "glob_files",
                JsonSerializer.Serialize(new { path = Path.Combine(kubai, "spec.md") })));
            checks.Check(!globFile.Success && globFile.Content.Contains("文件而非目录", StringComparison.Ordinal),
                "glob_files clarifies when target is a file");

            // 3. KernelPathResolver: tilde, foreign Windows paths, bare drive normalization & malformed drive rejection.
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                checks.Equal(Path.GetFullPath(Path.Combine(home, "sub", "a.txt")),
                    KernelPathResolver.ResolvePath("~/sub/a.txt", root),
                    "ResolvePath expands ~/ relative to UserProfile");
                checks.Equal(Path.GetFullPath(home),
                    KernelPathResolver.ResolvePath("~", root),
                    "ResolvePath expands bare ~ to UserProfile");
            }
            if (OperatingSystem.IsWindows())
            {
                checks.Equal(@"C:\", KernelPathResolver.ResolvePath("C:", root),
                    "ResolvePath normalizes bare drive letter C: to drive root C:\\");
                checks.Equal(@"C:\Great-notes\Design\Kubai",
                    KernelPathResolver.ResolvePath("/mnt/c/Great-notes/Design/Kubai", root),
                    "ResolvePath converts WSL /mnt/c/ path");
                checks.Check(!KernelPathResolver.TryResolvePath("D:relpath", root, out _, out var relErr) &&
                             relErr.Contains("分隔符", StringComparison.Ordinal),
                    "ResolvePath rejects ambiguous drive-relative Windows path like D:relpath");
            }

            // 4. Physical ListDir / GlobFiles enforce SecurityReadable on denied target dir even without outer SecurityToolDispatcher.
            var dataDir = TestTemp.Create("read-sec-data");
            try
            {
                var deniedDir = Directory.CreateDirectory(Path.Combine(root, "private-sub")).FullName;
                await File.WriteAllTextAsync(Path.Combine(deniedDir, "secret.txt"), "top-secret");
                var store = new FuFuCode.Core.Security.SecurityPolicyStore(dataDir);
                store.Update(s => s with
                {
                    Enabled = true,
                    FileRules = [new FuFuCode.Core.Security.FileSecurityRule("private-sub/**", FuFuCode.Core.Security.SecurityAction.Deny, FuFuCode.Core.Security.SecurityAction.Deny, FuFuCode.Core.Security.SecurityAction.Deny)]
                });
                var secured = new ProductionToolDispatcher(root)
                {
                    SecurityEvaluator = new FuFuCode.Core.Security.SecurityPolicyEvaluator(store, root)
                };
                var secLs = await secured.DispatchAsync(new("sec-ls", "list_dir", """{"path":"private-sub"}"""));
                var secGlob = await secured.DispatchAsync(new("sec-glob", "glob_files", """{"path":"\"private-sub\""}"""));
                checks.Check(!secLs.Success && secLs.Content.Contains("访问被拒绝", StringComparison.Ordinal),
                    "list_dir refuses denied target directory directly");
                checks.Check(!secGlob.Success && secGlob.Content.Contains("访问被拒绝", StringComparison.Ordinal),
                    "glob_files refuses denied quoted directory via identical KernelPathResolver rules");

                var resolvedCwd = FuFuCode.Core.Security.CommandDirectoryGrants.Resolve(root, uri);
                checks.Equal(Path.TrimEndingDirectorySeparator(kubai), resolvedCwd.Requested,
                    "CommandDirectoryGrants resolves file:// URI consistently");
            }
            finally
            {
                TestTemp.Delete(dataDir);
            }
        }
        finally
        {
            TestTemp.Delete(extBase);
        }
    }
}
