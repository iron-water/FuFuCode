using System;
using FuFuCode.Core;

namespace FuFuCode.App.Integration;

/// <summary>
/// 当前生效的内存优化开关。设置页写入后立即更新；各子系统只读这里，
/// 不直接读磁盘，避免热路径反复解析 settings.json。
/// 默认全部关闭 = 高性能模式。
/// </summary>
public static class MemoryProfile
{
    private static volatile PerformanceSettings _current = new();

    public static PerformanceSettings Current => _current;
    public static bool SoftwareRendering => _current.SoftwareRendering;
    public static bool DisableVisualEffects => _current.DisableVisualEffects;
    public static bool ReduceTerminalScrollback => _current.ReduceTerminalScrollback;
    public static bool ReduceBackgroundBrowserMemory => _current.ReduceBackgroundBrowserMemory;

    /// <summary>当前进程可用物理内存总量（来自 .NET GC 内存信息，兼容容器/作业限额）。</summary>
    public static long TotalAvailableMemoryBytes => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>
    /// 按主机可用内存与当前负载自适应的 Skia GPU 资源缓存上限：
    /// 高内存低载留足热缓存保证滚动与字形渲染流畅，低内存、高负载或省内存模式收紧避免显存/写合并页膨胀。
    /// </summary>
    public static long SkiaGpuCacheBytes =>
        AdaptiveResourceProfile.SkiaGpuCacheBytes(AdaptiveResourceSnapshot.Capture(), DisableVisualEffects);

    /// <summary>按主机可用内存与当前负载自适应的 diff 语法高亮 grammar 缓存上限。</summary>
    public static int SyntaxGrammarCacheCapacity =>
        AdaptiveResourceProfile.SyntaxGrammarCacheCapacity(AdaptiveResourceSnapshot.Capture(), DisableVisualEffects);

    internal static long RecommendedSkiaGpuCacheBytes(long totalAvailableMemoryBytes, bool reducedMemory) =>
        AdaptiveResourceProfile.SkiaGpuCacheBytes(
            new AdaptiveResourceSnapshot(totalAvailableMemoryBytes, 0, 0, Environment.ProcessorCount),
            reducedMemory);

    internal static int RecommendedSyntaxGrammarCacheCapacity(long totalAvailableMemoryBytes, bool reducedMemory) =>
        AdaptiveResourceProfile.SyntaxGrammarCacheCapacity(
            new AdaptiveResourceSnapshot(totalAvailableMemoryBytes, 0, 0, Environment.ProcessorCount),
            reducedMemory);

    internal static event Action? VisualEffectsChanged;

    public static void Apply(PerformanceSettings? settings)
    {
        var previous = DisableVisualEffects;
        _current = settings ?? new PerformanceSettings();
        if (previous != DisableVisualEffects) VisualEffectsChanged?.Invoke();
    }
}
