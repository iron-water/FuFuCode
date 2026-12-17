using System.Diagnostics;
using System.Text;
using FuFuCode.Core;

namespace FuFuCode.Fui;

/// <summary>
/// Linux/Unix 剪贴板适配器：
/// - Wayland 会话（WAYLAND_DISPLAY）优先 wl-copy / wl-paste；
/// - X11 会话（DISPLAY）回退 xclip / xsel；
/// - 写剪贴板时将 stdout/stderr 重定向至 /dev/null，防止 wl-copy/xclip 驻留守护子进程永久拖住管道；
/// - 无图形剪贴板工具（SSH / 无头 / WSL）时，CopyText 透明回退至 OSC 52，并在超出 74 KB 限额时如实报错。
/// </summary>
internal sealed class LinuxTextClipboard(Action<string>? osc52Copy) : IFuiClipboard
{
    private const int TimeoutMs = 1500;
    private const int MaxHtmlBytes = 8 * 1024 * 1024;
    private const int MaxOsc52Utf8Bytes = 74_994;

    private enum BackendKind { None, Wayland, Xclip, Xsel }

    private static (BackendKind Kind, string? CopyTool, string? PasteTool) DetectBackend()
    {
        if (OperatingSystem.IsWindows()) return (BackendKind.None, null, null);
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            var copy = FindTool("wl-copy");
            var paste = FindTool("wl-paste");
            if (copy is not null || paste is not null)
                return (BackendKind.Wayland, copy, paste);
        }
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            var xclip = FindTool("xclip");
            if (xclip is not null) return (BackendKind.Xclip, xclip, xclip);
            var xsel = FindTool("xsel");
            if (xsel is not null) return (BackendKind.Xsel, xsel, xsel);
        }
        return (BackendKind.None, null, null);
    }

    public FuiClipboardResult CopyText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var byteCount = Encoding.UTF8.GetByteCount(text);
        var runeCount = text.EnumerateRunes().Count();

        var (kind, copyTool, _) = DetectBackend();
        if (copyTool is not null)
        {
            var shellCmd = kind switch
            {
                BackendKind.Wayland => $"exec {Quote(copyTool)} >/dev/null 2>&1",
                BackendKind.Xclip => $"exec {Quote(copyTool)} -selection clipboard -in >/dev/null 2>&1",
                BackendKind.Xsel => $"exec {Quote(copyTool)} --clipboard --input >/dev/null 2>&1",
                _ => null
            };
            if (shellCmd is not null && TryWriteViaShell(shellCmd, Encoding.UTF8.GetBytes(text)))
                return new(true, runeCount, byteCount, null);
        }

        // 无本地图形剪贴板（SSH / 无头）或写入失败时，回退至终端 OSC 52。
        if (osc52Copy is not null)
        {
            if (byteCount > MaxOsc52Utf8Bytes)
                return FuiClipboardResult.Failed(
                    $"正文超过终端 OSC 52 限额（{byteCount:N0} > {MaxOsc52Utf8Bytes:N0} 字节），请安装 wl-clipboard 或 xclip 后重试。",
                    text);
            osc52Copy(text);
            return new(true, runeCount, byteCount, null);
        }

        return FuiClipboardResult.Failed("未检测到可用的 Linux 剪贴板工具（wl-copy / xclip / xsel），且当前终端未启用 OSC 52。", text);
    }

    public bool TryReadText(out string text, out string? error)
    {
        text = "";
        error = null;
        var (kind, _, pasteTool) = DetectBackend();
        if (pasteTool is null)
        {
            error = "未检测到 wl-paste / xclip / xsel；请安装后重试或直接用终端粘贴（Ctrl+Shift+V）。";
            return false;
        }
        string[] args = kind switch
        {
            BackendKind.Wayland => ["--no-newline", "--type", "text/plain;charset=utf-8"],
            BackendKind.Xclip => ["-selection", "clipboard", "-o", "-t", "UTF8_STRING"],
            BackendKind.Xsel => ["--clipboard", "--output"],
            _ => []
        };
        if (TryReadBytes(pasteTool, args, MaxHtmlBytes, out var bytes) && bytes.Length > 0)
        {
            text = Encoding.UTF8.GetString(bytes);
            return true;
        }
        // 回退普通 text/plain（部分旧 X11 客户端不提供 UTF8_STRING）。
        if (kind == BackendKind.Xclip && TryReadBytes(pasteTool, ["-selection", "clipboard", "-o"], MaxHtmlBytes, out bytes) && bytes.Length > 0)
        {
            text = Encoding.UTF8.GetString(bytes);
            return true;
        }
        if (kind == BackendKind.Wayland && TryReadBytes(pasteTool, ["--no-newline"], MaxHtmlBytes, out bytes) && bytes.Length > 0)
        {
            text = Encoding.UTF8.GetString(bytes);
            return true;
        }
        error = "剪贴板为空或不包含可读文本。";
        return false;
    }

    public bool TryReadHtml(out FuiClipboardHtml html)
    {
        html = new("");
        var (kind, _, pasteTool) = DetectBackend();
        if (pasteTool is null || kind == BackendKind.Xsel) return false;
        string[] args = kind == BackendKind.Wayland
            ? ["--no-newline", "--type", "text/html"]
            : ["-selection", "clipboard", "-o", "-t", "text/html"];
        if (!TryReadBytes(pasteTool, args, MaxHtmlBytes, out var bytes) || bytes.Length == 0)
            return false;
        var decoded = Encoding.UTF8.GetString(bytes).Trim();
        if (decoded.Length == 0) return false;
        html = new(decoded);
        return true;
    }

    public bool HasImage()
    {
        var targets = ReadTargets();
        return targets.Any(t => ProjectImage.NormalizeClipboardImageMime(t) is not null);
    }

    public string[]? ReadDropEntries(int maxEntries = ProjectFiles.MaxAttachments)
    {
        if (maxEntries <= 0) return null;
        var (kind, _, pasteTool) = DetectBackend();
        if (pasteTool is null || kind == BackendKind.Xsel) return null;
        foreach (var mime in (ReadOnlySpan<string>)["text/uri-list", "x-special/gnome-copied-files"])
        {
            string[] args = kind == BackendKind.Wayland
                ? ["--type", mime]
                : ["-selection", "clipboard", "-o", "-t", mime];
            if (!TryReadBytes(pasteTool, args, 1024 * 1024, out var bytes) || bytes.Length == 0)
                continue;
            var parsed = SmartPasteRouter.ParseFileUriList(Encoding.UTF8.GetString(bytes), maxEntries);
            var existing = parsed.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
            if (existing.Length > 0) return existing;
        }
        return null;
    }

    internal static byte[]? TryReadPngBytes(int maxBytes) =>
        TryReadImage(maxBytes) is { } img
            ? (img.MimeType == "image/png"
                ? img.Bytes
                : (ImageDecoder.TryDecode(img.Bytes, img.MimeType) is { } dec ? ImageDecoder.EncodePng(dec) : null))
            : null;

    internal static ClipboardImagePayload? TryReadImage(int maxBytes)
    {
        var (kind, _, pasteTool) = DetectBackend();
        if (pasteTool is null || kind == BackendKind.Xsel) return null;
        var available = ReadTargets();
        var rawLimit = Math.Max(maxBytes, ProjectImage.MaxClipboardRawBytes);
        string[] preferred =
        [
            "image/png", "image/webp", "image/jpeg", "image/gif",
            "image/bmp", "image/tiff", "image/svg+xml", "image/avif", "image/heic", "image/heif"
        ];
        var ordered = new List<string>();
        foreach (var p in preferred)
            if (available.Any(t => t.Equals(p, StringComparison.OrdinalIgnoreCase)))
                ordered.Add(p);
        foreach (var t in available)
            if (ProjectImage.NormalizeClipboardImageMime(t) is not null &&
                !ordered.Any(o => o.Equals(t, StringComparison.OrdinalIgnoreCase)))
                ordered.Add(t);
        if (ordered.Count == 0) ordered.Add("image/png");

        var entries = new List<(string FormatName, byte[] Bytes)>();
        foreach (var target in ordered)
        {
            string[] args = kind == BackendKind.Wayland
                ? ["--type", target]
                : ["-selection", "clipboard", "-o", "-t", target];
            if (TryReadBytes(pasteTool, args, rawLimit, out var bytes) && bytes.Length > 0)
                entries.Add((target, bytes));
        }
        return entries.Count == 0 ? null : ProjectImage.DecodeClipboardImageEntries(entries, null, null, maxBytes);
    }

    private static string[] ReadTargets()
    {
        var (kind, _, pasteTool) = DetectBackend();
        if (pasteTool is null || kind == BackendKind.Xsel) return [];
        string[] args = kind == BackendKind.Wayland
            ? ["--list-types"]
            : ["-selection", "clipboard", "-o", "-t", "TARGETS"];
        if (!TryReadBytes(pasteTool, args, 64 * 1024, out var bytes) || bytes.Length == 0)
            return [];
        return Encoding.UTF8.GetString(bytes)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool TryWriteViaShell(string shellCmd, byte[] payload)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(shellCmd);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.StandardInput.BaseStream.Write(payload, 0, payload.Length);
            proc.StandardInput.BaseStream.Flush();
            proc.StandardInput.Close();
            if (!proc.WaitForExit(TimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadBytes(string tool, string[] args, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.StandardInput.Close();

            using var ms = new MemoryStream();
            var readTask = Task.Run(() =>
            {
                var buf = new byte[16384];
                var stdout = proc.StandardOutput.BaseStream;
                int n;
                while ((n = stdout.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > maxBytes)
                    {
                        ms.SetLength(0);
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        return false;
                    }
                    ms.Write(buf, 0, n);
                }
                return true;
            });

            if (!proc.WaitForExit(TimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            if (!readTask.Wait(TimeoutMs) || !readTask.Result || proc.ExitCode != 0)
                return false;
            bytes = ms.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindTool(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), name);
                if (PlatformFs.IsExecutableFile(full)) return full;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    private static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
