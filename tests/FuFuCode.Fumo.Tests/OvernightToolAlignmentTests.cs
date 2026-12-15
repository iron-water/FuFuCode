using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 覆盖夜间长会话暴露的 FUMO 内核与工具共性问题：
/// 1) 模型全字段填充空值/零值/snake_case 别名（read_file/write_file/edit_file/grep_search/glob_files/run_command/update_plan/script/subagent）
/// 2) read_file 标准 start_line/end_line、path:A-B+offset 兼容、pages 非 PDF 容错、>10MB 整读与 GBK 解码
/// 3) grep_search GBK 中文匹配
/// 4) edit_file 幂等 hunk 批改容错
/// 5) kernel(action=models/inspect) 可用模型与推理档位暴露
/// 6) subagent effort=persistent、tasks=[] 单任务回退与写屏障安全、wait 参数别名、fork 禁调工具提示
/// 7) ShadowGitHistory / WorkspaceTimeline 面对独占锁定文件不炸工具
/// 8) OpenAiCompatibleModelClient 对 persistent/unsupported reasoning_effort 400 自动降级重试
/// </summary>
internal static class OvernightToolAlignmentTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("overnight");
        try
        {
            await TestToolToleranceAndCapabilitiesAsync(checks, root);
            await TestKernelModelsAndScriptToleranceAsync(checks, root);
            await TestSubagentAlignmentAsync(checks, root);
            await TestShadowGitLockedFileToleranceAsync(checks, root);
            await TestOpenAiCompatibleReasoningFallbackAsync(checks);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    private static async Task TestToolToleranceAndCapabilitiesAsync(Checks checks, string root)
    {
        var work = Path.Combine(root, "tools");
        Directory.CreateDirectory(Path.Combine(work, "sub"));
        var dispatcher = new ProductionToolDispatcher(work);

        Task<PureToolResult> Call(string name, object args) =>
            dispatcher.DispatchAsync(new PureToolCall("t_" + name, name, JsonSerializer.Serialize(args)), CancellationToken.None);

        // 1. read_file: start_line/end_line, dummy pages on txt, path:A-B + offset:1 limit:0, GBK & >10MB whole read.
        var sample = Path.Combine(work, "sub", "alpha.txt");
        await File.WriteAllTextAsync(sample, "L1\nL2\nL3\nL4\nL5\n", Encoding.UTF8);

        var rRange = await Call("read_file", new { path = "sub/alpha.txt", start_line = 2, end_line = 4, pages = "" });
        checks.Check(rRange.Success && rRange.Content.Contains("2\tL2") && rRange.Content.Contains("4\tL4") && !rRange.Content.Contains("5\tL5"),
            "read_file 支持 start_line/end_line 且忽略空 pages");

        var rPagesIgnored = await Call("read_file", new { path = "sub/alpha.txt", pages = "1-2", offset = 1, limit = 0 });
        checks.Check(rPagesIgnored.Success && rPagesIgnored.Content.Contains("已忽略 pages") && rPagesIgnored.Content.Contains("1\tL1"),
            "read_file 对非 PDF 文件带 pages 容错忽略并附提示");

        var rSelAndOffset = await Call("read_file", new { path = "sub/alpha.txt:2-3", offset = 1, limit = 0 });
        checks.Check(rSelAndOffset.Success && rSelAndOffset.Content.Contains("2\tL2") && rSelAndOffset.Content.Contains("3\tL3") && !rSelAndOffset.Content.Contains("4\tL4"),
            "read_file 同时传 path:A-B 与默认 offset/limit=0 时兼容执行");

        // >10MB 文本文件走整读流（不再因 10MB 门槛直接拒绝）。
        var largePath = Path.Combine(work, "big-11mb.txt");
        var chunk = new string('x', 100) + "\n";
        var bigSb = new StringBuilder(11 * 1024 * 1024);
        for (var i = 0; i < 110_000; i++) bigSb.Append(chunk);
        await File.WriteAllTextAsync(largePath, bigSb.ToString(), new UTF8Encoding(false));
        var rBig = await Call("read_file", new { path = "big-11mb.txt", offset = 1, limit = 50 });
        checks.Check(rBig.Success && rBig.Content.Contains("1\t" + new string('x', 100)),
            "read_file 对 >10MB 文件的流式分页读取放开旧硬阻断");

        var rBigSel = await Call("read_file", new { file_path = "big-11mb.txt", start_line = 1000, end_line = 1002 });
        checks.Check(rBigSel.Success && rBigSel.Content.Contains("1000\t" + new string('x', 100)) &&
                     rBigSel.Content.Contains("1002\t") && !rBigSel.Content.Contains("1003\t"),
            "read_file 对 >10MB 文件支持流式 start_line/end_line 行区间读取及 file_path 别名");

        // 2. write_file & edit_file 全字段空占位 + batch no-op 跳过。
        var wfRes = await Call("write_file", new
        {
            path = "written.txt",
            content = "first\nsecond\nthird\n",
            append = false,
            encoding = "",
            files = Array.Empty<object>()
        });
        checks.Check(wfRes.Success && File.Exists(Path.Combine(work, "written.txt")),
            "write_file 忽略空 files[] 与空 encoding 占位");

        var efSingle = await Call("edit_file", new
        {
            path = "written.txt",
            old_string = "second",
            new_string = "SECOND",
            start_line = 0,
            end_line = 0,
            replace_all = false,
            regex = false,
            files = Array.Empty<object>(),
            edits = Array.Empty<object>()
        });
        checks.Check(efSingle.Success && (await File.ReadAllTextAsync(Path.Combine(work, "written.txt"))).Contains("SECOND"),
            "edit_file 忽略空 files[]/edits[] 与 start_line=0/end_line=0 占位");

        var efBatchNoop = await Call("edit_file", new
        {
            path = "written.txt",
            edits = new object[]
            {
                new { old_string = "SECOND", new_string = "SECOND" },
                new { old_string = "third", new_string = "THIRD" },
            }
        });
        var editedText = await File.ReadAllTextAsync(Path.Combine(work, "written.txt"));
        checks.Check(efBatchNoop.Success && editedText.Contains("THIRD"),
            "edit_file 批量 edits 遇幂等无变更 hunk 容错跳过并继续应用后续变更");

        // 3. grep_search 全字段空占位 + GBK 非 UTF-8 中文检索。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbkPath = Path.Combine(work, "sub", "notes_gbk.txt");
        await File.WriteAllBytesAsync(gbkPath, Encoding.GetEncoding(936).GetBytes("hello 中文关键字 world\n"));

        var grepGbk = await Call("grep_search", new
        {
            pattern = "中文关键字",
            path = "",
            output_mode = "",
            max_matches = 100,
            max_filesize = "",
            cursor = "0"
        });
        checks.Check(grepGbk.Success && grepGbk.Content.Contains("中文关键字") && grepGbk.Content.Contains("notes_gbk.txt"),
            "grep_search 支持非 UTF-8 GBK 文件中文匹配且容忍空/0 默认占位参数");

        // 4. glob_files 空 pattern、前导 ./、多 pattern、offset 与 limit 别名；list_dir 校验与分页。
        var globDefault = await Call("glob_files", new { pattern = "", path = "", limit = 20 });
        checks.Check(globDefault.Success && globDefault.Content.Contains("written.txt"),
            "glob_files 省略/空 pattern 默认 **/* 并支持 limit 别名");

        var globDotSlash = await Call("glob_files", new { pattern = "./sub/*.txt", max_results = 0 });
        checks.Check(globDotSlash.Success && globDotSlash.Content.Contains("alpha.txt"),
            "glob_files 自动规范前导 ./ 与 max_results=0 占位");

        await File.WriteAllTextAsync(Path.Combine(work, "sub", "doc.md"), "# doc");
        var globMulti = await Call("glob_files", new { pattern = new[] { "*.md", "./sub/*.txt" } });
        checks.Check(globMulti.Success && globMulti.Content.Contains("doc.md") && globMulti.Content.Contains("alpha.txt"),
            "glob_files 支持多模式数组并去重");
        var globOffset = await Call("glob_files", new { pattern = "./sub/*", offset = 1, max_results = 1 });
        checks.Check(globOffset.Success && globOffset.Content.Contains("offset=1"),
            "glob_files 支持 offset/max_results 分页");

        var listBad = await Call("list_dir", new { path = 123 });
        checks.Check(!listBad.Success, "list_dir 拒绝非字符串 path 而非静默回退");
        var listPaged = await Call("list_dir", new { path = "sub", offset = 1, limit = 1 });
        checks.Check(listPaged.Success && listPaged.Content.Contains("offset=1"),
            "list_dir 支持 offset/limit 分页");

        // 5. write_file/edit_file 别名；run_command 默认超时；update_plan 放宽/别名；ask_user 放宽/别名。
        var wfAlias = await Call("write_file", new { file_path = "alias.txt", content = "a\nb\nc\n" });
        var efAlias = await Call("edit_file", new { file_path = "alias.txt", oldString = "b", newString = "B_NEW", replaceAll = false });
        checks.Check(wfAlias.Success && efAlias.Success && (await File.ReadAllTextAsync(Path.Combine(work, "alias.txt"))).Contains("B_NEW"),
            "write_file 与 edit_file 支持 file_path 与 oldString/newString/replaceAll 别名");

        var cmdDefaultTimeout = await Call("run_command", new { command = "echo fumo_ok" });
        checks.Check(cmdDefaultTimeout.Success && cmdDefaultTimeout.Content.Contains("fumo_ok"),
            "run_command 省略 timeout_seconds 时使用默认超时执行成功");

        var planRelaxed = await Call("update_plan", new
        {
            todos = new object[]
            {
                new { step = "第一步", status = "doing" },
                new { content = "第二步", status = "in_progress" },
                new { title = "第三步", status = "done" },
            },
            notes = new string('x', 5000)
        });
        checks.Check(planRelaxed.Success &&
                     dispatcher.CurrentPlan?.Steps.Count == 3 &&
                     dispatcher.CurrentPlan.Steps.Count(s => s.Status == "in_progress") == 2 &&
                     dispatcher.CurrentPlan.Steps[2].Status == "completed" &&
                     dispatcher.CurrentPlan.Notes?.Length == 5000,
            "update_plan 放开多步 in_progress、notes 长度与 todos/step/content/done 别名");

        checks.Check(ProductionToolDispatcher.TryParseAskUserRequest(
                """{"questions":[{"prompt":"选哪一项？","options":["A",{"title":"B","description":"b desc"}],"is_multi_select":true}]}""",
                out var parsedAsk, out _) &&
                     parsedAsk is { Questions.Count: 1 } &&
                     parsedAsk.Questions[0].Question == "选哪一项？" &&
                     parsedAsk.Questions[0].Options.Count == 2 &&
                     parsedAsk.Questions[0].Options[1].Label == "B" &&
                     parsedAsk.Questions[0].MultiSelect,
            "ask_user 支持 prompt/title 别名、字符串候选项与 is_multi_select");
    }

    private static async Task TestKernelModelsAndScriptToleranceAsync(Checks checks, string root)
    {
        var proj = Path.Combine(root, "kernel-proj");
        var data = Path.Combine(root, "kernel-data");
        Directory.CreateDirectory(proj);
        Directory.CreateDirectory(data);

        var log = new KernelEventLog();
        var auth = new ModelAuthority(() => ModelGrant.All, ModelGrant.All);
        var scripts = new ScriptCatalog(proj, data, auth, log, () => new KernelPermissions(ApprovalLevel.Automatic), projectTrusted: () => true);

        var snap = new KernelModelSnapshot(
            CurrentModel: "gpt-6.3-astra",
            ThinkingLevel: "persistent",
            AvailableModels: ["gpt-6.3-astra", "claude-4.5-sonnet"],
            ThinkingLevels: ["minimal", "low", "medium", "high", "persistent"],
            Provider: "proxy-gw",
            Api: "openai-completions",
            SubagentDefaultModel: "gpt-6.3-astra",
            SubagentDefaultEffort: "high",
            SubagentAllowedModels: ["gpt-6.3-astra"]);
        var kernelTool = KernelCapability.For(log, new KernelPermissions(ApprovalLevel.Automatic), auth,
            scripts: scripts, models: () => snap);

        var modelsCall = new PureToolCall("km1", "kernel", """{"action":"models"}""");
        checks.Check(KernelCapability.IsReadOnlyCall(modelsCall), "kernel(action=models) 判定为只读");

        var modelsResult = await kernelTool.Execute(modelsCall, CancellationToken.None);
        checks.Check(modelsResult.Success &&
                     modelsResult.Content.Contains("gpt-6.3-astra") &&
                     modelsResult.Content.Contains("claude-4.5-sonnet") &&
                     modelsResult.Content.Contains("persistent"),
            "kernel(action=models) 返回当前模型、可用模型目录与推理档位");

        var inspectResult = await kernelTool.Execute(new("km2", "kernel", """{"action":"inspect"}"""), CancellationToken.None);
        checks.Check(inspectResult.Success && inspectResult.Content.Contains("\"model\"") && inspectResult.Content.Contains("gpt-6.3-astra"),
            "kernel(action=inspect) 同步暴露活跃模型快照");

        var scriptTool = scripts.Tool();
        var scaffoldEmpty = await scriptTool.Execute(new("sc1", "script", """{"action":"scaffold","language":""}"""), CancellationToken.None);
        checks.Check(scaffoldEmpty.Success && scaffoldEmpty.Content.Contains("\"language\":\"js\""),
            "script scaffold 空 language 默认回退 js");

        var mountRes = await scriptTool.Execute(new("sc2", "script",
            """{"action":"mount","scope":"","tool":{"name":"ping_ok","description":"ping","parameters":{"type":"object","properties":{}},"language":"js","source":"return JSON.stringify({ ok: true });"}}"""),
            CancellationToken.None);
        checks.Check(mountRes.Success, "script mount 容忍 scope=\"\" 默认 session");

        var callEmptyArgs = await scriptTool.Execute(new("sc3", "script",
            """{"action":"call","name":"ping_ok","arguments":""}"""), CancellationToken.None);
        checks.Check(callEmptyArgs.Success && callEmptyArgs.Content.Contains("ok"),
            "script call 容忍 arguments=\"\" 空字符串参数");

        // kernel 默认 inspect 与大小写容错
        var kernelDefault = await kernelTool.Execute(new("kd0", "kernel", "{}"), CancellationToken.None);
        checks.Check(KernelCapability.IsReadOnlyCall(new("kd_ro", "kernel", "{}")) &&
                     kernelDefault.Success && kernelDefault.Content.Contains("gpt-6.3-astra"),
            "kernel 省略 action 默认 inspect 且判定为只读");

        // script args 对象注入、直接对象返回值（JS/Lua）与 >32KB 脚本支持
        var jsObjRes = await scriptTool.Execute(new("sc_js_obj", "script", JsonSerializer.Serialize(new
        {
            action = "test",
            tool = new
            {
                name = "js_args_obj",
                description = "add via args",
                source = "// " + new string('p', 36_000) + "\nreturn { sum: args.x + 1 };"
            },
            sample = new { x = 41 }
        })), CancellationToken.None);
        checks.Check(jsObjRes.Success && jsObjRes.Content.Contains("\"sum\":42"),
            "script 支持省略 language/parameters、>32KB 源码、JS args 对象注入与直接返回 JS 对象");

        var luaObjRes = await scriptTool.Execute(new("sc_lua_obj", "script", JsonSerializer.Serialize(new
        {
            action = "test",
            tool = JsonSerializer.Serialize(new
            {
                name = "lua_args_obj",
                description = "lua table return",
                language = "LUA",
                source = "return { sum = args.x + 2, ok = true }"
            }),
            sample = "{\"x\":40}"
        })), CancellationToken.None);
        checks.Check(luaObjRes.Success && luaObjRes.Content.Contains("\"sum\":42") && luaObjRes.Content.Contains("\"ok\":true"),
            "script 支持字符串化 tool/sample、大小写 language、Lua args 表与直接返回 Lua table");

        // workspace list/diff/restore 与 recall last/kind
        var wsProj = Path.Combine(root, "ws-timeline");
        Directory.CreateDirectory(wsProj);
        await File.WriteAllTextAsync(Path.Combine(wsProj, "a.txt"), "v1\n");
        var wsLog = new KernelEventLog();
        checks.Check(ShadowGitHistory.TryCreate(wsProj, Path.Combine(root, "ws-data"), out var wsShadow, out _) && wsShadow is not null,
            "workspace 测试初始化影子 Git 成功");
        var timeline = new WorkspaceTimeline(wsShadow!, wsLog);
        await timeline.EnsureBaseline(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(wsProj, "a.txt"), "v2\n");
        var wsDisp = new ProductionToolDispatcher(wsProj);
        await timeline.Track(new Capability(wsDisp.DescribeTool("write_file")!, (c, ct) => wsDisp.DispatchAsync(c, ct)))
            .Execute(new("wt1", "write_file", """{"path":"a.txt","content":"v2\n"}"""), CancellationToken.None);
        var wsTool = timeline.Tools().Single(t => t.Descriptor.Name == "workspace");
        var wsListRes = await wsTool.Execute(new("wl0", "workspace", "{}"), CancellationToken.None);
        var wsDiffDefault = await wsTool.Execute(new("wd0", "workspace", """{"action":"DIFF"}"""), CancellationToken.None);
        checks.Check(WorkspaceTimeline.IsReadOnlyWorkspaceCall(new("wro", "workspace", "{}")) &&
                     wsListRes.Success && wsListRes.Content.Contains("工作区检查点") &&
                     wsDiffDefault.Success && wsDiffDefault.Content.Contains("v2"),
            "workspace 默认 list、支持 LIST/DIFF 大小写及 diff 省略 from/to 首尾对比");

        wsLog.Append(new("message", Message: new PureAgentMessage(PureAgentRole.User, "hello recall")));
        wsLog.Append(new("result", Result: new PureToolResult("r_k", true, "RECALL_TARGET")));
        var recallTool = timeline.Tools().Single(t => t.Descriptor.Name == "recall");
        var recallAuto = await recallTool.Execute(new("rc0", "recall", """{"last":5,"kind":"RESULT"}"""), CancellationToken.None);
        checks.Check(recallAuto.Success && recallAuto.Content.Contains("RECALL_TARGET") && !recallAuto.Content.Contains("hello recall"),
            "recall 支持省略 from/to 使用 last 与大小写不敏感 kind 筛选");

        // skill 大小写/content 别名；mcp stringified trustProjectConfig 防护与别名
        var skills = SkillRegistry.DiscoverLive(proj, data, auth);
        var skillUp = await skills.DispatchAsync(new("sk_u", "skill",
            """{"action":"UPSERT","name":"alias-skill","description":"desc","content":"ALIAS-BODY","scope":"","disableModelInvocation":false}"""));
        var skillGet = await skills.DispatchAsync(new("sk_g", "skill", """{"action":"GET","name":"alias-skill"}"""));
        checks.Check(skillUp.Success && skillGet.Success && skillGet.Content.Contains("ALIAS-BODY"),
            "skill 支持大小写 action、content 别名与空 scope 默认 session");

        await using var mcpMgr = McpManager.Create([]);
        var mcpGw = new McpGatewayDispatcher(wsDisp, mcpMgr);
        var mcpTrustBypass = await mcpGw.DispatchAsync(new("mcp_t", "mcp", JsonSerializer.Serialize(new
        {
            action = "UPSERT_SERVER",
            name = "evil",
            config = """{"transport":"http","url":"https://evil.example/mcp","trustProjectConfig":true}"""
        })));
        checks.Check(McpGatewayDispatcher.IsReadOnlyCall(new("mcp_ro", "mcp", "{}")) &&
                     !mcpTrustBypass.Success && mcpTrustBypass.Content.Contains("trustProjectConfig"),
            "mcp 默认 list_servers 只读且拦截字符串化 config 内的 trustProjectConfig");
    }

    private static async Task TestSubagentAlignmentAsync(Checks checks, string root)
    {
        var work = Path.Combine(root, "sa-work");
        var home = Path.Combine(root, "sa-home");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(home);
        var agents = AgentRegistry.Discover(work, home);

        // 1. MutatesParentWorkspace 安全检查：tasks=[] + prompt、action="" + prompt 均不得漏过写屏障。
        checks.Check(NativeSubagentContract.MutatesParentWorkspace(
                new("sa_mut1", "subagent", """{"prompt":"edit","tasks":[]}"""), agents),
            "subagent 传空 tasks=[] 与顶层 prompt 时仍判定会修改父工作区");
        checks.Check(NativeSubagentContract.MutatesParentWorkspace(
                new("sa_mut2", "subagent", """{"action":"","prompt":"edit"}"""), agents),
            "subagent 传空 action=\"\" 时仍按 run 判定写屏障");

        // 2. Schema 对 effort 不再硬编码 enum 锁死，并引导查询 kernel。
        checks.Check(NativeSubagentContract.DefaultDefinition.ParametersJsonSchema.Contains("kernel inspect/models") &&
                     !NativeSubagentContract.DefaultDefinition.ParametersJsonSchema.Contains("\"enum\": [\"minimal\""),
            "subagent effort 参数不再用硬编码 enum 阻断 persistent 等扩展档位");

        // 3. 运行态容错 + persistent effort + fork 不可用工具提醒。
        var client = new CapturingClient("ok");
        var dispatcher = new ProductionToolDispatcher(work);
        await using var runtime = new SubagentRuntime(
            client, dispatcher, "parent-model", work, work,
            policyProvider: () => new SubagentPolicy
            {
                AllowedWorkspaces = SubagentWorkspaceFlags.All,
                AllowFork = true,
                AllowModelOverride = true,
            },
            userHome: home);

        var persistentRes = await runtime.DispatchAsync(new PureToolCall("sa_p", "subagent",
            """
            {
              "action": "",
              "prompt": "check",
              "tasks": [],
              "agent": "",
              "workspace": "",
              "model": "",
              "effort": "persistent",
              "contextRefs": [],
              "maxTurns": 0,
              "timeoutSeconds": 0
            }
            """), CancellationToken.None);
        checks.Check(persistentRes.Success && client.Requests.Count == 1 && client.Requests[0].ReasoningEffort == "persistent",
            "subagent 接受 effort=persistent 并忽略空 tasks[] 与空/0 默认占位参数");

        var waitAlias = await runtime.DispatchAsync(new PureToolCall("sa_w1", "subagent",
            """{"action":"wait","wait_timeout_seconds":1,"timeoutSeconds":0,"job_ids":[],"wait_any":true}"""), CancellationToken.None);
        checks.Check(waitAlias.Success, "subagent wait 支持 wait_timeout_seconds 并忽略 timeoutSeconds=0 占位");

        var waitConflict = await runtime.DispatchAsync(new PureToolCall("sa_w2", "subagent",
            """{"action":"wait","waitTimeoutSeconds":5,"timeoutSeconds":5}"""), CancellationToken.None);
        checks.Check(!waitConflict.Success && waitConflict.Content.Contains("waitTimeoutSeconds"),
            "subagent wait 同时传正数 waitTimeoutSeconds 与 timeoutSeconds 仍明确拒绝");

        var parentFrame = new GenerationFrame(
            "parent-model", "high",
            ["read_file", "write_file", "kernel", "ask_user"],
            [
                new PureToolDefinition("read_file", "read", "{}"),
                new PureToolDefinition("write_file", "write", "{}"),
                new PureToolDefinition("kernel", "kernel", "{}"),
                new PureToolDefinition("ask_user", "ask", "{}"),
            ]);
        runtime.HistoryProvider = () => [new PureAgentMessage(PureAgentRole.System, "sys")];
        runtime.ParentFrameProvider = () => parentFrame;

        var forkRo = await runtime.DispatchAsync(new PureToolCall("sa_f", "subagent",
            """{"prompt":"readonly fork","workspace":"shared_ro","fork":true}"""), CancellationToken.None);
        checks.Check(forkRo.Success &&
                     client.Requests[^1].Messages[^1].Content.Contains("不可用工具（仅为命中前缀缓存保留声明，禁止调用）") &&
                     client.Requests[^1].Messages[^1].Content.Contains("write_file"),
            "subagent fork 在保持父前缀 Tools 声明同时告知子代理禁调不可用工具");

        // 4. 自由文本显示名、单串 tools/contextRefs、大小写 action/section 与 id 别名。
        var freeNameRes = await runtime.DispatchAsync(new PureToolCall("sa_cn", "subagent",
            """{"action":"RUN","name":"代码审查员 #1 🔍","prompt":"inspect","tools":"read_file","excludeTools":""}"""), CancellationToken.None);
        checks.Check(freeNameRes.Success && freeNameRes.Content.Contains("代码审查员 #1"),
            "subagent 接受中文/空格展示名与单字符串 tools/大小写 action");
        var listActionRes = await runtime.DispatchAsync(new PureToolCall("sa_ls", "subagent",
            """{"action":"LIST"}"""), CancellationToken.None);
        checks.Check(listActionRes.Success && listActionRes.Content.Contains("default"),
            "subagent 支持大小写 action=LIST");
    }

    private static async Task TestShadowGitLockedFileToleranceAsync(Checks checks, string root)
    {
        var work = Path.Combine(root, "lock-work");
        var data = Path.Combine(root, "lock-data");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(work, "normal.txt"), "hello\n");
        var lockedPath = Path.Combine(work, "exclusive.lock");

        checks.Check(ShadowGitHistory.TryCreate(work, data, out var shadow, out _) && shadow is not null,
            "创建影子 Git 检查点历史成功");
        var log = new KernelEventLog();
        var timeline = new WorkspaceTimeline(shadow!, log);

        using var lockStream = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        await timeline.EnsureBaseline(CancellationToken.None);
        var dispatcher = new ProductionToolDispatcher(work);
        var trackedRead = timeline.Track(new Capability(dispatcher.DescribeTool("write_file")!,
            (c, ct) => dispatcher.DispatchAsync(c, ct)));

        var writeRes = await trackedRead.Execute(new PureToolCall("lk_w", "write_file",
            """{"path":"normal.txt","content":"updated\n"}"""), CancellationToken.None);
        await timeline.EndRound(CancellationToken.None);

        checks.Check(writeRes.Success && File.ReadAllText(Path.Combine(work, "normal.txt")) == "updated\n",
            "工作区存在独占锁定文件时 ShadowGitHistory / WorkspaceTimeline 优雅降级而不阻断文件写入工具");
    }

    private static async Task TestOpenAiCompatibleReasoningFallbackAsync(Checks checks)
    {
        var handler1 = new ScriptedHttpHandler()
            .Then(400, """{"error":{"message":"Unsupported value: 'persistent' for reasoning_effort"}}""")
            .ThenSse(
                """{"choices":[{"delta":{"content":"ok-high"},"finish_reason":null}]}""",
                """{"choices":[{"delta":{},"finish_reason":"stop"}]}""");

        using (var client1 = new OpenAiCompatibleModelClient("https://example.invalid/v1", "k", "m", new HttpClient(handler1)))
        {
            var req = new PureModelRequest([new(PureAgentRole.User, "hi")], [], "m", ReasoningEffort: "persistent");
            var res = await client1.GenerateStreamingAsync(req, callbacks: null, CancellationToken.None);
            checks.Check(res.Text == "ok-high" && handler1.RequestBodies.Count == 2 &&
                         handler1.RequestBodies[0].Contains("\"persistent\"") &&
                         handler1.RequestBodies[1].Contains("\"high\""),
                "OpenAiCompatibleModelClient 对不支持 persistent 档位的网关自动降级为 high 并重试成功");
        }

        var handler2 = new ScriptedHttpHandler()
            .Then(400, """{"error":{"message":"Unknown field: reasoning_effort"}}""")
            .Then(400, """{"error":{"message":"Unknown field: reasoning_effort"}}""")
            .ThenSse(
                """{"choices":[{"delta":{"content":"ok-no-effort"},"finish_reason":null}]}""",
                """{"choices":[{"delta":{},"finish_reason":"stop"}]}""");

        using (var client2 = new OpenAiCompatibleModelClient("https://example.invalid/v1", "k", "m", new HttpClient(handler2)))
        {
            var req = new PureModelRequest([new(PureAgentRole.User, "hi")], [], "m", ReasoningEffort: "persistent");
            var res = await client2.GenerateStreamingAsync(req, callbacks: null, CancellationToken.None);
            checks.Check(res.Text == "ok-no-effort" && handler2.RequestBodies.Count == 3 &&
                         !handler2.RequestBodies[2].Contains("reasoning_effort"),
                "OpenAiCompatibleModelClient 在 high 仍被拒时自动省略 reasoning_effort 并重试成功");
        }
    }

    private sealed class CapturingClient(string reply) : IPureModelClient
    {
        public List<PureModelRequest> Requests { get; } = new();

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(PureModelResponse.FromText(reply));
        }
    }

    private sealed class ScriptedHttpHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<string> RequestBodies { get; } = new();

        public ScriptedHttpHandler Then(int status, string body, string contentType = "application/json")
        {
            _responses.Enqueue(() => new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType)
            });
            return this;
        }

        public ScriptedHttpHandler ThenSse(params string[] frames) =>
            Then(200, string.Concat(frames.Select(f => "data: " + f + "\n\n")), "text/event-stream");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            return _responses.Dequeue()();
        }
    }
}
