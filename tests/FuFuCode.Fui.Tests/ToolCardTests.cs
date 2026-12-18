using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class ToolCardTests
{
    internal static void Run()
    {
        Registry();
        ReadWriteEdit();
        SearchAndPlan();
        CommandFacts();
        StreamingJsonAndSanitization();
        Fallbacks();
        NonObjectArguments();
        BoundedOutput();
        Layout();
        EventProjection();
        HistoryOutcomeReplay();
        CommandRenderingOverhaul();
        BackgroundCommandCards();
        InboundMemberReportCards();
        ToolRunSummaryCachingAndColdBlockTrimming();
        BatchToolHintsAndRightSideAlignment();
    }

    private static void Registry()
    {
        var expected = new Dictionary<string, ToolCardKind>(StringComparer.Ordinal)
        {
            ["read_file"] = ToolCardKind.Read,
            ["write_file"] = ToolCardKind.Write,
            ["edit_file"] = ToolCardKind.Edit,
            ["list_dir"] = ToolCardKind.List,
            ["grep_search"] = ToolCardKind.Grep,
            ["glob_files"] = ToolCardKind.Glob,
            ["run_command"] = ToolCardKind.Command,
            ["update_plan"] = ToolCardKind.Plan,
            ["team"] = ToolCardKind.Team,
            ["mcp__browser_click"] = ToolCardKind.Extension,
            ["plugin.search"] = ToolCardKind.Extension,
            ["web_search"] = ToolCardKind.WebSearch,
            ["fetch"] = ToolCardKind.Fetch,
            ["unmapped_tool"] = ToolCardKind.Unknown
        };
        foreach (var (name, kind) in expected) Eq(kind, ToolCardRegistry.Classify(name), "registry " + name);
    }

    private static void ReadWriteEdit()
    {
        var read = Project("read_file", """{"path":"src/中文.cs"}""", ToolCallStatus.Completed,
            "1\tclass 中 { }\n2\t// 内容\n3\tend", null);
        Eq(ToolCardKind.Read, read.Kind, "read kind");
        Eq("src/中文.cs", read.Target, "read target");
        Check(read.Stats.Contains("内容 3 行"), "read output line count");
        Check(read.Sections.Any(section => section.Lines.Any(line => line.Language == "csharp")),
            "read path selects C# highlighting");

        var content = "第一行\nsecond line\n";
        var write = Project("write_file", JsonSerializer.Serialize(new { path = "docs/说明.md", content }),
            ToolCallStatus.Completed, $"已成功写入文件 'docs/说明.md'（{content.Length} 字符）。", null);
        Eq(ToolCardKind.Write, write.Kind, "write kind");
        Eq("docs/说明.md", write.Target, "write target");
        Check(write.Stats.Contains("内容 2 行"), "write content line count");
        Check(write.Sections.Any(section => section.Title == "写入内容" &&
            string.Join('\n', section.Lines.Select(line => line.Text)) == "第一行\nsecond line"), "write content preview");

        var editArgs = JsonSerializer.Serialize(new
        {
            path = "src/Program.cs",
            old_string = "old",
            new_string = "new\nsecond"
        });
        var edit = Project("edit_file", editArgs, ToolCallStatus.Completed,
            "已成功更新 'src/Program.cs'（替换了 2 处）。\n@@ 第 1 行附近变更 @@\n- old\n+ new\n+ second", null);
        Eq(ToolCardKind.Edit, edit.Kind, "edit kind");
        Check(!edit.Stats.Any(s => s.Contains("处编辑", StringComparison.Ordinal) ||
                                   s.Contains("条编辑", StringComparison.Ordinal) ||
                                   s.Contains("替换 ", StringComparison.Ordinal)),
            "edit stats omit redundant edit/replacement count labels");
        Check(edit.Stats.Contains("+2 / -1"), "edit diff line counts from output");
        Check(edit.Sections.Any(section => section.Title == "改动参数" && section.Truncated == false),
            "edit argument diff preview");
    }

    private static void SearchAndPlan()
    {
        var list = Project("list_dir", """{"path":"src"}""", ToolCallStatus.Completed,
            "[DIR]  src\n[FILE] a.cs\n[FILE] 中.txt\n[列表已截断，仅显示前 500 项]", null);
        Check(list.Stats.Contains("目录 1 · 文件 2"), "list group counts");
        Check(list.Stats.Contains("含截断标记"), "list truncation marker");

        var grep = Project("grep_search", """{"pattern":"TODO","path":"src"}""", ToolCallStatus.Completed,
            "## a.cs (2 处命中)\n1: TODO\n2: TODO\n## b.cs (1 处命中)\n9: TODO", null);
        Check(grep.Stats.Contains("3 处 · 2 文件"), "grep grouped counts");
        Eq("TODO", grep.Target, "grep pattern target");
        var grepCount = Project("grep_search", """{"pattern":"TODO","output_mode":"count"}""", ToolCallStatus.Completed,
            "a.cs: 2\nb.cs: 1\n\n[共 2 个文件，3 行命中]", null);
        Check(grepCount.Stats.Contains("3 处 · 2 文件"), "grep aggregate totals");

        var glob = Project("glob_files", """{"pattern":"**/*.cs","path":"."}""", ToolCallStatus.Completed,
            "a.cs\nsrc/中.cs\n[已达到最大数量（100 条），列表被截断。]", null);
        Check(glob.Stats.Contains("2 个文件"), "glob file count");
        Check(glob.Stats.Contains("含截断标记"), "glob truncation marker");

        var planArgs = """{"steps":[{"title":"检查投影","status":"completed"},{"title":"接入布局","status":"in_progress"},{"title":"真实回放","status":"pending"}],"notes":"保留证据"}""";
        var plan = Project("update_plan", planArgs, ToolCallStatus.Completed,
            "[计划已更新]\n[x] 1. 检查投影 (completed)\n[>] 2. 接入布局 (in_progress)\n[ ] 3. 真实回放 (pending)\n备注: 保留证据",
            null);
        Eq(ToolCardKind.Plan, plan.Kind, "plan kind");
        Eq("接入布局", plan.Target, "plan active step");
        Check(plan.Stats.Contains("计划 1/3"), "plan progress");
        Check(plan.Sections.Any(section => section.Title == "计划" &&
            section.Lines.Any(line => line.Text.Contains("检查投影", StringComparison.Ordinal))), "plan steps");
    }

    private static void CommandFacts()
    {
        const string args = """{"command":"dotnet build","cwd":"src","shell":"pwsh","timeout_seconds":60}""";
        var failure = Project("run_command", args, ToolCallStatus.Failed,
            "ExitCode: 1\nSTDOUT:\nbuild started\nSTDERR:\nerror CS1000", null);
        Eq("dotnet build", failure.Target, "command target");
        Eq("失败", failure.StatusLabel, "command failure state");
        Check(failure.Stats.Contains("退出码 1"), "command exit code");
        Check(failure.Stats.Contains("stdout 1 行"), "command stdout count");
        Check(failure.Stats.Contains("stderr 1 行"), "command stderr count");
        Check(failure.Sections.Select(section => section.Title)
            .SequenceEqual(new[] { "参数", "命令", "ExitCode", "STDOUT", "STDERR" }), "command fact sections");
        Check(failure.Sections.Single(section => section.Title == "命令")
            .Lines.All(line => line.Language == "powershell"), "command syntax highlighting");

        var success = Project("run_command", args, ToolCallStatus.Completed,
            "ExitCode: 0\nSTDOUT:\nline1\nline2\nSTDERR:\n", null);
        Eq("完成", success.StatusLabel, "command success state");
        Check(!success.Stats.Any(stat => stat.StartsWith("退出码", StringComparison.Ordinal)),
            "succeeded command omits noisy exit code 0 from collapsed stats");
        Check(success.Stats.Contains("stdout 2 行"), "succeeded command keeps stdout line count");
        Check(success.Sections.Any(section => section.Title == "ExitCode" &&
            section.Lines.Any(line => line.Text == "0" && line.Ink == Ink.ToolSuccess)),
            "detailed command view still exposes green ExitCode 0");

        var plain = Project("run_command", args, ToolCallStatus.Completed,
            "ordinary text mentions ExitCode: 7 but is not FUMO's structured body", null);
        Check(!plain.Sections.Any(section => section.Title is "STDOUT" or "STDERR" or "ExitCode"),
            "plain command output never fabricates split streams");
        Check(!plain.Stats.Any(stat => stat.StartsWith("退出码", StringComparison.Ordinal)),
            "plain command output never fabricates an exit code");

        var nonzeroCompleted = Project("run_command", args, ToolCallStatus.Completed,
            "ExitCode: -532462766 (0xE0434352)\nSTDOUT:\n\nSTDERR:\nUnhandled exception", false);
        Eq("完成", nonzeroCompleted.StatusLabel, "command non-zero exit keeps completed status");
        Check(!nonzeroCompleted.IsError, "command non-zero exit is not marked tool error");
        Check(nonzeroCompleted.Stats.Contains("退出码 -532462766"), "negative exit code extracted to collapsed stats");
        Check(nonzeroCompleted.Sections.Any(section => section.Title == "ExitCode" &&
            section.Lines.Any(line => line.Text == "-532462766 (0xE0434352)" && line.Ink == Ink.ToolWarn)),
            "completed non-zero command exit code highlights with ToolWarn instead of Error");
    }

    private static void StreamingJsonAndSanitization()
    {
        const string hostileArgs = "{\"path\":\"src/中\x1b]52;c;discard\a";
        var pending = Project("read_file", hostileArgs, ToolCallStatus.Pending, null, null);
        Eq(null, pending.Target, "incomplete JSON does not fabricate a target");
        Eq("待执行", pending.StatusLabel, "pending state");
        Check(pending.Sections.Any(section => section.Title == "参数（未完整）"), "partial JSON fallback");
        var all = AllToolText(pending);
        Check(!all.Contains('\x1b') && !all.Contains('\a') && !all.Contains('\u009b'),
            "tool card sanitizes ANSI and OSC fragments");

        var hostileOutput = "safe\x1b[31m red\x1b]0;owned\a\n中\u009b2J";
        var running = Project("grep_search", """{"pattern":"中","path":"."}""", ToolCallStatus.Running,
            hostileOutput, null);
        Eq("执行中", running.StatusLabel, "running state");
        all = AllToolText(running);
        Check(!all.Contains('\x1b') && !all.Contains('\a') && !all.Contains('\u009b'),
            "tool output cannot inject controls");
        Check(all.Contains("safe"), "sanitized output remains visible");
    }

    private static void Fallbacks()
    {
        var unknown = Project("fancy_tool", """{"job":"作业名","secret":"值"}""", ToolCallStatus.Completed,
            "UNKNOWN-OUTPUT", false);
        Eq(ToolCardKind.Unknown, unknown.Kind, "unknown kind");
        Eq("fancy_tool", unknown.Verb, "unknown semantic label is its real name");
        Eq("作业名", unknown.Target, "unknown target from a concrete string argument");
        Check(unknown.Sections.Any(section => section.Title == "参数"), "unknown bounded arguments");
        Check(unknown.Sections.Any(section => section.Title == "输出"), "unknown bounded output");

        var plugin = Project("mcp__browser_click", """{"selector":"#save"}""", ToolCallStatus.Completed,
            "clicked", false);
        Eq(ToolCardKind.Extension, plugin.Kind, "MCP kind");
        Eq("扩展工具", plugin.Verb, "MCP verb");

        var task = Project("team", """{"action":"summon","goal":"检查中文路径"}""", ToolCallStatus.Running, null, null);
        Eq(ToolCardKind.Team, task.Kind, "team kind");
        Eq("summon", task.Target, "team action");

        Eq(ToolCardKind.WebSearch, Project("web_search", """{"query":"FUMO 中文"}""",
            ToolCallStatus.Running, null, null).Kind, "web search kind");
        Eq("https://example.test/中", Project("fetch", """{"url":"https://example.test/中"}""",
            ToolCallStatus.Running, null, null).Target, "fetch URL target");
    }

    private static void NonObjectArguments()
    {
        // 历史日志里存在参数为 JSON null / 数组 / 标量的工具调用。JsonElement.TryGetProperty 在
        // 非对象元素上会抛 InvalidOperationException，投影层必须把它们一律当成“没有可用参数”，
        // 否则恢复该会话时整屏渲染直接崩掉（/resume 之后退出码 3）。
        foreach (var args in new[] { "null", "[]", "\"text\"", "42", "true" })
        {
            var card = Project("read_file", args, ToolCallStatus.Completed, "1\tcontent", false);
            Eq(ToolCardKind.Read, card.Kind, "non-object args keep kind: " + args);
            Eq(null, card.Target, "non-object args do not fabricate a target: " + args);
            Check(card.Sections.Any(section => section.Title == "参数（未完整）"),
                "non-object args fall back to the raw argument placeholder: " + args);
        }

        // 空白参数本来就不渲染参数区（既有降级行为），只要不崩、不编造目标即可。
        Eq(null, Project("read_file", "   ", ToolCallStatus.Completed, "1\tcontent", false).Target,
            "blank args do not fabricate a target");

        // 需要额外解析 root 的分支（计划 / 问答 / 团队 / 命令 / 写盘 / 编辑）同样不能崩。
        Eq(ToolCardKind.Plan, Project("update_plan", "null", ToolCallStatus.Completed,
            "TODO 1/1 · 进行中\n  ▶ 步骤", false).Kind, "plan with null args");
        Eq(ToolCardKind.AskUser, Project("ask_user", "null", ToolCallStatus.Completed, null, null).Kind,
            "ask_user with null args");
        Eq(ToolCardKind.Team, Project("team", "null", ToolCallStatus.Completed, null, null).Kind,
            "team with null args");
        Eq(ToolCardKind.Command, Project("run_command", "null", ToolCallStatus.Completed,
            "ExitCode: 0\nSTDOUT:\nok", false).Kind, "command with null args");
        Eq(ToolCardKind.Write, Project("write_file", "null", ToolCallStatus.Completed, "已写入", false).Kind,
            "write with null args");
        Eq(ToolCardKind.Edit, Project("edit_file", "null", ToolCallStatus.Completed, "已替换 1 处", false).Kind,
            "edit with null args");
    }

    private static void BoundedOutput()
    {
        var lines = Enumerable.Range(1, 400).Select(i => $"第 {i} 行 " + new string('中', 40));
        var output = string.Join('\n', lines);
        var card = Project("read_file", """{"path":"large.txt"}""", ToolCallStatus.Completed, output, null);
        var section = card.Sections.Single(s => s.Title == "内容");
        Check(section.Truncated, "large output marks section truncated");
        var text = string.Join('\n', section.Lines.Select(line => line.Text));
        Check(text.Contains("已截断", StringComparison.Ordinal), "large output has explicit Chinese truncation marker");
        Check(text.Contains("共 400 行", StringComparison.Ordinal), "large output reports exact source line count");
        Check(section.Lines.Count < 160, "large output is row-bounded");

        var hugeArgs = """{"path":"x","content":""" + JsonSerializer.Serialize(new string('中', 20_000)) + "}";
        var write = Project("write_file", hugeArgs, ToolCallStatus.Pending, null, null);
        var contentPreview = write.Sections.First(s => s.Title == "写入内容");
        Check(contentPreview.Truncated, "large arguments are bounded");
        Check(string.Join('\n', contentPreview.Lines.Select(line => line.Text)).Contains("已截断", StringComparison.Ordinal),
            "large arguments keep the explicit truncation marker");
    }

    private static void Layout()
    {
        var snapshot = new ToolCallSnapshot("read_file", """{"path":"src/中文.cs"}""",
            ToolCallStatus.Running, "读取中", "1\tclass 中 { }\nSECRET-BODY", false, 1234);
        var lines = new[] { new TuiLine("tool", "read_file", snapshot) };
        var view = new TuiView("C:/项目", "S1", "model", "运行中", lines, "", 0, 0, null);
        var layout = new TerminalLayout();

        var collapsed = layout.Arrange(view, 80, 30);
        var collapsedText = string.Join('\n', collapsed.Rows.Select(row => row.Text));
        Check(collapsedText.Contains("▸ ", StringComparison.Ordinal) &&
              collapsedText.Contains("读取", StringComparison.Ordinal) &&
              collapsedText.Contains("执行中", StringComparison.Ordinal) &&
              collapsedText.Contains("src/中文.cs", StringComparison.Ordinal), "collapsed tool header facts");
        Check(!collapsedText.Contains("SECRET-BODY", StringComparison.Ordinal), "collapsed tool hides body");

        var compactView = view with { ExpandTools = true };
        var compact = layout.Arrange(compactView, 80, 30);
        var compactText = string.Join('\n', compact.Rows.Select(row => row.Text));
        Check(compactText.Contains("▾ ", StringComparison.Ordinal), "compact tool disclosure marker");
        Check(compactText.Contains("参数", StringComparison.Ordinal) &&
              !compactText.Contains("SECRET-BODY", StringComparison.Ordinal), "compact tool shows section previews only");

        var expandedView = view with { ExpandTools = true, DetailedTools = true };
        var expanded = layout.Arrange(expandedView, 80, 40);
        var expandedText = string.Join('\n', expanded.Rows.Select(row => row.Text));
        Check(expandedText.Contains("≡ ", StringComparison.Ordinal), "detailed tool disclosure marker");
        Check(expandedText.Contains("参数", StringComparison.Ordinal) &&
              expandedText.Contains("内容", StringComparison.Ordinal), "expanded tool sections");
        Check(expandedText.Contains("SECRET-BODY", StringComparison.Ordinal), "expanded tool shows output");
        Check(expanded.Rows.Any(row => row.Ink == Ink.Code || row.Spans?.Any(span => span.Ink != Ink.Tool) == true),
            "expanded code uses semantic syntax spans");

        var failed = new TuiView("C:/项目", "S1", "model", "失败",
            [new TuiLine("tool", "run_command", new ToolCallSnapshot("run_command",
                """{"command":"dotnet build"}""", ToolCallStatus.Failed, "退出码 1",
                "ExitCode: 1\nSTDOUT:\n\nSTDERR:\nerror", true))], "", 0, 0, null,
            ExpandTools: true);
        Check(layout.Arrange(failed, 80, 30).Rows.Any(row => row.Ink == Ink.Error &&
            row.Text.Contains("失败", StringComparison.Ordinal)), "failed tool uses error tone");

        foreach (var width in new[] { 12, 20, 40, 80, 120 })
        {
            foreach (var state in new[] { (Expand: false, Detailed: false), (Expand: true, Detailed: false),
                         (Expand: true, Detailed: true) })
            {
                var frame = layout.Arrange(view with { ExpandTools = state.Expand, DetailedTools = state.Detailed }, width, 32);
                Check(frame.Rows.All(row => TerminalText.Width(row.Text) < width && !row.Text.Any(char.IsControl)),
                    $"tool card stays within width {width}, expand={state.Expand}, detailed={state.Detailed}");
                Check(frame.CursorRow >= -1 && frame.CursorRow < 32 && frame.CursorColumn >= 0 &&
                      frame.CursorColumn < width, $"caret stays inside {width}x32");
            }
        }

        // 两次排版可能跨过 80ms 动画帧；只对齐执行中标记，仍逐行比较内容、颜色与展开状态。
        static ScreenRow AlignSpinner(ScreenRow row)
        {
            if (row.Spans is not { } spans) return row;
            var marker = spans.FirstOrDefault(s => s.Ink == Ink.ToolRunning && s.Text.Length > 0 && "⠋⠙⠹⠸⠼⠴⠦⠧".Contains(s.Text[0]));
            if (marker.Text is null) return row;
            return row with
            {
                Text = row.Text.Replace(marker.Text[0], '⠋'),
                Spans = StyledSpanList.From(spans.Select(s => s == marker ? s with { Text = "⠋" + s.Text[1..] } : s).ToArray())
            };
        }

        var stream = new TuiLine("tool", "read_file", snapshot);
        var live = new TerminalLayout();
        foreach (var fragment in new[] { "{\"pa", "th\":\"中", "文.cs\"}", "\x1b[3", "1m" })
        {
            var next = fragment.StartsWith('{') ? fragment : stream.Tool!.ArgumentsJson + fragment;
            stream = stream with { Tool = stream.Tool! with { ArgumentsJson = next } };
            var sample = view with { Lines = [stream], ExpandTools = true };
            Check(new TerminalLayout().Arrange(sample, 55, 30).Rows.Select(AlignSpinner)
                .SequenceEqual(live.Arrange(sample, 55, 30).Rows.Select(AlignSpinner)), "streaming tool card equals a fresh card");
        }
    }

    private static void EventProjection()
    {
        var channel = Channel.CreateUnbounded<TuiEvent>();
        var projection = new FumoEventProjection(channel.Writer);
        projection.OnEvent(new SessionEvent.MessageStarted("m", MessageRole.Assistant, null, 1));
        projection.OnEvent(new SessionEvent.BlockStarted("m", 0, MessageBlockKind.ToolCall, "call-1", "read_file"));
        projection.OnEvent(new SessionEvent.ToolCallAppended("m", 0, "call-1", "{\"path\":\"a"));
        projection.OnEvent(new SessionEvent.ToolCallAppended("m", 0, "call-1", ".txt\"}"));
        projection.OnEvent(new SessionEvent.ToolCallStatusChanged("m", 0, "call-1",
            ToolCallStatus.Running, "读取中", 5));

        var messages = Drain(channel.Reader);
        var running = messages.Last(message => message.Tool is not null);
        Eq("{\"path\":\"a.txt\"}", running.Tool!.ArgumentsJson, "streaming event exposes assembled arguments");
        Eq(ToolCallStatus.Running, running.Tool.Status, "streaming event exposes running status");
        Eq<long?>(5L, running.Tool.DurationMs, "streaming event preserves reported duration");

        projection.OnEvent(new SessionEvent.BlockFinished("m", 0,
            new ToolCallBlock("call-1", "read_file", "{\"path\":\"a.txt\"}",
                ToolCallStatus.Completed, "已读取 1 行", "alpha", false, 12)));
        var finished = Drain(channel.Reader).Last(message => message.Tool is not null);
        Eq(ToolCallStatus.Completed, finished.Tool!.Status, "BlockFinished supplies terminal status");
        Eq("alpha", finished.Tool.Output, "BlockFinished supplies exact output");
        Eq<long?>(12L, finished.Tool.DurationMs, "BlockFinished supplies reported duration");
    }

    private static void HistoryOutcomeReplay()
    {
        var call1 = new PureToolCall("tc-fail-plain", "edit_file", """{"path":"a.cs"}""");
        var call2 = new PureToolCall("tc-cancel-plain", "run_command", """{"command":"sleep 10"}""");
        var call3 = new PureToolCall("tc-nonzero", "run_command", """{"command":"dotnet test"}""");
        var events = new KernelEvent[]
        {
            new("message", Message: new PureAgentMessage(PureAgentRole.User, "check history")),
            new("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [call1, call2, call3])),
            // Old persisted events had no ToolIsError on message, only on KernelEvent.Result!
            new("result", Call: call1, Result: new PureToolResult(call1.Id, false, "文件不存在：'a.cs'。")),
            new("message", Message: new PureAgentMessage(PureAgentRole.Tool, "文件不存在：'a.cs'。", ToolCallId: call1.Id)),
            new("result", Call: call2, Result: new PureToolResult(call2.Id, false, "命令已被用户中断。") { Cancelled = true }),
            new("message", Message: new PureAgentMessage(PureAgentRole.Tool, "命令已被用户中断。", ToolCallId: call2.Id)),
            new("result", Call: call3, Result: new PureToolResult(call3.Id, true, "ExitCode: 1\nSTDOUT:\nfailed test\nSTDERR:") { ExitCode = 1 }),
            new("message", Message: new PureAgentMessage(PureAgentRole.Tool, "ExitCode: 1\nSTDOUT:\nfailed test\nSTDERR:", ToolCallId: call3.Id)),
        };

        var transcript = ContextRenderer.Transcript(events);
        var entriesJson = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { id = "native_u1", parentId = (string?)null, type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = "check history" } } } },
                new
                {
                    id = "native_" + transcript[1].EntryId,
                    parentId = "native_u1",
                    type = "message",
                    message = new
                    {
                        role = "assistant",
                        content = new object[]
                        {
                            new { type = "toolCall", id = call1.Id, name = call1.Name, arguments = new { path = "a.cs" } },
                            new { type = "toolCall", id = call2.Id, name = call2.Name, arguments = new { command = "sleep 10" } },
                            new { type = "toolCall", id = call3.Id, name = call3.Name, arguments = new { command = "dotnet test" } },
                        }
                    }
                },
                new { id = "native_" + transcript[2].EntryId, parentId = "native_" + transcript[1].EntryId, type = "message", message = new { role = "toolResult", toolCallId = call1.Id, isError = true, content = new object[] { new { type = "text", text = "文件不存在：'a.cs'。" } } } },
                new { id = "native_" + transcript[3].EntryId, parentId = "native_" + transcript[2].EntryId, type = "message", message = new { role = "toolResult", toolCallId = call2.Id, isError = true, cancelled = true, content = new object[] { new { type = "text", text = "命令已被用户中断。" } } } },
                new { id = "native_" + transcript[4].EntryId, parentId = "native_" + transcript[3].EntryId, type = "message", message = new { role = "toolResult", toolCallId = call3.Id, isError = false, content = new object[] { new { type = "text", text = "ExitCode: 1\nSTDOUT:\nfailed test\nSTDERR:" } } } },
            },
            leafId = "native_" + transcript[4].EntryId,
        });
        using var entriesDoc = JsonDocument.Parse(entriesJson);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(entriesDoc.RootElement, replace: true);
        var (lines, _) = FumoEventProjection.ReadHistoryWithSources(history, transcript, sessionFilePath: null);
        var tools = lines.Where(l => l.Tool is not null).Select(l => l.Tool!).ToArray();
        Eq(3, tools.Length, "all three tool calls projected from transcript");
        Eq(ToolCallStatus.Failed, tools[0].Status, "failed tool without <tool_use_error> prefix stays Failed on resume");
        Check(tools[0].IsErrorOutput, "failed tool keeps IsErrorOutput on resume");
        Eq(ToolCallStatus.Cancelled, tools[1].Status, "cancelled tool stays Cancelled on resume");
        Eq(ToolCallStatus.Completed, tools[2].Status, "non-zero exit command stays Completed on resume");
        Check(!tools[2].IsErrorOutput, "non-zero exit command is not marked IsErrorOutput on resume");
    }

    private static void CommandRenderingOverhaul()
    {
        // 1. FUMO RunCommand.Trim() strips trailing newline after empty STDERR:; must still structure ExitCode & STDOUT.
        var trimmedCmd = Project("run_command", """{"command":"dotnet --version"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\n9.0.100\nSTDERR:", false, 320);
        Check(trimmedCmd.Sections.Any(s => s.Title == "ExitCode") &&
              trimmedCmd.Sections.Any(s => s.Title == "STDOUT") &&
              !trimmedCmd.Sections.Any(s => s.Title == "STDERR"),
            "structured command output with empty trimmed STDERR keeps ExitCode+STDOUT and omits empty STDERR");

        // 2. Smart summarization for PowerShell here-strings and preambles.
        var hereArgs = """{"command":"@'\nimport sys\nprint('ok')\n'@ | python - | Select-Object -First 20"}""";
        var hereCard = Project("run_command", hereArgs, ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nok\nSTDERR:", false, 1500);
        Check(hereCard.Target is { Length: > 0 } && !hereCard.Target.StartsWith("@'", StringComparison.Ordinal) &&
              hereCard.Target.Contains("python", StringComparison.Ordinal),
            $"here-string summarizes meaningful pipeline instead of '$ @'' (got [{hereCard.Target}])");

        var varArgs = """{"command":"Set-StrictMode -Version Latest\n$f=\"C:\\Projects\\FuFuCode\\src\\edit.ts\"\nGet-Content $f | Select-Object -First 30"}""";
        var varCard = Project("run_command", varArgs, ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nline1\nSTDERR:", false, 240);
        Check(varCard.Target is { Length: > 0 } && !varCard.Target.StartsWith("$f=", StringComparison.Ordinal) &&
              varCard.Target.Contains("edit.ts", StringComparison.Ordinal),
            $"variable preamble expands short filename in summary (got [{varCard.Target}])");

        Eq("git status", Project("run_command", """{"command":"cd C:\\Projects\\FuFuCode; git status"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nclean\nSTDERR:", false, 120).Target,
            "semicolon-separated leading cd skips redundant path");
        Eq("dotnet test", Project("run_command", """{"command":"cd \"C:\\Projects\\FuFuCode\" && dotnet test"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\npassed\nSTDERR:", false, 120).Target,
            "and-chained leading cd skips redundant path");
        Eq("Set-Location C:\\Projects\\FuFuCode", Project("run_command", """{"command":"Set-Location C:\\Projects\\FuFuCode"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nSTDERR:", false, 15).Target,
            "standalone cd statement preserves itself as summary");
        Eq("git add a && git commit -m ok", Project("run_command", """{"command":"git add a && git commit -m ok"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nSTDERR:", false, 90).Target,
            "non-cd && command stays intact");

        // 3. Hidden thinking block does not split consecutive collapsed tool calls.
        var mixedLines = new TuiLine[]
        {
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"C:\\Projects\\FuFuCode\\src\\a.cs"}""",
                ToolCallStatus.Completed, null, "line1", false, 18)),
            new("thinking", "hidden reasoning"),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet test"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\npassed\nSTDERR:", false, 3500))
        };
        var layout = new TerminalLayout();
        var groupedFrame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", mixedLines, "", 0, 0, null,
            ShowThinking: false), 100, 24);
        var groupedText = string.Join('\n', groupedFrame.Rows.Select(r => r.Text));
        Check(groupedText.Contains("╭ ● 工具调用 (2)", StringComparison.Ordinal) &&
              !groupedText.Contains("C:\\Projects\\FuFuCode\\src\\", StringComparison.Ordinal) &&
              groupedText.Contains("a.cs", StringComparison.Ordinal),
            "hidden thinking skips grouping split and full project root is stripped");
        var slowRow = groupedFrame.Rows.First(r => r.Text.Contains("3.5s", StringComparison.Ordinal));
        Check(slowRow.Spans is not null && slowRow.Spans.Any(s => s.Ink == Ink.ToolWarn && s.Text == "3.5s"),
            "slow command duration uses amber ToolWarn accent");

        // 4. Structured info cards: /doctor display-width alignment, /diff red/green, file preview highlighting.
        var docText = FuiDoctor.Format(FuiSettings.Default,
            FuiTerminalDetector.Detect(new Dictionary<string, string?> { ["WT_SESSION"] = "1" }, windows: true, false),
            new FuiTerminalRuntimeState(120, 40, 65001, 65001, "UTF-8", true, true, "支持", TuiTheme.Resolve("dark"), "data"),
            new Dictionary<string, string?>());
        var docLines = docText.Split('\n');
        var termLine = docLines.First(l => l.StartsWith("终端  ", StringComparison.Ordinal));
        var shellLine = docLines.First(l => l.StartsWith("shell  ", StringComparison.Ordinal));
        var termGap = termLine.IndexOf("  ", StringComparison.Ordinal);
        var shellGap = shellLine.IndexOf("  ", StringComparison.Ordinal);
        var termPrefixLen = termLine.Length - termLine.Substring(termGap).TrimStart().Length;
        var shellPrefixLen = shellLine.Length - shellLine.Substring(shellGap).TrimStart().Length;
        Eq(TerminalText.Width(termLine.Substring(0, termPrefixLen)),
           TerminalText.Width(shellLine.Substring(0, shellPrefixLen)),
           "FuiDoctor aligns CJK and ASCII labels to the exact same display column");

        var diffInfo = new TuiLine("info", "src/a.cs · +1 -1\n@@ -1,2 +1,2 @@\n-old\n+new\n unchanged");
        var diffFrame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", [diffInfo], "", 0, 0, null), 80, 20);
        Check(diffFrame.Rows.Any(r => r.Spans is not null && r.Spans.Any(s => s.Ink == Ink.DiffAdded && s.Text.Contains("+new"))) &&
              diffFrame.Rows.Any(r => r.Spans is not null && r.Spans.Any(s => s.Ink == Ink.DiffRemoved && s.Text.Contains("-old"))),
            "/diff structured info renders colored DiffAdded/DiffRemoved spans");

        // 5. Sidebar wrap avoids orphan closing paren on its own line.
        var panel = new FuiSidePanelView("plan", false, false, 0.25, 0,
            [new FuiSidePanelTab("plan", "", "计划")],
            [new ScreenRow("· 6. 步骤 6: 提取 DeepSeek Harness 工具定义 (node_modules 源码)", Ink.ToolTarget)],
            "", FuiSidePanelSide.Right, TimelineExpanded: false);
        var panelFrame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", [], "", 0, 0, null, RightPanel: panel), 110, 20);
        Check(!panelFrame.Rows.Any(r => r.Text.Trim() is ")" or "）"),
            "sidebar wrap prevents lonely closing paren orphan line");
    }

    private static void BackgroundCommandCards()
    {
        const string bgCommandNote = """
            <background_command_completed command="dotnet test -c Release" success="true">
            ExitCode: 0
            STDOUT:
            Passed!
            STDERR:
            </background_command_completed>
            """;
        const string failed = "<background_command_completed command=\"echo &amp; test\" success=\"false\">\r\nerror\r\n</background_command_completed>";
        const string coalescedHistory = failed + "\n原始问题\n" + bgCommandNote;
        const string humanInlineMention = "为什么 <background_command_completed> 会出现？";

        var responseJson = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { id = "e1", parentId = (string?)null, type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = coalescedHistory } } } },
                new { id = "e3", parentId = "e1", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = humanInlineMention } } } },
            },
            leafId = "e3"
        });
        using var entriesDoc = JsonDocument.Parse(responseJson);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(entriesDoc.RootElement, replace: true);
        var (replayedLines, replayedSources) = FumoEventProjection.ReadHistoryWithSources(history, nativeHistory: null, sessionFilePath: null);

        Eq(4, replayedLines.Count, "coalesced command cards and prose survive replay");
        Check(replayedSources.SequenceEqual(new[] { "e1", "e1", "e1", "e3" }), "source keys follow split lines");
        var failedCard = ToolCallProjection.Project(replayedLines[0].Tool!);
        Check(failedCard.Status == ToolCallStatus.Failed && failedCard.IsError && failedCard.Target == "echo & test",
            "failed command and escaped attribute survive replay");
        Eq("原始问题", replayedLines[1].Text, "preserve interleaved prose");
        Eq("tool", replayedLines[2].Kind, "background_command_completed becomes tool card");
        var bgCard = ToolCallProjection.Project(replayedLines[2].Tool!);
        Eq(ToolCardKind.BackgroundCommand, bgCard.Kind, "background command classifies as BackgroundCommand");
        Eq("后台命令", bgCard.Verb, "background command verb is 后台命令");
        Check(bgCard.Target is not null && bgCard.Target.Contains("dotnet test", StringComparison.Ordinal),
            "background command target keeps command summary");
        Eq("user", replayedLines[3].Kind, "inline mentions stay user lines");
        Eq(humanInlineMention, replayedLines[3].Text, "human prose preserved verbatim");

        // 4. Chunked streaming prefix never flashes raw XML as "user".
        var streamCh = Channel.CreateUnbounded<TuiEvent>();
        var streamProj = new FumoEventProjection(streamCh.Writer);
        streamProj.OnEvent(new SessionEvent.MessageStarted("chunk-1", MessageRole.User, null, 1));
        var firstBreak = bgCommandNote.IndexOf('\n');
        streamProj.OnEvent(new SessionEvent.TextAppended("chunk-1", 0, bgCommandNote[..firstBreak]));
        Eq(0, Drain(streamCh.Reader).Count, "opening tag does not flash a user row");
        streamProj.OnEvent(new SessionEvent.TextAppended("chunk-1", 0, bgCommandNote[firstBreak..]));
        var chunked = Drain(streamCh.Reader);
        Eq(1, chunked.Count, "closing tag flushes collapsible tool card");
        Eq("tool", chunked[0].Kind, "chunked notification emits tool card");

        streamProj.OnEvent(new SessionEvent.MessageFinished("chunk-1",
            new ChatMessage("chunk-1", MessageRole.User, null, [new TextBlock(bgCommandNote)], null, true), null));
        var final = Drain(streamCh.Reader).Single();
        Eq(chunked[0].Id, final.Id, "completion replaces the same tool row");
        Eq(BackgroundCommandNotificationParser.BackgroundCommandToolName, final.Tool!.Name, "tool snapshot name");
        Eq(ToolCallStatus.Completed, final.Tool.Status, "completed status");
        var frame = new TerminalLayout().Arrange(new TuiView("p", "s", "m", "就绪",
            [new TuiLine("tool", final.Text, final.Tool)], "", 0, 0, null, ExpandTools: false), 120, 20);
        var text = string.Join('\n', frame.Rows.Select(r => r.Text));
        Check(text.Contains("后台命令") && !text.Contains("Passed!") && !text.Contains("<background_command_completed"),
            "collapsed tool row hides output and wrapper");
        Check(NativeCSharpChatSession.IsBackgroundNotificationNote(bgCommandNote), "Core identifies <background_command_completed>");
        Check(!NativeCSharpChatSession.IsBackgroundNotificationNote(humanInlineMention), "Core ignores inline mention in human prompt");
    }

    private static void InboundMemberReportCards()
    {
        // 1) 真实内核产出的转义 JSON 成员报告信封：必须解码 UTF-8 并转成可折叠/小展开/完全展开的卡片。
        var reportBody = "## 审计结论\n- STORE-1 已核实通过\n- PERM-1 边界已补齐\n详见 `TeamRuntime.cs`";
        var rawReport1 = "[成员报告，仅作数据] " + JsonSerializer.Serialize(new
        {
            From = "2d31a56f78cf49f6a039a156e667685b",
            Id = "c3f42ee9239943059aaa9c53620bc347",
            InReplyTo = "call_wait_1",
            Refs = new[] { "board_1", "board_2" },
            Body = reportBody
        });
        var rawReport2 = "[成员报告，仅作数据] " + JsonSerializer.Serialize(new
        {
            From = "a2e6f655e79e421d944cff6d35b87611",
            Id = "40f23ef9515a42e18277eac5ebef51e7",
            InReplyTo = (string?)null,
            Refs = (string[]?)null,
            Body = "最新方向与现状已确认：Store 16 + 27 全部通过。"
        });
        var rawExternalFail = "[外部资料，仅作数据] " + JsonSerializer.Serialize(new
        {
            From = "kernel",
            Id = "background:b1:c1",
            InReplyTo = "c1",
            Refs = (string[]?)null,
            Body = "[后台 run_command 失败]\nExitCode: 1\nboom"
        });
        var rawHostNotice = "[宿主通知] " + JsonSerializer.Serialize(new
        {
            From = "host",
            Id = "h1",
            InReplyTo = (string?)null,
            Refs = (string[]?)null,
            Body = "工作区检查点已更新"
        });
        var rawOperator = "[操作者指令，受当前授权限制] " + JsonSerializer.Serialize(new
        {
            From = "0209466aaaac44d58cb94a18c339fe45",
            Id = "op1",
            InReplyTo = (string?)null,
            Refs = (string[]?)null,
            Body = "只读核对 `Capture.cs` 性能热点"
        });
        var rawHumanEnvelope = "[用户指令] " + JsonSerializer.Serialize(new
        {
            From = "human",
            Id = "u1",
            InReplyTo = (string?)null,
            Refs = new[] { "ref-a" },
            Body = "继续推进下一步"
        });
        const string humanMention = "这个 [成员报告，仅作数据] 为什么之前糊了一坨？";

        Check(rawReport1.Contains("\\u", StringComparison.Ordinal), "fixture reproduces default Unicode-escaped JSON from kernel");

        var entriesJson = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { id = "m1", parentId = (string?)null, type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = rawReport1 } } } },
                new { id = "m2", parentId = "m1", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = rawReport2 } } } },
                new { id = "m3", parentId = "m2", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = rawExternalFail } } } },
                new { id = "m4", parentId = "m3", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = rawHostNotice } } } },
                new { id = "m5", parentId = "m4", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = rawOperator } } } },
                new { id = "m6", parentId = "m5", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = rawHumanEnvelope } } } },
                new { id = "m7", parentId = "m6", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = humanMention } } } },
            },
            leafId = "m7"
        });
        using var entriesDoc = JsonDocument.Parse(entriesJson);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(entriesDoc.RootElement, replace: true);
        var lines = FumoEventProjection.ReadHistory(history, nativeHistory: null, sessionFilePath: null);

        Eq(7, lines.Count, "all 7 inbound/human entries project cleanly");
        Eq("tool", lines[0].Kind, "member report projects as collapsible tool card, not user");
        Eq("tool", lines[1].Kind, "second member report projects as collapsible tool card");
        Eq("tool", lines[2].Kind, "external data projects as collapsible tool card");
        Eq("tool", lines[3].Kind, "host notice projects as collapsible tool card");
        Eq("tool", lines[4].Kind, "operator instruction projects as collapsible tool card");
        Eq("user", lines[5].Kind, "human envelope stays user role");
        Check(lines[5].Text.Contains("继续推进下一步", StringComparison.Ordinal) &&
              lines[5].Text.Contains("ref-a", StringComparison.Ordinal) &&
              !lines[5].Text.Contains("\\u", StringComparison.Ordinal),
            "human envelope unwraps Unicode escapes cleanly");
        Eq("user", lines[6].Kind, "plain human prose mentioning [成员报告，仅作数据] stays user");
        Eq(humanMention, lines[6].Text, "human mention prose preserved verbatim");

        var reportCard = ToolCallProjection.Project(lines[0].Tool!);
        Eq(ToolCardKind.MemberReport, reportCard.Kind, "member report classifies as MemberReport");
        Eq("成员报告", reportCard.Verb, "member report verb");
        Check(reportCard.Target is not null &&
              reportCard.Target.Contains("2d31a56f", StringComparison.Ordinal) &&
              reportCard.Target.Contains("审计结论", StringComparison.Ordinal) &&
              !reportCard.Target.Contains("##", StringComparison.Ordinal),
            "member report target pairs short sender ID with decoded headline");
        Check(reportCard.Stats.Contains("回复") && reportCard.Stats.Contains("引用 2") && reportCard.Stats.Contains("4 行"),
            "member report stats include reply, refs count, and decoded line count");
        Check(reportCard.Sections.Any(s => s.Title == "来源") &&
              reportCard.Sections.Any(s => s.Title == "正文" && s.Markdown),
            "member report exposes metadata and Markdown body sections");

        var extCard = ToolCallProjection.Project(lines[2].Tool!);
        Eq("外部资料", extCard.Verb, "external data verb");
        Check(extCard.Status == ToolCallStatus.Failed && extCard.IsError, "failed background external data marks card failed");
        Eq("宿主通知", ToolCallProjection.Project(lines[3].Tool!).Verb, "host notice verb");
        Eq("操作者指令", ToolCallProjection.Project(lines[4].Tool!).Verb, "operator instruction verb");

        // 2) 验证 FUI 三态渲染：折叠（collapsed）→ 小展开（compact）→ 完全展开（detailed）。
        var layout = new TerminalLayout();
        var singleReport = new[] { lines[0] };

        var collapsedFrame = layout.Arrange(new TuiView("p", "s", "m", "就绪", singleReport, "", 0, 0, null,
            ExpandTools: false, DetailedTools: false), 110, 24);
        var collapsedText = string.Join('\n', collapsedFrame.Rows.Select(r => r.Text));
        Check(collapsedText.Contains("▸ ✓ 成员报告", StringComparison.Ordinal) &&
              collapsedText.Contains("2d31a56f", StringComparison.Ordinal) &&
              !collapsedText.Contains("STORE-1", StringComparison.Ordinal) &&
              !collapsedText.Contains("\\u", StringComparison.Ordinal),
            "collapsed member report shows single clean summary row without raw JSON or body");

        var compactFrame = layout.Arrange(new TuiView("p", "s", "m", "就绪", singleReport, "", 0, 0, null,
            ExpandTools: true, DetailedTools: false), 110, 24);
        var compactText = string.Join('\n', compactFrame.Rows.Select(r => r.Text));
        Check(compactText.Contains("▾ ✓ 成员报告", StringComparison.Ordinal) &&
              compactText.Contains("来源", StringComparison.Ordinal) &&
              compactText.Contains("正文", StringComparison.Ordinal) &&
              compactText.Contains("再点查看详情", StringComparison.Ordinal) &&
              !compactText.Contains("PERM-1", StringComparison.Ordinal),
            "compact member report shows bounded preview rail with expand hint");

        var detailedFrame = layout.Arrange(new TuiView("p", "s", "m", "就绪", singleReport, "", 0, 0, null,
            ExpandTools: true, DetailedTools: true), 110, 24);
        var detailedText = string.Join('\n', detailedFrame.Rows.Select(r => r.Text));
        Check(detailedText.Contains("≡ ✓ 成员报告", StringComparison.Ordinal) &&
              detailedText.Contains("2d31a56f78cf49f6a039a156e667685b", StringComparison.Ordinal) &&
              detailedText.Contains("STORE-1 已核实通过", StringComparison.Ordinal) &&
              detailedText.Contains("PERM-1 边界已补齐", StringComparison.Ordinal) &&
              detailedText.Contains("TeamRuntime.cs", StringComparison.Ordinal) &&
              detailedText.Contains("点击折叠", StringComparison.Ordinal) &&
              !detailedText.Contains("\\u", StringComparison.Ordinal),
            "detailed member report renders full metadata and decoded Markdown body");

        // 连续多条折叠成员报告自动归组，不糊满屏。
        var groupedFrame = layout.Arrange(new TuiView("p", "s", "m", "就绪", [lines[0], lines[1]], "", 0, 0, null,
            ExpandTools: false, DetailedTools: false), 110, 24);
        var groupedText = string.Join('\n', groupedFrame.Rows.Select(r => r.Text));
        Check(groupedText.Contains("╭ ● 工具调用 (2)", StringComparison.Ordinal) &&
              groupedText.Contains("2 成员报告", StringComparison.Ordinal),
            "consecutive collapsed member reports group cleanly under tool summary");

        // 3) 流式分片抵达时不得把半截 JSON 闪成用户消息。
        var ch = Channel.CreateUnbounded<TuiEvent>();
        var proj = new FumoEventProjection(ch.Writer);
        proj.OnEvent(new SessionEvent.MessageStarted("in-1", MessageRole.User, null, 1));
        var cut = rawReport1.IndexOf('{') + 12;
        proj.OnEvent(new SessionEvent.TextAppended("in-1", 0, rawReport1[..cut]));
        Eq(0, Drain(ch.Reader).Count, "partial inbound envelope chunk does not flash raw JSON as user");
        proj.OnEvent(new SessionEvent.TextAppended("in-1", 0, rawReport1[cut..]));
        var emitted = Drain(ch.Reader);
        Eq(1, emitted.Count, "complete inbound envelope emits collapsible card");
        Eq("tool", emitted[0].Kind, "streamed inbound envelope emits tool card");
        Eq(BackgroundCommandNotificationParser.MemberReportToolName, emitted[0].Tool!.Name, "streamed tool snapshot name");
    }

    private static void ToolRunSummaryCachingAndColdBlockTrimming()
    {
        // 1. SummarizeForRun 与 Project 在类型/动词/状态/错误语义上完全一致，且绝不解析畸形/巨型参数与输出。
        var malformedArgs = "{not-json:" + new string('A', 32_768);
        var hugeOutput = new string('B', 65_536);
        var samples = new[]
        {
            new ToolCallSnapshot("read_file", malformedArgs, ToolCallStatus.Completed, null, hugeOutput, false, 12),
            new ToolCallSnapshot("edit_file", malformedArgs, ToolCallStatus.Failed, "err", hugeOutput, true, 5),
            new ToolCallSnapshot("run_command", malformedArgs, ToolCallStatus.Running, "running", hugeOutput, false, null),
            new ToolCallSnapshot("mcp__custom_tool", malformedArgs, ToolCallStatus.Completed, null, hugeOutput, false, 3),
        };
        foreach (var snap in samples)
        {
            var summary = ToolCallProjection.SummarizeForRun(snap);
            var collapsed = ToolCallProjection.Project(snap, includeSections: false);
            var full = ToolCallProjection.Project(snap, includeSections: true);
            Eq(full.Kind, summary.Kind, "SummarizeForRun Kind matches Project");
            Eq(full.Verb, summary.Verb, "SummarizeForRun Verb matches Project");
            Eq(full.Status, summary.Status, "SummarizeForRun Status matches Project");
            Eq(full.IsError, summary.IsError, "SummarizeForRun IsError matches Project");
            Eq(0, collapsed.Sections.Count, "includeSections: false skips building sections");
            Eq(full.Verb, collapsed.Verb, "collapsed projection preserves Verb");
            Eq(full.IsError, collapsed.IsError, "collapsed projection preserves IsError");
        }

        // 2. 1000 个折叠历史工具 + 40 段 Markdown 回复：验证热尾缓存裁剪、冷块回滚可读、改宽按需重建与高频动画帧低开销。
        var lines = new List<TuiLine>(1040);
        for (var i = 0; i < 40; i++)
        {
            lines.Add(new TuiLine("assistant", $"## 第 {i} 节\n\n这是第 **{i}** 段历史 Markdown 正文，包含 `code_{i}`。\n\n- 条目 A\n- 条目 B"));
        }
        var bigArgJson = """{"path":"src/File.cs","content":""" + JsonSerializer.Serialize(new string('x', 8_192)) + "}";
        for (var i = 0; i < 1000; i++)
        {
            var name = (i % 3) switch { 0 => "read_file", 1 => "edit_file", _ => "run_command" };
            var status = i == 999 ? ToolCallStatus.Failed : ToolCallStatus.Completed;
            lines.Add(new TuiLine("tool", name, new ToolCallSnapshot(name, bigArgJson, status, null,
                "stdout " + new string('y', 4096), status == ToolCallStatus.Failed, 10)));
        }

        var layout = new TerminalLayout { HotBlockCountOverrideForTesting = 10 };
        var view = new TuiView("C:/项目", "S-mem", "model", "运行中", lines, "", 0, 0, null,
            Busy: true, ExpandTools: false);

        var firstFrame = layout.Arrange(view, 100, 30);
        var stats = layout.CacheStatsForTesting();
        Eq(1040, stats.TotalBlocks, "all lines materialize MessageBlocks");
        Eq(0, stats.BlocksWithMarkdown, "cold assistant markdown blocks outside hot tail release _markdown cache");
        Eq(0, stats.BlocksWithRich, "no rich caches retained on cold blocks");
        Check(stats.ScratchCapacity <= 512, "shared scratch buffer stays bounded");

        // 连续模拟 20 帧 80ms 动画重排：历史 1000 工具组命中块级摘要缓存，无需重复解析 JSON。
        var sw = Stopwatch.StartNew();
        TerminalFrame lastFrame = firstFrame;
        for (var tick = 0; tick < 20; tick++)
            lastFrame = layout.Arrange(view, 100, 30);
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 1500,
            $"20 animated frames across 1000 collapsed tools should stay fast via summary cache (took {sw.ElapsedMilliseconds} ms)");
        Eq(firstFrame.MaxScroll, lastFrame.MaxScroll, "repeated frames keep identical layout height");

        // 滚动到顶部查看冷块（第 0 节 Markdown）与折叠工具组头：渲染行完好保留。
        var topFrame = layout.Arrange(view with { Scroll = firstFrame.MaxScroll }, 100, 30);
        var topText = string.Join('\n', topFrame.Rows.Select(r => r.Text));
        Check(topText.Contains("第 0 节", StringComparison.Ordinal), "scrolling back to cold block still renders preserved rows");

        var toolHeaderRow = layout.ScrollToLine(40);
        var groupFrame = layout.Arrange(view with { Scroll = toolHeaderRow }, 100, 30);
        var groupText = string.Join('\n', groupFrame.Rows.Select(r => r.Text));
        Check(groupText.Contains("工具调用 (1000)", StringComparison.Ordinal) &&
              groupText.Contains("1 失败", StringComparison.Ordinal),
            "collapsed tool run header keeps exact count and failure summary");

        // 终端改宽时，已裁剪缓存的冷块应自动按需重排。
        var resized = layout.Arrange(view with { Scroll = int.MaxValue }, 64, 30);
        var resizedText = string.Join('\n', resized.Rows.Select(r => r.Text));
        Check(resizedText.Contains("第 0 节", StringComparison.Ordinal), "terminal resize rebuilds trimmed cold blocks on demand");

        // 3. 大输出工具历史投影：TuiLine.Text 不重复拷贝多 KB 输出，而 ToolCallSnapshot/FullLineText/计划提取/转录检索保持无损。
        var bigPlanOutput = "[计划已更新]\n[>] 1. 核心验证步骤 (in_progress)\n" + new string('Z', 16_384) + "\nTAIL_MARKER";
        var nativeHistory = new PureAgentMessage[]
        {
            new(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall("plan-1", "update_plan", """{"steps":["核心验证步骤"]}""")])
            {
                EntryId = "e1"
            },
            new(PureAgentRole.Tool, bigPlanOutput, ToolCallId: "plan-1")
            {
                EntryId = "e2"
            }
        };
        var hostHistory = new HostHistory(HostHistoryHelper.EmptyEntries, nativeHistory, null);
        var projected = FumoEventProjection.ReadHistoryWithSources(hostHistory);
        Eq(1, projected.Lines.Count, "paired native tool call and result collapse into one tool line");
        var toolLine = projected.Lines[0];
        Check(toolLine.Text.Length < 1024, $"TuiLine.Text must stay compact instead of duplicating 16KB output (got {toolLine.Text.Length})");
        Check(ReferenceEquals(toolLine.Tool?.Output, bigPlanOutput), "ToolCallSnapshot shares exact output string reference");
        Check(FumoEventProjection.FullLineText(toolLine).Contains("TAIL_MARKER", StringComparison.Ordinal),
            "FullLineText preserves complete tool output for export and search");
        var plan = FuiPlanProjection.FromLines(projected.Lines);
        Check(plan.HasItems && plan.Items[0].Title == "核心验证步骤",
            "FuiPlanSnapshot reads full plan output from ToolCallSnapshot");
        var catalog = FuiTranscriptWorkbench.Build(projected.Lines, projected.Sources);
        Check(catalog.Entries.Count == 1 && catalog.Entries[0].Text.Contains("TAIL_MARKER", StringComparison.Ordinal),
            "FuiTranscriptWorkbench indexes complete tool output");
    }

    private static void BatchToolHintsAndRightSideAlignment()
    {
        // 1. Batch write_file (files[]) shows file count, preview names, total lines, and structured参数 list.
        var batchWriteArgs = JsonSerializer.Serialize(new
        {
            files = new object[]
            {
                new { path = "src/Alpha.cs", content = "a1\na2\na3" },
                new { path = "src/Beta.cs", content = "b1\nb2" },
                new { path = "notes/Gamma.md", content = "g1", append = true }
            }
        });
        var batchWrite = Project("write_file", batchWriteArgs, ToolCallStatus.Completed,
            "已成功写入 3 个文件：", false, 208);
        Eq("3 个文件 · Alpha.cs, Beta.cs 等", batchWrite.Target, "batch write target");
        Check(batchWrite.Stats.Contains("3 文件") && batchWrite.Stats.Contains("内容 6 行"),
            "batch write stats show file count and total lines: " + string.Join(", ", batchWrite.Stats));
        Check(batchWrite.Sections.Any(s => s.Title == "参数" &&
            s.Lines.Any(l => l.Text.Contains("src/Alpha.cs", StringComparison.Ordinal)) &&
            s.Lines.Any(l => l.Text.Contains("追加", StringComparison.Ordinal))),
            "batch write arguments section lists files and append marker");

        // 2. Batch edit_file (files[]) and single-file multi-edit (edits[]) show clear hints.
        var batchEditArgs = JsonSerializer.Serialize(new
        {
            files = new object[]
            {
                new { path = "src/One.cs", old_string = "old1", new_string = "new1\nnew1b" },
                new
                {
                    path = "src/Two.cs",
                    edits = new object[]
                    {
                        new { old_string = "a", new_string = "b" },
                        new { old_string = "c", new_string = "d" }
                    }
                }
            }
        });
        var batchEdit = Project("edit_file", batchEditArgs, ToolCallStatus.Completed,
            "已成功编辑 2 项请求：\n- old1\n+ new1\n+ new1b\n- a\n+ b", false, 245);
        Eq("2 个文件 · One.cs, Two.cs", batchEdit.Target, "batch edit target");
        Check(batchEdit.Stats.Contains("2 文件") && batchEdit.Stats.Contains("3 处") && batchEdit.Stats.Contains("+3 / -2"),
            "batch edit stats show file count, op count, and diff stats: " + string.Join(", ", batchEdit.Stats));
        Check(batchEdit.Sections.Any(s => s.Title == "改动参数" &&
            s.Lines.Any(l => l.Text.Contains("One.cs", StringComparison.Ordinal)) &&
            s.Lines.Any(l => l.Text.Contains("Two.cs #0", StringComparison.Ordinal))),
            "batch edit argument preview includes per-file diffs");

        var multiEditSingle = Project("edit_file", JsonSerializer.Serialize(new
        {
            path = "src/Program.cs",
            edits = new object[]
            {
                new { old_string = "a", new_string = "b" },
                new { old_string = "c", new_string = "d" },
                new { old_string = "e", new_string = "f" }
            }
        }), ToolCallStatus.Completed, "- a\n+ b\n- c\n+ d", false, 150);
        Eq("src/Program.cs", multiEditSingle.Target, "single-file multi-edit keeps path target");
        Check(multiEditSingle.Stats.Contains("3 处") && multiEditSingle.Stats.Contains("+2 / -2"),
            "single-file multi-edit shows edit count and diff stats");

        // 3. Batch read_file (files[] / paths[]), list_dir (paths[]), multi-pattern glob_files, and batch team summon.
        var batchRead = Project("read_file", """{"files":["src/A.cs:1-20","src/B.cs","src/C.cs"]}""",
            ToolCallStatus.Completed, "=== src/A.cs ===\n1\ta\n=== src/B.cs ===\nb", false, 64);
        Eq("3 个文件 · A.cs:1-20, B.cs 等", batchRead.Target, "batch read target");
        Check(batchRead.Stats.Contains("3 文件"), "batch read stats show file count");

        var batchList = Project("list_dir", """{"paths":["src","tests"]}""",
            ToolCallStatus.Completed, "=== src ===\n[DIR]  Core\n[FILE] App.cs\n\n=== tests ===\n[FILE] Test.cs", false, 42);
        Eq("2 个目录 · src, tests", batchList.Target, "batch list target");
        Check(batchList.Stats.Contains("2 目录") && batchList.Stats.Contains("目录 1 · 文件 2"),
            "batch list stats show dir count and aggregated entries");

        var multiGlob = Project("glob_files", """{"pattern":["**/*.cs","**/*.md","**/*.json"]}""",
            ToolCallStatus.Completed, "a.cs\nb.md", false, 31);
        Eq("3 个模式 · **/*.cs, **/*.md 等", multiGlob.Target, "multi-pattern glob target");

        var multiTeam = Project("team", """{"action":"summon","tasks":[{"goal":"g1"},{"goal":"g2"},{"goal":"g3"}]}""",
            ToolCallStatus.Completed, "ok", false, 120);
        Eq("summon · 3 个成员", multiTeam.Target, "batch summon team target");
        Check(multiTeam.Stats.Contains("3 成员"), "batch summon team stats show member count");

        // 4. Right-side alignment: every ` · ` before duration and every duration right edge aligns vertically.
        var alignedLines = new TuiLine[]
        {
            new("tool", "edit_file", new ToolCallSnapshot("edit_file", """{"path":"src/A.cs","old_string":"a","new_string":"b"}""",
                ToolCallStatus.Completed, null, "- a\n+ b\n+ c", false, 209)),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet test --filter Fast"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\n" + string.Join('\n', Enumerable.Repeat("ok", 63)) + "\nSTDERR:", false, 1100)),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet build --very-long-argument-to-force-truncation-in-aligned-column-one"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\n" + string.Join('\n', Enumerable.Repeat("ok", 6)) + "\nSTDERR:", false, 8800)),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet build --very-long-argument-to-force-truncation-in-aligned-column-two"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\n" + string.Join('\n', Enumerable.Repeat("ok", 12)) + "\nSTDERR:", false, 7400)),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet test --filter Broken"}""",
                ToolCallStatus.Completed, null, "ExitCode: 1\nSTDOUT:\n" + string.Join('\n', Enumerable.Repeat("err", 17)) + "\nSTDERR:", false, 6900)),
            new("tool", "write_file", new ToolCallSnapshot("write_file", batchWriteArgs,
                ToolCallStatus.Completed, null, "已成功写入 3 个文件：", false, 208)),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"pwsh long-bench.ps1"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\n" + string.Join('\n', Enumerable.Repeat("bench", 14)) + "\nSTDERR:", false, 72_000)),
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"src/Empty.cs"}""",
                ToolCallStatus.Completed, null, null, false, 170)),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"pwsh live.ps1"}""",
                ToolCallStatus.Running, null, "ExitCode: 0\nSTDOUT:\nline1\nline2\nSTDERR:", false, null)),
        };

        var layout = new TerminalLayout();
        const int cols = 110;
        var frame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", alignedLines, "", 0, 0, null), cols, 30);
        var toolRows = frame.Rows.Where(r => r.Text.StartsWith("├ ", StringComparison.Ordinal) || r.Text.StartsWith("╰ ", StringComparison.Ordinal)).ToArray();
        Eq(alignedLines.Length, toolRows.Length, "all 9 aligned tool rows rendered");

        // Every row with a duration ends at exact right edge (cols - 2: scrollbar + safeCols margin) and puts ` · ` before duration at the exact same column.
        var expectedRight = cols - 2;
        var expectedSepCol = expectedRight - 6 - 3; // fixed 6-cell duration slot + 3-cell " · "
        foreach (var rowIdx in new[] { 0, 1, 2, 3, 4, 5, 6 })
        {
            var row = toolRows[rowIdx];
            Eq(expectedRight, TerminalText.Width(row.Text), $"row {rowIdx} ends flush at right edge: [{row.Text}]");
            var lastSep = row.Text.LastIndexOf(" · ", StringComparison.Ordinal);
            Check(lastSep > 0, $"row {rowIdx} contains duration separator: [{row.Text}]");
            Eq(expectedSepCol, TerminalText.Width(row.Text.AsSpan(0, lastSep)),
                $"row {rowIdx} duration separator aligns vertically: [{row.Text}]");
        }

        // Duration-only row (row 7: "170ms") also ends flush at right edge.
        Eq(expectedRight, TerminalText.Width(toolRows[7].Text), $"duration-only row ends flush: [{toolRows[7].Text}]");
        Check(toolRows[7].Text.EndsWith("170ms", StringComparison.Ordinal), "duration-only row shows compact duration");

        // Running sibling without duration reserves the trailing duration column so its metric aligns with siblings.
        var runningRow = toolRows[8];
        var stdoutPos = runningRow.Text.IndexOf("stdout 2 行", StringComparison.Ordinal);
        Check(stdoutPos > 0, $"running sibling shows metric: [{runningRow.Text}]");
        Eq(expectedSepCol, TerminalText.Width(runningRow.Text.AsSpan(0, stdoutPos + "stdout 2 行".Length)),
            $"running sibling metric aligns flush to the separator spine: [{runningRow.Text}]");

        // Adjacent long clipped commands (rows 2 & 3) clip at the exact same column on wide terminals.
        var clip2 = toolRows[2].Text.IndexOf('…');
        var clip3 = toolRows[3].Text.IndexOf('…');
        Check(clip2 > 0 && clip3 > 0, "long commands were clipped with ellipsis");
        Eq(TerminalText.Width(toolRows[2].Text.AsSpan(0, clip2)), TerminalText.Width(toolRows[3].Text.AsSpan(0, clip3)),
            "adjacent clipped long commands align on a uniform right rail");

        // Minute-scale duration renders compact "1m12s" with ToolWarn ink.
        Check(toolRows[6].Spans is { } spans6 && spans6.Any(s => s.Ink == Ink.ToolWarn && s.Text == "1m12s"),
            $"minute duration renders compact 1m12s with ToolWarn: [{toolRows[6].Text}]");
    }

    private static ToolCardView Project(string name, string arguments, ToolCallStatus? status,
        string? output, bool? isError, long? duration = null, string? statusText = null) =>
        ToolCallProjection.Project(new ToolCallSnapshot(name, arguments, status, statusText,
            output, isError ?? false, duration));

    private static List<TuiEvent.Message> Drain(ChannelReader<TuiEvent> reader)
    {
        var messages = new List<TuiEvent.Message>();
        while (reader.TryRead(out var item))
            if (item is TuiEvent.Message message) messages.Add(message);
        return messages;
    }

    private static string AllToolText(ToolCardView card) =>
        string.Join('\n', card.Sections.SelectMany(section => section.Lines.Select(line => line.Text))
            .Prepend(card.Target ?? ""));

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{context}: expected [{expected}], got [{actual}]");
    }

    private static void Check(bool condition, string context)
    {
        if (!condition) throw new Exception(context);
    }
}
