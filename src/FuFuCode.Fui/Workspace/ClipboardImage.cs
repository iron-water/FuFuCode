using System.Security.Cryptography;
using FuFuCode.Core.Reading;

namespace FuFuCode.Fui;

// Reads an in-memory image from the system clipboard (PNG, JPEG, WebP, GIF, BMP, TIFF, SVG,
// AVIF, HEIC, JXL, CopyQ/Qt MIME formats, CF_DIBV5 or CF_DIB) and normalizes it to a bounded
// model-ready FileAttachment so users can paste screenshots and images directly into FUI input.
internal static class ClipboardImage
{
    private static int _sequence;

    internal static Func<FileAttachment?>? OverrideForTests { get; set; }

    internal static FileAttachment ReadAttachment()
    {
        if (OverrideForTests is { } hook)
            return hook() ?? throw new InvalidOperationException("剪贴板中没有可用图片。");
        ClipboardImagePayload? payload;
        if (OperatingSystem.IsWindows())
        {
            payload = ProjectImage.ReadWindowsClipboardImage(ProjectFiles.MaxAttachmentBytes);
        }
        else if (OperatingSystem.IsLinux())
        {
            payload = LinuxTextClipboard.TryReadImage(ProjectFiles.MaxAttachmentBytes);
        }
        else
        {
            throw new PlatformNotSupportedException("当前平台不支持直接粘贴剪贴板图片，请用 /attach 指定项目内图片。");
        }
        if (payload is null)
            throw new InvalidOperationException("剪贴板中没有可用图片（Linux 需安装 wl-paste 或 xclip）。");
        return BuildFromPayload(payload.Bytes, payload.MimeType)
            ?? throw new InvalidDataException("剪贴板图片无法解码。");
    }

    internal static FileAttachment? TryBuildFromPng(byte[] bytes) =>
        BuildFromPayload(bytes, "image/png");

    internal static FileAttachment? TryBuildFromBytes(byte[] bytes, string? mimeHint = null)
    {
        if (bytes.Length == 0 || bytes.Length > ProjectImage.MaxClipboardRawBytes) return null;
        var effectiveMime = ProjectImage.NormalizeClipboardImageMime(mimeHint)
            ?? ImageFormats.Sniff(bytes)
            ?? "image/png";
        try
        {
            if (ModelImage.TryInspect(bytes, effectiveMime, out _, out _, out _, out var decoded))
            {
                var (wireBytes, wireMime) = ModelImage.PrepareModelImage("clipboard", bytes, effectiveMime, decoded, ProjectFiles.MaxAttachmentBytes);
                return BuildFromPayload(wireBytes, wireMime);
            }
            if (ImageDecoder.TryDecode(bytes, effectiveMime) is { } fallbackDecoded)
            {
                var png = ImageDecoder.EncodePng(fallbackDecoded);
                if (png is { Length: > 0 })
                {
                    var (wireBytes, wireMime) = ModelImage.PrepareModelImage("clipboard", png, "image/png", null, ProjectFiles.MaxAttachmentBytes);
                    return BuildFromPayload(wireBytes, wireMime);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
        }
        return null;
    }

    internal static FileAttachment? TryBuildFromDib(ReadOnlySpan<byte> dib)
    {
        if (dib.IsEmpty || dib.Length > ProjectImage.MaxRawDibBytes) return null;
        try
        {
            var png = ProjectImage.DibToPng(dib, ProjectFiles.MaxAttachmentBytes);
            return TryBuildFromPng(png);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static FileAttachment? BuildFromPayload(byte[] bytes, string mimeType)
    {
        if (bytes.Length == 0 || bytes.Length > ProjectFiles.MaxAttachmentBytes) return null;
        if (!ImageFormats.IsNativeModelMime(mimeType)) return null;
        if (!ModelImage.TryInspect(bytes, mimeType, out var width, out var height, out var label, out var decoded))
            return null;
        var preview = decoded is not null
            ? ProjectImage.CreatePreview(decoded)
            : ProjectImage.CreatePreview(bytes, mimeType);
        return new(NextName(mimeType), "", SHA256.HashData(bytes), mimeType, bytes, width, height, label,
            IsClipboard: true, Preview: preview,
            Payload: bytes, Source: FileAttachmentSource.Clipboard, ByteCount: bytes.Length,
            Kind: FileAttachmentKind.Image);
    }

    internal static string ExtensionForMime(string mimeType) => mimeType switch
    {
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".png"
    };

    private static string NextName(string mimeType) =>
        $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}-{Interlocked.Increment(ref _sequence)}{ExtensionForMime(mimeType)}";
}
