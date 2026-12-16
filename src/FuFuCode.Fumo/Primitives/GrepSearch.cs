using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive GrepSearch = new(new(new("grep_search",
            "按 ripgrep 语义检索内容（默认区分大小写并遵守 .gitignore；显式路径照常搜）。output_mode 可选 files_with_matches/count 省 token；分页用 cursor=next_cursor。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string", "description": "正则表达式；literal=true 按原文" },
                    "literal": { "type": "boolean", "description": "按固定串匹配（rg -F），默认 false" },
                    "multiline": { "type": "boolean", "description": "跨行匹配（rg -U），默认 false" },
                    "path": { "type": "string", "description": "文件或目录（支持 file_path 别名），默认工作区根" },
                    "glob": { "type": ["string", "array"], "items": { "type": "string" }, "description": "路径过滤（rg --glob），支持数组与 ! 排除" },
                    "type": { "type": ["string", "array"], "items": { "type": "string" }, "description": "类型过滤（rg --type，如 cs/ts/py），支持数组与 !" },
                    "ignore_case": { "type": "boolean", "description": "忽略大小写（rg -i），默认 false" },
                    "word": { "type": "boolean", "description": "全词匹配（rg -w）" },
                    "line": { "type": "boolean", "description": "整行匹配（rg -x）" },
                    "invert_match": { "type": "boolean", "description": "反选行（rg -v）" },
                    "only_matching": { "type": "boolean", "description": "仅输出命中片段（rg -o）" },
                    "output_mode": { "type": "string", "enum": ["content", "files_with_matches", "count"], "description": "输出：content（默认）/ files_with_matches / count" },
                    "context_lines": { "type": "integer", "description": "上下文行数（rg -C，0–20）" },
                    "max_matches": { "type": "integer", "description": "每页上限，默认 100（最大 1000）" },
                    "max_filesize": { "type": ["integer", "string"], "description": "单文件上限（如 5M/500K），默认 5M" },
                    "include_ignored": { "type": "boolean", "description": "包含 .gitignore 与默认忽略目录，默认 false" },
                    "cursor": { "type": "string", "description": "续页游标（上页的 next_cursor）" }
                },
                "required": ["pattern"]
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => d.ExecuteGrepSearchAsync(c, t));

    /// <summary>接受的全部参数名；改名或移除的参数会命中 <see cref="GrepParameterHints"/> 的迁移提示而不是被静默忽略。</summary>
    private const string GrepParameters =
        "pattern、literal、multiline、path/file_path、glob、type、ignore_case、word、line、invert_match、only_matching、" +
        "output_mode、context_lines、max_matches、max_filesize、include_ignored、cursor";

    private static string? GrepParameterHint(string name) => name switch
    {
        "case_sensitive" => "case_sensitive 已移除：默认即大小写敏感（同 ripgrep），需要忽略大小写请传 ignore_case: true。",
        "ignoreCase" => "ignoreCase 已改名为 ignore_case。",
        "offset" => "offset 已移除：续页只用上页返回的 next_cursor，它按「文件:行」精确定位，不会跳过文件内的剩余命中。",
        "include" => "include 已改名为 glob（rg --glob 语义，可用数组与 ! 排除）。",
        "max_results" => "max_results 已改名为 max_matches。",
        "context" => "context 已改名为 context_lines。",
        _ => null,
    };

    private sealed record GrepRequest(string Path, string Target, bool IncludeIgnored, GrepMatcher Matcher,
        GrepSearchPage Page, CandidateFilter Filter);

    private PureToolResult? ParseGrepRequest(PureToolCall call, bool physical, out GrepRequest request)
    {
        request = null!;
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!args.TryGetProperty("pattern", out var patternElement) || patternElement.ValueKind != JsonValueKind.String ||
            patternElement.GetString() is not { Length: > 0 } pattern)
            return new PureToolResult(call.Id, false, "缺少必需参数 'pattern'。");

        // 未知参数必须报错：改名后的旧参数被静默忽略会直接改变检索语义（例如 case_sensitive 失效）。
        foreach (var property in args.EnumerateObject())
        {
            if (IsGrepParameter(property.Name)) continue;
            var hint = GrepParameterHint(property.Name);
            return new PureToolResult(call.Id, false,
                $"未知参数 '{property.Name}'。" + (hint ?? $"支持：{GrepParameters}。"));
        }

        if (!ToolJsonArgs.TryGetOptionalString(args, out var parsedRelPath, out var pathParseErr, trim: true, "path", "file_path"))
            return new PureToolResult(call.Id, false, pathParseErr!);
        var relPath = parsedRelPath ?? ".";
        var literal = ReadBool(args, "literal");
        var multiline = ReadBool(args, "multiline");
        var ignoreCase = ReadBool(args, "ignore_case");
        var word = ReadBool(args, "word");
        var wholeLine = ReadBool(args, "line");
        var invert = ReadBool(args, "invert_match");
        var onlyMatching = ReadBool(args, "only_matching");
        var includeIgnored = ReadBool(args, "include_ignored");

        if (word && wholeLine)
            return new PureToolResult(call.Id, false, "word 与 line 不能同时使用：整行匹配已经限定了命中边界。");
        if (invert && onlyMatching)
            return new PureToolResult(call.Id, false, "invert_match 与 only_matching 不能同时使用：反选没有可输出的命中文本。");
        if (multiline && (wholeLine || invert || onlyMatching))
            return new PureToolResult(call.Id, false,
                "multiline 只支持 word 边界：line、invert_match、only_matching 都需要逐行语义，请去掉 multiline 后重试。");

        // 逐行匹配时含换行的模式永远不会命中：直接说明原因，不返回误导性的"未找到"。
        if (!multiline && PatternSpansLines(pattern, literal))
            return new PureToolResult(call.Id, false,
                "pattern 含换行，逐行匹配永远不会命中；跨行检索请加 multiline: true。");

        // 参数越界不再静默改语义：要么如实报错，要么按上限执行并把裁剪写进页尾提示。
        var notices = new List<string>();
        var contextLines = 0;
        if (args.TryGetProperty("context_lines", out var contextElement) && contextElement.ValueKind != JsonValueKind.Null)
        {
            if (!contextElement.TryGetInt32(out var requestedContext) || requestedContext < 0)
                return new PureToolResult(call.Id, false, "context_lines 必须是 ≥ 0 的整数（上限 20）。");
            contextLines = Math.Min(requestedContext, GrepSearchPage.MaxContextLines);
            if (requestedContext > GrepSearchPage.MaxContextLines)
                notices.Add($"context_lines 上限 {GrepSearchPage.MaxContextLines}，已按 {GrepSearchPage.MaxContextLines} 执行");
        }

        var maxMatches = 100;
        if (args.TryGetProperty("max_matches", out var maxElement) && maxElement.ValueKind != JsonValueKind.Null)
        {
            if (!maxElement.TryGetInt32(out var requestedMax) || requestedMax < 1)
                return new PureToolResult(call.Id, false, $"max_matches 必须是正整数（上限 {GrepSearchPage.MaxMatchesLimit}）。");
            maxMatches = Math.Min(requestedMax, GrepSearchPage.MaxMatchesLimit);
            if (requestedMax > GrepSearchPage.MaxMatchesLimit)
                notices.Add($"max_matches 上限 {GrepSearchPage.MaxMatchesLimit}，已按 {GrepSearchPage.MaxMatchesLimit} 执行");
        }

        var maxFileSize = GrepSearchPage.DefaultFileLimit;
        if (args.TryGetProperty("max_filesize", out var sizeElement) && sizeElement.ValueKind != JsonValueKind.Null &&
            !(sizeElement.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(sizeElement.GetString())) &&
            !(sizeElement.ValueKind == JsonValueKind.Number && sizeElement.TryGetInt64(out var rawSz) && rawSz == 0))
        {
            if (TryReadSize(sizeElement, out var requestedSize)) maxFileSize = requestedSize;
            else return new PureToolResult(call.Id, false,
                "max_filesize 必须是正整数字节数或带 K/M/G 后缀的写法（如 500K、5M）。");
        }

        var outputMode = GrepOutputMode.Content;
        if (args.TryGetProperty("output_mode", out var modeElement) && modeElement.ValueKind != JsonValueKind.Null)
        {
            if (modeElement.ValueKind != JsonValueKind.String)
                return new PureToolResult(call.Id, false, "output_mode 只能是 content、files_with_matches 或 count。");
            var modeText = modeElement.GetString()?.Trim();
            if (!string.IsNullOrEmpty(modeText))
            {
                outputMode = modeText switch
                {
                    "content" => GrepOutputMode.Content,
                    "files_with_matches" => GrepOutputMode.FilesWithMatches,
                    "count" => GrepOutputMode.Count,
                    _ => (GrepOutputMode)(-1)
                };
                if ((int)outputMode < 0)
                    return new PureToolResult(call.Id, false, "output_mode 只能是 content、files_with_matches 或 count。");
            }
        }

        GrepSearchPage.Cursor? cursor = null;
        if (args.TryGetProperty("cursor", out var cursorElement) && cursorElement.ValueKind != JsonValueKind.Null)
        {
            if (cursorElement.ValueKind != JsonValueKind.String)
                return new PureToolResult(call.Id, false, "cursor 无效；请传入同一 output_mode 上页返回的 next_cursor 字符串。");
            var cursorText = cursorElement.GetString()?.Trim();
            if (!string.IsNullOrEmpty(cursorText) && cursorText != "0")
            {
                if (!GrepSearchPage.Cursor.TryParse(cursorText, out var next) ||
                    (next.Line == 0) != (outputMode != GrepOutputMode.Content))
                    return new PureToolResult(call.Id, false, "cursor 无效；请传入同一 output_mode 上页返回的 next_cursor 字符串。");
                cursor = next;
            }
        }

        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var wasTransformed, out var pathError);
        if (targetDir is null) return new PureToolResult(call.Id, false, pathError);

        if (physical && !SecurityReadable(targetDir))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");

        if (physical && !File.Exists(targetDir) && !Directory.Exists(targetDir))
        {
            var resolvedNote = wasTransformed ? $"（解析为 '{targetDir}'）" : string.Empty;
            return new PureToolResult(call.Id, false, $"路径不存在：'{relPath}'{resolvedNote}。");
        }

        var query = new GrepQuery(pattern, ignoreCase, literal, multiline, invert, onlyMatching, word, wholeLine);
        GrepMatcher matcher;
        GrepSearchPage page;
        try
        {
            matcher = new GrepMatcher(query);
            page = new GrepSearchPage(query, maxMatches, contextLines, cursor, outputMode, maxFileSize);
        }
        catch (ArgumentException ex)
        {
            return new PureToolResult(call.Id, false,
                $"正则表达式无效：{ex.Message}\n只想按原文查找（含 ( [ . * 等符号）请加 literal: true。");
        }
        foreach (var notice in notices) page.Note(notice);

        if (!GrepCandidateFilter.TryCreate(ReadStringList(args, "glob"), ReadStringList(args, "type"), out var filter, out var filterError))
            return new PureToolResult(call.Id, false, filterError!);

        request = new(relPath, targetDir, includeIgnored, matcher, page, filter);
        return null;
    }

    private async Task<PureToolResult> ExecuteGrepSearchAsync(PureToolCall call, CancellationToken ct)
    {
        if (ParseGrepRequest(call, physical: true, out var request) is { } error) return error;
        var (_, targetDir, includeIgnored, matcher, page, filter) = request;
        var singleFile = File.Exists(targetDir);
        // 每次检索自带独立上下文：检索根、展示基准与从仓库根到检索根的 .gitignore 分层。
        var scope = CreateSearchScope(singleFile ? Path.GetDirectoryName(targetDir)! : targetDir, includeIgnored);
        var notes = new TraversalNotes();

        try
        {
            if (singleFile)
            {
                if (SecurityReadable(targetDir))
                {
                    var display = scope.Display(targetDir);
                    if (filter.Accept(display))
                        GrepPipeline.RunSingleFile(targetDir, display, page, matcher, ct);
                }
            }
            else
            {
                // 专用线程跑消费端：工作线程要用线程池，消费端占住池线程会在小机器上诱发饥饿注入延迟。
                await Task.Factory.StartNew(
                    () => GrepPipeline.Run(this, scope, filter, includeIgnored, page, matcher, notes, ct),
                    ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new PureToolResult(call.Id, false,
                "正则匹配超时（灾难性回溯），搜索已中止。请简化正则表达式后重试。");
        }

        return FormatGrepPage(call, page, notes);
    }

    private static PureToolResult FormatGrepPage(PureToolCall call, GrepSearchPage page, TraversalNotes notes)
    {
        page.NoteTraversal(notes);
        if (page.CursorNotReached)
            return new PureToolResult(call.Id, false, "cursor 已失效或不在本次检索范围内；请从第一页重新搜索。");
        if (page.CursorInvalid)
            return new PureToolResult(call.Id, false, "cursor 指向的行已不存在（文件变短了）；请从第一页重新搜索。");
        return new PureToolResult(call.Id, true, page.Format());
    }

    private static bool IsGrepParameter(string name) => name is
        "pattern" or "literal" or "multiline" or "path" or "file_path" or "glob" or "type" or "ignore_case" or "word" or "line" or
        "invert_match" or "only_matching" or "output_mode" or "context_lines" or "max_matches" or "max_filesize" or
        "include_ignored" or "cursor";

    private static bool ReadBool(JsonElement args, string name) =>
        args.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.True;

    /// <summary>接受字符串或字符串数组；null 与空串被丢弃。</summary>
    private static List<string> ReadStringList(JsonElement args, string name)
    {
        var values = new List<string>();
        if (!args.TryGetProperty(name, out var element)) return values;
        switch (element.ValueKind)
        {
            case JsonValueKind.String when element.GetString() is { Length: > 0 } single:
                values.Add(single);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                        values.Add(text);
                break;
        }
        return values;
    }

    /// <summary>rg --max-filesize：字节数或 500K / 5M / 1G 写法。</summary>
    internal static bool TryReadSize(JsonElement element, out long bytes)
    {
        bytes = 0;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number))
        {
            if (number <= 0) return false;
            bytes = number;
            return true;
        }
        if (element.ValueKind != JsonValueKind.String) return false;
        var text = element.GetString()!.Trim();
        if (text.Length == 0) return false;
        var multiplier = 1L;
        if (char.ToUpperInvariant(text[^1]) is 'K' or 'M' or 'G')
        {
            multiplier = char.ToUpperInvariant(text[^1]) switch { 'K' => 1L << 10, 'M' => 1L << 20, _ => 1L << 30 };
            text = text[..^1].TrimEnd('B', 'b');
        }
        return long.TryParse(text, out var value) && value > 0 && (bytes = value * multiplier) > 0;
    }

    /// <summary>
    /// 逐行模式下 pattern 能否跨行：原文换行，或正则里未被转义的 <c>\n</c> / <c>\r</c>。
    /// （<c>\s</c> 等字符类在逐行文本里本来就碰不到换行，不算。）
    /// </summary>
    internal static bool PatternSpansLines(string pattern, bool literal)
    {
        if (pattern.AsSpan().IndexOfAny('\n', '\r') >= 0) return true;
        if (literal) return false;
        for (var i = 0; i < pattern.Length - 1; i++)
        {
            if (pattern[i] != '\\') continue;
            if (pattern[i + 1] is 'n' or 'r') return true;
            i++; // 跳过被转义的字符：\\n 是反斜杠 + n
        }
        return false;
    }
}
