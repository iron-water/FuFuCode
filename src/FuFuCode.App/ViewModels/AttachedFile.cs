using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Reading;

namespace FuFuCode.App.ViewModels;

/// <summary>
/// 输入框附件。识别与抽取与 FUMO 的 <c>read_file</c> 共用 <see cref="ImageFormats"/> / <see cref="DocumentExtractors"/>：
/// 用户附加一个 PDF 与模型自己读它得到同一份内容。
/// </summary>
public sealed record AttachedFile(string Path, string Context, ChatImage? Image = null)
{
    private const long MaxImageBytes = 10 * 1024 * 1024;
    private const long MaxExtractBytes = 64 * 1024 * 1024;

    public long? ByteCount { get; init; }
    public bool IsDirectory { get; init; }
    public int ReferenceNumber { get; set; }
    public string Name
    {
        get
        {
            var trimmed = System.IO.Path.TrimEndingDirectorySeparator(Path);
            var leaf = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(leaf) ? Path : leaf;
        }
    }

    public static async Task<AttachedFile> LoadAsync(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (Directory.Exists(path))
        {
            var normalized = System.IO.Path.TrimEndingDirectorySeparator(path);
            if (string.IsNullOrEmpty(normalized)) normalized = path;
            var extractedDir = DocumentExtractors.ExtractDirectory(normalized, normalized, _ => true, CancellationToken.None);
            return new(normalized, $"目录：{normalized}\n{extractedDir.Text}") { IsDirectory = true };
        }
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("文件或目录不存在", path);
        // SVG 是文本，按源码抽取；其余非原生图片格式原样发出，由 FumoHost 转码。
        if (ImageFormats.MimeForPath(path) is { } other && other != "image/svg+xml" && !ImageFormats.IsNativeModelMime(other))
        {
            if (info.Length > MaxImageBytes) throw new IOException("图片超过 10 MB");
            var data = await File.ReadAllBytesAsync(path);
            if (ImageFormats.Sniff(data) is { } sniffed && ImageFormats.IsNativeModelMime(sniffed)) throw new IOException("图片文件头与扩展名不符");
            return new(path, "图片：" + path, new(System.Convert.ToBase64String(data), other)) { ByteCount = info.Length };
        }
        if (ImageFormats.MimeForPath(path) is { } mime && ImageFormats.IsNativeModelMime(mime))
        {
            if (info.Length > MaxImageBytes) throw new IOException("图片超过 10 MB");
            var data = await File.ReadAllBytesAsync(path);
            if (ImageFormats.Sniff(data) != mime) throw new IOException("图片文件头与扩展名不符");
            using var stream = new MemoryStream(data);
            using var decoded = new Avalonia.Media.Imaging.Bitmap(stream);
            if (decoded.PixelSize.Width <= 0 || decoded.PixelSize.Height <= 0) throw new IOException("图片无法解码");
            return new(path, "图片：" + path, new(System.Convert.ToBase64String(data), mime)) { ByteCount = info.Length };
        }
        if (info.Length > MaxExtractBytes)
            return new(path, $"文件：{path}\n[{DocumentExtractors.FormatBytes(info.Length)} · 过大未抽取，请用 read_file 读取]") { ByteCount = info.Length };
        var bytes = await File.ReadAllBytesAsync(path);
        var extracted = DocumentExtractors.ExtractFile(path, bytes, bytes.Length);
        var body = extracted.Kind == FileAttachmentKind.Text && !extracted.IsTruncated
            ? extracted.Text
            : $"[{extracted.FormatLabel} · {extracted.SummaryBadge}{(extracted.IsTruncated ? " · 已截断" : "")}]\n{extracted.Text}";
        return new(path, $"文件：{path}\n{body}") { ByteCount = info.Length };
    }
}
