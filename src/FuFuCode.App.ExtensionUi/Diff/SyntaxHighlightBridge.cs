using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace FuFuCode.App.Infrastructure;

/// <summary>一段同色文本。Color 为 null 表示主题没有为该作用域指定颜色，沿用正文色。</summary>
public sealed record SyntaxSpan(string Text, Color? Color, bool Italic);

/// <summary>宿主提供的逐行语法着色服务，由宿主按 TextMateSharp 注册，扩展按契约调用。</summary>
public interface ISyntaxHighlightService
{
    bool Supports(string extension);
    IReadOnlyList<IReadOnlyList<SyntaxSpan>>? Highlight(string text, string? extension, bool dark);
}

/// <summary>进程级语法高亮桥；未接入宿主时优雅降级为单色。</summary>
public static class SyntaxHighlightHost
{
    public const int MaximumHighlightLines = 4000;

    private static ISyntaxHighlightService? _service;

    public static void Configure(ISyntaxHighlightService? service) => _service = service;

    public static bool Supports(string extension) => _service?.Supports(extension) ?? false;

    public static IReadOnlyList<IReadOnlyList<SyntaxSpan>>? Highlight(string text, string? extension, bool dark) =>
        _service?.Highlight(text, extension, dark);
}
