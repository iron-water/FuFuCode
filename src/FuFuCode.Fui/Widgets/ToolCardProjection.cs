using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.App.Abstractions;

namespace FuFuCode.Fui;

internal enum ToolCardKind
{
    Read,
    Write,
    Edit,
    List,
    Grep,
    Glob,
    Command,
    Plan,
    AskUser,
    Team,
    MemberReport,
    BackgroundCommand,
    Extension,
    WebSearch,
    Fetch,
    Unknown
}

/// <summary>The facts FUI actually received for one tool call. No display-only facts are inferred here.</summary>
internal sealed record ToolCallSnapshot(
    string Name,
    string ArgumentsJson,
    ToolCallStatus? Status = null,
    string? StatusText = null,
    string? Output = null,
    bool IsErrorOutput = false,
    long? DurationMs = null);

internal sealed record ToolCardText(string Text, Ink Ink = Ink.Tool, string? Language = null);

internal sealed record ToolCardSection(
    string Title,
    IReadOnlyList<ToolCardText> Lines,
    bool Markdown = false,
    bool Truncated = false);

internal readonly record struct ToolRunItemSummary(
    ToolCardKind Kind,
    string Verb,
    ToolCallStatus? Status,
    bool IsError);

internal sealed record ToolCardView(
    ToolCardKind Kind,
    string ToolName,
    string Verb,
    string? Target,
    ToolCallStatus? Status,
    string StatusLabel,
    string? StatusText,
    IReadOnlyList<string> Stats,
    IReadOnlyList<ToolCardSection> Sections,
    bool IsError);

/// <summary>Tool-name to semantic-card mapping. Unknown names remain first-class fallback cards.</summary>
internal static class ToolCardRegistry
{
    private static readonly IReadOnlyDictionary<string, ToolCardKind> Exact =
        new Dictionary<string, ToolCardKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["read"] = ToolCardKind.Read,
            ["read_file"] = ToolCardKind.Read,
            ["readfile"] = ToolCardKind.Read,
            ["read_text_file"] = ToolCardKind.Read,
            ["open_file"] = ToolCardKind.Read,

            ["write"] = ToolCardKind.Write,
            ["write_file"] = ToolCardKind.Write,
            ["writefile"] = ToolCardKind.Write,
            ["create_file"] = ToolCardKind.Write,
            ["createfile"] = ToolCardKind.Write,

            ["edit"] = ToolCardKind.Edit,
            ["edit_file"] = ToolCardKind.Edit,
            ["editfile"] = ToolCardKind.Edit,
            ["apply_patch"] = ToolCardKind.Edit,
            ["replace_in_file"] = ToolCardKind.Edit,
            ["str_replace"] = ToolCardKind.Edit,
            ["str_replace_editor"] = ToolCardKind.Edit,
            ["multiedit"] = ToolCardKind.Edit,

            ["list"] = ToolCardKind.List,
            ["list_dir"] = ToolCardKind.List,
            ["ls"] = ToolCardKind.List,
            ["list_directory"] = ToolCardKind.List,

            ["grep"] = ToolCardKind.Grep,
            ["grep_search"] = ToolCardKind.Grep,
            ["search_files"] = ToolCardKind.Grep,
            ["search_content"] = ToolCardKind.Grep,
            ["find"] = ToolCardKind.Grep,

            ["glob"] = ToolCardKind.Glob,
            ["glob_files"] = ToolCardKind.Glob,
            ["find_files"] = ToolCardKind.Glob,

            ["run_command"] = ToolCardKind.Command,
            ["bash"] = ToolCardKind.Command,
            ["shell"] = ToolCardKind.Command,
            ["exec"] = ToolCardKind.Command,
            ["command"] = ToolCardKind.Command,
            ["run_shell_command"] = ToolCardKind.Command,
            ["terminal"] = ToolCardKind.Command,

            ["update_plan"] = ToolCardKind.Plan,
            ["todo_write"] = ToolCardKind.Plan,
            ["todo"] = ToolCardKind.Plan,
            ["plan"] = ToolCardKind.Plan,

            ["ask_user"] = ToolCardKind.AskUser,
            ["ask_user_question"] = ToolCardKind.AskUser,
            ["request_user_input"] = ToolCardKind.AskUser,

            ["team"] = ToolCardKind.Team,
            ["msg"] = ToolCardKind.Team,
            ["board"] = ToolCardKind.Team,
            [BackgroundCommandNotificationParser.MemberReportToolName] = ToolCardKind.MemberReport,
            [BackgroundCommandNotificationParser.ExternalDataToolName] = ToolCardKind.MemberReport,
            [BackgroundCommandNotificationParser.HostNoticeToolName] = ToolCardKind.MemberReport,
            [BackgroundCommandNotificationParser.OperatorInstructionToolName] = ToolCardKind.MemberReport,
            ["background_command_completed"] = ToolCardKind.BackgroundCommand,

            ["web_search"] = ToolCardKind.WebSearch,
            ["websearch"] = ToolCardKind.WebSearch,
            ["search_web"] = ToolCardKind.WebSearch,
            ["browser_search"] = ToolCardKind.WebSearch,
            ["web_search_preview"] = ToolCardKind.WebSearch,

            ["fetch"] = ToolCardKind.Fetch,
            ["fetch_url"] = ToolCardKind.Fetch,
            ["read_url"] = ToolCardKind.Fetch,
            ["http_get"] = ToolCardKind.Fetch,
            ["browser_open"] = ToolCardKind.Fetch,
            ["browse_url"] = ToolCardKind.Fetch
        };

    internal static ToolCardKind Classify(string? toolName)
    {
        var name = TerminalText.SingleLine(toolName ?? "").Trim();
        if (name.Length == 0) return ToolCardKind.Unknown;
        if (Exact.TryGetValue(name, out var kind)) return kind;

        var normalized = name.ToLowerInvariant();
        return normalized.StartsWith("mcp__", StringComparison.Ordinal) ||
               normalized.StartsWith("mcp.", StringComparison.Ordinal) ||
               normalized.StartsWith("mcp_", StringComparison.Ordinal) ||
               normalized.StartsWith("plugin__", StringComparison.Ordinal) ||
               normalized.StartsWith("plugin.", StringComparison.Ordinal) ||
               normalized.StartsWith("plugin_", StringComparison.Ordinal)
            ? ToolCardKind.Extension
            : ToolCardKind.Unknown;
    }
}

/// <summary>
/// Pure projection from received tool facts to a bounded semantic card. It performs no I/O,
/// no tool dispatch, no transcript writes and no timing estimates.
/// </summary>
internal static class ToolCallProjection
{
    private const int ArgumentLineLimit = 72;
    private const int ArgumentCharLimit = 8 * 1024;
    private const int OutputLineLimit = 140;
    private const int OutputCharLimit = 20 * 1024;

    /// <summary>
    /// 供折叠工具组摘要使用的零 JSON 解析、零输出清洗极简分类，
    /// 避免高频动画帧反复全量投影历史工具造成 CPU 飙升与 GC 抖动。
    /// </summary>
    internal static ToolRunItemSummary SummarizeForRun(ToolCallSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var name = SafeSingle(snapshot.Name, "工具");
        var kind = ToolCardRegistry.Classify(name);
        return new(
            kind,
            Verb(kind, name),
            snapshot.Status,
            snapshot.Status == ToolCallStatus.Failed || snapshot.IsErrorOutput);
    }

    internal static ToolRunItemSummary SummarizeLegacyForRun(string text)
    {
        var newline = text.IndexOf('\n');
        var firstRaw = newline < 0 ? text : text[..newline];
        var first = TerminalText.Clean(firstRaw).Trim();
        if (first.Length == 0)
            return new(ToolCardKind.Unknown, "工具", null, false);

        var split = first.IndexOf(' ');
        var name = split < 0 ? first : first[..split];
        var rest = split < 0 ? "" : first[(split + 1)..].Trim();
        ToolCallStatus? status = null;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close > 1)
            {
                status = rest[1..close].Trim() switch
                {
                    "执行中" => ToolCallStatus.Running,
                    "完成" => ToolCallStatus.Completed,
                    "失败" => ToolCallStatus.Failed,
                    "已取消" => ToolCallStatus.Cancelled,
                    "待执行" => ToolCallStatus.Pending,
                    _ => null
                };
            }
        }

        var safeName = SafeSingle(name, "工具");
        var kind = ToolCardRegistry.Classify(safeName);
        return new(kind, Verb(kind, safeName), status, status == ToolCallStatus.Failed);
    }

    internal static ToolCardView Project(ToolCallSnapshot snapshot, bool includeSections = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var name = SafeSingle(snapshot.Name, "工具");
        var kind = ToolCardRegistry.Classify(name);
        var args = TerminalText.Clean(snapshot.ArgumentsJson ?? "");
        var output = snapshot.Output is null ? null : TerminalText.Clean(snapshot.Output);
        var statusText = string.IsNullOrWhiteSpace(snapshot.StatusText)
            ? null
            : TerminalText.Clean(snapshot.StatusText).Trim();
        using var json = ParseJson(args);
        // 工具参数必须是 JSON 对象。历史里存在参数为 null（或其它非对象根）的调用，
        // 这类根节点不能按对象访问——JsonElement.TryGetProperty 在非对象元素上会抛
        // InvalidOperationException，而不是返回 false，一旦崩溃会连带整个会话无法恢复。
        var root = json?.RootElement is { ValueKind: JsonValueKind.Object } parsedArgs ? parsedArgs : (JsonElement?)null;

        var plan = kind == ToolCardKind.Plan ? ReadPlan(root, output) : PlanFacts.Empty;
        var command = kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand ? ReadCommand(output) : CommandFacts.Empty;
        var list = kind == ToolCardKind.List ? ReadList(output) : ListFacts.Empty;
        var grep = kind == ToolCardKind.Grep ? ReadGrep(output) : GrepFacts.Empty;
        var glob = kind == ToolCardKind.Glob ? ReadGlob(output) : GlobFacts.Empty;

        var target = ReadTarget(kind, root, output, plan, command);
        var stats = ReadStats(snapshot, kind, root, output, plan, command, list, grep, glob);
        IReadOnlyList<ToolCardSection> sections;
        if (includeSections)
        {
            var listSections = new List<ToolCardSection>();
            if (statusText is not null && !ContainsStatus(output, statusText))
                listSections.Add(Bound("状态", statusText, maxLines: 12, maxChars: 2 * 1024));

            AddArgumentSections(listSections, kind, root, args, plan);
            AddResultSections(listSections, kind, snapshot.Status, root, output, plan, command, list, grep, glob);
            sections = listSections;
        }
        else
        {
            sections = [];
        }

        return new(
            kind,
            name,
            Verb(kind, name),
            target,
            snapshot.Status,
            StatusLabel(snapshot.Status),
            statusText,
            stats,
            sections,
            snapshot.Status == ToolCallStatus.Failed || snapshot.IsErrorOutput);
    }

    internal static ToolCardView ProjectLegacy(string text, bool includeSections = true)
    {
        var clean = TerminalText.Clean(text);
        var newline = clean.IndexOf('\n');
        var first = (newline < 0 ? clean : clean[..newline]).Trim();
        var body = newline < 0 ? "" : clean[(newline + 1)..];
        if (first.Length == 0) return Project(new ToolCallSnapshot("工具", "", Output: body), includeSections);

        var split = first.IndexOf(' ');
        var name = split < 0 ? first : first[..split];
        var rest = split < 0 ? "" : first[(split + 1)..].Trim();
        ToolCallStatus? status = null;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close > 1)
            {
                status = rest[1..close].Trim() switch
                {
                    "执行中" => ToolCallStatus.Running,
                    "完成" => ToolCallStatus.Completed,
                    "失败" => ToolCallStatus.Failed,
                    "已取消" => ToolCallStatus.Cancelled,
                    "待执行" => ToolCallStatus.Pending,
                    _ => null
                };
                rest = rest[(close + 1)..].Trim();
            }
        }

        return Project(new ToolCallSnapshot(name, rest, status, Output: body,
            IsErrorOutput: status == ToolCallStatus.Failed), includeSections);
    }

    private static void AddArgumentSections(List<ToolCardSection> sections, ToolCardKind kind,
        JsonElement? root, string args, PlanFacts plan)
    {
        root = TryObject(root, out var objectRoot) ? objectRoot : null;
        if (kind == ToolCardKind.AskUser)
        {
            if (root is { } r && r.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array)
            {
                var qLines = new List<ToolCardText>();
                var idx = 1;
                foreach (var q in qs.EnumerateArray())
                {
                    if (q.ValueKind != JsonValueKind.Object) continue;
                    var qText = StringArg(q, "question");
                    var header = StringArg(q, "header");
                    if (string.IsNullOrWhiteSpace(qText)) continue;
                    var prefix = string.IsNullOrWhiteSpace(header) ? $"Q{idx}. " : $"Q{idx} [{header}] ";
                    qLines.Add(new ToolCardText(prefix + TerminalText.SingleLine(qText), Ink.ToolTarget));
                    idx++;
                }
                if (qLines.Count > 0)
                    sections.Add(new("提问", qLines));
                return;
            }
            AddRawArguments(sections, args, root);
            return;
        }

        if (kind == ToolCardKind.Plan)
        {
            if (plan.HasItems)
            {
                sections.Add(new("计划", plan.Items.Select(item => new ToolCardText(
                    $"{item.Glyph} {item.Number}. {item.Title} · {item.StateLabel}",
                    PlanInk(item.State))).ToArray()));
                if (!string.IsNullOrWhiteSpace(plan.Notes))
                    sections.Add(Bound("备注", plan.Notes, maxLines: 20, maxChars: 4 * 1024));
            }
            else
            {
                AddRawArguments(sections, args, root);
            }
            return;
        }

        if (root is not { } value)
        {
            AddRawArguments(sections, args, root: null);
            return;
        }

        switch (kind)
        {
            case ToolCardKind.Read:
            {
                if (TryReadBatchPathItems(value, out var readItems, "files", "paths") && readItems.Count > 1)
                {
                    var parameters = new List<ToolCardText>();
                    AddFact(parameters, "files", $"{readItems.Count} 个文件");
                    AddBatchPathList(parameters, readItems);
                    AddNumberFact(parameters, "offset", value, "offset");
                    AddNumberFact(parameters, "limit", value, "limit");
                    AddTextSection(sections, "参数", parameters);
                }
                else
                {
                    AddRawArguments(sections, args, value);
                }
                break;
            }
            case ToolCardKind.List:
            {
                if (TryReadBatchPathItems(value, out var listItems, "paths", "files") && listItems.Count > 1)
                {
                    var parameters = new List<ToolCardText>();
                    AddFact(parameters, "paths", $"{listItems.Count} 个目录");
                    AddBatchPathList(parameters, listItems);
                    AddNumberFact(parameters, "offset", value, "offset");
                    AddNumberFact(parameters, "limit", value, "limit");
                    AddTextSection(sections, "参数", parameters);
                }
                else
                {
                    AddRawArguments(sections, args, value);
                }
                break;
            }
            case ToolCardKind.Write:
            {
                var parameters = new List<ToolCardText>();
                if (TryReadWriteBatchFiles(value, out var writeFiles) && writeFiles.Count > 0)
                {
                    if (writeFiles.Count == 1)
                    {
                        AddFact(parameters, "path", writeFiles[0].Path);
                        if (writeFiles[0].Content is { } singleContent)
                            AddFact(parameters, "content", $"{LineCount(singleContent)} 行 / {singleContent.Length} 字符");
                        if (writeFiles[0].Append)
                            AddFact(parameters, "append", "true");
                        AddTextSection(sections, "参数", parameters);
                        if (writeFiles[0].Content is { Length: > 0 } singleWriteBody)
                            sections.Add(Bound("写入内容", singleWriteBody, LanguageForPath(writeFiles[0].Path),
                                maxLines: ArgumentLineLimit, maxChars: ArgumentCharLimit));
                    }
                    else
                    {
                        var totalLines = writeFiles.Sum(f => f.Content is { } c ? LineCount(c) : 0);
                        AddFact(parameters, "files", $"{writeFiles.Count} 个文件（共 {totalLines} 行）");
                        for (var i = 0; i < writeFiles.Count && i < 12; i++)
                        {
                            var f = writeFiles[i];
                            var detail = f.Content is { } c ? $"{LineCount(c)} 行" : "空";
                            if (f.Append) detail += " · 追加";
                            parameters.Add(new($"- {SafeSingle(f.Path, "文件")} ({detail})", Ink.ToolPath));
                        }
                        if (writeFiles.Count > 12)
                            parameters.Add(new($"… 其余 {writeFiles.Count - 12} 个文件", Ink.Quiet));
                        AddTextSection(sections, "参数", parameters);
                    }
                    break;
                }
                AddFact(parameters, "path", StringArg(value, "path", "file_path", "file"));
                var content = StringArg(value, "content", "text");
                if (content is not null)
                    AddFact(parameters, "content", $"{LineCount(content)} 行 / {content.Length} 字符");
                AddBoolFact(parameters, "append", value, "append");
                AddBoolFact(parameters, "replace", value, "replace");
                AddTextSection(sections, "参数", parameters);
                if (!string.IsNullOrEmpty(content))
                    sections.Add(Bound("写入内容", content, LanguageForPath(PathArg(value)),
                        maxLines: ArgumentLineLimit, maxChars: ArgumentCharLimit));
                break;
            }
            case ToolCardKind.Edit:
            {
                var parameters = new List<ToolCardText>();
                if (TryReadEditBatchFiles(value, out var editFiles) && editFiles.Count > 0)
                {
                    var totalOps = editFiles.Sum(f => f.EditCount);
                    AddFact(parameters, "files", $"{editFiles.Count} 个文件（共 {totalOps} 处编辑）");
                    for (var i = 0; i < editFiles.Count && i < 12; i++)
                    {
                        var f = editFiles[i];
                        var suffix = f.EditCount > 1 ? $" ({f.EditCount} 处)" : "";
                        parameters.Add(new($"- {SafeSingle(f.Path, "文件")}{suffix}", Ink.ToolPath));
                    }
                    if (editFiles.Count > 12)
                        parameters.Add(new($"… 其余 {editFiles.Count - 12} 个文件", Ink.Quiet));
                    AddTextSection(sections, "参数", parameters);
                    var batchPreview = EditArgumentPreview(value);
                    if (batchPreview.Length > 0)
                        sections.Add(Bound("改动参数", batchPreview, "diff",
                            maxLines: ArgumentLineLimit, maxChars: ArgumentCharLimit));
                    break;
                }
                AddFact(parameters, "path", PathArg(value));
                if (TryArrayLength(value, "edits", out var editCount))
                    AddFact(parameters, "edits", $"{editCount} 条");
                AddBoolFact(parameters, "replace_all", value, "replace_all");
                AddTextSection(sections, "参数", parameters);
                var preview = EditArgumentPreview(value);
                if (preview.Length > 0)
                    sections.Add(Bound("改动参数", preview, "diff",
                        maxLines: ArgumentLineLimit, maxChars: ArgumentCharLimit));
                break;
            }
            case ToolCardKind.Command:
            case ToolCardKind.BackgroundCommand:
            {
                var parameters = new List<ToolCardText>();
                AddFact(parameters, "mode", StringArg(value, "mode"));
                AddFact(parameters, "cwd", StringArg(value, "cwd", "working_directory", "workdir"));
                AddFact(parameters, "shell", StringArg(value, "shell"));
                if (value.TryGetProperty("timeout_seconds", out var to) && to.ValueKind == JsonValueKind.Number &&
                    to.TryGetInt64(out var secs))
                    AddFact(parameters, "timeout", $"{secs.ToString(CultureInfo.InvariantCulture)}s");
                AddTextSection(sections, "参数", parameters);
                var command = StringArg(value, "command", "cmd", "script");
                if (!string.IsNullOrEmpty(command))
                    sections.Add(Bound("命令", command, LanguageForShell(StringArg(value, "shell")),
                        maxLines: ArgumentLineLimit, maxChars: ArgumentCharLimit));
                else
                    AddRawArguments(sections, args, value);
                break;
            }
            case ToolCardKind.MemberReport:
            {
                var meta = new List<ToolCardText>();
                AddFact(meta, "来自", StringArg(value, "from"));
                AddFact(meta, "消息", StringArg(value, "id"));
                AddFact(meta, "回复", StringArg(value, "inReplyTo"));
                if (value.TryGetProperty("refs", out var refsElem) && refsElem.ValueKind == JsonValueKind.Array)
                {
                    var refs = new List<string>();
                    foreach (var item in refsElem.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } r)
                            refs.Add(r);
                    if (refs.Count > 0) AddFact(meta, "引用", string.Join(", ", refs));
                }
                AddTextSection(sections, "来源", meta);
                break;
            }
            default:
                AddRawArguments(sections, args, value);
                break;
        }
    }

    private static void AddResultSections(List<ToolCardSection> sections, ToolCardKind kind,
        ToolCallStatus? status, JsonElement? root, string? output, PlanFacts plan, CommandFacts command,
        ListFacts list, GrepFacts grep, GlobFacts glob)
    {
        if (output is null) return;
        if (kind == ToolCardKind.Plan && plan.HasItems) return;

        if (kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand && command.Structured)
        {
            if (!string.IsNullOrWhiteSpace(command.Prefix))
                sections.Add(Bound("状态", command.Prefix, maxLines: 16, maxChars: 3 * 1024));
            if (command.ExitLabel is not null)
                sections.Add(TextSection("ExitCode", [new(command.ExitLabel,
                    command.ExitCode == 0 ? Ink.ToolSuccess
                    : status == ToolCallStatus.Failed ? Ink.Error
                    : Ink.ToolWarn)]));
            if (!string.IsNullOrEmpty(command.Stdout))
                AddCommandStream(sections, "STDOUT", command.Stdout);
            if (!string.IsNullOrEmpty(command.Stderr))
                AddCommandStream(sections, "STDERR", command.Stderr, stderr: true);
            return;
        }

        if (kind == ToolCardKind.AskUser)
        {
            if (TryAddAskUserResultSection(sections, output))
                return;
        }

        var language = kind switch
        {
            ToolCardKind.Read => LanguageForPath(PathArg(root)),
            ToolCardKind.Edit => LooksLikeDiff(output) ? "diff" : null,
            ToolCardKind.Command => LooksLikeDiff(output) ? "diff" : null,
            _ => null
        };
        var title = kind switch
        {
            ToolCardKind.Read => "内容",
            ToolCardKind.List => "条目",
            ToolCardKind.Grep => "结果",
            ToolCardKind.Glob => "匹配",
            ToolCardKind.Write or ToolCardKind.Edit => "结果",
            ToolCardKind.Command => "输出",
            ToolCardKind.Team => "结果",
            ToolCardKind.MemberReport => "正文",
            ToolCardKind.WebSearch => "结果",
            ToolCardKind.Fetch => "内容",
            ToolCardKind.Extension => "输出",
            _ => "输出"
        };
        var markdown = kind is ToolCardKind.Team or ToolCardKind.MemberReport or ToolCardKind.WebSearch;
        var lineInk = kind == ToolCardKind.Grep
            ? GrepInk
            : kind == ToolCardKind.List
                ? ListInk
                : kind == ToolCardKind.Glob
                    ? GlobInk
                    : (Func<string, Ink>?)null;
        if (output.Length == 0)
            sections.Add(TextSection(title, [new("无输出", Ink.Quiet)]));
        else
            sections.Add(Bound(title, output, language, markdown,
                OutputLineLimit, OutputCharLimit, lineInk));
    }

    private static void AddCommandStream(List<ToolCardSection> sections, string title, string? text, bool stderr = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        var lang = !stderr && LooksLikeDiff(text) ? "diff"
            : !stderr && LooksLikeJson(text) ? "json"
            : null;
        sections.Add(Bound(title, text, lang,
            maxLines: OutputLineLimit, maxChars: OutputCharLimit,
            lineInk: stderr ? StderrInk : LogInk));
    }

    private static void AddRawArguments(List<ToolCardSection> sections, string args, JsonElement? root)
    {
        if (string.IsNullOrWhiteSpace(args)) return;
        var title = root is null ? "参数（未完整）" : "参数";
        sections.Add(Bound(title, args, "json", maxLines: ArgumentLineLimit, maxChars: ArgumentCharLimit));
    }

    private static string? ReadTarget(ToolCardKind kind, JsonElement? root, string? output, PlanFacts plan, CommandFacts command)
    {
        root = TryObject(root, out var args) ? args : null;
        return kind switch
        {
            ToolCardKind.Read => root is { } r
                ? PathArg(r) ?? TryFormatBatchPathTarget(r, "个文件", "files", "paths")
                : null,
            ToolCardKind.Write or ToolCardKind.Edit => root is { } r
                ? PathArg(r) ?? TryFormatBatchPathTarget(r, "个文件", "files")
                : null,
            ToolCardKind.List => root is { } r
                ? PathArg(r) ?? TryFormatBatchPathTarget(r, "个目录", "paths", "files")
                : null,
            ToolCardKind.Grep => root is { } r ? StringArg(r, "pattern", "query") : null,
            ToolCardKind.Glob => root is { } r ? ReadGlobTarget(r) : null,
            ToolCardKind.Command or ToolCardKind.BackgroundCommand => root is { } r
                ? SummarizeCommandTarget(StringArg(r, "command", "cmd", "script"))
                : null,
            ToolCardKind.Plan => plan.Active?.Title,
            ToolCardKind.AskUser => ReadAskUserTarget(root),
            ToolCardKind.Team => root is { } r ? ReadTeamTarget(r) : null,
            ToolCardKind.MemberReport => ReadMemberReportTarget(root, output),
            ToolCardKind.WebSearch => root is { } r
                ? FirstLine(StringArg(r, "query", "q", "search_query"))
                : null,
            ToolCardKind.Fetch => root is { } r
                ? FirstLine(StringArg(r, "url", "uri", "path"))
                : null,
            ToolCardKind.Extension or ToolCardKind.Unknown => root is { } r
                ? FirstLine(FirstMeaningfulString(r))
                : null,
            _ => null
        };
    }

    private static IReadOnlyList<string> ReadStats(ToolCallSnapshot snapshot, ToolCardKind kind,
        JsonElement? root, string? output, PlanFacts plan, CommandFacts command,
        ListFacts list, GrepFacts grep, GlobFacts glob)
    {
        root = TryObject(root, out var args) ? args : null;
        var stats = new List<string>();
        switch (kind)
        {
            case ToolCardKind.Read:
                if (root is { } readRoot && TryReadBatchPathItems(readRoot, out var readBatch, "files", "paths") && readBatch.Count > 1)
                    stats.Add($"{readBatch.Count} 文件");
                if (output is not null) stats.Add($"内容 {LineCount(output)} 行");
                break;
            case ToolCardKind.Write:
                if (root is { } writeRoot)
                {
                    if (TryReadWriteBatchFiles(writeRoot, out var writeFiles) && writeFiles.Count > 0)
                    {
                        var totalLines = writeFiles.Sum(f => f.Content is { } c ? LineCount(c) : 0);
                        if (writeFiles.Count > 1)
                        {
                            stats.Add($"{writeFiles.Count} 文件");
                            if (totalLines > 0) stats.Add($"内容 {totalLines} 行");
                        }
                        else if (writeFiles[0].Content is { } singleWriteContent)
                        {
                            stats.Add($"内容 {LineCount(singleWriteContent)} 行");
                        }
                    }
                    else if (StringArg(writeRoot, "content", "text") is { } content)
                    {
                        stats.Add($"内容 {LineCount(content)} 行");
                    }
                }
                break;
            case ToolCardKind.Edit:
                if (root is { } editRoot)
                {
                    if (TryReadEditBatchFiles(editRoot, out var editFiles) && editFiles.Count > 1)
                    {
                        stats.Add($"{editFiles.Count} 文件");
                        var totalOps = editFiles.Sum(f => f.EditCount);
                        if (totalOps > editFiles.Count) stats.Add($"{totalOps} 处");
                    }
                    else if (TryArrayLength(editRoot, "edits", out var editCount) && editCount > 1)
                    {
                        stats.Add($"{editCount} 处");
                    }
                }
                if (output is { } editOutput)
                {
                    var (added, removed) = DiffStats(editOutput);
                    if (added + removed > 0) stats.Add($"+{added} / -{removed}");
                }
                break;
            case ToolCardKind.List:
                if (root is { } listRoot && TryReadBatchPathItems(listRoot, out var listBatch, "paths", "files") && listBatch.Count > 1)
                    stats.Add($"{listBatch.Count} 目录");
                if (list.Known) stats.Add($"目录 {list.Directories} · 文件 {list.Files}");
                if (list.Truncated) stats.Add("含截断标记");
                break;
            case ToolCardKind.Grep:
                if (grep.Known) stats.Add($"{grep.Matches} 处 · {grep.Files} 文件");
                if (grep.Truncated) stats.Add("含截断标记");
                break;
            case ToolCardKind.Glob:
                if (glob.Known) stats.Add($"{glob.Count} 个文件");
                if (glob.Truncated) stats.Add("含截断标记");
                break;
            case ToolCardKind.Command:
            case ToolCardKind.BackgroundCommand:
                if (command.ExitCode is { } exit)
                {
                    if (exit != 0) stats.Add($"退出码 {exit}");
                }
                else if (command.ExitLabel is not null)
                {
                    stats.Add("退出 " + command.ExitLabel);
                }
                if (!string.IsNullOrEmpty(command.Stdout)) stats.Add($"stdout {LineCount(command.Stdout)} 行");
                if (!string.IsNullOrEmpty(command.Stderr)) stats.Add($"stderr {LineCount(command.Stderr)} 行");
                if (kind == ToolCardKind.BackgroundCommand && stats.Count == 0 && !string.IsNullOrEmpty(output))
                    stats.Add($"输出 {LineCount(output)} 行");
                break;
            case ToolCardKind.Plan:
                if (plan.HasItems) stats.Add($"计划 {plan.Completed}/{plan.Items.Count}");
                break;
            case ToolCardKind.AskUser:
                if (root is { } ar && ar.TryGetProperty("questions", out var aqs) && aqs.ValueKind == JsonValueKind.Array)
                    stats.Add($"{aqs.GetArrayLength()} 问");
                if (output is not null && output.Contains("\"cancelled\"", StringComparison.OrdinalIgnoreCase))
                    stats.Add("已取消");
                break;
            case ToolCardKind.MemberReport:
                if (root is { } mr)
                {
                    if (!string.IsNullOrWhiteSpace(StringArg(mr, "inReplyTo")))
                        stats.Add("回复");
                    if (TryArrayLength(mr, "refs", out var refCount) && refCount > 0)
                        stats.Add($"引用 {refCount}");
                }
                if (!string.IsNullOrEmpty(output)) stats.Add($"{LineCount(output)} 行");
                break;
            case ToolCardKind.Team:
                if (root is { } teamRoot &&
                    string.Equals(StringArg(teamRoot, "action"), "summon", StringComparison.OrdinalIgnoreCase) &&
                    TryArrayLength(teamRoot, "tasks", out var taskCount) && taskCount > 1)
                    stats.Add($"{taskCount} 成员");
                if (output is not null) stats.Add($"输出 {LineCount(output)} 行");
                break;
            case ToolCardKind.WebSearch:
            case ToolCardKind.Fetch:
            case ToolCardKind.Extension:
            case ToolCardKind.Unknown:
                if (output is not null) stats.Add($"输出 {LineCount(output)} 行");
                break;
        }

        if (snapshot.DurationMs is { } duration)
            stats.Add("耗时 " + FormatDuration(duration));
        return stats.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static PlanFacts ReadPlan(JsonElement? root, string? output)
    {
        if (!string.IsNullOrWhiteSpace(output))
        {
            var parsed = FuiPlanProjection.FromSnippet(output);
            if (parsed.HasItems) return new(parsed.Items, parsed.Notes);
        }

        if (!TryObject(root, out var value) || !value.TryGetProperty("steps", out var steps) ||
            steps.ValueKind != JsonValueKind.Array) return PlanFacts.Empty;
        var items = new List<FuiPlanItem>();
        var number = 0;
        foreach (var step in steps.EnumerateArray())
        {
            number++;
            var title = StringProperty(step, "title");
            var status = StringProperty(step, "status")?.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(title) || status is not ("pending" or "in_progress" or "completed")) continue;
            items.Add(new(number, SafeSingle(title, "步骤"), status switch
            {
                "completed" => FuiPlanItemState.Completed,
                "in_progress" => FuiPlanItemState.InProgress,
                _ => FuiPlanItemState.Pending
            }));
        }
        var notes = StringProperty(value, "notes");
        return items.Count == 0 ? PlanFacts.Empty : new(items, notes);
    }

    private static CommandFacts ReadCommand(string? output)
    {
        if (string.IsNullOrEmpty(output)) return CommandFacts.Empty;
        var marker = output.IndexOf("ExitCode:", StringComparison.Ordinal);
        if (marker < 0 || marker > 0 && output[marker - 1] != '\n') return CommandFacts.Empty;
        var codeStart = marker + "ExitCode:".Length;
        var codeEnd = output.IndexOf('\n', codeStart);
        if (codeEnd < 0) return CommandFacts.Empty;
        var codeText = output[codeStart..codeEnd].Trim();
        const string stdoutHeader = "\nSTDOUT:\n";
        int stdoutStart;
        int stderrHead;
        if (output.AsSpan(codeEnd).StartsWith(stdoutHeader, StringComparison.Ordinal))
        {
            stdoutStart = codeEnd + stdoutHeader.Length;
            stderrHead = output.IndexOf("\nSTDERR:", stdoutStart, StringComparison.Ordinal);
            if (stderrHead < 0 && output.AsSpan(codeEnd + stdoutHeader.Length - 1).StartsWith("\nSTDERR:", StringComparison.Ordinal))
            {
                stdoutStart = codeEnd + stdoutHeader.Length - 1;
                stderrHead = stdoutStart;
            }
        }
        else
        {
            return CommandFacts.Empty;
        }
        if (stderrHead < 0) return CommandFacts.Empty;
        var afterStderr = stderrHead + "\nSTDERR:".Length;
        string stderr;
        if (afterStderr == output.Length)
            stderr = "";
        else if (output[afterStderr] == '\n')
            stderr = output[(afterStderr + 1)..];
        else
            return CommandFacts.Empty;
        var stdout = output[stdoutStart..stderrHead];
        var space = codeText.IndexOf(' ');
        var numberSpan = space > 0 ? codeText.AsSpan(0, space) : codeText.AsSpan();
        int? exit = int.TryParse(numberSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
            ? code
            : null;
        var label = space > 0 || exit is null ? codeText : exit.Value.ToString(CultureInfo.InvariantCulture);
        var prefix = output[..marker].Trim();
        return new(true, exit, label.Length == 0 ? "未知" : label, stdout, stderr, prefix);
    }

    private static ListFacts ReadList(string? output)
    {
        if (string.IsNullOrEmpty(output)) return ListFacts.Empty;
        var lines = output.Split('\n');
        var dirs = lines.Count(line => line.StartsWith("[DIR]", StringComparison.Ordinal));
        var files = lines.Count(line => line.StartsWith("[FILE]", StringComparison.Ordinal));
        if (dirs + files == 0) return ListFacts.Empty;
        return new(true, dirs, files, lines.Any(line => line.Contains("已截断", StringComparison.Ordinal)));
    }

    private static GrepFacts ReadGrep(string? output)
    {
        if (string.IsNullOrEmpty(output)) return GrepFacts.Empty;
        var files = 0;
        var matches = 0;
        foreach (var line in output.Split('\n'))
        {
            // files_with_matches / count 的总计行：[共 N 个文件，M 行命中] 或 [本页 N 个文件…]。
            if (line.StartsWith("[共 ", StringComparison.Ordinal) || line.StartsWith("[本页 ", StringComparison.Ordinal))
            {
                var numbers = Regex.Matches(line, "[0-9]+");
                if (numbers.Count > 0 && line.Contains(" 个文件", StringComparison.Ordinal))
                {
                    files += int.Parse(numbers[0].Value, CultureInfo.InvariantCulture);
                    if (numbers.Count > 1) matches += int.Parse(numbers[1].Value, CultureInfo.InvariantCulture);
                }
                continue;
            }
            if (!line.StartsWith("## ", StringComparison.Ordinal)) continue;
            files++;
            var open = line.LastIndexOf(" (", StringComparison.Ordinal);
            var close = line.LastIndexOf(" 处命中)", StringComparison.Ordinal);
            if (open < 0 || close <= open) continue;
            if (int.TryParse(line[(open + 2)..close], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                matches += count;
        }
        if (files == 0 && !output.Contains("未找到匹配项", StringComparison.Ordinal)) return GrepFacts.Empty;
        var truncated = output.Contains("上限", StringComparison.Ordinal) ||
                        output.Contains("已截断", StringComparison.Ordinal) ||
                        output.Contains("未参与检索", StringComparison.Ordinal);
        return new(true, files, matches, truncated);
    }

    private static GlobFacts ReadGlob(string? output)
    {
        if (string.IsNullOrEmpty(output)) return GlobFacts.Empty;
        if (output.Contains("未找到匹配文件", StringComparison.Ordinal)) return new(true, 0, false);
        var count = output.Split('\n').Count(line =>
            line.Length > 0 && !line.StartsWith('[') && !line.Contains("已截断", StringComparison.Ordinal));
        return count == 0 ? GlobFacts.Empty : new(true, count,
            output.Contains("截断", StringComparison.Ordinal));
    }

    private static string EditArgumentPreview(JsonElement root)
    {
        var builder = new StringBuilder();
        if (root.ValueKind != JsonValueKind.Object) return "";
        if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            var shown = 0;
            foreach (var file in files.EnumerateArray())
            {
                if (shown >= 8 || file.ValueKind != JsonValueKind.Object) continue;
                var fileLabel = ShortBatchItemName(PathArg(file) ?? "file");
                if (file.TryGetProperty("edits", out var fileEdits) && fileEdits.ValueKind == JsonValueKind.Array)
                {
                    var editIndex = 0;
                    foreach (var edit in fileEdits.EnumerateArray())
                    {
                        if (shown >= 8) break;
                        AppendDiff(builder, $"{fileLabel} #{editIndex}",
                            StringProperty(edit, "old_string") ?? StringProperty(edit, "old_text") ?? StringProperty(edit, "oldString"),
                            StringProperty(edit, "new_string") ?? StringProperty(edit, "new_text") ?? StringProperty(edit, "newString"));
                        editIndex++;
                        shown++;
                    }
                }
                else
                {
                    AppendDiff(builder, fileLabel,
                        StringProperty(file, "old_string") ?? StringProperty(file, "old_text") ?? StringProperty(file, "oldString"),
                        StringProperty(file, "new_string") ?? StringProperty(file, "new_text") ?? StringProperty(file, "newString"));
                    shown++;
                }
            }
            return builder.ToString().TrimEnd();
        }
        if (root.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var edit in edits.EnumerateArray())
            {
                if (index++ >= 8) break;
                AppendDiff(builder, "edits[" + (index - 1).ToString(CultureInfo.InvariantCulture) + "]",
                    StringProperty(edit, "old_string"), StringProperty(edit, "new_string"));
            }
            return builder.ToString().TrimEnd();
        }

        AppendDiff(builder, "edit", StringProperty(root, "old_string"), StringProperty(root, "new_string"));
        return builder.ToString().TrimEnd();
    }

    private static void AppendDiff(StringBuilder builder, string title, string? oldText, string? newText)
    {
        if (oldText is null && newText is null) return;
        if (builder.Length > 0) builder.AppendLine();
        builder.Append("@@ ").Append(title).AppendLine(" @@");
        if (oldText is not null)
            foreach (var line in oldText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
                builder.Append("- ").AppendLine(line);
        if (newText is not null)
            foreach (var line in newText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
                builder.Append("+ ").AppendLine(line);
    }

    private static ToolCardSection Bound(string title, string text, string? language = null,
        bool markdown = false, int maxLines = 40, int maxChars = 8 * 1024,
        Func<string, Ink>? lineInk = null)
    {
        text = TerminalText.Clean(text).TrimEnd('\n');
        if (text.Length == 0)
            return new(title, [new("", lineInk?.Invoke("") ?? Ink.Tool)], markdown);
        var source = text.Split('\n');
        var totalChars = text.Length;
        if (source.Length <= maxLines && totalChars <= maxChars)
            return new(title, source.Select(line => Line(line, language, lineInk)).ToArray(), markdown);

        var headLines = new List<string>();
        var tailLines = new List<string>();
        var headLimit = Math.Max(1, maxLines * 2 / 3);
        var tailLimit = Math.Max(0, maxLines - headLimit);
        var headBudget = Math.Max(1, maxChars * 2 / 3);
        var tailBudget = Math.Max(0, maxChars - headBudget);
        var headChars = 0;
        var tailChars = 0;
        var clipped = false;

        for (var i = 0; i < source.Length && headLines.Count < headLimit; i++)
        {
            var line = source[i];
            var cost = line.Length + 1;
            if (headChars + cost <= headBudget)
            {
                headLines.Add(line);
                headChars += cost;
                continue;
            }
            if (headLines.Count == 0)
            {
                headLines.Add(TerminalText.Clip(line, Math.Max(1, headBudget - 1)));
                clipped = true;
            }
            break;
        }

        for (var i = source.Length - 1; i >= 0 && tailLines.Count < tailLimit; i--)
        {
            if (i < headLines.Count)
            {
                clipped = true;
                break;
            }
            var line = source[i];
            var cost = line.Length + 1;
            if (tailChars + cost <= tailBudget)
            {
                tailLines.Insert(0, line);
                tailChars += cost;
                continue;
            }
            if (tailLines.Count == 0)
            {
                tailLines.Add(TerminalText.Clip(line, Math.Max(1, tailBudget - 1), tail: true));
                clipped = true;
            }
            break;
        }

        if (headLines.Count + tailLines.Count >= source.Length && !clipped &&
            headChars + tailChars >= totalChars)
        {
            return new(title, source.Select(line => Line(line, language, lineInk)).ToArray(), markdown);
        }

        var lines = new List<ToolCardText>(headLines.Count + tailLines.Count + 1);
        lines.AddRange(headLines.Select(line => Line(line, language, lineInk)));
        lines.Add(new($"… [已截断：共 {source.Length} 行 / {totalChars} 字符，仅显示头尾摘录]", Ink.ToolWarn));
        lines.AddRange(tailLines.Select(line => Line(line, language, lineInk)));
        return new(title, lines, markdown, true);
    }

    private static ToolCardText Line(string text, string? language, Func<string, Ink>? lineInk) =>
        new(text, lineInk?.Invoke(text) ?? Ink.Tool, language);

    private static ToolCardSection TextSection(string title, IReadOnlyList<ToolCardText> lines) => new(title, lines);

    private static void AddTextSection(List<ToolCardSection> sections, string title, IReadOnlyList<ToolCardText> lines)
    {
        if (lines.Count > 0) sections.Add(TextSection(title, lines));
    }

    private static void AddFact(List<ToolCardText> lines, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) lines.Add(new($"{name} · {SafeSingle(value, "")}"));
    }

    private static void AddBoolFact(List<ToolCardText> lines, string name, JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (root.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            lines.Add(new($"{name} · {(value.GetBoolean() ? "true" : "false")}"));
    }

    private static void AddNumberFact(List<ToolCardText> lines, string name, JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var number))
            lines.Add(new($"{name} · {number.ToString(CultureInfo.InvariantCulture)}"));
    }

    private static JsonDocument? ParseJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 把可空 JsonElement 归一化成"确定是 JSON 对象"的值。历史日志里存在参数为 JSON <c>null</c>
    /// 或数组等非对象根的调用；<see cref="JsonElement.TryGetProperty"/> 在非对象元素上会抛
    /// <see cref="InvalidOperationException"/>（不是返回 false），投影层必须一律当成"没有可用参数"。
    /// </summary>
    private static bool TryObject(JsonElement? root, out JsonElement value)
    {
        if (root is { ValueKind: JsonValueKind.Object } element) { value = element; return true; }
        value = default;
        return false;
    }

    private static string? StringArg(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) continue;
            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return null;
    }

    private static string? PathArg(JsonElement? root) =>
        TryObject(root, out var value) ? StringArg(value, "path", "file_path", "filePath", "file", "filename") : null;

    private readonly record struct BatchWriteItem(string Path, string? Content, bool Append);
    private readonly record struct BatchEditItem(string Path, int EditCount);

    private static bool TryReadBatchPathItems(JsonElement root, out List<string> paths, params string[] arrayNames)
    {
        paths = [];
        if (root.ValueKind != JsonValueKind.Object) return false;
        foreach (var arrayName in arrayNames)
        {
            if (!root.TryGetProperty(arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            var len = arr.GetArrayLength();
            if (len == 0) continue;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } str)
                {
                    var trimmed = str.Trim();
                    if (trimmed.Length > 0) paths.Add(trimmed);
                }
                else if (item.ValueKind == JsonValueKind.Object && PathArg(item) is { Length: > 0 } objPath)
                {
                    paths.Add(objPath.Trim());
                }
            }
            if (paths.Count > 0) return true;
        }
        return false;
    }

    private static bool TryReadWriteBatchFiles(JsonElement root, out List<BatchWriteItem> items)
    {
        items = [];
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array ||
            arr.GetArrayLength() == 0)
            return false;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var path = PathArg(item);
            if (string.IsNullOrWhiteSpace(path)) continue;
            var content = StringProperty(item, "content") ?? StringProperty(item, "text");
            var append = item.TryGetProperty("append", out var appElem) && appElem.ValueKind == JsonValueKind.True;
            items.Add(new(path.Trim(), content, append));
        }
        return items.Count > 0;
    }

    private static bool TryReadEditBatchFiles(JsonElement root, out List<BatchEditItem> items)
    {
        items = [];
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array ||
            arr.GetArrayLength() == 0)
            return false;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var path = PathArg(item);
            if (string.IsNullOrWhiteSpace(path)) continue;
            var count = TryArrayLength(item, "edits", out var editsLen) && editsLen > 0 ? editsLen : 1;
            items.Add(new(path.Trim(), count));
        }
        return items.Count > 0;
    }

    private static string? TryFormatBatchPathTarget(JsonElement root, string unit, params string[] arrayNames)
    {
        if (!TryReadBatchPathItems(root, out var paths, arrayNames) || paths.Count == 0) return null;
        if (paths.Count == 1) return paths[0];
        var preview = paths.Take(2).Select(ShortBatchItemName).ToArray();
        var suffix = paths.Count > 2 ? " 等" : "";
        return $"{paths.Count} {unit} · {string.Join(", ", preview)}{suffix}";
    }

    private static string ShortBatchItemName(string rawPath)
    {
        var clean = TerminalText.SingleLine(rawPath).Trim().TrimEnd('/', '\\');
        if (clean.Length == 0) return ".";
        var sep = clean.LastIndexOfAny(['/', '\\']);
        var leaf = sep >= 0 && sep + 1 < clean.Length ? clean[(sep + 1)..] : clean;
        return leaf.Length == 0 ? clean : leaf;
    }

    private static void AddBatchPathList(List<ToolCardText> parameters, IReadOnlyList<string> paths)
    {
        for (var i = 0; i < paths.Count && i < 12; i++)
            parameters.Add(new($"- {SafeSingle(paths[i], ".")}", Ink.ToolPath));
        if (paths.Count > 12)
            parameters.Add(new($"… 其余 {paths.Count - 12} 项", Ink.Quiet));
    }

    private static string? ReadGlobTarget(JsonElement root)
    {
        if (StringArg(root, "pattern", "glob") is { } single) return single;
        if (root.TryGetProperty("pattern", out var pat) && pat.ValueKind == JsonValueKind.Array && pat.GetArrayLength() > 0)
        {
            var items = new List<string>();
            foreach (var elem in pat.EnumerateArray())
            {
                if (elem.ValueKind == JsonValueKind.String && elem.GetString() is { Length: > 0 } s)
                    items.Add(TerminalText.SingleLine(s).Trim());
            }
            if (items.Count == 1) return items[0];
            if (items.Count > 1)
            {
                var suffix = items.Count > 2 ? " 等" : "";
                return $"{items.Count} 个模式 · {string.Join(", ", items.Take(2))}{suffix}";
            }
        }
        return null;
    }

    private static string? ReadTeamTarget(JsonElement root)
    {
        var action = FirstLine(StringArg(root, "action"));
        if (string.Equals(action, "summon", StringComparison.OrdinalIgnoreCase) &&
            TryArrayLength(root, "tasks", out var taskCount) && taskCount > 1)
            return $"summon · {taskCount} 个成员";
        return FirstLine(StringArg(root, "action", "goal", "memberId", "teamId"));
    }

    private static string? FirstMeaningfulString(JsonElement root)
    {
        foreach (var name in new[]
                 {
                     "path", "url", "command", "query", "pattern", "name", "job_id", "jobId", "action",
                     "task", "description", "message"
                 })
        {
            if (StringArg(root, name) is { } value) return value;
        }
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String &&
                property.Value.GetString() is { Length: > 0 } value) return value;
        return null;
    }

    private static string? StringProperty(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryArrayLength(JsonElement root, string name, out int count)
    {
        count = 0;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return false;
        count = value.GetArrayLength();
        return true;
    }

    private static string Verb(ToolCardKind kind, string name) => kind switch
    {
        ToolCardKind.Read => "读取",
        ToolCardKind.Write => "写入",
        ToolCardKind.Edit => "编辑",
        ToolCardKind.List => "目录",
        ToolCardKind.Grep => "搜索",
        ToolCardKind.Glob => "查找",
        ToolCardKind.Command => "命令",
        ToolCardKind.Plan => "计划",
        ToolCardKind.AskUser => "问答",
        ToolCardKind.Team => "团队",
        ToolCardKind.MemberReport => name.ToLowerInvariant() switch
        {
            BackgroundCommandNotificationParser.ExternalDataToolName => "外部资料",
            BackgroundCommandNotificationParser.HostNoticeToolName => "宿主通知",
            BackgroundCommandNotificationParser.OperatorInstructionToolName => "操作者指令",
            _ => "成员报告"
        },
        ToolCardKind.BackgroundCommand => "后台命令",
        ToolCardKind.Extension => "扩展工具",
        ToolCardKind.WebSearch => "搜网",
        ToolCardKind.Fetch => "抓取",
        _ => name
    };

    private static string? ReadMemberReportTarget(JsonElement? root, string? output)
    {
        var from = root is { } r ? StringArg(r, "from") : null;
        var shortFrom = string.IsNullOrWhiteSpace(from)
            ? null
            : BackgroundCommandNotificationParser.ShortIdentity(from);
        var headline = SummarizeReportHeadline(output);
        if (shortFrom is { Length: > 0 } && headline is { Length: > 0 })
            return $"{shortFrom} · {headline}";
        return headline ?? shortFrom;
    }

    private static string? SummarizeReportHeadline(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (var raw in output.Split('\n'))
        {
            var line = TerminalText.SingleLine(raw).Trim();
            if (line.Length == 0) continue;
            // 去掉行首常见 Markdown 装饰（标题 #、列表 -/*/•、引用 >），保留可读摘要。
            var trimmed = line.TrimStart('#', '>', '-', '*', '•', ' ', '\t');
            if (trimmed.Length == 0) continue;
            return trimmed;
        }
        return null;
    }

    private static string? ReadAskUserTarget(JsonElement? root)
    {
        if (!TryObject(root, out var r)) return null;
        var title = FirstLine(StringArg(r, "title"));
        if (r.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array)
        {
            var count = qs.GetArrayLength();
            if (count > 0)
            {
                var first = qs[0];
                var qText = first.ValueKind == JsonValueKind.Object ? FirstLine(StringArg(first, "question")) : null;
                var head = !string.IsNullOrWhiteSpace(title) ? title : qText;
                if (!string.IsNullOrWhiteSpace(head))
                    return count > 1 ? $"{head} (+{count - 1})" : head;
            }
        }
        return title;
    }

    private static bool TryAddAskUserResultSection(List<ToolCardSection> sections, string output)
    {
        using var doc = ParseJson(output);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return false;
        var root = doc.RootElement;
        var status = StringArg(root, "status");
        if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            sections.Add(TextSection("回答", [new("用户取消了本次问答", Ink.Quiet)]));
            return true;
        }
        if (root.TryGetProperty("answers", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var lines = new List<ToolCardText>();
            var idx = 1;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var header = StringArg(item, "header");
                var selected = new List<string>();
                if (item.TryGetProperty("selected", out var sel) && sel.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sel.EnumerateArray())
                        if (s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } str)
                            selected.Add(str);
                }
                var custom = StringArg(item, "customText");
                if (!string.IsNullOrWhiteSpace(custom)) selected.Add(custom.Trim());
                var label = string.IsNullOrWhiteSpace(header) ? $"A{idx}" : header;
                var answerText = selected.Count > 0 ? string.Join("、", selected) : "（未填写）";
                lines.Add(new ToolCardText($"{label}: {TerminalText.SingleLine(answerText)}", Ink.ToolSuccess));
                idx++;
            }
            if (lines.Count > 0)
            {
                sections.Add(new("回答", lines));
                return true;
            }
        }
        return false;
    }

    private static string StatusLabel(ToolCallStatus? status) => status switch
    {
        ToolCallStatus.Pending => "待执行",
        ToolCallStatus.Running => "执行中",
        ToolCallStatus.Completed => "完成",
        ToolCallStatus.Failed => "失败",
        ToolCallStatus.Cancelled => "已取消",
        _ => "状态未提供"
    };

    private static Ink PlanInk(FuiPlanItemState state) => state switch
    {
        FuiPlanItemState.Completed => Ink.DiffAdded,
        FuiPlanItemState.InProgress => Ink.SyntaxKeyword,
        _ => Ink.Quiet
    };

    private static Ink GrepInk(string line)
    {
        if (line.StartsWith("## ", StringComparison.Ordinal)) return Ink.Heading;
        if (line.StartsWith('[')) return Ink.Quiet;
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 && int.TryParse(line[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? Ink.Code
            : Ink.Tool;
    }

    private static Ink ListInk(string line) => line.StartsWith("[DIR]", StringComparison.Ordinal)
        ? Ink.SyntaxType
        : line.StartsWith("[FILE]", StringComparison.Ordinal) ? Ink.Code : Ink.Quiet;

    private static Ink GlobInk(string line) => line.StartsWith('[') ? Ink.Quiet : Ink.Code;

    private static Ink LogInk(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0) return Ink.ToolTarget;
        if (IsZeroCountSummary(trimmed)) return Ink.ToolTarget;
        if (trimmed.StartsWith("error:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("panic:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("FAIL ", StringComparison.Ordinal) ||
            trimmed.StartsWith("Traceback ", StringComparison.Ordinal) ||
            trimmed.Contains(": error CS", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(": error TS", StringComparison.OrdinalIgnoreCase))
            return Ink.Error;
        if (trimmed.StartsWith("warning:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("warn:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(": warning ", StringComparison.OrdinalIgnoreCase))
            return Ink.ToolWarn;
        return Ink.ToolTarget;
    }

    private static Ink StderrInk(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Contains("warn", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("error", StringComparison.OrdinalIgnoreCase))
            return Ink.ToolWarn;
        return Ink.Error;
    }

    private static bool IsZeroCountSummary(string line) =>
        line.Contains("0 error", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("0 个错误", StringComparison.Ordinal) ||
        line.Contains("0 failed", StringComparison.OrdinalIgnoreCase);

    private static string SafeSingle(string? value, string fallback)
    {
        var clean = TerminalText.SingleLine(value ?? "").Trim();
        return clean.Length == 0 ? fallback : clean;
    }

    internal static string? SummarizeCommandTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = TerminalText.Clean(value).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (clean.Length == 0) return null;

        var rawLines = clean.Split('\n');
        var assignedVars = new Dictionary<string, string>(StringComparer.Ordinal);
        var statements = new List<string>(rawLines.Length);
        var inHereString = false;
        char hereQuote = '\0';
        var hereBodyLines = 0;
        string? herePipe = null;
        string? hereFirstLine = null;
        string? hereVarName = null;

        foreach (var raw in rawLines)
        {
            var trimmed = raw.Trim();
            if (inHereString)
            {
                if (StartsWithHereClose(trimmed, hereQuote, out var tail))
                {
                    inHereString = false;
                    var cleanTail = tail.TrimStart('|', ' ');
                    if (cleanTail.Length > 0) herePipe = CollapseSpaces(cleanTail);
                    if (hereVarName is not null)
                        assignedVars[hereVarName] = $"(脚本 {hereBodyLines} 行)";
                }
                else
                {
                    hereBodyLines++;
                    if (hereFirstLine is null && !IsBoilerplateCommandLine(trimmed))
                        hereFirstLine = trimmed;
                }
                continue;
            }

            if (TryStartHereString(trimmed, out hereQuote, out hereVarName))
            {
                inHereString = true;
                hereBodyLines = 0;
                herePipe = null;
                hereFirstLine = null;
                continue;
            }

            foreach (var part in SplitTopLevelStatements(trimmed))
            {
                var stmt = CollapseSpaces(part);
                if (stmt.Length == 0 || IsBoilerplateCommandLine(stmt)) continue;
                if (TryParseSimpleAssignment(stmt, out var varName, out var varVal))
                {
                    assignedVars[varName] = FormatAssignedHint(varVal);
                    continue;
                }
                statements.Add(SubstituteVarHints(stmt, assignedVars));
            }
        }

        if (statements.Count > 0)
        {
            var primary = SelectPrimaryCommandStatement(statements);
            if (hereBodyLines > 0 && statements.Count == 1 && hereVarName is null)
                return TerminalText.SingleLine($"{primary} (脚本 {hereBodyLines} 行)").Trim();
            return TerminalText.SingleLine(primary).Trim();
        }

        if (herePipe is { Length: > 0 })
            return TerminalText.SingleLine(hereBodyLines > 0 ? $"{herePipe}  (脚本 {hereBodyLines} 行)" : herePipe).Trim();

        if (hereFirstLine is { Length: > 0 })
            return TerminalText.SingleLine(hereBodyLines > 1 ? $"{hereFirstLine}  (+{hereBodyLines - 1} 行)" : hereFirstLine).Trim();

        if (inHereString || hereBodyLines > 0)
            return $"内联脚本 ({hereBodyLines} 行)";

        return FirstLine(value);
    }

    private static bool TryStartHereString(string trimmed, out char quote, out string? varName)
    {
        quote = '\0';
        varName = null;
        if (trimmed is "@'" or "@\"")
        {
            quote = trimmed[1];
            return true;
        }
        var eq = trimmed.IndexOf('=');
        if (eq > 1 && trimmed[0] == '$')
        {
            var lhs = trimmed[..eq].Trim();
            var rhs = trimmed[(eq + 1)..].Trim();
            if (IsIdentifier(lhs.AsSpan(1)) && rhs is "@'" or "@\"")
            {
                varName = lhs;
                quote = rhs[1];
                return true;
            }
        }
        return false;
    }

    private static bool StartsWithHereClose(string trimmed, char quote, out string tail)
    {
        tail = "";
        if (trimmed.Length >= 2 && trimmed[0] == quote && trimmed[1] == '@')
        {
            tail = trimmed[2..].Trim();
            return true;
        }
        return false;
    }

    private static string SelectPrimaryCommandStatement(List<string> statements)
    {
        foreach (var candidate in statements)
        {
            var stripped = StripLeadingDirectoryChangePrefixes(candidate);
            if (stripped.Length > 0 && !IsPureDirectoryChangeStatement(stripped))
                return stripped;
        }
        return statements[0];
    }

    private static string StripLeadingDirectoryChangePrefixes(string stmt)
    {
        var current = stmt.Trim();
        while (current.Length > 0)
        {
            if (!TryFindDirectoryChangeEnd(current, out var sepIndex)) break;
            if (sepIndex < 0) return current;
            var rest = current[sepIndex..].Trim();
            if (rest.Length == 0) return current;
            current = rest;
        }
        return current;
    }

    private static bool IsPureDirectoryChangeStatement(string stmt) =>
        TryFindDirectoryChangeEnd(stmt, out var sepIndex) && sepIndex < 0;

    private static bool TryFindDirectoryChangeEnd(string stmt, out int nextCommandStart)
    {
        nextCommandStart = -1;
        var span = stmt.AsSpan().TrimStart();
        var matched = false;
        foreach (var verb in (ReadOnlySpan<string>)["cd ", "cd\t", "chdir ", "chdir\t", "Set-Location ", "Set-Location\t", "Push-Location ", "Push-Location\t", "pushd ", "pushd\t"])
        {
            if (span.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                matched = true;
                break;
            }
        }
        if (!matched) return false;

        char quote = '\0';
        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (quote != '\0')
            {
                if (ch == quote && (quote == '\'' || i == 0 || span[i - 1] != '`')) quote = '\0';
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (i + 1 < span.Length && ((ch == '&' && span[i + 1] == '&') || (ch == '|' && span[i + 1] == '|')))
            {
                var rest = span[(i + 2)..].TrimStart();
                if (rest.Length > 0)
                {
                    nextCommandStart = stmt.Length - rest.Length;
                    return true;
                }
            }
        }
        return true;
    }

    private static bool IsBoilerplateCommandLine(string stmt) =>
        stmt.Length == 0 ||
        stmt.StartsWith('#') ||
        stmt.StartsWith("Set-StrictMode", StringComparison.OrdinalIgnoreCase) ||
        stmt.StartsWith("$ErrorActionPreference", StringComparison.OrdinalIgnoreCase) ||
        stmt.StartsWith("[Console]::OutputEncoding", StringComparison.OrdinalIgnoreCase) ||
        stmt.StartsWith("@echo off", StringComparison.OrdinalIgnoreCase) ||
        stmt.StartsWith("chcp ", StringComparison.OrdinalIgnoreCase);

    private static List<string> SplitTopLevelStatements(string line)
    {
        var result = new List<string>();
        var start = 0;
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote != '\0')
            {
                if (ch == quote && (quote == '\'' || i == 0 || line[i - 1] != '`')) quote = '\0';
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (ch == ';')
            {
                if (i > start) result.Add(line[start..i]);
                start = i + 1;
            }
        }
        if (start < line.Length) result.Add(line[start..]);
        return result;
    }

    private static bool TryParseSimpleAssignment(string stmt, out string varName, out string value)
    {
        varName = "";
        value = "";
        if (!stmt.StartsWith('$')) return false;
        var eq = stmt.IndexOf('=');
        if (eq <= 1 || eq + 1 >= stmt.Length) return false;
        // Skip $env:FOO = ... environment overrides vs path vars
        var lhs = stmt[..eq].Trim();
        if (!IsIdentifier(lhs.AsSpan(1))) return false;
        var rhs = stmt[(eq + 1)..].Trim();
        if (rhs.Length >= 2 && ((rhs[0] == '"' && rhs[^1] == '"') || (rhs[0] == '\'' && rhs[^1] == '\'')))
            rhs = rhs[1..^1];
        if (rhs.Length == 0) return false;
        varName = lhs;
        value = rhs;
        return true;
    }

    private static string FormatAssignedHint(string val)
    {
        if (val.IndexOfAny(['/', '\\']) >= 0)
        {
            var leaf = Path.GetFileName(val.TrimEnd('/', '\\'));
            if (leaf.Length > 0) return leaf;
        }
        return val.Length <= 24 ? val : val[..24] + "…";
    }

    private static string SubstituteVarHints(string stmt, Dictionary<string, string> vars)
    {
        if (vars.Count == 0 || !stmt.Contains('$')) return stmt;
        foreach (var (k, v) in vars)
        {
            var idx = stmt.IndexOf(k, StringComparison.Ordinal);
            while (idx >= 0)
            {
                var after = idx + k.Length;
                if (after >= stmt.Length || !(char.IsAsciiLetterOrDigit(stmt[after]) || stmt[after] == '_'))
                    stmt = string.Concat(stmt.AsSpan(0, idx), v, stmt.AsSpan(after));
                idx = stmt.IndexOf(k, Math.Min(stmt.Length, idx + v.Length), StringComparison.Ordinal);
            }
        }
        return stmt;
    }

    private static bool IsIdentifier(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty || !(char.IsAsciiLetter(span[0]) || span[0] == '_')) return false;
        for (var i = 1; i < span.Length; i++)
            if (!(char.IsAsciiLetterOrDigit(span[i]) || span[i] == '_')) return false;
        return true;
    }

    private static string CollapseSpaces(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.Contains("  ", StringComparison.Ordinal) && !trimmed.Contains('\t')) return trimmed;
        var sb = new StringBuilder(trimmed.Length);
        var prevWs = false;
        foreach (var ch in trimmed)
        {
            if (ch is ' ' or '\t')
            {
                if (!prevWs) sb.Append(' ');
                prevWs = true;
            }
            else
            {
                sb.Append(ch);
                prevWs = false;
            }
        }
        return sb.ToString();
    }

    private static bool LooksLikeJson(string text)
    {
        var t = text.AsSpan().Trim();
        return t.Length >= 2 && ((t[0] == '{' && t[^1] == '}') || (t[0] == '[' && t[^1] == ']'));
    }

    private static string? FirstLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = TerminalText.Clean(value).Trim();
        if (clean.Length == 0) return null;
        var newline = clean.IndexOf('\n');
        return TerminalText.SingleLine(newline < 0 ? clean : clean[..newline]).Trim();
    }

    private static bool ContainsStatus(string? output, string status) =>
        output is not null && output.Contains(status, StringComparison.Ordinal);

    private static int LineCount(string text)
    {
        if (text.Length == 0) return 0;
        var lines = 1;
        foreach (var ch in text)
            if (ch == '\n') lines++;
        return text[^1] == '\n' ? lines - 1 : lines;
    }

    private static (int Added, int Removed) DiffStats(string text)
    {
        var added = 0;
        var removed = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("+ ", StringComparison.Ordinal)) added++;
            else if (line.StartsWith("- ", StringComparison.Ordinal)) removed++;
        }
        return (added, removed);
    }

    private static bool LooksLikeDiff(string text) =>
        text.Contains("\n@@ ", StringComparison.Ordinal) ||
        text.StartsWith("@@ ", StringComparison.Ordinal) ||
        text.Contains("\n+ ", StringComparison.Ordinal) && text.Contains("\n- ", StringComparison.Ordinal);

    private static string? LanguageForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var language = SyntaxHighlighter.NormalizeLanguage(Path.GetExtension(path));
        return language switch
        {
            "csharp" or "javascript" or "typescript" or "json" or "python" or "bash" or "powershell" or
                "rust" or "go" or "sql" or "diff" => language,
            _ => null
        };
    }

    private static string LanguageForShell(string? shell)
    {
        var value = shell?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
            return OperatingSystem.IsWindows() ? "powershell" : "bash";
        return value switch
        {
            "cmd" or "cmd.exe" => "",
            "bash" or "sh" or "zsh" or "dash" or "ash" or "ksh" or "fish" or "git-bash" or "gitbash" => "bash",
            "powershell" or "pwsh" or "powershell.exe" or "pwsh.exe" => "powershell",
            _ => ""
        };
    }

    private static string FormatDuration(long milliseconds)
    {
        milliseconds = Math.Max(0, milliseconds);
        return milliseconds switch
        {
            < 1_000 => milliseconds.ToString(CultureInfo.InvariantCulture) + " ms",
            < 60_000 => (milliseconds / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " s",
            _ => (milliseconds / 60_000).ToString(CultureInfo.InvariantCulture) + " min " +
                 (milliseconds % 60_000 / 1000).ToString(CultureInfo.InvariantCulture) + " s"
        };
    }

    private sealed record PlanFacts(IReadOnlyList<FuiPlanItem> Items, string? Notes)
    {
        internal static PlanFacts Empty { get; } = new([], null);
        internal bool HasItems => Items.Count > 0;
        internal int Completed => Items.Count(item => item.State == FuiPlanItemState.Completed);
        internal FuiPlanItem? Active => Items.FirstOrDefault(item => item.State == FuiPlanItemState.InProgress) ??
            Items.FirstOrDefault(item => item.State == FuiPlanItemState.Pending);
    }

    private sealed record CommandFacts(bool Structured, int? ExitCode, string? ExitLabel,
        string? Stdout, string? Stderr, string? Prefix)
    {
        internal static CommandFacts Empty { get; } = new(false, null, null, null, null, null);
    }

    private sealed record ListFacts(bool Known, int Directories, int Files, bool Truncated)
    {
        internal static ListFacts Empty { get; } = new(false, 0, 0, false);
    }

    private sealed record GrepFacts(bool Known, int Files, int Matches, bool Truncated)
    {
        internal static GrepFacts Empty { get; } = new(false, 0, 0, false);
    }

    private sealed record GlobFacts(bool Known, int Count, bool Truncated)
    {
        internal static GlobFacts Empty { get; } = new(false, 0, false);
    }
}
