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
    private static readonly Primitive ListDir = new(new(new("list_dir",
            "列出目录直接子项（[DIR]/[FILE]，不递归），支持单目录 path 或批量并行 paths[]。找文件用 glob_files，搜内容用 grep_search。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "[单目录] 目录路径（支持 file_path 别名），默认工作区根" },
                    "paths": {
                        "type": "array",
                        "description": "[批量] 多目录并行列出（与 path 二选一）；元素可为路径字符串或 { path, offset?, limit? } 对象",
                        "items": { "type": ["string", "object"] }
                    },
                    "offset": { "type": "integer", "description": "起始偏移（0 起），用于分页" },
                    "limit": { "type": "integer", "description": "最大条数（支持 max_results），默认 500，上限 2000" }
                }
            }
            """), ToolEffect.Read, PathArgument: "path")
    {
        CustomClaims = BuildListDirClaims,
    },
        static (d, c, t) => d.ExecuteListDirAsync(c, t));

    private sealed record ListDirSpec(string RelPath, int Offset, int Limit);

    private static IReadOnlyList<ResourceClaim> BuildListDirClaims(PureToolCall call, string root) =>
        BuildMultiOrSingleReadClaims(call, root, stripLineSelector: false);

    private static PureToolResult? TryParseListDirSpecs(string callId, string argumentsJson, List<ListDirSpec> specs)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(callId, false, "工具参数必须是 JSON 对象。");

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var defaultOffsetRaw, out var offErr, "offset"))
                return new PureToolResult(callId, false, offErr!);
            if (defaultOffsetRaw is < 0)
                return new PureToolResult(callId, false, "参数 'offset' 必须是非负整数。");
            var defaultOffset = defaultOffsetRaw ?? 0;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var defaultLimitRaw, out var limErr, "limit", "max_results"))
                return new PureToolResult(callId, false, limErr!);
            if (defaultLimitRaw is < 0)
                return new PureToolResult(callId, false, "参数 'limit' 必须是正整数。");
            var defaultLimit = defaultLimitRaw is > 0 ? Math.Min(defaultLimitRaw.Value, 2000) : 500;

            JsonElement batchElem = default;
            string? batchPropName = null;
            var hasEmptyBatch = false;
            foreach (var prop in (ReadOnlySpan<string>)["paths", "files"])
            {
                if (root.TryGetProperty(prop, out var elem) && elem.ValueKind != JsonValueKind.Null)
                {
                    if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() == 0)
                    {
                        hasEmptyBatch = true;
                        batchPropName ??= prop;
                        continue;
                    }
                    batchElem = elem;
                    batchPropName = prop;
                    break;
                }
            }

            var hasBatch = batchPropName is not null && batchElem.ValueKind != JsonValueKind.Undefined;
            var hasPath = ToolJsonArgs.HasAnyMeaningfulString(root, "path", "file_path");
            if (hasBatch && hasPath)
                return new PureToolResult(callId, false, $"path 与 {batchPropName} 不能同时提供，请二选一。");

            if (hasBatch)
            {
                if (batchElem.ValueKind != JsonValueKind.Array || batchElem.GetArrayLength() == 0)
                    return new PureToolResult(callId, false, $"{batchPropName} 必须是非空数组。");

                var idx = 0;
                foreach (var item in batchElem.EnumerateArray())
                {
                    var itemPrefix = $"{batchPropName}[{idx}] ";
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var p = item.GetString()?.Trim();
                        specs.Add(new(string.IsNullOrEmpty(p) ? "." : p, defaultOffset, defaultLimit));
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        if (!ToolJsonArgs.TryGetOptionalString(item, out var p, out var itemPathErr, trim: true, "path", "file_path"))
                            return new PureToolResult(callId, false, $"{itemPrefix}{itemPathErr}");
                        if (!ToolJsonArgs.TryGetOptionalInt(item, out var itemOffsetRaw, out var itemOffErr, "offset"))
                            return new PureToolResult(callId, false, $"{itemPrefix}{itemOffErr}");
                        if (itemOffsetRaw is < 0)
                            return new PureToolResult(callId, false, $"{itemPrefix}参数 'offset' 必须是非负整数。");
                        if (!ToolJsonArgs.TryGetOptionalInt(item, out var itemLimitRaw, out var itemLimErr, "limit", "max_results"))
                            return new PureToolResult(callId, false, $"{itemPrefix}{itemLimErr}");
                        if (itemLimitRaw is < 0)
                            return new PureToolResult(callId, false, $"{itemPrefix}参数 'limit' 必须是正整数。");
                        var itemLimit = itemLimitRaw is > 0 ? Math.Min(itemLimitRaw.Value, 2000) : defaultLimit;
                        specs.Add(new(string.IsNullOrEmpty(p) ? "." : p, itemOffsetRaw ?? defaultOffset, itemLimit));
                    }
                    else
                    {
                        return new PureToolResult(callId, false, $"{itemPrefix}必须是目录路径字符串或对象。");
                    }
                    idx++;
                }
                return null;
            }

            if (!ToolJsonArgs.TryGetOptionalString(root, out var parsedPath, out var pathErr, trim: true, "path", "file_path"))
                return new PureToolResult(callId, false, pathErr!);
            if (hasEmptyBatch && string.IsNullOrEmpty(parsedPath))
                return new PureToolResult(callId, false, $"{batchPropName} 必须是非空数组。");

            specs.Add(new(string.IsNullOrEmpty(parsedPath) ? "." : parsedPath, defaultOffset, defaultLimit));
            return null;
        }
        catch (JsonException ex)
        {
            return new PureToolResult(callId, false, $"参数 JSON 无效：{ex.Message}");
        }
    }

    private static PureToolResult FormatBatchListDirResult(
        string callId, IReadOnlyList<ListDirSpec> specs, IReadOnlyList<PureToolResult> results)
    {
        if (specs.Count == 1) return results[0];
        var succeeded = results.Count(r => r.Success);
        var failed = results.Count - succeeded;
        var sb = new StringBuilder();
        if (failed > 0)
            sb.Append($"[批量列出 {specs.Count} 个目录（成功 {succeeded}，失败 {failed}）]\n\n");
        for (var i = 0; i < specs.Count; i++)
        {
            if (i > 0) sb.Append("\n\n");
            var header = results[i].Success
                ? $"=== {specs[i].RelPath} ==="
                : $"=== {specs[i].RelPath} [失败] ===";
            sb.Append(header).Append('\n').Append(results[i].Content);
        }
        return new PureToolResult(callId, succeeded > 0, sb.ToString());
    }

    private async Task<PureToolResult> ExecuteListDirAsync(PureToolCall call, CancellationToken ct)
    {
        var specs = new List<ListDirSpec>();
        if (TryParseListDirSpecs(call.Id, call.ArgumentsJson, specs) is { } parseErr)
            return parseErr;

        if (specs.Count == 1)
            return await Task.Run(() => ExecuteSingleListDir(call.Id, specs[0], ct), ct).ConfigureAwait(false);

        var results = new PureToolResult[specs.Count];
        using var gate = new SemaphoreSlim(Math.Min(specs.Count, BatchReadMaxConcurrency));
        var tasks = new Task[specs.Count];
        for (var i = 0; i < specs.Count; i++)
        {
            var idx = i;
            var spec = specs[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    results[idx] = ExecuteSingleListDir(call.Id, spec, ct);
                }
                finally
                {
                    gate.Release();
                }
            }, ct);
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return FormatBatchListDirResult(call.Id, specs, results);
    }

    private PureToolResult ExecuteSingleListDir(string callId, ListDirSpec spec, CancellationToken ct)
    {
        var relPath = spec.RelPath;
        var offset = spec.Offset;
        var limit = spec.Limit;

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var wasTransformed, out var error);
        if (target is null) return new PureToolResult(callId, false, error);

        if (!SecurityReadable(target))
            return new PureToolResult(callId, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");

        if (!Directory.Exists(target))
        {
            if (File.Exists(target))
                return new PureToolResult(callId, false, $"目录不存在：'{relPath}'（该路径是文件而非目录；查看文件内容请改用 read_file）。");
            if (PlatformFs.TryReadLinkTarget(target) is not null)
                return new PureToolResult(callId, false, $"目录链接指向不存在的目标：'{relPath}'。");
            var resolvedNote = wasTransformed ? $"（解析为 '{target}'）" : string.Empty;
            return new PureToolResult(callId, false, $"目录不存在：'{relPath}'{resolvedNote}。");
        }

        FileSystemInfo[] entries;
        try
        {
            // 一次枚举拿到类型属性，不再逐项 stat。
            entries = new DirectoryInfo(target).GetFileSystemInfos()
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new PureToolResult(callId, false, $"无法读取目录 '{relPath}'：{ex.Message}");
        }

        // 先过安全策略再计数，截断提示只在确有未显示的可读条目时出现。
        var lines = new List<string>(Math.Min(entries.Length, limit + 1));
        var skipped = 0;
        var hasMore = false;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!SecurityReadable(entry.FullName)) continue;
            if (skipped < offset) { skipped++; continue; }
            if (lines.Count == limit) { hasMore = true; break; }
            lines.Add((entry is DirectoryInfo ? "[DIR]  " : "[FILE] ") + entry.Name);
        }
        if (lines.Count == 0)
        {
            return new PureToolResult(callId, true,
                skipped > 0 && offset > 0 ? $"（offset {offset} 超出目录条目总数 {skipped}）" : "（空目录）");
        }
        if (hasMore)
        {
            var nextOffset = offset + lines.Count;
            lines.Add($"[列表已截断，仅显示前 {lines.Count} 项{(offset > 0 ? $"（offset={offset}）" : "")}；继续翻页请传 offset: {nextOffset}]");
        }

        return new PureToolResult(callId, true, string.Join("\n", lines));
    }
}
