using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private const int WriteFileMaxResultChars = 100 * 1024;
    private const int WriteFileFullInspectBytes = 16 * 1024 * 1024;
    private const int WriteFileSampleBytes = 256 * 1024;
    private const int MaxWriteDiffPreviewChars = 24 * 1024;
    private const int MaxEditableFileBytes = int.MaxValue;

    private static readonly UTF8Encoding Utf8NoBom = TextFileEncoding.Utf8NoBom;

    private static readonly Primitive WriteFile = new(new(new("write_file",
            "新建、覆盖或追加写入文件（自动建父目录，返回 diff；已有文件局部修改优先 edit_file）。支持单文件 path/content 或批量 files[]。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "[单文件] 目标路径（支持 file_path 别名）" },
                    "content": { "type": "string", "description": "[单文件] 完整内容（或 append=true 时追加内容）" },
                    "append": { "type": "boolean", "description": "[单文件] true 追加到末尾，默认 false 覆盖" },
                    "files": {
                        "type": "array",
                        "description": "[批量] 多文件写入（与 path/content 二选一）",
                        "items": {
                            "type": "object",
                            "properties": {
                                "path": { "type": "string", "description": "目标路径（支持 file_path）" },
                                "content": { "type": "string", "description": "文件内容" },
                                "append": { "type": "boolean", "description": "true 追加，默认 false 覆盖" }
                            },
                            "required": ["path", "content"]
                        }
                    }
                }
            }
            """), ToolEffect.Write, PathArgument: "path")
    {
        MaxResultChars = WriteFileMaxResultChars,
        CustomClaims = BuildWriteFileClaims,
    },
        static (d, c, t) => d.ExecuteWriteFileAsync(c, t));

    private static IReadOnlyList<ResourceClaim> BuildWriteFileClaims(PureToolCall call, string root)
        => BuildMultiOrSingleWriteClaims(call, root, allowFilesArray: true);

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static IReadOnlyList<ResourceClaim> BuildMultiOrSingleWriteClaims(PureToolCall call, string root, bool allowFilesArray)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [new("*", ResourceAccess.Barrier)];

            var keys = new HashSet<string>(PathComparer);
            if (allowFilesArray &&
                doc.RootElement.TryGetProperty("files", out var filesElem) &&
                filesElem.ValueKind == JsonValueKind.Array &&
                filesElem.GetArrayLength() > 0)
            {
                foreach (var item in filesElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        ToolJsonArgs.ReadOptionalString(item, "path", "file_path")?.Trim() is not { Length: > 0 } pStr)
                        return [new("*", ResourceAccess.Barrier)];
                    keys.Add(KernelPathResolver.ResolveRealPath(KernelPathResolver.ResolvePath(pStr, root)));
                }
                return keys.Count > 0
                    ? keys.OrderBy(k => k, PathComparer).Select(k => new ResourceClaim(k, ResourceAccess.Write)).ToArray()
                    : [new("*", ResourceAccess.Barrier)];
            }

            if (ToolJsonArgs.ReadOptionalString(doc.RootElement, "path", "file_path")?.Trim() is { Length: > 0 } sp)
            {
                return [new(KernelPathResolver.ResolveRealPath(KernelPathResolver.ResolvePath(sp, root)), ResourceAccess.Write)];
            }
            return [new("*", ResourceAccess.Barrier)];
        }
        catch
        {
            return [new("*", ResourceAccess.Barrier)];
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool IsWindowsReservedDeviceName(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return true;
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        return !string.IsNullOrEmpty(stem) && WindowsReservedDeviceNames.Contains(stem);
    }

    private static string? CheckTargetWritableKind(string writeTarget, string displayPath, string verb)
    {
        if (IsWindowsReservedDeviceName(writeTarget))
            return $"'{displayPath}' 指向系统保留设备名，不能{verb}。";
        if (Directory.Exists(writeTarget))
            return $"'{displayPath}' 是目录，不能用{verb}操作。";
        if (File.Exists(writeTarget))
        {
            try
            {
                if (File.GetAttributes(writeTarget).HasFlag(FileAttributes.Device))
                    return $"'{displayPath}' 不是普通文件（设备或特殊句柄），不能{verb}。";
            }
            catch (IOException ex)
            {
                return $"无法检查 '{displayPath}' 属性：{ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"无法检查 '{displayPath}' 属性：{ex.Message}";
            }
        }
        return null;
    }

    // 同进程所有会话共享；按路径字典序加锁以避免多文件并行批写互相死锁。
    private static readonly object PathLocksGate = new();
    private static readonly Dictionary<string, PathLock> PathLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class PathLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class PathLease(string path, PathLock entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            // 幂等：重复 Dispose 不能二次 Release 或把引用计数减成负数。
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            entry.Semaphore.Release();
            ReleasePathReference(path, entry);
        }
    }

    private sealed class MultiPathLease(List<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (var i = leases.Count - 1; i >= 0; i--)
                leases[i].Dispose();
        }
    }

    private static void ReleasePathReference(string path, PathLock entry)
    {
        lock (PathLocksGate)
        {
            if (--entry.Users != 0) return;
            PathLocks.Remove(path);
            entry.Semaphore.Dispose();
        }
    }

    private static Task<IDisposable> AcquirePathAsync(string target, CancellationToken ct) =>
        AcquirePathsAsync([target], ct);

    private static async Task<IDisposable> AcquirePathsAsync(IEnumerable<string> targets, CancellationToken ct)
    {
        var keys = targets
            .Select(ResolveRealPath)
            .Distinct(PathComparer)
            .OrderBy(p => p, PathComparer)
            .ToArray();

        var leases = new List<IDisposable>(keys.Length);
        try
        {
            foreach (var key in keys)
            {
                PathLock entry;
                lock (PathLocksGate)
                {
                    if (!PathLocks.TryGetValue(key, out entry!)) PathLocks[key] = entry = new PathLock();
                    entry.Users++;
                }
                try
                {
                    await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                    leases.Add(new PathLease(key, entry));
                }
                catch
                {
                    ReleasePathReference(key, entry);
                    throw;
                }
            }
            return new MultiPathLease(leases);
        }
        catch
        {
            for (var i = leases.Count - 1; i >= 0; i--)
                leases[i].Dispose();
            throw;
        }
    }

    private static string ResolveWriteTarget(string target)
    {
        var resolved = ResolveRealPath(target);
        try
        {
            var info = new FileInfo(resolved);
            if (info.LinkTarget is not null)
                return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? resolved;
        }
        catch
        {
        }
        return resolved;
    }

    private async Task<WriteCommitOutcome> WriteTextAtomicWithTargetAsync(
        string target, string content, Encoding encoding, bool existedHint, CancellationToken ct)
    {
        var (bytes, actualEncoding, upgradedToUtf8) = TextFileEncoding.EncodeWithPreamble(content, encoding, includePreamble: true);
        await WriteBytesAtomicAsync(target, bytes, existedHint, ct).ConfigureAwait(false);
        return new WriteCommitOutcome(bytes.Length, actualEncoding, upgradedToUtf8);
    }

    private Task WriteAllTextAtomicAsync(string target, string content, Encoding encoding, CancellationToken ct) =>
        WriteTextAtomicWithTargetAsync(target, content, encoding, File.Exists(ResolveWriteTarget(target)), ct);

    private async Task WriteBytesAtomicAsync(string target, byte[] bytes, bool existedHint, CancellationToken ct)
    {
        var writeTarget = ResolveWriteTarget(target);
        var literalAction = SecurityEvaluator?.FileAction(target, "write");
        var resolvedAction = !string.Equals(writeTarget, target, PathComparison)
            ? SecurityEvaluator?.FileAction(writeTarget, "write")
            : literalAction;
        if (literalAction == Security.SecurityAction.Deny ||
            resolvedAction == Security.SecurityAction.Deny ||
            (literalAction == Security.SecurityAction.Allow && resolvedAction == Security.SecurityAction.Ask))
            throw new UnauthorizedAccessException("安全策略禁止未经审批写入目标路径。");

        var writeDir = Path.GetDirectoryName(writeTarget);
        if (!string.IsNullOrEmpty(writeDir) && !Directory.Exists(writeDir))
            Directory.CreateDirectory(writeDir);

        // POSIX 语义对齐：Linux File.Replace 只执行 rename(2)，不会保留原文件的 +x 可执行位或 0600 私密权限。
        // 先读取目标文件权限（屏蔽 SUID/SGID），在创建临时文件时直接以该权限落盘，消除 0644 暴露窗口。
        var preservedMode = !OperatingSystem.IsWindows() ? PlatformFs.ReadPreservableMode(writeTarget) : null;
        var temp = writeTarget + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            if (!OperatingSystem.IsWindows() && preservedMode is { } mode)
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = mode,
                };
                await using (var stream = new FileStream(temp, options))
                {
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                }
                PlatformFs.ApplyPreservedMode(temp, mode);
            }
            else
            {
                await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            }
            if (existedHint && File.Exists(writeTarget))
            {
                try
                {
                    // File.Replace 在 Windows 下调用 ReplaceFileW，保留原文件 DACL、时间戳与属性，同时不破坏指向它的符号链接。
                    File.Replace(temp, writeTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (Exception ex) when (ex is FileNotFoundException or PlatformNotSupportedException or IOException)
                {
                    File.Move(temp, writeTarget, overwrite: true);
                }
            }
            else
            {
                File.Move(temp, writeTarget, overwrite: true);
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed record WriteCommitOutcome(int BytesWritten, Encoding ActualEncoding, bool UpgradedToUtf8);

    private sealed record ExistingFileInspect(
        bool Existed,
        long LengthBytes,
        Encoding Encoding,
        string? LineEnding,
        string? FullText,
        int? PreviousLines,
        bool BinaryOrLargeSkippedDiff);

    private static int CountTextLines(string text)
    {
        if (text.Length == 0) return 0;
        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && i < text.Length - 1) lines++;
        }
        return lines;
    }

    private static string? DetectMajorityLineEnding(string text)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') crlf++;
            else lf++;
        }
        if (crlf == 0 && lf == 0) return null;
        return crlf >= lf ? "\r\n" : "\n";
    }

    private static async Task<ExistingFileInspect> InspectExistingForWriteAsync(string writeTarget, CancellationToken ct)
    {
        if (!File.Exists(writeTarget))
            return new(false, 0, Utf8NoBom, null, null, null, false);

        var info = new FileInfo(writeTarget);
        if (info.Length == 0)
            return new(true, 0, Utf8NoBom, null, string.Empty, 0, false);

        if (info.Length <= WriteFileFullInspectBytes)
        {
            var (existingBytes, tooLarge) = await ReadFileBytesBoundedAsync(writeTarget, WriteFileFullInspectBytes, ct).ConfigureAwait(false);
            if (!tooLarge && existingBytes is not null)
            {
                if (TextFileEncoding.TryDecode(existingBytes) is { } decoded)
                {
                    return new(true, existingBytes.Length, decoded.Encoding, DetectMajorityLineEnding(decoded.Text),
                        decoded.Text, CountTextLines(decoded.Text), false);
                }
                return new(true, existingBytes.Length, TextFileEncoding.DetectBomEncoding(existingBytes) ?? Utf8NoBom, null, null, null, true);
            }
        }

        // 大文件：仅采样头部检测 BOM / UTF-8 / 兼容代码页 / CRLF 风格，避免读爆内存也不退化瞎猜。
        var (sampleBytes, _) = await ReadFileBytesBoundedAsync(writeTarget, WriteFileSampleBytes, ct).ConfigureAwait(false);
        sampleBytes ??= [];
        var encoding = TextFileEncoding.DetectBomEncoding(sampleBytes);
        string? eol = null;
        if (encoding is not null)
        {
            try
            {
                var sampleLen = TextFileEncoding.TrimTrailingIncompleteBomChars(sampleBytes, encoding);
                var sampleText = encoding.GetString(sampleBytes, encoding.Preamble.Length, Math.Max(0, sampleLen - encoding.Preamble.Length));
                eol = DetectMajorityLineEnding(sampleText);
            }
            catch
            {
            }
        }
        else if (!sampleBytes.AsSpan().Contains((byte)0))
        {
            var utf8Len = TextFileEncoding.TrimTrailingIncompleteUtf8(sampleBytes);
            var sampleSlice = sampleBytes.AsSpan(0, utf8Len);
            try
            {
                var utf8Sample = TextFileEncoding.Utf8NoBomStrict.GetString(sampleSlice);
                encoding = Utf8NoBom;
                eol = DetectMajorityLineEnding(utf8Sample);
            }
            catch (DecoderFallbackException)
            {
                var fallbackSample = sampleBytes.AsSpan(0, TextFileEncoding.TrimTrailingIncompleteDbcs(sampleBytes));
                if (TextFileEncoding.TryDecodeFallbackCodePage(fallbackSample) is { } fb)
                {
                    encoding = fb.Encoding;
                    eol = DetectMajorityLineEnding(fb.Text);
                }
            }
        }

        return new(true, info.Length, encoding ?? Utf8NoBom, eol, null, null, true);
    }

    private static string ApplyLineEndingConvention(string text, string? targetEol)
    {
        if (targetEol is null || !text.Contains('\n')) return text;
        if (targetEol == "\r\n")
            return text.Contains('\r') ? text : text.Replace("\n", "\r\n");
        return text.Replace("\r\n", "\n");
    }

    private static string DescribeEncodingName(Encoding encoding) => TextFileEncoding.DescribeEncodingName(encoding);

    private static string FormatConventionsNote(ExistingFileInspect inspect, Encoding actualEncoding, bool upgradedToUtf8, string? appliedEol)
    {
        var notes = new List<string>(3);
        if (upgradedToUtf8)
            notes.Add($"新增字符超出 {DescribeEncodingName(inspect.Encoding)} 范围，已自动转为无 BOM UTF-8");
        else if (inspect.Existed && actualEncoding.CodePage != 65001)
            notes.Add($"保留原 {DescribeEncodingName(actualEncoding)} 编码");
        else if (inspect.Existed && actualEncoding.Preamble.Length > 0)
            notes.Add($"保留原 {DescribeEncodingName(actualEncoding)}");

        if (inspect.Existed && appliedEol is not null)
            notes.Add($"保留原 {(appliedEol == "\r\n" ? "CRLF" : "LF")} 行尾");

        return notes.Count == 0 ? string.Empty : "，" + string.Join("，", notes);
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadFileBytesBoundedAsync(
        string path, int maxBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        if (stream.CanSeek && stream.Length > maxBytes)
            return (null, true);

        using var ms = stream.CanSeek && stream.Length is > 0 and <= int.MaxValue
            ? new MemoryStream((int)Math.Min(stream.Length, maxBytes))
            : new MemoryStream();
        var buffer = new byte[Math.Min(64 * 1024, Math.Max(1, maxBytes))];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return (null, true);
            ms.Write(buffer, 0, read);
        }
        return (ms.ToArray(), false);
    }

    private sealed record WriteSpec(string RelPath, string Content, bool Append, string Target, string WriteTarget);

    private PureToolResult? ParseWriteRequests(PureToolCall call, List<WriteSpec> specs)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

        var root = doc.RootElement;
        var hasFilesProp = root.TryGetProperty("files", out var filesElem) && filesElem.ValueKind != JsonValueKind.Null;
        var hasEmptyFilesArray = hasFilesProp && filesElem.ValueKind == JsonValueKind.Array && filesElem.GetArrayLength() == 0;
        var hasFiles = hasFilesProp && !hasEmptyFilesArray;
        var hasPath = ToolJsonArgs.HasAnyMeaningfulString(root, "path", "file_path");
        var hasMeaningfulContent = ToolJsonArgs.HasMeaningfulString(root, "content");

        if (hasFiles && (hasPath || hasMeaningfulContent))
            return new PureToolResult(call.Id, false, "path/content 与 files 不能同时提供，请二选一。");

        if (hasFiles)
        {
            if (filesElem.ValueKind != JsonValueKind.Array || filesElem.GetArrayLength() == 0)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");
            var idx = 0;
            foreach (var item in filesElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"files[{idx}] 必须是对象。");
                if (!ToolJsonArgs.TryGetOptionalString(item, out var fp, out var fpErr, trim: true, "path", "file_path"))
                    return new PureToolResult(call.Id, false, $"files[{idx}] {fpErr}");
                if (string.IsNullOrEmpty(fp))
                    return new PureToolResult(call.Id, false, $"files[{idx}] 缺少必需参数 'path'。");
                if (!item.TryGetProperty("content", out var fcElem) || fcElem.ValueKind != JsonValueKind.String ||
                    fcElem.GetString() is not { } fc)
                    return new PureToolResult(call.Id, false, $"files[{idx}] 缺少必需参数 'content'（字符串）。");
                var appendItem = item.TryGetProperty("append", out var faElem) && faElem.ValueKind == JsonValueKind.True;
                var t = ResolveWritablePath(fp, out var err);
                if (t is null) return new PureToolResult(call.Id, false, $"files[{idx}] {err}");
                specs.Add(new(fp, fc, appendItem, t, ResolveWriteTarget(t)));
                idx++;
            }
        }
        else
        {
            var hasContentProp = root.TryGetProperty("content", out var contentElem) && contentElem.ValueKind != JsonValueKind.Null;
            if (!ToolJsonArgs.TryGetOptionalString(root, out var relPath, out var pathErr, trim: true, "path", "file_path"))
                return new PureToolResult(call.Id, false, pathErr!);
            if (hasEmptyFilesArray && relPath is null && !hasContentProp)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");
            if (string.IsNullOrEmpty(relPath))
                return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");
            if (!hasContentProp || contentElem.ValueKind != JsonValueKind.String || contentElem.GetString() is not { } content)
                return new PureToolResult(call.Id, false, "缺少必需参数 'content'（字符串）。");
            var append = root.TryGetProperty("append", out var appElem) && appElem.ValueKind == JsonValueKind.True;
            var target = ResolveWritablePath(relPath, out var error);
            if (target is null) return new PureToolResult(call.Id, false, error);
            specs.Add(new(relPath, content, append, target, ResolveWriteTarget(target)));
        }

        return null;
    }

    private async Task<PureToolResult> ExecuteWriteFileAsync(PureToolCall call, CancellationToken ct)
    {
        var specs = new List<WriteSpec>();
        if (ParseWriteRequests(call, specs) is { } error) return error;
        using var lease = await AcquirePathsAsync(specs.Select(s => s.Target), ct).ConfigureAwait(false);

        // 先对全部目标做类型与权限预检，避免批写半途失败留下半成品。
        foreach (var spec in specs)
        {
            if (CheckTargetWritableKind(spec.WriteTarget, spec.RelPath, "写入") is { } kindError)
                return new PureToolResult(call.Id, false, kindError);
            if (SecurityEvaluator?.FileAction(spec.Target, "write") == Security.SecurityAction.Deny ||
                (!string.Equals(spec.WriteTarget, spec.Target, PathComparison) &&
                 SecurityEvaluator?.FileAction(spec.WriteTarget, "write") == Security.SecurityAction.Deny))
                return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止写入 '{spec.RelPath}'。");
        }

        var perFileDiffBudget = Math.Max(4 * 1024, MaxWriteDiffPreviewChars / Math.Max(1, specs.Count));
        var reports = new string[specs.Count];
        var allDistinctTargets = specs.Count > 1 &&
            specs.Select(s => s.WriteTarget).Distinct(PathComparer).Count() == specs.Count;
        if (allDistinctTargets)
        {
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
                        reports[idx] = await ExecuteSingleWriteSpecAsync(spec, perFileDiffBudget, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        else
        {
            for (var i = 0; i < specs.Count; i++)
                reports[i] = await ExecuteSingleWriteSpecAsync(specs[i], perFileDiffBudget, ct).ConfigureAwait(false);
        }

        if (specs.Count == 1)
            return new PureToolResult(call.Id, true, reports[0]);

        return new PureToolResult(call.Id, true, $"已成功写入 {specs.Count} 个文件：\n" + string.Join("\n\n", reports));
    }

    private async Task<string> ExecuteSingleWriteSpecAsync(WriteSpec spec, int diffBudgetChars, CancellationToken ct)
    {
        var inspect = await InspectExistingForWriteAsync(spec.WriteTarget, ct).ConfigureAwait(false);
        var writeDir = Path.GetDirectoryName(spec.WriteTarget);
        if (!string.IsNullOrEmpty(writeDir) && !Directory.Exists(writeDir))
            Directory.CreateDirectory(writeDir);

        var appliedEol = inspect.Existed ? inspect.LineEnding : null;
        var preparedContent = ApplyLineEndingConvention(spec.Content, appliedEol);

        if (spec.Append)
        {
            var includePreamble = !inspect.Existed || inspect.LengthBytes == 0;
            if (!includePreamble && preparedContent.StartsWith('\uFEFF'))
                preparedContent = preparedContent[1..];

            var (bytes, actualEncoding, upgradedToUtf8) = TextFileEncoding.EncodeWithPreamble(preparedContent, inspect.Encoding, includePreamble);
            if (!includePreamble && upgradedToUtf8)
            {
                // 若原非 UTF-8 文件内容已在内存可解码且新增内容超出窄编码，安全转码整文件为无 BOM UTF-8，避免混合编码损坏。
                if (inspect.FullText is not null)
                {
                    var combined = inspect.FullText + preparedContent;
                    var commit = await WriteTextAtomicWithTargetAsync(spec.Target, combined, Utf8NoBom, inspect.Existed, ct).ConfigureAwait(false);
                    var addedLines = CountTextLines(preparedContent);
                    var conv = FormatConventionsNote(inspect, Utf8NoBom, upgradedToUtf8: true, preparedContent.Contains('\n') ? appliedEol : null);
                    return $"已成功追加文件 '{spec.RelPath}'（原 {inspect.PreviousLines} 行，+{addedLines} 行，整文件共 {commit.BytesWritten} 字节{conv}）。";
                }
            }

            await AppendBytesAsync(spec.Target, spec.WriteTarget, bytes, ct).ConfigureAwait(false);
            var deltaLines = CountTextLines(preparedContent);
            var eolNote = preparedContent.Contains('\n') ? appliedEol : null;
            var convAppend = FormatConventionsNote(inspect, actualEncoding, upgradedToUtf8: false, eolNote);
            var action = !inspect.Existed || inspect.LengthBytes == 0 ? "新建/写入" : "追加";
            return $"已成功{action}文件 '{spec.RelPath}'（{(inspect.Existed ? $"原 {inspect.PreviousLines?.ToString() ?? "未知"} 行，" : "")}+{deltaLines} 行，本次写入 {bytes.Length} 字节{convAppend}）。";
        }

        var outcome = await WriteTextAtomicWithTargetAsync(
            spec.Target, preparedContent, inspect.Encoding, inspect.Existed, ct).ConfigureAwait(false);
        var newLines = CountTextLines(preparedContent);
        var eolForNote = preparedContent.Contains('\n') ? appliedEol : null;
        var convNote = FormatConventionsNote(inspect, outcome.ActualEncoding, outcome.UpgradedToUtf8, eolForNote);

        var summary = !inspect.Existed
            ? $"已成功写入文件 '{spec.RelPath}'（新建，{newLines} 行，{outcome.BytesWritten} 字节）。"
            : inspect.PreviousLines is { } oldLines
                ? $"已成功写入文件 '{spec.RelPath}'（覆盖，原 {oldLines} 行 → {newLines} 行，{outcome.BytesWritten} 字节{convNote}）。"
                : $"已成功写入文件 '{spec.RelPath}'（覆盖，{newLines} 行，{outcome.BytesWritten} 字节{convNote}）。";

        if (!inspect.Existed) return summary;
        if (inspect.BinaryOrLargeSkippedDiff || inspect.FullText is null)
            return summary + (inspect.LengthBytes > WriteFileFullInspectBytes ? "\n（原文件超过 16 MiB，已跳过覆盖 diff 预览）" : "");

        var diffPreview = BuildTextDiffPreview(inspect.FullText, preparedContent, diffBudgetChars, ct);
        return string.IsNullOrEmpty(diffPreview) ? summary : $"{summary}\n{diffPreview}";
    }

    private async Task AppendBytesAsync(string target, string writeTarget, byte[] bytes, CancellationToken ct)
    {
        if (SecurityEvaluator?.FileAction(target, "write") == Security.SecurityAction.Deny ||
            (!string.Equals(writeTarget, target, PathComparison) &&
             SecurityEvaluator?.FileAction(writeTarget, "write") == Security.SecurityAction.Deny))
            throw new UnauthorizedAccessException("安全策略禁止写入。");

        await using var stream = new FileStream(writeTarget, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
