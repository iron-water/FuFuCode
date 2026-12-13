using FuFuCode.App.Abstractions;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;
using System.Text.Json;

internal static class CliTests
{
    public static async Task RunAsync(string root, string dotnet)
    {
        await TestDispatchAsync();
        await TestStatusAndRenameAsync(root);
        await TestGraphMcpStdioAsync(root, dotnet);
        await TestNativeSessionDeletionAsync(root);
        await TestSessionSurfaceAsync(root);
        await TestAuditRegressionsAsync(root);
        // The headless UI group drives the App; it is skipped when the App cannot render in this environment.
        if (Environment.GetEnvironmentVariable("FUFUCODE_SKIP_UI_GROUP") != "1") await RunUiAsync(root);
        await RunContractsAsync(root);
    }

    public static Task RunUiAsync(string root) => CliUiTests.RunAsync(root);
    public static async Task RunContractsAsync(string root)
    {
        SessionUsageQueryTests.Run();
        await ReadOnlyReportTests.RunAsync(root);
        await TestSessionGrantRepliesAsync();
    }

    /// <summary>FUMO confirms for an outside command start directory accept "session"; other confirms take no value.</summary>
    private static async Task TestSessionGrantRepliesAsync()
    {
        const string session = FuFuCode.Core.Security.CommandDirectoryApproval.SessionResponse;
        var grant = new StubApprovals(new { title = "在工作区外启动命令", allowSession = true });
        using var output = new StringWriter();
        await CliApprovalCommands.ExecuteAsync(grant, ["accept", "r1", session], true, output);
        Check(grant.Responses.Single() is { Kind: PiExtensionUiResponseKind.Value, Value: session } &&
              output.ToString().Contains("\"accepted\":true", StringComparison.Ordinal),
            "CLI approve accept <id> session grants an outside command start directory for the session");

        var once = new StubApprovals(new { title = "在工作区外启动命令", allowSession = true });
        await CliApprovalCommands.ExecuteAsync(once, ["accept", "r1"], true, TextWriter.Null);
        await ExpectAsync<ArgumentException>(() => CliApprovalCommands.ExecuteAsync(
            new StubApprovals(new { allowSession = true }), ["accept", "r1", "always"], true, TextWriter.Null));
        Check(once.Responses.Single() is { Kind: PiExtensionUiResponseKind.Confirmation, Confirmed: true },
            "CLI approve accept <id> without a value still approves the outside directory once");

        var plain = new StubApprovals(new { title = "工具执行确认" });
        await ExpectAsync<ArgumentException>(() => CliApprovalCommands.ExecuteAsync(
            plain, ["accept", "r1", session], true, TextWriter.Null));
        Check(plain.Responses.Count == 0, "CLI refuses a session grant on a confirm that does not offer one");
    }

    private static async Task TestDispatchAsync()
    {
        var oldIn = Console.In; var oldOut = Console.Out; var oldError = Console.Error;
        using var output = new StringWriter(); using var errors = new StringWriter();
        try
        {
            Console.SetIn(TextReader.Null); Console.SetOut(output); Console.SetError(errors);
            foreach (var args in new[] { new[] { "approve" }, new[] { "approve", "accept" }, new[] { "sessions", "show" },
                new[] { "models", "set" }, new[] { "chat", "--unknown" }, new[] { "--project" } })
                if (await FuFuCode.Cli.Program.Main(args) != 2) throw new Exception("CLI incomplete command did not return exit 2.");
            if (errors.ToString().Length == 0 || output.ToString().Length != 0)
                throw new Exception("CLI incomplete command diagnostics did not stay on stderr.");
        }
        finally { Console.SetIn(oldIn); Console.SetOut(oldOut); Console.SetError(oldError); }
        Console.WriteLine("PASS CLI incomplete commands return exit 2 with diagnostics only on stderr");
        var literal = CliOptions.Parse(["chat", "--json", "--", "--project", "literal prompt"]);
        Check(literal.LiteralArguments && literal.Arguments.SequenceEqual(["--project", "literal prompt"]),
            "CLI -- preserves option-like prompt content");
        var direct = CliOptions.Parse(["fix", "the", "build"]);
        Check(direct.Command == "chat" && direct.Arguments.SequenceEqual(["fix", "the", "build"]),
            "CLI treats an unknown first positional as a direct chat prompt");
        var flags = CliOptions.Parse(["-c", "-y", "--plan", "-m", "provider/model", "review", "this"]);
        Check(flags.Continue && flags.AutoApprove && flags.PermissionMode == "plan" &&
            flags.ModelOverride == "provider/model" && flags.Command == "chat",
            "CLI parses continue, auto-approve, plan and model override together");
        var resume = CliOptions.Parse(["-r"]);
        Check(resume.Continue && resume.SessionId is null,
            "CLI -r without an id resumes the most recent conversation");
    }

    /// <summary>状态总览只读、会话改名不依赖外部后端运行时。</summary>
    private static async Task TestStatusAndRenameAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-status", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        var record = metadata.CreateSession(metadata.GetOrCreateProject(project), "before", BackendId.NativeCSharp);

        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            using var output = new StringWriter();
            Console.SetOut(output);
            var statusCode = await FuFuCode.Cli.Program.Main(["status", "--json", "--project", project,
                "--app-data", layout.Root]);
            Console.SetOut(oldOut);
            var statusJson = output.ToString();
            output.GetStringBuilder().Clear();
            Check(statusCode == 0, "CLI status exits 0");
            using (var status = JsonDocument.Parse(statusJson))
            {
                Check(status.RootElement.GetProperty("sessions").GetProperty("count").GetInt32() == 1,
                    "CLI status reports project sessions without opening one");
            }

            Console.SetOut(output);
            var renameCode = await FuFuCode.Cli.Program.Main(["sessions", "rename", record.Id, "after", "--project", project,
                "--app-data", layout.Root, "--json"]);
            Console.SetOut(oldOut);
            Check(renameCode == 0, "CLI sessions rename succeeds for a closed session");
            Check(metadata.GetSession(record.Id).Name == "after",
                "CLI sessions rename persists the new name without starting the backend");

            output.GetStringBuilder().Clear();
            Console.SetOut(output);
            var commandsCode = await FuFuCode.Cli.Program.Main(["commands", "--project", project,
                "--app-data", layout.Root, "--json"]);
            Console.SetOut(oldOut);
            var commandsJson = output.ToString();
            Check(commandsCode == 0, "CLI commands lists the native tool surface without a model call");
            using (var commands = JsonDocument.Parse(commandsJson))
            {
                var names = commands.RootElement.EnumerateArray()
                    .Select(command => command.GetProperty("name").GetString())
                    .ToArray();
                Check(names.Contains("read_file") && names.Contains("update_plan"),
                    "CLI commands reports builtin tools and the plan tool");
            }
        }
        finally
        {
            Console.SetOut(oldOut); Console.SetError(oldError);
            if (FuFuCode.Core.Hosting.HostEndpointFile.Read(layout) is not null)
            {
                try
                {
                    await FuFuCode.Core.Hosting.RemoteSession.QueryAsync<object>(
                        new FuFuCode.Core.Hosting.RemoteSessionOptions(layout, "cli-test-cleanup") { StartHost = false },
                        FuFuCode.Core.Hosting.HostProtocol.Ops.Shutdown,
                        new FuFuCode.Core.Hosting.HostShutdownArgs(Force: true));
                }
                catch { }
            }
        }
    }

    /// <summary>真实子进程 fufucode graph mcp 经 FUMO StdioMcpTransport + McpClient 握手、列工具与只读查询。</summary>
    private static async Task TestGraphMcpStdioAsync(string root, string dotnet)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-graph-mcp", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        await File.WriteAllTextAsync(Path.Combine(project, "src", "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        await File.WriteAllTextAsync(Path.Combine(project, "src", "App.cs"), "public static class App { }\n");

        var oldOut = Console.Out;
        try
        {
            using var scanOut = new StringWriter();
            Console.SetOut(scanOut);
            var scanCode = await FuFuCode.Cli.Program.Main(["graph", "scan", "--project", project, "--app-data", layout.Root]);
            Console.SetOut(oldOut);
            Check(scanCode == 0, "CLI graph scan initializes project graph before MCP server launch");
        }
        finally { Console.SetOut(oldOut); }

        var cliDll = typeof(FuFuCode.Cli.Program).Assembly.Location;
        var config = new McpServerConfig(
            Name: "fufucode-graph",
            Transport: "stdio",
            Command: dotnet,
            Args: [cliDll, "graph", "mcp", "--project", project, "--app-data", layout.Root],
            WorkingDirectory: project,
            TimeoutSeconds: 30);
        await using var client = new McpClient(config, new StdioMcpTransport(config));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var tools = await client.ListToolsAsync(cts.Token);
        Check(tools.Count == 5 &&
              tools.Select(t => t.Name).Order(StringComparer.Ordinal).SequenceEqual(
                  ["graph_context", "graph_metrics", "graph_organization", "graph_read", "graph_reference"]),
            "CLI graph mcp child process serves the 5 read-only Graph tools over real stdio MCP");

        using var readArgs = JsonDocument.Parse("""{"full":true}""");
        var readResult = await client.CallToolAsync("graph_read", readArgs.RootElement, cts.Token);
        Check(readResult.Success && readResult.Content.Contains("App.cs", StringComparison.Ordinal),
            "McpClient calls graph_read over stdio and receives scanned project modules");

        using var writeArgs = JsonDocument.Parse("""{"title":"t","goal":"g","moduleIds":[],"acceptance":["a"]}""");
        var writeResult = await client.CallToolAsync("graph_create_ticket", writeArgs.RootElement, cts.Token);
        Check(!writeResult.Success,
            "CLI graph mcp rejects unbound mutation calls over stdio with isError=true");
    }

    /// <summary>FUMO 会话删除按 fumo/ 租约目录拒绝活会话。</summary>
    private static async Task TestNativeSessionDeletionAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-native-delete", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var manager = new PersistentSessionManager(layout);
        string sessionId; string sessionFile;
        await using (var live = await manager.CreateAsync(project))
        {
            sessionId = live.Session.Id;
            sessionFile = live.Session.FilePath!;
            await ExpectAsync<InvalidOperationException>(() =>
                CliSessionCommands.DeleteAsync(layout, project, sessionId, true, TextWriter.Null));
            Check(manager.Metadata.GetSession(sessionId).Id == sessionId,
                "CLI sessions delete refuses a live FUMO session lease");
        }
        // 新会话可能尚未落盘；写入一个合法 JSON 历史后再验证删除确实移除 .json 文件。
        Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
        var journal = new KernelEventLog(); journal.Bind(sessionFile);
        journal.Append(new("selection") { Selection = new(null, "off", "full", ApprovalLevel.Full) });
        await CliSessionCommands.DeleteAsync(layout, project, sessionId, true, TextWriter.Null);
        var projectRecord = manager.Metadata.GetOrCreateProject(project);
        Check(!File.Exists(sessionFile) &&
            manager.Metadata.ListSessions(projectRecord.Id).All(s => s.Id != sessionId),
            "CLI sessions delete removes the FUMO .json history and metadata");
    }

    /// <summary>FUMO 离线报告、离线查看/导出、--new/--backend 与后端选择。</summary>
    private static async Task TestSessionSurfaceAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-session-surface",
            Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        var record = metadata.CreateSession(metadata.GetOrCreateProject(project), "offline",
            BackendId.NativeCSharp);
        var file = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var messages = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "hello"),
            new(PureAgentRole.Assistant, "world", Usage: new PureUsage(10, 5, 15))
        };
        var journal = new KernelEventLog(); journal.Bind(file);
        foreach (var message in messages) journal.Append(new("message", Message: message));
        journal.Append(new("selection") { Selection = new("test-model", "high", "plan", ApprovalLevel.Human) });
        metadata.UpdateSessionFile(record.Id, file);

        var report = ReadOnlySessionReport.Load(layout, project, record.Id);
        Check(report.History.Entries.Count == 2 && report.ModelId == "test-model" &&
            report.ThinkingLevel == "high" && report.ExecutionMode == "plan",
            "ReadOnlySessionReport parses FUMO .json history and session settings");
        Check(SessionUsageQuery.QueryHistory(report.History).Session.TotalTokens.Value == 15,
            "FUMO offline usage keeps the recorded token total");

        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            async Task<(int Code, string Out)> Run(params string[] args)
            {
                using var writer = new StringWriter();
                Console.SetOut(writer);
                try { return (await FuFuCode.Cli.Program.Main(args), writer.ToString()); }
                finally { Console.SetOut(oldOut); }
            }

            var usage = await Run("usage", "show", "--project", project, "--app-data", layout.Root, "--json");
            Check(usage.Code == 0, "CLI usage show works for the default FUMO backend");
            using (var usageJson = JsonDocument.Parse(usage.Out))
                Check(usageJson.RootElement.GetProperty("report").GetProperty("session")
                    .GetProperty("totalTokens").GetProperty("value").GetInt64() == 15,
                    "CLI usage show reports the FUMO token total");

            var shown = await Run("sessions", "show", record.Id, "--offline", "--project", project,
                "--app-data", layout.Root, "--json");
            Check(shown.Code == 0, "CLI sessions show defaults to offline and does not take a lease");
            using (var shownJson = JsonDocument.Parse(shown.Out))
                Check(shownJson.RootElement.GetProperty("backend").GetString() == "fumo" &&
                    shownJson.RootElement.GetProperty("model").GetString() == "test-model" &&
                    shownJson.RootElement.GetProperty("summary").GetArrayLength() == 2,
                    "CLI sessions show reports offline FUMO entries and model");

            var markdown = await Run("sessions", "export", record.Id, "--format", "md",
                "--project", project, "--app-data", layout.Root);
            Check(markdown.Code == 0 && markdown.Out.Contains("hello") && markdown.Out.Contains("world"),
                "CLI sessions export writes Markdown text to stdout");

            var exportPath = Path.Combine(layout.Root, "session-export.json");
            var exported = await Run("sessions", "export", record.Id, "--format", "json", "-o", exportPath,
                "--project", project, "--app-data", layout.Root, "--json");
            Check(exported.Code == 0 && File.Exists(exportPath),
                "CLI sessions export writes JSON to a new file");
            using (var exportedJson = JsonDocument.Parse(File.ReadAllText(exportPath)))
                Check(exportedJson.RootElement.GetProperty("messages").GetArrayLength() == 2,
                    "CLI sessions JSON export contains the offline branch messages");

            var parsed = CliOptions.Parse(["--new", "hello"]);
            Check(parsed.NewSession && parsed.Command == "chat",
                "CLI parses --new for a fresh conversation");
            await ExpectAsync<ArgumentException>(() =>
            {
                CliOptions.Parse(["--new", "--session", "abc", "hello"]);
                return Task.CompletedTask;
            });
            Console.WriteLine("PASS CLI rejects --new with --session");
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }

    private static async Task TestAuditRegressionsAsync(string root)
    {
        var work = Path.Combine(root, "tmp", "cli-audit-regressions", Guid.NewGuid().ToString("N"));
        var layout = new AppDataLayout(work);
        var project = Path.Combine(work, "proj");
        Directory.CreateDirectory(project);

        var oldIn = Console.In;
        var oldOut = Console.Out;
        var oldErr = Console.Error;

        async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
        {
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();
            Console.SetIn(TextReader.Null);
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            try
            {
                var code = await FuFuCode.Cli.Program.Main(args);
                return (code, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                Console.SetIn(oldIn);
                Console.SetOut(oldOut);
                Console.SetError(oldErr);
            }
        }

        // 1. CliOptions strict parsing, case-insensitive commands, and `help`
        Check(CliOptions.Parse(["STATUS", "--json"]).Command == "status", "CliOptions normalizes uppercase command");
        Check(CliOptions.Parse(["--max-iterations=3", "--max-turns", "7", "hi"]).MaxIterations == 7, "CliOptions parses positive max-iterations");
        Check(CliOptions.Parse(["--", "-x"]) is { Command: "chat", LiteralArguments: true } dash &&
              dash.Arguments.SequenceEqual(["-x"]), "CliOptions preserves dashed prompt after '--'");
        foreach (var badArgs in new[]
        {
            new[] { "--max-iterations", "0", "hi" },
            new[] { "--max-iterations=-2", "hi" },
            new[] { "--max-iterations", "abc", "hi" },
            new[] { "--permission-mode", "bogus", "hi" },
            new[] { "--plan", "--permission-mode", "full", "hi" },
            new[] { "-c", "--session", "s1", "hi" },
            new[] { "-x" },
            new[] { "hello", "--bogus" },
            new[] { "chat", "-x" },
            new[] { "--detach" },
            new[] { "--detach", "status" },
            new[] { "help", "unknown-topic" },
            new[] { "open", "a", "b" },
            new[] { "changes", "diff" },
            new[] { "extensions", "status", "extra" },
            new[] { "runtime", "status", "node", "extra" },
            new[] { "host", "log", "--lines", "bad", "--app-data", work },
            new[] { "host", "autostart", "status", "--exe", "C:\\foo.exe", "--app-data", work },
            new[] { "browser-relay", "serve", "--port", "abc", "--app-data", work },
            new[] { "browser-relay", "serve", "--port", "70000", "--app-data", work },
            new[] { "browser-relay", "serve", "--bind", "not-an-ip", "--app-data", work },
            new[] { "browser-relay", "devices", "revoke", "d1", "extra", "--app-data", work },
            new[] { "browser-relay", "native-host", "--bogus", "--app-data", work },
            new[] { "graph", "bogus-cmd", "--project", project, "--app-data", work },
            new[] { "graph", "trust", "bogus", "--project", project, "--app-data", work },
            new[] { "graph", "reference", "999", "r1", "--project", project, "--app-data", work },
        })
        {
            var res = await RunAsync(badArgs);
            Check(res.Code == 2 && string.IsNullOrEmpty(res.Out) && res.Err.Length > 0,
                $"CLI rejects invalid invocation '{string.Join(' ', badArgs)}' with exit 2 on stderr");
        }

        var portErr = await RunAsync("browser-relay", "serve", "--port", "abc", "--app-data", work);
        Check(portErr.Err.Contains("端口号", StringComparison.Ordinal), "browser-relay serve --port bad-int reports port error without shifting args");

        CliBrowserRelayCommands.ValidateNativeHostArgs([
            "native-host", "chrome-extension://lpcjnbacienfhnhbkbnjhhnglhedofgm/", "--parent-window=0"
        ]);
        Console.WriteLine("PASS browser-relay native-host accepts Chrome/Edge caller origin and --parent-window arguments");

        var diffMissing = await RunAsync("changes", "diff", "--project", project, "--app-data", work);
        Check(diffMissing.Code == 2 && diffMissing.Err.Contains("changes diff", StringComparison.Ordinal),
            "changes diff without path reports diff usage instead of list usage");

        var helpMain = await RunAsync("help", "host");
        Check(helpMain.Code == 0 && helpMain.Out.Contains("FumoHost daemon commands", StringComparison.Ordinal),
            "fufucode help host exits 0 with host usage without starting a chat session");

        // Ensure invalid graph commands left desktop.db/graph.db clean (no project or graph.db created).
        Check(!File.Exists(layout.DatabasePath) &&
              Directory.GetFiles(work, "graph.db", SearchOption.AllDirectories).Length == 0,
            "Invalid graph commands validate before creating project or graph storage");

        // 2. Settings: allow-command-timeout-override, bare selectedModel, endpoint round-trip
        var epSet = await RunAsync("settings", "SET", "ENDPOINT",
            """{"providerName":"Magpie","baseUrl":"http://127.0.0.1:3425/v1","modelId":"deepseek-chat","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","models":["deepseek-chat","gpt-5"],"api":null,"effectiveApi":"openai-completions","availableModels":["deepseek-chat","gpt-5"]}""",
            "--app-data", work, "--json");
        Check(epSet.Code == 0, "settings set ENDPOINT accepts round-tripped endpoint JSON with models and computed fields");

        var modelSet = await RunAsync("settings", "set", "SELECTEDMODEL", "deepseek-chat", "--app-data", work, "--json");
        Check(modelSet.Code == 0, "settings set selectedModel accepts bare model IDs without slash");
        var modelBad = await RunAsync("settings", "set", "selectedModel", "   ", "--app-data", work);
        Check(modelBad.Code == 2, "settings set selectedModel rejects whitespace-only values");

        var settingsAll = await RunAsync("settings", "get", "--app-data", work, "--json");
        Check(settingsAll.Code == 0, "settings get exits 0");
        using (var settingsDoc = JsonDocument.Parse(settingsAll.Out))
        {
            var rootElem = settingsDoc.RootElement;
            Check(rootElem.TryGetProperty("fumo.allow-command-timeout-override", out _),
                "settings get includes fumo.allow-command-timeout-override");
            Check(rootElem.GetProperty("selectedModel").GetString() == "deepseek-chat",
                "settings get reflects saved bare selectedModel");
            Check(rootElem.GetProperty("endpoint").GetProperty("models").GetArrayLength() == 2,
                "settings endpoint round-trip preserves models array");
        }

        // 3. Empty sessions import-claude JSON consistency & host log --json with open writer lock
        var emptyClaude = Path.Combine(work, "empty-claude");
        Directory.CreateDirectory(emptyClaude);
        var importEmpty = await RunAsync("sessions", "import-claude", "--from", emptyClaude, "--project", project, "--app-data", work, "--json");
        Check(importEmpty.Code == 0, "sessions import-claude empty exits 0");
        using (var impDoc = JsonDocument.Parse(importEmpty.Out))
            Check(impDoc.RootElement.TryGetProperty("imported", out var impProp) && impProp.GetInt32() == 0 &&
                  impDoc.RootElement.TryGetProperty("skipped", out _) &&
                  impDoc.RootElement.TryGetProperty("failed", out _) &&
                  impDoc.RootElement.GetProperty("entries").GetArrayLength() == 0,
                "sessions import-claude empty --json matches populated schema");

        var hostLogDir = HostEndpointFile.DirectoryOf(layout);
        Directory.CreateDirectory(hostLogDir);
        var hostLogPath = Path.Combine(hostLogDir, "host.log");
        using (var lockedWriter = new StreamWriter(new FileStream(hostLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)))
        {
            await lockedWriter.WriteLineAsync("line1");
            await lockedWriter.WriteLineAsync("line2");
            await lockedWriter.WriteLineAsync("line3");
            await lockedWriter.FlushAsync();
            var logRes = await RunAsync("host", "log", "--lines", "2", "--app-data", work, "--json");
            Check(logRes.Code == 0, "host log --json succeeds while host.log has active shared writer");
            using var logDoc = JsonDocument.Parse(logRes.Out);
            var logLines = logDoc.RootElement.GetProperty("lines").EnumerateArray().Select(e => e.GetString()).ToArray();
            Check(logLines.SequenceEqual(["line2", "line3"]), "host log --lines 2 --json returns trailing 2 lines");
        }

        // 4. Child source_id workspace sessions + changes list --scope session with write_file/edit_file + files[]
        var metadata = new DesktopMetadataStore(layout);
        var rootProj = metadata.GetOrCreateProject(project);
        var childWorkspace = Path.Combine(work, "child-ws");
        Directory.CreateDirectory(childWorkspace);
        var childProj = metadata.GetOrCreateProject(childWorkspace);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = layout.DatabasePath, Pooling = false }.ToString()))
        {
            db.Open();
            using var bindCmd = db.CreateCommand();
            bindCmd.CommandText = "UPDATE projects SET source_id=$s WHERE id=$c";
            bindCmd.Parameters.AddWithValue("$s", rootProj.Id);
            bindCmd.Parameters.AddWithValue("$c", childProj.Id);
            bindCmd.ExecuteNonQuery();
        }
        var childSess = metadata.CreateSession(childProj, "child-chat", BackendId.NativeCSharp);
        var childFile = NativeSessionFactory.SessionFilePath(layout, childProj.Id, childSess.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(childFile)!);

        File.WriteAllText(Path.Combine(project, "a.cs"), "a\n");
        File.WriteAllText(Path.Combine(project, "b.cs"), "b\n");
        File.WriteAllText(Path.Combine(project, "c.cs"), "c\n");
        var fumoMsgs = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "edit files"),
            new(PureAgentRole.Assistant, "", ToolCalls:
            [
                new PureToolCall("tc1", "write_file", """{"path":"a.cs","content":"a"}"""),
                new PureToolCall("tc2", "edit_file", """{"files":[{"path":"b.cs","old_string":"b","new_string":"b2"},{"path":"c.cs","old_string":"c","new_string":"c2"}]}"""),
                new PureToolCall("tc3", "write_file", """{"path":"fail.cs","content":"x"}""")
            ], Usage: new PureUsage(10, 5, 15)),
            new(PureAgentRole.Tool, "ok", ToolCallId: "tc1") { ToolIsError = false },
            new(PureAgentRole.Tool, "ok", ToolCallId: "tc2") { ToolIsError = false },
            new(PureAgentRole.Tool, "err", ToolCallId: "tc3") { ToolIsError = true },
        };
        var childJournal = new KernelEventLog();
        childJournal.Bind(childFile);
        foreach (var m in fumoMsgs) childJournal.Append(new("message", Message: m));
        metadata.UpdateSessionFile(childSess.Id, childFile);

        var childShow = await RunAsync("sessions", "show", childSess.Id, "--offline", "--project", project, "--app-data", work, "--json");
        Check(childShow.Code == 0, "sessions show --offline accepts child source_id session from parent project");
        var childUsage = await RunAsync("usage", "show", "--session", childSess.Id, "--project", project, "--app-data", work, "--json");
        Check(childUsage.Code == 0, "usage show accepts child source_id session from parent project");

        var unrelated = Path.Combine(work, "other-proj");
        Directory.CreateDirectory(unrelated);
        var unrelatedShow = await RunAsync("sessions", "show", childSess.Id, "--offline", "--project", unrelated, "--app-data", work);
        Check(unrelatedShow.Code == 3, "sessions show still rejects unrelated project");

        var changesSess = await RunAsync("CHANGES", "LIST", "--SCOPE", "SESSION", "--session", childSess.Id, "--project", project, "--app-data", work, "--json");
        Check(changesSess.Code == 0, "CHANGES LIST --SCOPE SESSION exits 0");
        using (var chDoc = JsonDocument.Parse(changesSess.Out))
        {
            var changedPaths = chDoc.RootElement.GetProperty("report").GetProperty("files")
                .EnumerateArray().Select(f => f.GetProperty("path").GetString()).Order(StringComparer.Ordinal).ToArray();
            Check(changedPaths.SequenceEqual(["a.cs", "b.cs", "c.cs"]),
                "changes list --scope session matches write_file/edit_file including batch files[] and skips errors");
        }

        var childDel = await RunAsync("sessions", "delete", childSess.Id, "--project", project, "--app-data", work, "--json");
        Check(childDel.Code == 0 && !File.Exists(childFile),
            "sessions delete succeeds for child source_id session from parent project");

        // 5. ask_user approvals & CliChatRunner
        var askPayload = new
        {
            title = "选择方案",
            questions = new[]
            {
                new
                {
                    id = "mode",
                    header = "模式",
                    question = "选择执行模式？",
                    multiSelect = false,
                    allowCustom = true,
                    options = new[]
                    {
                        new { label = "Alpha", description = "first", recommended = true },
                        new { label = "Beta", description = "second", recommended = false }
                    }
                }
            }
        };
        var askGrant = new StubApprovals(new[]
        {
            new ExtensionUiRequest(Guid.NewGuid(), "gen123:d1", "ask_user", JsonSerializer.SerializeToElement(askPayload),
                DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
        });
        using (var approveOut = new StringWriter())
            await CliApprovalCommands.ExecuteAsync(askGrant, ["ACCEPT", "d1", "1"], true, approveOut);
        using (var ansDoc = JsonDocument.Parse(askGrant.Responses.Single().Value!))
            Check(!ansDoc.RootElement.GetProperty("cancelled").GetBoolean() &&
                  ansDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString() == "Alpha",
                "CliApprovalCommands supports ask_user option resolution, short suffix id, and case-insensitive verb");

        var runnerChat = new StubAskUserChatSession(askPayload);
        using (var runnerOut = new StringWriter())
        using (var runnerDiag = new StringWriter())
        using (var runnerIn = new StringReader("2\n"))
        {
            var res = await CliChatRunner.RunAsync(runnerChat, runnerChat, "ask", false, runnerOut, runnerIn,
                CancellationToken.None, runnerDiag, autoApprove: false);
            Check(res.Outcome == SessionOutcome.Completed && res.Error is null,
                $"CliChatRunner completes interactive ask_user turn cleanly (outcome={res.Outcome}, error={res.Error})");
            using var respDoc = JsonDocument.Parse(runnerChat.LastResponse!.Value!);
            Check(respDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString() == "Beta",
                "CliChatRunner maps ask_user option index reply to structured answer JSON");
        }

        var jsonAskChat = new StubAskUserChatSession(askPayload);
        using (var runnerOut = new StringWriter())
        using (var runnerDiag = new StringWriter())
        using (var runnerIn = new StringReader("""{"id":"dlg1","value":"1"}""" + "\n"))
        {
            var res = await CliChatRunner.RunAsync(jsonAskChat, jsonAskChat, "ask", true, runnerOut, runnerIn,
                CancellationToken.None, runnerDiag, autoApprove: false);
            Check(res.Outcome == SessionOutcome.Completed && res.Error is null,
                $"CliChatRunner completes JSON ask_user turn cleanly (outcome={res.Outcome}, error={res.Error})");
            using var respDoc = JsonDocument.Parse(jsonAskChat.LastResponse!.Value!);
            Check(respDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString() == "Alpha",
                "CliChatRunner --json accepts ask_user JSON reply cleanly");
        }

        var autoChat = new StubAskUserChatSession(askPayload);
        using (var runnerOut = new StringWriter())
        using (var runnerDiag = new StringWriter())
        using (var runnerIn = new StringReader(""))
        {
            var res = await CliChatRunner.RunAsync(autoChat, autoChat, "ask", true, runnerOut, runnerIn,
                CancellationToken.None, runnerDiag, autoApprove: true);
            Check(res.Outcome == SessionOutcome.Failed &&
                  autoChat.LastResponse?.Kind == PiExtensionUiResponseKind.Cancelled,
                "CliChatRunner --yes cancels ask_user instead of forging Confirm(true)");
        }

        // 6. CliUiCommands versioned app/current.txt payload resolution
        var versionedRoot = Path.Combine(work, "ui-install");
        var appRoot = Path.Combine(versionedRoot, "app");
        var payloadDir = Path.Combine(appRoot, "versions", "2.0.0");
        Directory.CreateDirectory(payloadDir);
        File.WriteAllText(Path.Combine(payloadDir, "FuFuCode.App.dll"), "");
        File.WriteAllText(Path.Combine(appRoot, "current.txt"), "versions/2.0.0/FuFuCode.App.dll\n");
        var resolvedAppDir = CliUiCommands.ResolveVersionedAppDirectory(appRoot);
        Check(string.Equals(resolvedAppDir, Path.GetFullPath(payloadDir), StringComparison.OrdinalIgnoreCase),
            "CliUiCommands resolves current.txt versioned App payload directory");
    }

    private sealed class StubAskUserChatSession(object payload) : IChatSession, IExtensionUiSession
    {
        private readonly ExtensionUiRequest _request = new(
            Guid.NewGuid(), "dlg1", "ask_user", JsonSerializer.SerializeToElement(payload),
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        private readonly List<ExtensionUiRequest> _pending = [];

        public PiExtensionUiResponse? LastResponse { get; private set; }
        public SessionConnection Connection => SessionConnection.Connected;
        public SessionActivity Activity => SessionActivity.Idle;
        public SessionOutcome? LastOutcome => SessionOutcome.Completed;
        public string? CurrentModel => "stub-model";
        public bool CanSend => true;
        public bool CanStop => false;
        public int QueuedCount => 0;
        public event EventHandler<SessionEvent>? Event;
        public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests => _pending;
        public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Verified;
        public string? ApprovalDiagnostic => null;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed;
        public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
        public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }

        public Task SendAsync(string text, CancellationToken cancellationToken = default)
        {
            _pending.Add(_request);
            ExtensionUiRequestReceived?.Invoke(_request);
            return Task.CompletedTask;
        }

        public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
            CancellationToken cancellationToken = default)
        {
            LastResponse = response;
            _pending.Remove(request);
            ExtensionUiRequestClosed?.Invoke(request);
            Event?.Invoke(this, new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class GateReader : TextReader
    {
        private readonly ManualResetEventSlim _release = new(false);
        public override string? ReadLine() { _release.Wait(); return null; }
        public void Release() => _release.Set();
        protected override void Dispose(bool disposing) { if (disposing) Release(); base.Dispose(disposing); }
    }

    /// <summary>One pending confirm "r1" with the given payload, or custom requests; records every reply.</summary>
    private sealed class StubApprovals : IExtensionUiSession
    {
        private readonly ExtensionUiRequest[] _pending;
        public StubApprovals(object payload) =>
            _pending = [new(Guid.NewGuid(), "r1", "confirm", JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))];
        public StubApprovals(ExtensionUiRequest[] pending) => _pending = pending;
        public List<PiExtensionUiResponse> Responses { get; } = [];
        public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests => _pending;
        public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Verified;
        public string? ApprovalDiagnostic => null;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived { add { } remove { } }
        public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed { add { } remove { } }
        public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
        public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }

        public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
            CancellationToken cancellationToken = default)
        {
            Responses.Add(response);
            return Task.CompletedTask;
        }
    }
}
