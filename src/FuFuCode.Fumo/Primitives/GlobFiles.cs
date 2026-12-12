using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive GlobFiles = new(new(new("glob_files",
            "递归按通配符找文件，遵守 .gitignore，返回相对路径。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string", "description": "如 **/*.cs、*.{ts,tsx}；可相对 path 书写" },
                    "path": { "type": "string", "description": "起始目录，默认工作区根" },
                    "max_results": { "type": "integer", "description": "默认 100" },
                    "include_ignored": { "type": "boolean", "description": "也找 .gitignore 忽略的文件与 bin/obj/node_modules 等默认排除目录，默认 false" }
                },
                "required": ["pattern"]
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => Task.Run(() => d.ExecuteGlobFiles(c, t), t));

    private PureToolResult ExecuteGlobFiles(PureToolCall call, CancellationToken ct)
    {
        using var span = PerfTracer.Step("tool.glob", "tool", "glob_files");
        var relPath = ".";
        var pattern = "*";
        var maxResults = 100;
        var includeIgnored = false;

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("pattern", out var patElem) && patElem.GetString() is { } p && !string.IsNullOrWhiteSpace(p))
                pattern = p;
            if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } path)
                relPath = path;
            if (doc.RootElement.TryGetProperty("max_results", out var mrElem) && mrElem.TryGetInt32(out var mr) && mr > 0)
                maxResults = Math.Min(mr, 1000);
            includeIgnored = doc.RootElement.TryGetProperty("include_ignored", out var iiElem) && iiElem.ValueKind == JsonValueKind.True;
        }
        catch (JsonException ex)
        {
            span.Fail("invalid_arguments");
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        span.Tag("path", relPath);
        span.Tag("pattern", pattern);
        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (targetDir is null) { span.Fail("path_rejected"); return new PureToolResult(call.Id, false, error); }

        if (!Directory.Exists(targetDir))
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");

        var globMatcher = BuildWildcardMatcher(pattern);
        if (ReferenceEquals(globMatcher, NeverMatch))
            return new PureToolResult(call.Id, false, $"无效的通配符模式：'{pattern}'。");
        var filter = globMatcher is null
            ? CandidateFilter.All
            : new WildcardCandidateFilter(globMatcher, GlobPrefix.Literal(pattern));
        // 与 grep_search 共用同一套检索上下文：起点自己的 .gitignore 与仓库祖先规则都要生效。
        var scope = CreateSearchScope(targetDir, includeIgnored);
        var notes = new TraversalNotes();

        var matched = new List<string>();
        var truncated = false;
        {
            using var scanSpan = PerfTracer.Step("tool.glob.scan");
            foreach (var (_, display) in EnumerateDirectoryCandidates(scope, filter, includeIgnored, notes, ct))
            {
                // 多看一条再截断：恰好 max_results 条时不误报"已截断"。
                if (matched.Count == maxResults) { truncated = true; break; }
                matched.Add(display);
            }
            matched.Sort(StringComparer.Ordinal);
            scanSpan.Tag("matched", matched.Count);
            scanSpan.Tag("truncated", truncated);
        }

        if (matched.Count == 0)
        {
            var miss = new StringBuilder("未找到匹配文件。");
            AppendTraversalNotes(miss, notes);
            return new PureToolResult(call.Id, true, miss.ToString());
        }

        var output = new StringBuilder(string.Join("\n", matched));
        if (truncated)
            output.Append(
                $"\n[已达到最大数量（{maxResults} 条），列表被截断。收窄方式：让 pattern 更具体（如 src/**/*.cs）、" +
                "指定更小的 path，或提高 max_results 后重试]");
        AppendTraversalNotes(output, notes);

        return new PureToolResult(call.Id, true, output.ToString());
    }

    /// <summary>默认排除目录与目录符号链接不再静默跳过：跳过数量写进结果，避免"未找到"被误读成"不存在"。</summary>
    private static void AppendTraversalNotes(StringBuilder output, TraversalNotes notes)
    {
        if (notes.ExcludedDirectories > 0)
            output.Append($"\n[已跳过 {notes.ExcludedDirectories} 个默认排除目录（bin、obj、node_modules、target 等）；" +
                          "需要检索它们请加 include_ignored: true]");
        if (notes.LinkedDirectories > 0)
            output.Append($"\n[已跳过 {notes.LinkedDirectories} 个目录符号链接/联接（不跟随，避免越出检索范围或成环）]");
    }
}
