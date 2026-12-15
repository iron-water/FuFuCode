using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Features.FilePreview;

/// <summary>文件预览扩展与宿主之间的可选 UI 能力桥接（Markdown 渲染、灯箱、图表扩展与扩展预览注册表）。</summary>
public static class FilePreviewHostBridge
{
    public static Func<string, string?, Control>? MarkdownViewFactory { get; set; }
    public static Action<Control, Control?, string>? ImageLightboxOpener { get; set; }
    public static Func<UiExtensionRegistry?>? UiRegistryAccessor { get; set; }
    public static Func<IReadOnlyList<HostDiagramRendererInfo>>? HostDiagramsAccessor { get; set; }
    public static Func<HostDiagramRenderArgs, CancellationToken, Task<HostDiagramRenderResult?>>? DiagramRenderer { get; set; }

    public static Control CreateMarkdownView(string markdown, string? basePath = null)
    {
        if (MarkdownViewFactory is { } factory)
            return factory(markdown, basePath);
        return new ScrollViewer
        {
            Content = new TextBox
            {
                Text = markdown,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
            },
        };
    }

    public static void ShowImageLightbox(Control owner, Control? source, string? filePath)
    {
        if (ImageLightboxOpener is { } opener && !string.IsNullOrWhiteSpace(filePath))
            opener(owner, source, filePath);
    }
}
