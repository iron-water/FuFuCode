using System.Buffers;
using System.Diagnostics;
using System.Runtime;

namespace FuFuCode.Core;

/// <summary>宿主机静态硬件档位（由可用物理内存决定，兼顾容器/作业对象限额）。</summary>
public enum HardwarePerformanceTier
{
    Constrained,
    Standard,
    High,
    Workstation,
}

/// <summary>当前运行期动态内存负载档位（由 GC 实时观测的物理内存负载决定）。</summary>
public enum MemoryPressureLevel
{
    Low,
    Elevated,
    High,
}

/// <summary>空闲期 LOH 碎片压缩策略（阈值与最小冷却时间）。</summary>
public readonly record struct LohCompactionPolicy(long FragmentationThresholdBytes, TimeSpan Cooldown);

/// <summary>单次大快照或大历史装载并释放临时对象后的空闲归还策略（触发门槛、防抖延迟与冷却时间）。</summary>
public readonly record struct BurstReclaimPolicy(long TriggerBytes, TimeSpan Delay, TimeSpan Cooldown);

/// <summary>宿主机静态规格与当前动态内存负载的轻量快照。</summary>
public readonly record struct AdaptiveResourceSnapshot(
    long TotalAvailableMemoryBytes,
    long MemoryLoadBytes,
    long HighMemoryLoadThresholdBytes,
    int ProcessorCount)
{
    internal const long KiB = 1024L;
    internal const long MiB = 1024L * 1024;
    internal const long GiB = 1024L * 1024 * 1024;

    public static AdaptiveResourceSnapshot Capture()
    {
        var info = GC.GetGCMemoryInfo();
        return new AdaptiveResourceSnapshot(
            info.TotalAvailableMemoryBytes,
            info.MemoryLoadBytes,
            info.HighMemoryLoadThresholdBytes,
            Environment.ProcessorCount);
    }

    /// <summary>
    /// 相对高负载阈值的当前内存占用比（0.0–1.0+）。
    /// 当系统尚未采样到负载（0）时按低负载处理，避免冷启动期过度保守。
    /// </summary>
    public double MemoryLoadRatio
    {
        get
        {
            if (MemoryLoadBytes <= 0) return 0d;
            var denominator = HighMemoryLoadThresholdBytes > 0
                ? HighMemoryLoadThresholdBytes
                : TotalAvailableMemoryBytes;
            if (denominator <= 0) return 0d;
            return (double)MemoryLoadBytes / denominator;
        }
    }

    public HardwarePerformanceTier HardwareTier => TotalAvailableMemoryBytes switch
    {
        <= 0 => HardwarePerformanceTier.Standard,
        <= 8 * GiB => HardwarePerformanceTier.Constrained,
        <= 16 * GiB => HardwarePerformanceTier.Standard,
        <= 32 * GiB => HardwarePerformanceTier.High,
        _ => HardwarePerformanceTier.Workstation,
    };

    public MemoryPressureLevel MemoryPressure => MemoryLoadRatio switch
    {
        >= 0.82 => MemoryPressureLevel.High,
        >= 0.65 => MemoryPressureLevel.Elevated,
        _ => MemoryPressureLevel.Low,
    };
}

/// <summary>
/// 跨端统一的性能与内存平衡自动调优器：
/// 同时依据宿主机静态性能（物理内存、CPU 逻辑核心数）和当前运行负载（实时内存压力、活跃会话数），
/// 计算缓冲保留、渲染热窗、图形缓存与空闲 LOH 压缩策略。
/// </summary>
public static class AdaptiveResourceProfile
{
    private const long KiB = AdaptiveResourceSnapshot.KiB;
    private const long MiB = AdaptiveResourceSnapshot.MiB;
    private const long GiB = AdaptiveResourceSnapshot.GiB;

    /// <summary>
    /// WebSocket 接收缓冲在单次大帧处理完后的保留上限。
    /// 小/中等帧完全零分配复用同一数组；超过此上限的一次性大包（如几十 MB 的完整历史快照或图片）
    /// 处理完立即归还 LOH，防止永久占坑。
    /// </summary>
    public static int WebSocketReceiveBufferRetainBytes() =>
        WebSocketReceiveBufferRetainBytes(AdaptiveResourceSnapshot.Capture());

    public static int WebSocketReceiveBufferRetainBytes(AdaptiveResourceSnapshot snapshot)
    {
        var baseBytes = snapshot.HardwareTier switch
        {
            HardwarePerformanceTier.Constrained => 256 * KiB,
            HardwarePerformanceTier.Standard => 512 * KiB,
            HardwarePerformanceTier.High => 1 * MiB,
            HardwarePerformanceTier.Workstation => 2 * MiB,
            _ => 512 * KiB,
        };
        var scaled = snapshot.MemoryPressure switch
        {
            MemoryPressureLevel.Elevated => Math.Max(256 * KiB, baseBytes / 2),
            MemoryPressureLevel.High => Math.Max(128 * KiB, baseBytes / 4),
            _ => baseBytes,
        };
        return (int)scaled;
    }

    /// <summary>
    /// 在单条消息处理完毕后决定复用或归还接收缓冲：未超出保留上限直接复用（零分配），
    /// 超出上限时替换为初始小容量缓冲，让超大 LOH 数组立即可被 GC 回收。
    /// </summary>
    public static ArrayBufferWriter<byte> RetainOrResetReceiveBuffer(
        ArrayBufferWriter<byte> buffer,
        int initialCapacity,
        int? retainLimitBytes = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var limit = retainLimitBytes ?? WebSocketReceiveBufferRetainBytes();
        return buffer.Capacity > Math.Max(initialCapacity, limit)
            ? new ArrayBufferWriter<byte>(initialCapacity)
            : buffer;
    }

    /// <summary>
    /// FUI 已完成消息块保留完整 Markdown/Rich 增量缓存的热尾窗口数量。
    /// 窗口外的已完成块只保留渲染后的轻量化 ScreenRow 列表（滚动仍 O(1) 零卡顿，仅终端改宽时按需重建）。
    /// </summary>
    public static int FuiHotMessageBlockCount() =>
        FuiHotMessageBlockCount(AdaptiveResourceSnapshot.Capture());

    public static int FuiHotMessageBlockCount(AdaptiveResourceSnapshot snapshot)
    {
        var highCoreBonus = snapshot.ProcessorCount >= 16;
        var baseCount = snapshot.HardwareTier switch
        {
            HardwarePerformanceTier.Constrained => 24,
            HardwarePerformanceTier.Standard => 48,
            HardwarePerformanceTier.High => highCoreBonus ? 96 : 80,
            HardwarePerformanceTier.Workstation => highCoreBonus ? 160 : 128,
            _ => 48,
        };
        return snapshot.MemoryPressure switch
        {
            MemoryPressureLevel.Elevated => Math.Max(12, baseCount / 2),
            MemoryPressureLevel.High => Math.Max(8, baseCount / 4),
            _ => baseCount,
        };
    }

    /// <summary>
    /// FumoHost 单会话断线补发环字节上限：按静态内存档位 + 动态内存压力 + 活跃会话数协同伸缩，
    /// 单会话高配低载留足冗余，多会话并发或高内存负载时自动分摊防止总环膨胀。
    /// </summary>
    public static long HostRingBufferMaxBytes(int activeSessions = 1) =>
        HostRingBufferMaxBytes(AdaptiveResourceSnapshot.Capture(), activeSessions);

    public static long HostRingBufferMaxBytes(AdaptiveResourceSnapshot snapshot, int activeSessions = 1)
    {
        var baseBytes = snapshot.HardwareTier switch
        {
            HardwarePerformanceTier.Constrained => 4 * MiB,
            HardwarePerformanceTier.Standard => 8 * MiB,
            HardwarePerformanceTier.High => 16 * MiB,
            HardwarePerformanceTier.Workstation => 32 * MiB,
            _ => 8 * MiB,
        };
        var pressureAdjusted = snapshot.MemoryPressure switch
        {
            MemoryPressureLevel.Elevated => baseBytes / 2,
            MemoryPressureLevel.High => baseBytes / 4,
            _ => baseBytes,
        };
        var sessions = Math.Max(1, activeSessions);
        var minFloor = snapshot.MemoryPressure == MemoryPressureLevel.High ? 1 * MiB : 2 * MiB;
        if (sessions <= 2)
            return Math.Max(minFloor, pressureAdjusted);
        var perSession = pressureAdjusted * 2 / sessions;
        return Math.Clamp(perSession, minFloor, pressureAdjusted);
    }

    /// <summary>
    /// FumoHost 非忙期（零活跃回合）触发后台 LOH 碎片压缩的阈值与冷却时间。
    /// 仅在完全空闲期调用；高配低载尽量少触发减少 GC 扰动，高内存压力下更积极回收碎片还给系统。
    /// </summary>
    public static LohCompactionPolicy HostLohCompactionPolicy(int liveSessionCount) =>
        HostLohCompactionPolicy(AdaptiveResourceSnapshot.Capture(), liveSessionCount);

    public static LohCompactionPolicy HostLohCompactionPolicy(AdaptiveResourceSnapshot snapshot, int liveSessionCount)
    {
        if (liveSessionCount <= 0)
        {
            return (snapshot.HardwareTier, snapshot.MemoryPressure) switch
            {
                (_, MemoryPressureLevel.High) => new(8 * MiB, TimeSpan.FromSeconds(20)),
                (HardwarePerformanceTier.Constrained, MemoryPressureLevel.Elevated) => new(8 * MiB, TimeSpan.FromSeconds(30)),
                (_, MemoryPressureLevel.Elevated) => new(12 * MiB, TimeSpan.FromSeconds(40)),
                (HardwarePerformanceTier.Workstation, _) => new(32 * MiB, TimeSpan.FromSeconds(90)),
                (HardwarePerformanceTier.Constrained, _) => new(12 * MiB, TimeSpan.FromSeconds(45)),
                _ => new(16 * MiB, TimeSpan.FromSeconds(60)),
            };
        }

        return (snapshot.HardwareTier, snapshot.MemoryPressure) switch
        {
            (HardwarePerformanceTier.Workstation or HardwarePerformanceTier.High, MemoryPressureLevel.High) =>
                new(16 * MiB, TimeSpan.FromSeconds(30)),
            (_, MemoryPressureLevel.High) =>
                new(8 * MiB, TimeSpan.FromSeconds(20)),
            (HardwarePerformanceTier.Workstation or HardwarePerformanceTier.High, MemoryPressureLevel.Elevated) =>
                new(32 * MiB, TimeSpan.FromSeconds(60)),
            (_, MemoryPressureLevel.Elevated) =>
                new(16 * MiB, TimeSpan.FromSeconds(45)),
            (HardwarePerformanceTier.Workstation, _) =>
                new(64 * MiB, TimeSpan.FromSeconds(180)),
            (HardwarePerformanceTier.High, _) =>
                new(48 * MiB, TimeSpan.FromSeconds(120)),
            (HardwarePerformanceTier.Standard, _) =>
                new(32 * MiB, TimeSpan.FromSeconds(90)),
            _ =>
                new(16 * MiB, TimeSpan.FromSeconds(60)),
        };
    }

    /// <summary>
    /// 单次大快照/大历史装载并释放临时对象后的空闲归还策略：
    /// 仅在完全空闲且经过防抖延迟后执行一次 Gen2+LOH 压缩归还操作系统，
    /// 活跃回合绝不触发，高配低载抬高触发门槛与冷却时间避免无谓 GC 扰动。
    /// </summary>
    public static BurstReclaimPolicy PostBurstReclaimPolicy() =>
        PostBurstReclaimPolicy(AdaptiveResourceSnapshot.Capture());

    public static BurstReclaimPolicy PostBurstReclaimPolicy(AdaptiveResourceSnapshot snapshot) =>
        (snapshot.HardwareTier, snapshot.MemoryPressure) switch
        {
            (_, MemoryPressureLevel.High) => new(1 * MiB, TimeSpan.FromMilliseconds(1200), TimeSpan.FromSeconds(15)),
            (HardwarePerformanceTier.Constrained, _) => new(1 * MiB, TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(20)),
            (_, MemoryPressureLevel.Elevated) => new(2 * MiB, TimeSpan.FromMilliseconds(1800), TimeSpan.FromSeconds(25)),
            (HardwarePerformanceTier.Workstation, _) => new(4 * MiB, TimeSpan.FromMilliseconds(2500), TimeSpan.FromSeconds(45)),
            (HardwarePerformanceTier.High, _) => new(3 * MiB, TimeSpan.FromMilliseconds(2000), TimeSpan.FromSeconds(30)),
            _ => new(2 * MiB, TimeSpan.FromMilliseconds(1800), TimeSpan.FromSeconds(25)),
        };

    /// <summary>按静态物理内存与当前内存压力自适应的 Skia GPU 资源缓存上限。</summary>
    public static long SkiaGpuCacheBytes(AdaptiveResourceSnapshot snapshot, bool reducedMemory)
    {
        var baseBytes = snapshot.TotalAvailableMemoryBytes switch
        {
            <= 0 => 64 * MiB,
            <= 8 * GiB => 32 * MiB,
            <= 16 * GiB => 48 * MiB,
            <= 32 * GiB => 64 * MiB,
            <= 64 * GiB => 96 * MiB,
            _ => 128 * MiB,
        };
        var adjusted = snapshot.MemoryPressure switch
        {
            MemoryPressureLevel.Elevated => Math.Max(16 * MiB, baseBytes * 3 / 4),
            MemoryPressureLevel.High => Math.Max(16 * MiB, baseBytes / 2),
            _ => baseBytes,
        };
        return reducedMemory ? Math.Max(16 * MiB, adjusted / 2) : adjusted;
    }

    /// <summary>按静态物理内存与当前内存压力自适应的语法高亮 grammar 缓存容量。</summary>
    public static int SyntaxGrammarCacheCapacity(AdaptiveResourceSnapshot snapshot, bool reducedMemory)
    {
        var baseCapacity = snapshot.TotalAvailableMemoryBytes switch
        {
            <= 0 => 10,
            <= 8 * GiB => 4,
            <= 16 * GiB => 8,
            <= 32 * GiB => 12,
            _ => 16,
        };
        var adjusted = snapshot.MemoryPressure switch
        {
            MemoryPressureLevel.Elevated => Math.Max(3, baseCapacity * 3 / 4),
            MemoryPressureLevel.High => Math.Max(3, baseCapacity / 2),
            _ => baseCapacity,
        };
        return reducedMemory ? Math.Max(3, adjusted / 2) : adjusted;
    }
}

/// <summary>
/// 跨端共享的空闲期内存归还协调器：
/// 合并短时间内的多次大快照/大历史突发分配，在完全空闲且超过防抖延迟与冷却时间后，
/// 执行一次真正会压缩 LOH 并向操作系统归还空段的 Gen2 回收；活跃期绝不触发。
/// </summary>
public sealed class AdaptiveIdleReclaimer : IDisposable
{
    private readonly Func<bool> _isBusy;
    private readonly Func<int> _liveSessionCount;
    private readonly Func<AdaptiveResourceSnapshot> _captureSnapshot;
    private readonly Action _compactAction;
    private long _pendingBurstBytes;
    private long _lastCompactTimestamp;
    private int _scheduled;
    private int _disposed;

    public AdaptiveIdleReclaimer(
        Func<bool> isBusy,
        Func<int>? liveSessionCount = null,
        Func<AdaptiveResourceSnapshot>? captureSnapshot = null,
        Action? compactAction = null)
    {
        _isBusy = isBusy ?? throw new ArgumentNullException(nameof(isBusy));
        _liveSessionCount = liveSessionCount ?? (() => 1);
        _captureSnapshot = captureSnapshot ?? AdaptiveResourceSnapshot.Capture;
        _compactAction = compactAction ?? DefaultCompactLoh;
    }

    /// <summary>记录一次已释放的大块突发负载（如历史快照发送/接收），达到档位门槛后安排一次空闲归还。</summary>
    public void NoteBurstBytes(long bytes)
    {
        if (bytes <= 0 || Volatile.Read(ref _disposed) != 0) return;
        var total = Interlocked.Add(ref _pendingBurstBytes, bytes);
        var policy = AdaptiveResourceProfile.PostBurstReclaimPolicy(_captureSnapshot());
        if (total < policy.TriggerBytes) return;
        ScheduleDelayedCheck(policy.Delay);
    }

    /// <summary>
    /// 在已知非忙期（例如会话卸载或回合结束）立即检查 LOH 碎片或已累积的大突发负载；
    /// 若仍在冷却期或有活跃工作则直接返回，不产生任何停顿。
    /// </summary>
    public bool TryReclaimIfIdle()
    {
        if (Volatile.Read(ref _disposed) != 0 || _isBusy()) return false;

        var snapshot = _captureSnapshot();
        var burstPolicy = AdaptiveResourceProfile.PostBurstReclaimPolicy(snapshot);
        var pendingBurst = Volatile.Read(ref _pendingBurstBytes);
        var hasBurst = pendingBurst >= burstPolicy.TriggerBytes;

        var lohPolicy = AdaptiveResourceProfile.HostLohCompactionPolicy(snapshot, _liveSessionCount());
        var hasFragmentation = false;
        if (!hasBurst)
        {
            var generations = GC.GetGCMemoryInfo().GenerationInfo;
            hasFragmentation = generations.Length > 3 &&
                generations[3].FragmentationAfterBytes >= lohPolicy.FragmentationThresholdBytes;
        }
        if (!hasBurst && !hasFragmentation) return false;

        var cooldown = hasBurst ? burstPolicy.Cooldown : lohPolicy.Cooldown;
        var now = Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref _lastCompactTimestamp);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < cooldown) return false;
        if (Interlocked.CompareExchange(ref _lastCompactTimestamp, now, last) != last) return false;

        Interlocked.Exchange(ref _pendingBurstBytes, 0);
        _compactAction();
        return true;
    }

    private void ScheduleDelayedCheck(TimeSpan delay)
    {
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0) return;
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            Volatile.Write(ref _scheduled, 0);
            if (Volatile.Read(ref _disposed) != 0) return;
            TryReclaimIfIdle();
        }, TaskScheduler.Default);
    }

    private static void DefaultCompactLoh()
    {
        // CoreCLR 仅在 blocking:true + Aggressive 的完全 Gen2 回收中执行 LargeObjectHeapCompactionMode.CompactOnce
        // 并向操作系统实际归还空段；本方法只在已确认零活跃回合的防抖空闲窗内调用。
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void Dispose() => Volatile.Write(ref _disposed, 1);
}
