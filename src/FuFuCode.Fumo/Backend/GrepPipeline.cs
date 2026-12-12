using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 有界并发的检索管线：工作线程**每个文件只读一遍**并产出轻量输出块，消费端按遍历序归并，
/// 写够一页立刻取消剩余任务。取代"先成批预筛 1024 个文件、再串行重读命中文件"的两遍全文件读取，
/// 也不再为首页预算已满的查询白读整批文件。
/// </summary>
internal static class GrepPipeline
{
    /// <summary>在飞文件数上限：够吃满并行 I/O，又不至于在首页写满后白读太多文件。</summary>
    private const int MaxDegree = 8;

    public static void Run(IEnumerable<(string Full, string Display)> candidates, GrepSearchPage page,
        GrepMatcher matcher, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var source = candidates.GetEnumerator();

        // 1) 游标未到达前串行推进：只比较展示路径，不开文件，也不做并行预读。
        while (page.CursorNotReached)
        {
            if (!source.MoveNext()) return;
            var (full, display) = source.Current;
            if (!page.LocateCursor(display, out var startAfter)) continue;
            if (startAfter < 0) continue; // 聚合游标：跳过游标文件本身，从下一个文件继续
            var first = GrepFileScanner.Scan(full, matcher, page.ScanOptions(), startAfter, () => page.Done, ct);
            if (first.CursorInvalid) { page.MarkCursorInvalid(); return; }
            if (!page.Accept(display, first)) return;
            if (!Replay(full, display, first, page, matcher, ct)) return;
            break;
        }

        // 2) 滑动窗口：按遍历序消费，完成一个补一个；页面写满即取消剩余任务。
        var degree = Math.Clamp(Environment.ProcessorCount, 2, MaxDegree);
        var window = new Queue<(string Full, string Display, Task<GrepFileResult> Task)>(degree);
        try
        {
            while (true)
            {
                while (window.Count < degree && !page.Done && source.MoveNext())
                {
                    var (full, display) = source.Current;
                    var options = page.ScanOptions();
                    var task = Task.Run(
                        () => GrepFileScanner.Scan(full, matcher, options, 0, () => page.Done, stop.Token), stop.Token);
                    window.Enqueue((full, display, task));
                }
                if (window.Count == 0) return;

                var head = window.Dequeue();
                GrepFileResult result;
                try
                {
                    result = head.Task.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return; // 页面已写满，在飞任务被取消：本页到此为止。
                }
                if (!page.Accept(head.Display, result)) return;
                if (!Replay(head.Full, head.Display, result, page, matcher, ct)) return;
            }
        }
        finally
        {
            stop.Cancel();
            // 早停后仍在飞的任务必须观察异常，避免未观测异常污染进程。
            foreach (var pending in window)
                _ = pending.Task.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// 尾页回放：文件还有未产出的命中时，从上一轮的续页游标继续扫描同一个文件。
    /// 只有"页面还装得下、文件产出被自身上限截断"时才发生，正常翻页由游标驱动。
    /// </summary>
    private static bool Replay(string full, string display, GrepFileResult result, GrepSearchPage page,
        GrepMatcher matcher, CancellationToken ct)
    {
        while (result.More && !page.Done)
        {
            var next = GrepFileScanner.Scan(full, matcher, page.ScanOptions(), result.ResumeAfter, () => page.Done, ct);
            if (next.CursorInvalid) { page.MarkCursorInvalid(); return false; }
            if (!page.Accept(display, next)) return false;
            if (next.More && next.ResumeAfter <= result.ResumeAfter) return !page.Done; // 防御：游标不前进就收手
            result = next;
        }
        return !page.Done;
    }
}
