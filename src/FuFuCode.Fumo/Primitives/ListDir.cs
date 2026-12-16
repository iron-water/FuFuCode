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
            "列出目录直接子项（[DIR]/[FILE]，不递归）。找文件用 glob_files，搜内容用 grep_search。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "目录路径（支持 file_path 别名），默认工作区根" },
                    "offset": { "type": "integer", "description": "起始偏移（0 起），用于分页" },
                    "limit": { "type": "integer", "description": "最大条数（支持 max_results），默认 500，上限 2000" }
                }
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => Task.Run(() => d.ExecuteListDir(c, t), t));

    private PureToolResult ExecuteListDir(PureToolCall call, CancellationToken ct)
    {
        var relPath = ".";
        var offset = 0;
        var limit = 500;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
            if (!ToolJsonArgs.TryGetOptionalString(root, out var parsedPath, out var pathErr, trim: true, "path", "file_path"))
                return new PureToolResult(call.Id, false, pathErr!);
            if (parsedPath is not null)
                relPath = parsedPath;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var offsetRaw, out var offErr, "offset"))
                return new PureToolResult(call.Id, false, offErr!);
            if (offsetRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'offset' 必须是非负整数。");
            offset = offsetRaw ?? 0;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var limitRaw, out var limErr, "limit", "max_results"))
                return new PureToolResult(call.Id, false, limErr!);
            if (limitRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'limit' 必须是正整数。");
            if (limitRaw is > 0)
                limit = Math.Min(limitRaw.Value, 2000);
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var wasTransformed, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (!SecurityReadable(target))
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");

        if (!Directory.Exists(target))
        {
            if (File.Exists(target))
                return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'（该路径是文件而非目录；查看文件内容请改用 read_file）。");
            if (PlatformFs.TryReadLinkTarget(target) is not null)
                return new PureToolResult(call.Id, false, $"目录链接指向不存在的目标：'{relPath}'。");
            var resolvedNote = wasTransformed ? $"（解析为 '{target}'）" : string.Empty;
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'{resolvedNote}。");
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
            return new PureToolResult(call.Id, false, $"无法读取目录 '{relPath}'：{ex.Message}");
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
            return new PureToolResult(call.Id, true,
                skipped > 0 && offset > 0 ? $"（offset {offset} 超出目录条目总数 {skipped}）" : "（空目录）");
        }
        if (hasMore)
        {
            var nextOffset = offset + lines.Count;
            lines.Add($"[列表已截断，仅显示前 {lines.Count} 项{(offset > 0 ? $"（offset={offset}）" : "")}；继续翻页请传 offset: {nextOffset}]");
        }

        return new PureToolResult(call.Id, true, string.Join("\n", lines));
    }
}
