using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;
using FuFuCode.Core.Reading;

namespace FuFuCode.Fui;

internal sealed record ClipboardImagePayload(byte[] Bytes, string MimeType);

// Identify and validate image containers safely before decoding untrusted pixel dimensions.
internal static class ProjectImage
{
    internal const int PreviewWidth = 96, PreviewHeight = 64;
    internal const int MaxRawDibBytes = 128 * 1024 * 1024;
    internal const int MaxClipboardRawBytes = 20 * 1024 * 1024;
    private const int MaxSourceDimension = 32768;
    private const long MaxSourcePixels = 64_000_000;


    internal static ProjectImagePreview CreatePreview(ReadOnlySpan<byte> data, string mimeType)
    {
        if (!ModelImage.Matches(data, mimeType)) throw new InvalidDataException("图片内容与声明的格式不符。");
        try
        {
            using var stream = new SKMemoryStream(data.ToArray());
            using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("图片编码无法解码。");
            var source = codec.Info;
            if (source.Width <= 0 || source.Height <= 0 || source.Width > MaxSourceDimension ||
                source.Height > MaxSourceDimension || (long)source.Width * source.Height > MaxSourcePixels)
                throw new InvalidDataException("图片尺寸过大，无法安全生成预览。");

            var desiredScale = MathF.Min(PreviewWidth / (float)source.Width, PreviewHeight / (float)source.Height);
            var scaled = codec.GetScaledDimensions(desiredScale);
            var width = Math.Clamp(scaled.Width, 1, source.Width);
            var height = Math.Clamp(scaled.Height, 1, source.Height);
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            // Prefer the codec's supported downscale. Small inputs and codecs that cannot scale
            // fall back to a full decode, still bounded by the source-pixel guard above.
            using var decoded = SKBitmap.Decode(codec, info) ??
                ((long)source.Width * source.Height <= 16_000_000 ? SKBitmap.Decode(data.ToArray()) : null) ??
                throw new InvalidDataException("图片像素无法完整解码。");
            return CreateThumbnail(decoded, source.Width, source.Height);
        }
        catch (Exception error) when (error is not (InvalidDataException or OutOfMemoryException or OperationCanceledException))
        {
            throw new InvalidDataException("图片无法解码，未加入附件。", error);
        }
    }

    internal static ProjectImagePreview CreatePreview(DecodedImage image)
    {
        if (!ImageDecoder.IsSafeDimensions(image.Width, image.Height) ||
            image.Rgba.Length < checked(image.Width * image.Height * 4))
            throw new InvalidDataException("图片尺寸或像素数据无效，无法安全生成预览。");
        using var bitmap = ImageDecoder.CreateBitmapFromRgba(image.Rgba, image.Width, image.Height)
            ?? throw new InvalidDataException("图片像素无法生成预览。");
        return CreateThumbnail(bitmap, image.Width, image.Height);
    }

    private static ProjectImagePreview CreateThumbnail(SKBitmap decoded, int sourceWidth, int sourceHeight)
    {
        using var thumbnail = new SKBitmap(new SKImageInfo(PreviewWidth, PreviewHeight,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(thumbnail))
        {
            canvas.Clear(SKColors.Transparent);
            var fit = MathF.Min(PreviewWidth / (float)decoded.Width, PreviewHeight / (float)decoded.Height);
            var w = Math.Min(PreviewWidth, Math.Max(1, (int)MathF.Round(decoded.Width * fit)));
            var h = Math.Min(PreviewHeight, Math.Max(1, (int)MathF.Round(decoded.Height * fit)));
            var destination = new SKRect((PreviewWidth - w) / 2f, (PreviewHeight - h) / 2f,
                (PreviewWidth + w) / 2f, (PreviewHeight + h) / 2f);
            using var paint = new SKPaint { IsAntialias = true };
            using var decodedImage = SKImage.FromBitmap(decoded);
            canvas.DrawImage(decodedImage, destination, new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
            canvas.Flush();
        }
        return new(PreviewWidth, PreviewHeight, thumbnail.Pixels, sourceWidth, sourceHeight);
    }

    internal static string[]? ReadWindowsClipboardFiles() =>
        OperatingSystem.IsWindows() ? WindowsClipboard.ReadDropFiles(includeDirectories: false, ProjectFiles.MaxAttachments) : null;

    internal static string[]? ReadWindowsClipboardEntries(int maxEntries = ProjectFiles.MaxAttachments) =>
        OperatingSystem.IsWindows() ? WindowsClipboard.ReadDropFiles(includeDirectories: true, maxEntries) : null;

    internal static bool HasWindowsClipboardImage() =>
        OperatingSystem.IsWindows() && WindowsClipboard.HasImageFormat();

    // Reads any supported Windows/CopyQ/Qt image clipboard format (PNG, JPEG, WebP, GIF, BMP, TIFF, SVG,
    // AVIF, HEIC, JXL, ICO, CF_DIBV5, CF_DIB, dynamic image/*) and normalizes to a bounded model-ready image.
    internal static ClipboardImagePayload? ReadWindowsClipboardImage(int maxBytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("剪贴板图片当前只支持 Windows。");
        return WindowsClipboard.ReadImage(maxBytes);
    }

    internal static byte[]? ReadWindowsClipboardPng(int maxBytes)
    {
        var payload = ReadWindowsClipboardImage(maxBytes);
        if (payload is null) return null;
        if (payload.MimeType == "image/png") return payload.Bytes;
        var decoded = ImageDecoder.TryDecode(payload.Bytes, payload.MimeType)
            ?? throw new InvalidDataException("剪贴板图片无法转换为 PNG。");
        return ImageDecoder.EncodePng(decoded)
            ?? throw new InvalidDataException("剪贴板图片无法编码为 PNG。");
    }

    internal static byte[]? DecodeClipboardFormats(byte[]? png, byte[]? dibV5, byte[]? dib, int maxBytes) =>
        WindowsClipboard.DecodeClipboardFormats(png, dibV5, dib, maxBytes);

    internal static ClipboardImagePayload? DecodeClipboardImageEntries(
        IReadOnlyList<(string FormatName, byte[] Bytes)> entries, byte[]? dibV5, byte[]? dib, int maxBytes) =>
        WindowsClipboard.DecodeClipboardImageEntries(entries, dibV5, dib, maxBytes);

    internal static string? NormalizeClipboardImageMime(string? formatName)
    {
        if (string.IsNullOrWhiteSpace(formatName)) return null;
        var name = formatName.Trim();
        // CopyQ / Qt on Windows wraps custom MIME types in: application/x-qt-windows-mime;value="image/webp"
        const string qtPrefix = "application/x-qt-windows-mime;value=\"";
        if (name.StartsWith(qtPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith('"'))
            name = name[qtPrefix.Length..^1].Trim();
        var semi = name.IndexOf(';');
        if (semi > 0) name = name[..semi].Trim();
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith("image/", StringComparison.Ordinal))
        {
            return lower switch
            {
                "image/jpg" => "image/jpeg",
                "image/x-bmp" or "image/x-ms-bmp" => "image/bmp",
                "image/svg" => "image/svg+xml",
                "image/vnd.microsoft.icon" => "image/x-icon",
                _ => lower
            };
        }
        return lower switch
        {
            "png" => "image/png",
            "jpeg" or "jpg" or "jfif" => "image/jpeg",
            "webp" => "image/webp",
            "gif" => "image/gif",
            "bmp" or "dib" => "image/bmp",
            "tiff" or "tif" => "image/tiff",
            "svg" => "image/svg+xml",
            "avif" => "image/avif",
            "heic" => "image/heic",
            "heif" => "image/heif",
            "jxl" => "image/jxl",
            "ico" => "image/x-icon",
            _ => null
        };
    }

    internal static byte[] DibToPng(ReadOnlySpan<byte> dib, int maxBytes)
    {
        var rawLimit = Math.Max(maxBytes, MaxRawDibBytes);
        if (dib.Length > rawLimit) throw new IOException($"剪贴板原始位图超过 {rawLimit / 1024 / 1024} MiB。");
        if (dib.Length < 40) throw new InvalidDataException("剪贴板 DIB 数据不完整。");
        var header = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (header is not (40 or 52 or 56 or 108 or 124))
            throw new InvalidDataException("剪贴板 DIB 头格式不受支持。");

        var width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var height = Math.Abs((long)signedHeight);
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(dib[12..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        if (width <= 0 || height is 0 or > MaxSourceDimension || width > MaxSourceDimension ||
            planes != 1 || (long)width * height > MaxSourcePixels)
            throw new InvalidDataException("剪贴板 DIB 的尺寸、位深或压缩格式不受支持。");

        // CF_DIBV5 BI_JPEG (4) / BI_PNG (5) embeds compressed image bytes directly after the header.
        if (compression is 4 or 5)
        {
            var embeddedOffset = checked((int)header);
            if (embeddedOffset >= dib.Length)
                throw new InvalidDataException("剪贴板 DIB 压缩数据不完整。");
            var embedded = dib[embeddedOffset..].ToArray();
            var embeddedMime = compression == 5 ? "image/png" : "image/jpeg";
            var decodedEmbedded = ImageDecoder.TryDecode(embedded, embeddedMime)
                ?? throw new InvalidDataException("剪贴板内嵌压缩位图无法解码。");
            var embeddedPng = ImageDecoder.EncodePng(decodedEmbedded)
                ?? throw new InvalidDataException("剪贴板内嵌压缩位图无法编码为 PNG。");
            if (embeddedPng.Length > maxBytes)
                throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
            return embeddedPng;
        }

        if (bits is not (1 or 4 or 8 or 16 or 24 or 32) || compression is not (0 or 3))
            throw new InvalidDataException("剪贴板 DIB 的尺寸、位深或压缩格式不受支持。");

        var stride = checked(((width * bits + 31) / 32) * 4);
        var pixels = checked((long)stride * height);
        var maskBytes = compression == 3 && header == 40 ? 12 : 0;
        if (maskBytes != 0 && bits == 32 &&
            dib.Length >= checked(40L + 16L + pixels) &&
            BinaryPrimitives.ReadUInt32LittleEndian(dib[(40 + 12)..]) != 0)
            maskBytes = 16;
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);
        long paletteEntries = bits <= 8 ? (colorsUsed > 0 ? Math.Min(colorsUsed, 1u << bits) : (1u << bits)) : colorsUsed;
        if (paletteEntries > 256) paletteEntries = 0;
        var paletteBytes = checked((int)(paletteEntries * 4));
        var dibPixelOffset = checked((int)header + maskBytes + paletteBytes);
        var pixelOffset = checked(14 + dibPixelOffset);
        if (dibPixelOffset > dib.Length || pixels > dib.Length - dibPixelOffset)
            throw new InvalidDataException("剪贴板 DIB 像素数据不完整。");

        var file = new byte[checked(14 + dib.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(file, 0x4d42);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), pixelOffset);
        dib.CopyTo(file.AsSpan(14));

        using var bitmap = SKBitmap.Decode(file) ?? throw new InvalidDataException("剪贴板 DIB 像素无法解码。");
        // Some Windows apps publish opaque BGRA as CF_DIB with an all-zero alpha channel.
        var colors = bitmap.Pixels;
        if (bits == 32 && !colors.Any(color => color.Alpha != 0))
        {
            for (var i = 0; i < colors.Length; i++)
                colors[i] = new SKColor(colors[i].Red, colors[i].Green, colors[i].Blue, 255);
            bitmap.Pixels = colors;
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ??
            throw new InvalidDataException("剪贴板 DIB 无法编码为 PNG。");
        var png = encoded.ToArray();
        if (png.Length > maxBytes)
        {
            if (maxBytes >= 64 * 1024 && ImageDecoder.TryDecode(png, "image/png") is { } dec)
            {
                var shrunk = ImageDecoder.EncodePng(dec, maxEdge: ModelImage.MaxModelImageDimension);
                if (shrunk is { Length: > 0 } && shrunk.Length <= maxBytes) return shrunk;
            }
            throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
        }
        return png;
    }


    private static class WindowsClipboard
    {
        private const uint CfBitmap = 2, CfTiff = 6, CfDib = 8, CfDibV5 = 17, CfHDrop = 15;
        private static readonly (string Name, uint Id)[] NamedImageFormats = InitNamedFormats([
            "PNG",
            "image/png",
            "application/x-qt-windows-mime;value=\"image/png\"",
            "image/webp",
            "WEBP",
            "application/x-qt-windows-mime;value=\"image/webp\"",
            "image/jpeg",
            "image/jpg",
            "JFIF",
            "JPEG",
            "JPG",
            "application/x-qt-windows-mime;value=\"image/jpeg\"",
            "image/gif",
            "GIF",
            "application/x-qt-windows-mime;value=\"image/gif\"",
            "image/bmp",
            "image/x-bmp",
            "image/x-ms-bmp",
            "application/x-qt-windows-mime;value=\"image/bmp\"",
            "image/tiff",
            "TIFF",
            "application/x-qt-windows-mime;value=\"image/tiff\"",
            "image/svg+xml",
            "image/svg",
            "application/x-qt-windows-mime;value=\"image/svg+xml\"",
            "image/avif",
            "image/heic",
            "image/heif",
            "image/jxl",
            "image/x-icon",
            "image/vnd.microsoft.icon",
            "image/qoi",
        ]);

        private static readonly uint CfUriList = Reg("text/uri-list");
        private static readonly uint CfQtUriList = Reg("application/x-qt-windows-mime;value=\"text/uri-list\"");
        private static readonly uint CfGnomeCopiedFiles = Reg("x-special/gnome-copied-files");
        private static readonly uint CfQtGnomeCopiedFiles = Reg("application/x-qt-windows-mime;value=\"x-special/gnome-copied-files\"");
        private static readonly uint CfFileNameW = Reg("FileNameW");
        private static readonly uint CfFileNameA = Reg("FileName");
        private static readonly uint CfUniformResourceLocatorW = Reg("UniformResourceLocatorW");
        private static readonly uint CfUniformResourceLocatorA = Reg("UniformResourceLocator");

        private static uint Reg(string name) => OperatingSystem.IsWindows() ? RegisterClipboardFormatW(name) : 0;

        private static (string Name, uint Id)[] InitNamedFormats(string[] names)
        {
            if (!OperatingSystem.IsWindows()) return [];
            var list = new List<(string, uint)>(names.Length);
            foreach (var name in names)
            {
                var id = RegisterClipboardFormatW(name);
                if (id != 0) list.Add((name, id));
            }
            return [.. list];
        }

        internal static bool HasImageFormat()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                if (IsClipboardFormatAvailable(CfDibV5) ||
                    IsClipboardFormatAvailable(CfDib) ||
                    IsClipboardFormatAvailable(CfBitmap) ||
                    IsClipboardFormatAvailable(CfTiff))
                    return true;
                foreach (var (_, id) in NamedImageFormats)
                    if (IsClipboardFormatAvailable(id)) return true;

                // Dynamic fallback for any custom CopyQ / Qt "image/*" clipboard format.
                if (OpenClipboard(0))
                {
                    try
                    {
                        uint fmt = 0;
                        while ((fmt = EnumClipboardFormats(fmt)) != 0)
                        {
                            var name = GetFormatName(fmt);
                            if (NormalizeClipboardImageMime(name) is not null)
                                return true;
                        }
                    }
                    finally { CloseClipboard(); }
                }
                return false;
            }
            catch { return false; }
        }

        internal static string[]? ReadDropFiles(bool includeDirectories = false, int maxEntries = ProjectFiles.MaxAttachments)
        {
            if (!OperatingSystem.IsWindows() || maxEntries <= 0) return null;
            var anyAvailable = IsClipboardFormatAvailable(CfHDrop) ||
                               (CfUriList != 0 && IsClipboardFormatAvailable(CfUriList)) ||
                               (CfQtUriList != 0 && IsClipboardFormatAvailable(CfQtUriList)) ||
                               (CfGnomeCopiedFiles != 0 && IsClipboardFormatAvailable(CfGnomeCopiedFiles)) ||
                               (CfQtGnomeCopiedFiles != 0 && IsClipboardFormatAvailable(CfQtGnomeCopiedFiles)) ||
                               (CfFileNameW != 0 && IsClipboardFormatAvailable(CfFileNameW)) ||
                               (CfFileNameA != 0 && IsClipboardFormatAvailable(CfFileNameA)) ||
                               (CfUniformResourceLocatorW != 0 && IsClipboardFormatAvailable(CfUniformResourceLocatorW)) ||
                               (CfUniformResourceLocatorA != 0 && IsClipboardFormatAvailable(CfUniformResourceLocatorA));
            if (!anyAvailable) return null;

            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (!OpenClipboard(0))
                {
                    if (attempt < 3) { Thread.Sleep(15); continue; }
                    return null;
                }
                try
                {
                    var paths = new List<string>(Math.Min(maxEntries, 16));
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    void TryAddPath(string? candidate)
                    {
                        if (paths.Count >= maxEntries || string.IsNullOrWhiteSpace(candidate)) return;
                        var trimmed = candidate.Trim().TrimEnd('\0');
                        if (trimmed.Length == 0) return;
                        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!SmartPasteRouter.TryParseFileUri(trimmed, out var uriLocal)) return;
                            trimmed = uriLocal;
                        }
                        try
                        {
                            if ((File.Exists(trimmed) || (includeDirectories && Directory.Exists(trimmed))) && seen.Add(trimmed))
                                paths.Add(trimmed);
                        }
                        catch { }
                    }

                    // 1. CF_HDROP (Explorer, PixPin, Snipaste, CopyQ native drops)
                    if (IsClipboardFormatAvailable(CfHDrop) && TryRead(CfHDrop, 512 * 1024, out var raw) && raw.Length >= 24)
                    {
                        var offset = BitConverter.ToInt32(raw, 0);
                        var wide = BitConverter.ToInt32(raw, 16) != 0;
                        if (offset >= 20 && offset < raw.Length)
                        {
                            var pos = offset;
                            if (wide)
                            {
                                while (pos + 2 <= raw.Length && paths.Count < maxEntries)
                                {
                                    var end = pos;
                                    while (end + 2 <= raw.Length && (raw[end] != 0 || raw[end + 1] != 0)) end += 2;
                                    if (end == pos) break;
                                    TryAddPath(Encoding.Unicode.GetString(raw, pos, end - pos));
                                    pos = end + 2;
                                }
                            }
                            else
                            {
                                while (pos < raw.Length && paths.Count < maxEntries)
                                {
                                    var end = pos;
                                    while (end < raw.Length && raw[end] != 0) end++;
                                    if (end == pos) break;
                                    TryAddPath(Encoding.Default.GetString(raw, pos, end - pos));
                                    pos = end + 1;
                                }
                            }
                        }
                    }

                    // 2. CopyQ / Qt / GTK / Electron URI lists: text/uri-list & x-special/gnome-copied-files
                    if (paths.Count == 0)
                    {
                        foreach (var uriFmt in (ReadOnlySpan<uint>)[CfUriList, CfQtUriList, CfGnomeCopiedFiles, CfQtGnomeCopiedFiles])
                        {
                            if (uriFmt == 0 || !IsClipboardFormatAvailable(uriFmt)) continue;
                            if (!TryRead(uriFmt, 512 * 1024, out var uriBytes) || uriBytes.Length == 0) continue;
                            var decoded = DecodeClipboardStringBytes(uriBytes, preferUnicode: false);
                            foreach (var entry in SmartPasteRouter.ParseFileUriList(decoded, maxEntries))
                                TryAddPath(entry);
                            if (paths.Count > 0) break;
                        }
                    }

                    // 3. FileNameW / FileName (legacy single-file drops)
                    if (paths.Count == 0 && CfFileNameW != 0 && IsClipboardFormatAvailable(CfFileNameW) &&
                        TryRead(CfFileNameW, 64 * 1024, out var fnW) && fnW.Length >= 2)
                    {
                        TryAddPath(DecodeClipboardStringBytes(fnW, preferUnicode: true));
                    }
                    if (paths.Count == 0 && CfFileNameA != 0 && IsClipboardFormatAvailable(CfFileNameA) &&
                        TryRead(CfFileNameA, 64 * 1024, out var fnA) && fnA.Length > 0)
                    {
                        TryAddPath(DecodeClipboardStringBytes(fnA, preferUnicode: false));
                    }

                    // 4. UniformResourceLocatorW / UniformResourceLocator (PixPin, CopyQ, browsers — file:// ONLY)
                    if (paths.Count == 0 && CfUniformResourceLocatorW != 0 && IsClipboardFormatAvailable(CfUniformResourceLocatorW) &&
                        TryRead(CfUniformResourceLocatorW, 64 * 1024, out var urlW) && urlW.Length >= 2)
                    {
                        var text = DecodeClipboardStringBytes(urlW, preferUnicode: true);
                        foreach (var entry in SmartPasteRouter.ParseFileUriList(text, maxEntries))
                            TryAddPath(entry);
                    }
                    if (paths.Count == 0 && CfUniformResourceLocatorA != 0 && IsClipboardFormatAvailable(CfUniformResourceLocatorA) &&
                        TryRead(CfUniformResourceLocatorA, 64 * 1024, out var urlA) && urlA.Length > 0)
                    {
                        var text = DecodeClipboardStringBytes(urlA, preferUnicode: false);
                        foreach (var entry in SmartPasteRouter.ParseFileUriList(text, maxEntries))
                            TryAddPath(entry);
                    }

                    return paths.Count == 0 ? null : [.. paths];
                }
                catch { return null; }
                finally { CloseClipboard(); }
            }
            return null;
        }

        private static string DecodeClipboardStringBytes(byte[] bytes, bool preferUnicode)
        {
            if (bytes.Length == 0) return "";
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).TrimEnd('\0');
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).TrimEnd('\0');
            if (preferUnicode)
            {
                var len = bytes.Length - (bytes.Length % 2);
                var str = Encoding.Unicode.GetString(bytes, 0, len);
                var nul = str.IndexOf('\0');
                return nul >= 0 ? str[..nul] : str;
            }
            var nulIdx = Array.IndexOf(bytes, (byte)0);
            var spanLen = nulIdx >= 0 ? nulIdx : bytes.Length;
            return Encoding.UTF8.GetString(bytes, 0, spanLen);
        }

        internal static ClipboardImagePayload? ReadImage(int maxBytes)
        {
            var rawLimit = Math.Max(maxBytes, MaxClipboardRawBytes);
            for (var attempt = 0; attempt < 6; attempt++)
            {
                if (!OpenClipboard(0))
                {
                    if (attempt < 5) { Thread.Sleep(20); continue; }
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开 Windows 剪贴板；它可能正被其他程序占用。");
                }
                try
                {
                    Exception? firstError = null;
                    var entries = new List<(string FormatName, byte[] Bytes)>();
                    var triedIds = new HashSet<uint>();

                    foreach (var (name, id) in NamedImageFormats)
                    {
                        if (!triedIds.Add(id) || !IsClipboardFormatAvailable(id)) continue;
                        if (TryReadBestEffort(id, rawLimit, out var data, ref firstError) && data.Length > 0)
                            entries.Add((name, data));
                    }

                    if (IsClipboardFormatAvailable(CfTiff) && triedIds.Add(CfTiff) &&
                        TryReadBestEffort(CfTiff, rawLimit, out var tiffData, ref firstError) && tiffData.Length > 0)
                        entries.Add(("image/tiff", tiffData));

                    // Dynamic CopyQ / Qt image/* discovery for any additional registered MIME formats.
                    uint dynFmt = 0;
                    while ((dynFmt = EnumClipboardFormats(dynFmt)) != 0)
                    {
                        if (!triedIds.Add(dynFmt)) continue;
                        var dynName = GetFormatName(dynFmt);
                        if (NormalizeClipboardImageMime(dynName) is null) continue;
                        if (TryReadBestEffort(dynFmt, rawLimit, out var dynData, ref firstError) && dynData.Length > 0)
                            entries.Add((dynName!, dynData));
                    }

                    var rawDibLimit = Math.Max(maxBytes, MaxRawDibBytes);
                    var dibV5 = TryReadBestEffort(CfDibV5, rawDibLimit, out var vector, ref firstError) ? vector : null;
                    var dib = TryReadBestEffort(CfDib, rawDibLimit, out var bitmap, ref firstError) ? bitmap : null;

                    if (entries.Count == 0 && dibV5 is null && dib is null && firstError is not null)
                        throw firstError;

                    return DecodeClipboardImageEntries(entries, dibV5, dib, maxBytes);
                }
                finally { CloseClipboard(); }
            }
            return null;
        }

        internal static ClipboardImagePayload? DecodeClipboardImageEntries(
            IReadOnlyList<(string FormatName, byte[] Bytes)> entries, byte[]? dibV5, byte[]? dib, int maxBytes)
        {
            Exception? lastError = null;
            foreach (var (formatName, raw) in entries)
            {
                if (raw is not { Length: > 0 }) continue;
                var declaredMime = NormalizeClipboardImageMime(formatName);
                var sniffedMime = ImageFormats.Sniff(raw);
                var candidates = new List<string>(2);
                if (sniffedMime is not null) candidates.Add(sniffedMime);
                if (declaredMime is not null && !candidates.Contains(declaredMime, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(declaredMime);

                foreach (var mime in candidates)
                {
                    if (mime == "image/svg+xml" && ImageDecoder.UnpackAndAuditSvg(raw) is null)
                        continue;
                    if (ModelImage.TryInspect(raw, mime, out _, out _, out _, out var decoded))
                    {
                        try
                        {
                            var (wireBytes, wireMime) = ModelImage.PrepareModelImage("剪贴板", raw, mime, decoded, maxBytes);
                            return new(wireBytes, wireMime);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException)
                        {
                            lastError ??= ex;
                        }
                    }
                    else if (ImageDecoder.TryDecode(raw, mime) is { } fallbackDecoded)
                    {
                        try
                        {
                            var png = ImageDecoder.EncodePng(fallbackDecoded);
                            if (png is { Length: > 0 })
                            {
                                var (wireBytes, wireMime) = ModelImage.PrepareModelImage("剪贴板", png, "image/png", null, maxBytes);
                                return new(wireBytes, wireMime);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException)
                        {
                            lastError ??= ex;
                        }
                    }
                }
            }

            var rawDibLimit = Math.Max(maxBytes, MaxRawDibBytes);
            foreach (var raw in new[] { dibV5, dib })
                if (raw is { Length: > 0 } && raw.Length > rawDibLimit)
                    throw new IOException($"剪贴板原始位图超过 {rawDibLimit / 1024 / 1024} MiB。");

            if (dibV5 is { Length: > 0 })
            {
                try
                {
                    var png = DibToPng(dibV5, maxBytes);
                    var (wireBytes, wireMime) = ModelImage.PrepareModelImage("剪贴板", png, "image/png", null, maxBytes);
                    return new(wireBytes, wireMime);
                }
                catch (InvalidDataException ex)
                {
                    lastError ??= ex;
                    if (dib is not { Length: > 0 }) throw;
                }
            }
            if (dib is { Length: > 0 })
            {
                var png = DibToPng(dib, maxBytes);
                var (wireBytes, wireMime) = ModelImage.PrepareModelImage("剪贴板", png, "image/png", null, maxBytes);
                return new(wireBytes, wireMime);
            }
            if (lastError is not null) throw lastError;
            return null;
        }

        internal static byte[]? DecodeClipboardFormats(byte[]? png, byte[]? dibV5, byte[]? dib, int maxBytes)
        {
            if (png is { Length: > 0 } && png.Length > maxBytes)
                throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
            var rawDibLimit = Math.Max(maxBytes, MaxRawDibBytes);
            foreach (var raw in new[] { dibV5, dib })
                if (raw is { Length: > 0 } && raw.Length > rawDibLimit)
                    throw new IOException($"剪贴板原始位图超过 {rawDibLimit / 1024 / 1024} MiB。");
            if (png is { Length: > 0 })
            {
                if (ModelImage.Matches(png, "image/png")) return png;
                if (dibV5 is not { Length: > 0 } && dib is not { Length: > 0 })
                    throw new InvalidDataException("剪贴板 PNG 数据无效。");
            }
            if (dibV5 is { Length: > 0 })
            {
                try { return DibToPng(dibV5, maxBytes); }
                catch (InvalidDataException) when (dib is { Length: > 0 }) { }
            }
            if (dib is { Length: > 0 }) return DibToPng(dib, maxBytes);
            return null;
        }

        private static string? GetFormatName(uint format)
        {
            var sb = new StringBuilder(256);
            return GetClipboardFormatNameW(format, sb, sb.Capacity) > 0 ? sb.ToString() : null;
        }

        private static bool TryReadBestEffort(uint format, int maxBytes, out byte[] bytes, ref Exception? firstError)
        {
            try
            {
                return TryRead(format, maxBytes, out bytes);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or Win32Exception)
            {
                firstError ??= ex;
                bytes = [];
                return false;
            }
        }

        private static bool TryRead(uint format, int maxBytes, out byte[] bytes)
        {
            bytes = [];
            var handle = GetClipboardData(format);
            if (handle == 0) return false;
            var size = GlobalSize(handle);
            if (size == 0) throw new InvalidDataException("剪贴板图片数据为空。");
            if ((ulong)size > (uint)maxBytes) throw new IOException($"剪贴板图片超过 {maxBytes / 1024 / 1024} MiB。");
            var pointer = GlobalLock(handle);
            if (pointer == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取 Windows 剪贴板图片。");
            try
            {
                bytes = new byte[checked((int)size)];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                return true;
            }
            finally { GlobalUnlock(handle); }
        }

        [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint format);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterClipboardFormatW(string format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClipboardFormatNameW(uint format, StringBuilder lpszFormatName, int cchMaxCount);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint GlobalSize(nint memory);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint memory);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint memory);
    }
}
