using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 检索坐标与契约回归：每次检索自带的 <see cref="SearchScope"/>（外部目录的 .gitignore 分层、展示路径、
/// 锚定基准）、<c>!type</c> 与 rg 类型别名、glob 前导归一化、参数裁剪可见性、输出预算与目录剪枝。
/// 这一组针对的正是"把工作区全局状态当成单次检索上下文"引发的一整串缺陷。
/// </summary>
internal static class GrepScopeTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("grep-scope");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);

            async Task<PureToolResult> Grep(object args) =>
                await dispatcher.DispatchAsync(new("scope", "grep_search", JsonSerializer.Serialize(args)));

            void Write(string relative, string content)
            {
                var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }

            await CheckExternalScopeAsync(checks);
            await CheckTypeContractAsync(checks, Grep, Write);
            await CheckGlobNormalizationAsync(checks, Grep, Write);
            await CheckParameterClampAsync(checks, Grep, Write);
            await CheckOutputBudgetAsync(checks, Grep, Write);
            await CheckTraversalNotesAsync(checks, dispatcher, Write);
            await CheckMultilineFoldAsync(checks, Grep, Write);
            await CheckOverlappingLiteralAsync(checks, Grep, Write);
            await CheckDirectoryPruningAsync(checks, Grep, Write);
            await CheckFastEngineEdgeCasesAsync(checks, root, Grep, Write);
        }
        finally { TestTemp.Delete(root); }
    }

    private static string[] Listed(string content) => content.Split('\n')
        .Select(line => line.TrimEnd('\r'))
        .Where(line => line.Length > 0 && !line.StartsWith('[') && !line.StartsWith("next_cursor", StringComparison.Ordinal))
        .ToArray();

    /// <summary>
    /// 工作区之外的目标目录：展示路径相对目标仓库根，.gitignore 分层从仓库根一路装到检索根。
    /// 旧实现把检索坐标与 .gitignore 绑死在工作区根上，外部目录的规则整层丢失（FuFuReFS 会话的 WSL2 UNC 目标）。
    /// </summary>
    private static async Task CheckExternalScopeAsync(Checks checks)
    {
        var external = TestTemp.Create("grep-scope-external");
        var workspace = TestTemp.Create("grep-scope-workspace");
        try
        {
            void Write(string relative, string content)
            {
                var full = Path.Combine(external, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }

            Directory.CreateDirectory(Path.Combine(external, ".git")); // 标记仓库根
            Write(".gitignore", "out/\n*.log\n");
            Write("project/.gitignore", "generated/\n");
            Write("project/src/a.rs", "EXT_HIT\n");
            Write("project/out/b.rs", "EXT_HIT\n");
            Write("project/generated/c.rs", "EXT_HIT\n");
            Write("project/d.log", "EXT_HIT\n");
            Write("plain/.gitignore", "skip/\n");
            Write("plain/keep/x.txt", "PLAIN_HIT\n");
            Write("plain/skip/y.txt", "PLAIN_HIT\n");
            File.WriteAllText(Path.Combine(workspace, "keep.txt"), "no hit\n");

            var dispatcher = new ProductionToolDispatcher(workspace);
            async Task<PureToolResult> Grep(object args) =>
                await dispatcher.DispatchAsync(new("scope-external", "grep_search", JsonSerializer.Serialize(args)));

            var project = Path.Combine(external, "project");
            var scoped = await Grep(new { path = project, pattern = "EXT_HIT", output_mode = "files_with_matches" });
            checks.Check(scoped.Success && Listed(scoped.Content).SequenceEqual(["project/src/a.rs"]),
                "外部目录检索按目标仓库的 .gitignore 分层排除产物（got " + string.Join(",", Listed(scoped.Content)) + "）");

            var fromRoot = await Grep(new { path = external, pattern = "EXT_HIT", output_mode = "files_with_matches" });
            checks.Check(fromRoot.Success && Listed(fromRoot.Content).SequenceEqual(["project/src/a.rs"]),
                "检索起点就是仓库根时，它自己的 .gitignore 同样生效（got " + string.Join(",", Listed(fromRoot.Content)) + "）");

            var included = await Grep(new
            {
                path = project, pattern = "EXT_HIT", output_mode = "files_with_matches", include_ignored = true
            });
            checks.Check(included.Success &&
                         Listed(included.Content).SequenceEqual(["project/d.log", "project/generated/c.rs",
                             "project/out/b.rs", "project/src/a.rs"]),
                "include_ignored 连目标仓库的被忽略路径一起检索（got " + string.Join(",", Listed(included.Content)) + "）");

            var plain = await Grep(new { path = Path.Combine(external, "plain"), pattern = "PLAIN_HIT", output_mode = "files_with_matches" });
            checks.Check(plain.Success && Listed(plain.Content).SequenceEqual(["plain/keep/x.txt"]),
                "没有 .git 的普通目录也按它自己的 .gitignore 过滤（got " + string.Join(",", Listed(plain.Content)) + "）");

            var content = await Grep(new { path = project, pattern = "EXT_HIT" });
            checks.Check(content.Success && content.Content.Contains("## project/src/a.rs (1 处命中)") &&
                         !content.Content.Contains(external),
                "外部目标的展示路径相对目标仓库根，不含绝对路径");

            var first = await Grep(new
            {
                path = external, pattern = "EXT_HIT", output_mode = "files_with_matches", max_matches = 1
            });
            var cursor = ReadCursor(first.Content);
            var next = await Grep(new
            {
                path = external, pattern = "EXT_HIT", output_mode = "files_with_matches", max_matches = 1, cursor
            });
            checks.Check(cursor == "0:project/src/a.rs" && next.Success &&
                         next.Content.StartsWith("未找到匹配项。", StringComparison.Ordinal),
                "外部目录的游标按展示路径定位，可跨页续用（cursor=" + cursor + "）");
        }
        finally
        {
            TestTemp.Delete(external);
            TestTemp.Delete(workspace);
        }
    }

    /// <summary><c>!type</c> 以前通过校验却完全不生效；类型名以前与 <c>rg --type</c> 契约不兼容（rust、python…）。</summary>
    private static async Task CheckTypeContractAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        write("types/a.cs", "TYPE_HIT\n");
        write("types/b.json", "TYPE_HIT\n");
        write("types/c.rs", "TYPE_HIT\n");
        write("types/d.md", "TYPE_HIT\n");

        async Task<string[]> List(object args) =>
            Listed((await grep(args)).Content).OrderBy(item => item, StringComparer.Ordinal).ToArray();

        var excluded = await List(new { path = "types", pattern = "TYPE_HIT", output_mode = "files_with_matches", type = "!json" });
        checks.Check(excluded.SequenceEqual(["types/a.cs", "types/c.rs", "types/d.md"]),
            "type 的 ! 前缀真的排除该类型（got " + string.Join(",", excluded) + "）");

        var mixed = await List(new
        {
            path = "types", pattern = "TYPE_HIT", output_mode = "files_with_matches", type = new[] { "cs", "rs", "!rs" }
        });
        checks.Check(mixed.SequenceEqual(["types/a.cs"]),
            "同一数组里后出现的 !type 覆盖先出现的包含集（got " + string.Join(",", mixed) + "）");

        var alias = await List(new { path = "types", pattern = "TYPE_HIT", output_mode = "files_with_matches", type = "rust" });
        checks.Check(alias.SequenceEqual(["types/c.rs"]), "type 接受 rg 别名 rust（got " + string.Join(",", alias) + "）");

        var aliases = await List(new
        {
            path = "types", pattern = "TYPE_HIT", output_mode = "files_with_matches", type = new[] { "markdown", "csharp" }
        });
        checks.Check(aliases.SequenceEqual(["types/a.cs", "types/d.md"]),
            "type 接受 markdown 与 csharp 别名（got " + string.Join(",", aliases) + "）");

        var unknown = await grep(new { path = "types", pattern = "TYPE_HIT", type = "nosuchtype" });
        checks.Check(!unknown.Success && unknown.Content.Contains("未知的 type") && unknown.Content.Contains("别名"),
            "未知 type 如实报错并提示别名");
    }

    /// <summary>锚定路径常见的前导 <c>./</c> 与 <c>/</c> 以前静默零命中。</summary>
    private static async Task CheckGlobNormalizationAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        write("norm/src/a.cs", "NORM_HIT\n");
        write("norm/src/deep/b.cs", "NORM_HIT\n");
        write("norm/other/c.cs", "NORM_HIT\n");

        async Task<string[]> List(string glob) => Listed((await grep(new
        {
            path = "norm", pattern = "NORM_HIT", output_mode = "files_with_matches", glob
        })).Content).OrderBy(item => item, StringComparer.Ordinal).ToArray();

        var dotted = await List("./src/*.cs");
        checks.Check(dotted.SequenceEqual(["norm/src/a.cs"]), "glob 的前导 ./ 等价于锚定写法（got " + string.Join(",", dotted) + "）");
        var slashed = await List("/src/*.cs");
        checks.Check(slashed.SequenceEqual(["norm/src/a.cs"]), "glob 的前导 / 等价于锚定写法（got " + string.Join(",", slashed) + "）");
        var recursive = await List("./src/**/*.cs");
        checks.Check(recursive.SequenceEqual(["norm/src/a.cs", "norm/src/deep/b.cs"]),
            "glob 归一化后 ** 语义不变（got " + string.Join(",", recursive) + "）");
        var negated = await List("!./other/*.cs");
        checks.Check(negated.SequenceEqual(["norm/src/a.cs", "norm/src/deep/b.cs"]),
            "否定 glob 同样接受前导 ./（got " + string.Join(",", negated) + "）");
    }

    /// <summary>参数越界以前静默钳制/回退，与"未知参数必须报错"的契约自相矛盾。</summary>
    private static async Task CheckParameterClampAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        write("clamp/hits.txt", "CLAMP_HIT\nsecond\n");

        var context = await grep(new { path = "clamp", pattern = "CLAMP_HIT", context_lines = 99 });
        checks.Check(context.Success && context.Content.Contains("context_lines 上限 20"),
            "context_lines 超上限按 20 执行并如实提示");

        var matches = await grep(new { path = "clamp", pattern = "CLAMP_HIT", max_matches = 5000 });
        checks.Check(matches.Success && matches.Content.Contains("max_matches 上限 1000"),
            "max_matches 超上限按 1000 执行并如实提示");

        var negative = await grep(new { pattern = "x", context_lines = -1 });
        checks.Check(!negative.Success && negative.Content.Contains("context_lines"),
            "负的 context_lines 报错而不是静默当 0");

        var zero = await grep(new { pattern = "x", max_matches = 0 });
        checks.Check(!zero.Success && zero.Content.Contains("max_matches"),
            "非正的 max_matches 报错而不是静默回退 100");

        var within = await grep(new { path = "clamp", pattern = "CLAMP_HIT", context_lines = 1, max_matches = 10 });
        checks.Check(within.Success && !within.Content.Contains("上限"),
            "参数在范围内时不产生多余提示");
    }

    /// <summary>
    /// 输出预算：页脚以前按每个命中行重复预扣（长路径下 100 行就凭空吃掉 30 KiB+），
    /// only_matching 一行多命中以前直接误报"路径或上下文过长"。
    /// </summary>
    private static async Task CheckOutputBudgetAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        var deep = "budget/" + string.Join('/', Enumerable.Repeat("segment0123456789", 5));
        write(deep + "/hits.txt", string.Join('\n', Enumerable.Repeat("BUDGETLINE", 100)) + "\n");

        var page = await grep(new { path = deep + "/hits.txt", pattern = "BUDGETLINE", max_matches = 100 });
        var hitRows = page.Content.Split('\n').Count(line => line.Contains(": BUDGETLINE", StringComparison.Ordinal));
        var budgetCursor = ReadCursor(page.Content);
        var beyond = budgetCursor is null
            ? null
            : await grep(new { path = deep + "/hits.txt", pattern = "BUDGETLINE", max_matches = 100, cursor = budgetCursor });
        checks.Check(page.Success && hitRows == 100 && beyond is { Success: true } &&
                     beyond.Content.StartsWith("未找到匹配项。", StringComparison.Ordinal),
            $"长路径下 100 行命中一页返回，不因页脚预算提前分页（hitRows={hitRows}）");

        write("budget/many.txt", string.Join(' ', Enumerable.Repeat("tok", 120)) + "\n");
        var only = await grep(new { path = "budget/many.txt", pattern = "tok", only_matching = true });
        checks.Check(only.Success && only.Content.Contains("(120 处命中)"),
            "only_matching 一行上百处命中不再触发输出预算错误");

        // 页面提示要区分"命中上限"与"字节预算"，并给出收敛引导。
        write("budget/limit.txt", string.Join('\n', Enumerable.Range(1, 40).Select(i => $"LIMIT_HIT {i}")) + "\n");
        var limited = await grep(new { path = "budget/limit.txt", pattern = "LIMIT_HIT", max_matches = 5 });
        checks.Check(limited.Success && limited.Content.Contains("命中上限") &&
                     limited.Content.Contains("files_with_matches") && limited.Content.Contains("next_cursor"),
            "命中上限触发的分页提示给出 output_mode 收敛引导");

        // 单文件命中数超过单轮产出上限时，页面仍应一次写满：走"尾页回放"而不是静默丢命中。
        write("budget/replay.txt", string.Join('\n', Enumerable.Range(1, 300).Select(i => $"REPLAY_HIT {i}")) + "\n");
        var replay = await grep(new { path = "budget/replay.txt", pattern = "REPLAY_HIT", max_matches = 1000 });
        var replayRows = replay.Content.Split('\n').Count(line => line.Contains(": REPLAY_HIT", StringComparison.Ordinal));
        checks.Check(replay.Success && replayRows == 300,
            $"单文件命中数超过单轮产出上限时靠尾页回放补齐（hitRows={replayRows}）");
    }

    /// <summary>默认排除目录与目录符号链接以前静默跳过，与二进制/超大/非 UTF-8 的提示口径不一致。</summary>
    private static async Task CheckTraversalNotesAsync(Checks checks, ProductionToolDispatcher dispatcher,
        Action<string, string> write)
    {
        write("notes/src/y.txt", "NOTE_HIT\n");
        write("notes/bin/x.txt", "NOTE_HIT\n");
        write("notes/pkg/obj/z.txt", "NOTE_HIT\n");

        var grep = await dispatcher.DispatchAsync(new("notes-grep", "grep_search",
            JsonSerializer.Serialize(new { path = "notes", pattern = "NOTE_HIT", output_mode = "files_with_matches" })));
        checks.Check(grep.Success && grep.Content.Contains("notes/src/y.txt") &&
                     grep.Content.Contains("已跳过 2 个默认排除目录") && grep.Content.Contains("include_ignored: true"),
            "grep 如实报告被默认排除的目录数量与开关（got " + grep.Content.Replace('\n', '|') + "）");

        var glob = await dispatcher.DispatchAsync(new("notes-glob", "glob_files",
            JsonSerializer.Serialize(new { path = "notes", pattern = "**/*.txt" })));
        checks.Check(glob.Success && glob.Content.Contains("notes/src/y.txt") &&
                     glob.Content.Contains("已跳过 2 个默认排除目录") && !glob.Content.Contains("bin/"),
            "glob_files 与 grep 共用同一份跳过口径（got " + glob.Content.Replace('\n', '|') + "）");

        var included = await dispatcher.DispatchAsync(new("notes-glob-included", "glob_files",
            JsonSerializer.Serialize(new { path = "notes", pattern = "**/*.txt", include_ignored = true })));
        checks.Check(included.Success && included.Content.Contains("notes/bin/x.txt") && !included.Content.Contains("默认排除"),
            "include_ignored 检索默认排除目录时不再报告跳过");
    }

    /// <summary>
    /// 多行匹配超过 30 行时折叠；折叠只推进"已写出"指针，紧随其后、起点落在折叠区里的匹配首部不能被吞掉。
    /// </summary>
    private static async Task CheckMultilineFoldAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        var lines = new List<string> { "S1" };
        for (var i = 0; i < 39; i++) lines.Add($"filler {i}");
        lines.Add("ENDMARK S2");
        write("fold/span.txt", string.Join('\n', lines) + "\n");

        var page = await grep(new { path = "fold/span.txt", pattern = "S1.*ENDMARK|S2", multiline = true });
        checks.Check(page.Success && page.Content.Contains("本处匹配延续到第 41 行") &&
                     page.Content.Contains("41: ENDMARK S2"),
            "折叠区里后续匹配的首行仍然展示（got " + page.Content.Replace('\n', '|') + "）");
    }

    /// <summary>多行字面量 + word：被边界拒绝的匹配以前按模式长度步进，会跳过与前一处重叠的合法命中。</summary>
    private static async Task CheckOverlappingLiteralAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        write("overlap/literal.txt", "xa-a-a\n");
        var page = await grep(new
        {
            path = "overlap/literal.txt", pattern = "a-a", literal = true, word = true, multiline = true
        });
        checks.Check(page.Success && page.Content.Contains("(1 处命中)") && page.Content.Contains("1: xa-a-a"),
            "重叠合法命中不再被按模式长度步进跳过（got " + page.Content.Replace('\n', '|') + "）");
    }

    /// <summary>
    /// 锚定 glob 必须按字面前缀剪掉不可达子树，同时不能漏掉任何可达文件。
    /// 剪枝是否发生用"默认排除目录的计数"观测：被剪掉的子树里的 bin/obj 根本不会被访问。
    /// </summary>
    private static async Task CheckDirectoryPruningAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        write("prune/src/a.cs", "PRUNE_HIT\n");
        write("prune/src/deep/b.cs", "PRUNE_HIT\n");
        write("prune/src/app/x.cs", "PRUNE_HIT\n");
        write("prune/lib/y.cs", "PRUNE_HIT\n");
        write("prune/other/z.cs", "PRUNE_HIT\n");
        write("prune/src/bin/skip1.txt", "PRUNE_HIT\n");
        write("prune/noise/bin/skip2.txt", "PRUNE_HIT\n");
        write("prune/noise/deep/bin/skip3.txt", "PRUNE_HIT\n");

        async Task<string[]> List(object glob) => Listed((await grep(new
        {
            path = "prune", pattern = "PRUNE_HIT", output_mode = "files_with_matches", glob
        })).Content).OrderBy(item => item, StringComparer.Ordinal).ToArray();

        var exact = await List(new[] { "src/deep/b.cs" });
        checks.Check(exact.SequenceEqual(["prune/src/deep/b.cs"]),
            "精确文件 glob 只返回目标文件（got " + string.Join(",", exact) + "）");

        var midSegment = await List(new[] { "src/ap*/x.cs" });
        checks.Check(midSegment.SequenceEqual(["prune/src/app/x.cs"]),
            "目录名中段带通配符的锚定 glob 不被误剪（got " + string.Join(",", midSegment) + "）");

        var doubleStar = await List(new[] { "**/b.cs" });
        checks.Check(doubleStar.SequenceEqual(["prune/src/deep/b.cs"]),
            "以 ** 开头的锚定 glob 不剪枝、不漏文件（got " + string.Join(",", doubleStar) + "）");

        var single = await List(new[] { "src/*.cs" });
        checks.Check(single.SequenceEqual(["prune/src/a.cs"]),
            "单层 * 不跨目录（got " + string.Join(",", single) + "）");

        var union = await List(new[] { "lib/*.cs", "other/*.cs" });
        checks.Check(union.SequenceEqual(["prune/lib/y.cs", "prune/other/z.cs"]),
            "多个正向锚定 glob 取并集（got " + string.Join(",", union) + "）");

        var pruned = await grep(new
        {
            path = "prune", pattern = "PRUNE_HIT", output_mode = "files_with_matches", glob = new[] { "src/deep/b.cs" }
        });
        checks.Check(pruned.Success && !pruned.Content.Contains("默认排除目录"),
            "锚定 glob 剪掉了不可达子树：那些子树里的 bin/ 根本没有被访问");

        var unpruned = await grep(new { path = "prune", pattern = "PRUNE_HIT", output_mode = "files_with_matches" });
        checks.Check(unpruned.Success && unpruned.Content.Contains("已跳过 3 个默认排除目录"),
            "没有锚定 glob 时三处 bin 全部访问并计数（got " + unpruned.Content.Replace('\n', '|') + "）");
    }

    /// <summary>
    /// 分块跨界（>256 KiB LF/CRLF/中文多字节与 >256 命中回放）、大文件块 2 非 UTF-8 GBK 回退、
    /// RegexPrefilter 合取/多分支/空分支/换行逃逸保真，以及 GitIgnore 无取反 FrozenSet 与含 ! 取反层混用。
    /// </summary>
    private static async Task CheckFastEngineEdgeCasesAsync(Checks checks, string root,
        Func<object, Task<PureToolResult>> grep, Action<string, string> write)
    {
        // 1) >256 KiB 分块跨界（CRLF + 中文多字节 + 跨页 >256 命中），确保行号与跨块匹配 100% 精确。
        var chunkLines = new List<string>(4200);
        for (var i = 1; i <= 4200; i++)
        {
            if (i == 3900) chunkLines.Add($"// 跨块标记_Async(中文注释) row={i}");
            else if (i <= 265) chunkLines.Add($"CHUNK_REPLAY_HIT row={i}");
            else chunkLines.Add($"// 普通填充行 number={i} ComputeSomething(context) // padding text to cross 256KiB");
        }
        write("fast/chunk_crlf.cs", string.Join("\r\n", chunkLines) + "\r\n");

        var crossContent = await grep(new { path = "fast/chunk_crlf.cs", pattern = "跨块标记_Async\\(" });
        checks.Check(crossContent.Success && crossContent.Content.Contains("3900: // 跨块标记_Async(中文注释) row=3900"),
            "超过 256 KiB 的 CRLF+中文文件分块对换行齐，跨块命中行号精确（got " + crossContent.Content.Replace('\n', '|') + "）");

        var replayMany = await grep(new { path = "fast/chunk_crlf.cs", pattern = "CHUNK_REPLAY_HIT", max_matches = 300 });
        var replayCount = replayMany.Content.Split('\n').Count(l => l.Contains(": CHUNK_REPLAY_HIT", StringComparison.Ordinal));
        checks.Check(replayMany.Success && replayCount == 265,
            $">256 KiB 大文件超过单轮 256 命中上限时仍通过尾页回放完整返回 265 行（got {replayCount}）");

        // 2) 第一块全纯 ASCII、第二块（>260 KiB 处）才出现 GBK 非 UTF-8 字节的大文件：不能误报 UTF-8 或漏匹配。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbkEnc = Encoding.GetEncoding(936);
        var bigGbkPath = Path.Combine(root, "fast", "late_gbk.txt");
        using (var fs = File.Create(bigGbkPath))
        {
            var pad = Encoding.ASCII.GetBytes(new string('a', 120) + "\r\n");
            for (var i = 0; i < 2300; i++) fs.Write(pad); // >280 KiB 纯 ASCII 首块
            fs.Write(gbkEnc.GetBytes("尾部中文关键字_LATE_GBK\r\n"));
        }
        var lateGbk = await grep(new { path = "fast/late_gbk.txt", pattern = "尾部中文关键字_LATE_GBK" });
        checks.Check(lateGbk.Success && lateGbk.Content.Contains("尾部中文关键字_LATE_GBK") &&
                     lateGbk.Content.Contains("不是 UTF-8"),
            "超过 256 KiB 且在第二块才出现 GBK 的文件仍正确回退解码并标记非 UTF-8");

        // 3) 独立 CR（'\r'）结尾文本与 \n 混合文件：保持与 StreamReader.ReadLine 一致。
        write("fast/cr_only.txt", "first\rCR_HIT_SECOND\rthird\n");
        var crRes = await grep(new { path = "fast/cr_only.txt", pattern = "CR_HIT_SECOND" });
        checks.Check(crRes.Success && crRes.Content.Contains("2: CR_HIT_SECOND"),
            "含独立 \\r 断行的文件与 StreamReader 行号口径一致");

        // 4) 正则预过滤声音性与边缘构造（合取多锚点、空分支 foo|bar|、multiline CRLF 换行转义、单行多命中 count 去重）。
        write("fast/regex.cs",
            "ComputeAlphaX ComputeBetaX ComputeGammaX\r\n" +
            "ComputeAlphaX line2\r\n" +
            "noUpperX ComputeOnly\r\n" +
            "alpha\r\nbeta\r\n");
        var conjCount = await grep(new { path = "fast/regex.cs", pattern = @"\bCompute[A-Za-z]+X\b", output_mode = "count" });
        checks.Check(conjCount.Success && conjCount.Content.Contains("fast/regex.cs: 2"),
            "同文件合取字面量预筛与单行多处命中只计一次行数语义严格一致");
        var emptyBranch = await grep(new { path = "fast/regex.cs", pattern = "NEVER_AAA|" });
        checks.Check(emptyBranch.Success && emptyBranch.Content.Contains("1: ComputeAlphaX"),
            "包含空分支的正则不误触发字面量拒检");
        var mlCrlf = await grep(new { path = "fast/regex.cs", pattern = @"alpha\nbeta", multiline = true });
        checks.Check(mlCrlf.Success && mlCrlf.Content.Contains("4: alpha") && mlCrlf.Content.Contains("5: beta"),
            "multiline 正则中的 \\n 在 CRLF 原始字节下不被预过滤器误过滤");
        var denseUpper = await grep(new { path = "fast/regex.cs", pattern = @"\b[A-Z]{2,}[a-z]+X\b", output_mode = "count" });
        checks.Check(denseUpper.Success && denseUpper.Content.StartsWith("未找到匹配项。", StringComparison.Ordinal),
            "密集字符类 [A-Z] 在不命中时正确返回空");

        // 5) GitIgnoreRules 快路径：纯正向 FrozenSet 层与带 ! 取反层嵌套 + 多点后缀 *.min.js。
        write("gi/pure/.gitignore", "*.tmp\n*.min.js\nbin/\nsecret.cfg\n");
        write("gi/pure/keep.js", "GI_FAST\n");
        write("gi/pure/app.min.js", "GI_FAST\n");
        write("gi/pure/a.tmp", "GI_FAST\n");
        write("gi/pure/secret.cfg", "GI_FAST\n");
        write("gi/pure/neg/.gitignore", "*.log\n!keep.log\n");
        write("gi/pure/neg/drop.log", "GI_FAST\n");
        write("gi/pure/neg/keep.log", "GI_FAST\n");
        var giFiles = Listed((await grep(new { path = "gi/pure", pattern = "GI_FAST", output_mode = "files_with_matches" })).Content)
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        checks.Check(giFiles.SequenceEqual(["gi/pure/keep.js", "gi/pure/neg/keep.log"]),
            "GitIgnore 无取反 FrozenSet 层与带 ! 取反层叠加结果完全正确（got " + string.Join(",", giFiles) + "）");
    }

    internal static string? ReadCursor(string page)
    {
        const string prefix = "next_cursor: ";
        var line = page[(page.LastIndexOf('\n') + 1)..];
        return line.StartsWith(prefix, StringComparison.Ordinal)
            ? System.Text.Json.JsonSerializer.Deserialize<string>(line[prefix.Length..])
            : null;
    }
}
