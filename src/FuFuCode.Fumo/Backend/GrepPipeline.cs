using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 并行 DFS 检索管线：保留精确的字典序深度优先输出顺序与无状态分页游标，
/// 同时将目录单遍枚举、.gitignore/过滤评估与文件池化批量扫描全面并行化，
/// 并对早停友好（前少量目录内即写满首页时自动止损，零命中或聚合模式瞬间释放全部逻辑核）。
/// </summary>
internal static class GrepPipeline
{
    private const int InitialEarlyStopDirProbe = 8;
    private const int EarlyStopUnlockFileThreshold = 4;
    private const int EarlyStopUnlockDirThreshold = 3;
    private const int MaxAheadFiles = 4096;

    /// <summary>单文件目标零线程直扫入口：避免为单个文件起额外 OS 线程与工作池。</summary>
    public static void RunSingleFile(string full, string display, GrepSearchPage page, GrepMatcher matcher,
        CancellationToken ct)
    {
        if (page.CursorNotReached)
        {
            if (!page.LocateCursor(display, out var startAfter)) return;
            if (startAfter < 0) return;
            ScanAndAcceptOne(full, display, -1, true, startAfter, page, matcher, ct);
            return;
        }
        ScanAndAcceptOne(full, display, -1, true, 0, page, matcher, ct);
    }

    private static void ScanAndAcceptOne(string full, string display, long knownSize, bool isReparse,
        int startAfter, GrepSearchPage page, GrepMatcher matcher, CancellationToken ct)
    {
        using var scratch = new GrepFileScanner.Scratch();
        var result = GrepFileScanner.Scan(full, matcher, page.ScanOptions(), startAfter, () => page.Done, ct,
            scratch, knownSize, isReparse);
        if (result.CursorInvalid) { page.MarkCursorInvalid(); return; }
        if (!page.Accept(display, result)) return;
        Replay(full, display, knownSize, isReparse, result, page, matcher, scratch, ct);
    }

    /// <summary>并行目录树检索：若带游标则先只比对路径推进到游标文件，再从该处并发接管剩余 DFS 树。</summary>
    public static void Run(ProductionToolDispatcher dispatcher, SearchScope scope, CandidateFilter filter,
        bool includeIgnored, GrepSearchPage page, GrepMatcher matcher, TraversalNotes notes, CancellationToken ct)
    {
        if (!page.CursorNotReached)
        {
            var rootNode = new DirNode(scope.Root, scope.RootPath, scope.Ignore, depth: 0);
            RunParallelFromRoots([rootNode], [], dispatcher, scope, filter, includeIgnored, page, matcher, notes, ct);
            return;
        }

        // 1) 游标定位阶段：仅单遍枚举路径并比较展示坐标，绝不开文件、不启工作池。
        var stack = new Stack<DirectoryChild>();
        stack.Push(new DirectoryChild(scope.Root, scope.RootPath, scope.Ignore));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var cur = stack.Pop();
            var snapshot = dispatcher.EnumerateDirectorySinglePass(
                cur.Full, cur.NormWithSlash, cur.Ignore, scope, filter, includeIgnored, ct);
            notes.Add(snapshot.ExcludedDirectories, snapshot.LinkedDirectories);

            for (var i = 0; i < snapshot.Files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                ref readonly var file = ref snapshot.Files[i];
                if (!page.LocateCursor(file.Display, out var startAfter)) continue;

                if (startAfter >= 0)
                {
                    using var scratch = new GrepFileScanner.Scratch();
                    var first = GrepFileScanner.Scan(file.Full, matcher, page.ScanOptions(), startAfter,
                        () => page.Done, ct, scratch, file.KnownSize, file.IsReparsePoint);
                    if (first.CursorInvalid) { page.MarkCursorInvalid(); return; }
                    if (!page.Accept(file.Display, first)) return;
                    if (!Replay(file.Full, file.Display, file.KnownSize, file.IsReparsePoint,
                            first, page, matcher, scratch, ct))
                        return;
                }

                if (page.Done) return;

                // 游标位置之后剩余同级文件 + 子目录 + 祖先栈未访问右兄弟，整体切入并行管线
                CandidateFile[]? tailFiles = i + 1 < snapshot.Files.Length
                    ? snapshot.Files[(i + 1)..]
                    : null;
                var pendingNodes = new List<DirNode>(snapshot.Children.Length + stack.Count);
                foreach (var child in snapshot.Children)
                    pendingNodes.Add(new DirNode(child.Full, child.NormWithSlash, child.Ignore, depth: 1));
                while (stack.Count > 0)
                {
                    var ancestorSibling = stack.Pop();
                    pendingNodes.Add(new DirNode(ancestorSibling.Full, ancestorSibling.NormWithSlash, ancestorSibling.Ignore, depth: 1));
                }

                RunParallelFromRoots(pendingNodes, tailFiles ?? [], dispatcher, scope, filter, includeIgnored, page, matcher, notes, ct);
                return;
            }

            for (var c = snapshot.Children.Length - 1; c >= 0; c--)
                stack.Push(snapshot.Children[c]);
        }
    }

    private static void RunParallelFromRoots(IReadOnlyList<DirNode> rootNodes, CandidateFile[] immediateFiles,
        ProductionToolDispatcher dispatcher, SearchScope scope, CandidateFilter filter, bool includeIgnored,
        GrepSearchPage page, GrepMatcher matcher, TraversalNotes notes, CancellationToken ct)
    {
        if (rootNodes.Count == 0 && immediateFiles.Length == 0) return;

        using var coordinator = new ParallelCoordinator(
            rootNodes, immediateFiles, dispatcher, scope, filter, includeIgnored, page, matcher, notes, ct);
        coordinator.Execute();
    }

    /// <summary>尾页回放：复用同一个池化 Scratch 在剩余行中继续推进。</summary>
    private static bool Replay(string full, string display, long knownSize, bool isReparse, GrepFileResult result,
        GrepSearchPage page, GrepMatcher matcher, GrepFileScanner.Scratch scratch, CancellationToken ct)
    {
        while (result.More && !page.Done)
        {
            var next = GrepFileScanner.Scan(full, matcher, page.ScanOptions(), result.ResumeAfter, () => page.Done, ct,
                scratch, knownSize, isReparse);
            if (next.CursorInvalid) { page.MarkCursorInvalid(); return false; }
            if (!page.Accept(display, next)) return false;
            if (next.More && next.ResumeAfter <= result.ResumeAfter) return !page.Done;
            result = next;
        }
        return !page.Done;
    }

    private sealed class DirNode(string full, string normWithSlash, IgnoreStack ignore, int depth)
    {
        public readonly string Full = full;
        public readonly string NormWithSlash = normWithSlash;
        public readonly IgnoreStack Ignore = ignore;
        public readonly int Depth = depth;

        public int EnumState; // 0=未枚举, 1=枚举中, 2=已完成
        public CandidateFile[] Files = [];
        public GrepFileResult?[] Results = [];
        public byte[] FileClaimed = [];
        public DirNode[] Children = [];
        public int ExcludedDirectories;
        public int LinkedDirectories;
        public int BatchCursor;
        public ManualResetEventSlim? EnumEvent;

        public bool TryClaimEnumerate() => Interlocked.CompareExchange(ref EnumState, 1, 0) == 0;
        public bool IsEnumerated => Volatile.Read(ref EnumState) == 2;
    }

    private sealed class ParallelCoordinator : IDisposable
    {
        private readonly ProductionToolDispatcher _dispatcher;
        private readonly SearchScope _scope;
        private readonly CandidateFilter _filter;
        private readonly bool _includeIgnored;
        private readonly GrepSearchPage _page;
        private readonly GrepMatcher _matcher;
        private readonly TraversalNotes _notes;
        private readonly CancellationToken _ct;
        private readonly CancellationTokenSource _stop;

        private readonly IReadOnlyList<DirNode> _topNodes;
        private readonly CandidateFile[] _immediateFiles;
        private readonly object _gate = new();
        private readonly object _waitGate = new();
        private readonly Stack<DirNode> _dirStack = new(64);
        private readonly Queue<DirNode> _fileFrontier = new(64);

        private int _inFlightDirs;
        private int _expandedDirs;
        private int _dirExpansionLimit;
        private int _unconsumedFiles;
        private int _consumedFilesCount;
        private int _consumedDirsCount;
        private volatile bool _aborted;
        private bool _consumerWaiting;
        private ExceptionDispatchInfo? _workerError;

        public ParallelCoordinator(IReadOnlyList<DirNode> rootNodes, CandidateFile[] immediateFiles,
            ProductionToolDispatcher dispatcher, SearchScope scope, CandidateFilter filter, bool includeIgnored,
            GrepSearchPage page, GrepMatcher matcher, TraversalNotes notes, CancellationToken ct)
        {
            _topNodes = rootNodes;
            _immediateFiles = immediateFiles;
            _dispatcher = dispatcher;
            _scope = scope;
            _filter = filter;
            _includeIgnored = includeIgnored;
            _page = page;
            _matcher = matcher;
            _notes = notes;
            _ct = ct;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var initialOpts = page.ScanOptions();
            _dirExpansionLimit = initialOpts.Mode == GrepOutputMode.Content && initialOpts.MaxHits <= 100
                ? InitialEarlyStopDirProbe
                : int.MaxValue;
        }

        public void Execute()
        {
            using var consumerScratch = new GrepFileScanner.Scratch();

            // 快速无线程直扫分支：只有单个根节点且无立即文件时先枚举根节点探清形状
            if (_immediateFiles.Length == 0 && _topNodes.Count == 1)
            {
                var root = _topNodes[0];
                if (root.TryClaimEnumerate())
                    PopulateNode(root, consumerScratch);
                if (root.Children.Length == 0 && root.Files.Length <= 1)
                {
                    _notes.Add(root.ExcludedDirectories, root.LinkedDirectories);
                    if (root.Files.Length == 1)
                    {
                        ref readonly var f = ref root.Files[0];
                        ScanAndAcceptOne(f.Full, f.Display, f.KnownSize, f.IsReparsePoint, 0, _page, _matcher, _ct);
                    }
                    return;
                }
            }

            // 按反向入栈保证 _dirStack 弹出严格遵循 DFS 前序
            for (var i = _topNodes.Count - 1; i >= 0; i--)
            {
                var node = _topNodes[i];
                if (node.IsEnumerated)
                {
                    PushNodeContentsLocked(node);
                }
                else
                {
                    _dirStack.Push(node);
                }
            }

            var maxWorkers = Math.Clamp(Environment.ProcessorCount, 2, 24);
            // 仅单一扁平目录无子目录（如 4 个 4MB 文件）：按文件数匹配精准工作线程数
            var hasDirsToExplore = _dirStack.Count > 0;
            var workerCount = hasDirsToExplore
                ? maxWorkers
                : Math.Clamp(_topNodes.Count == 1 ? _topNodes[0].Files.Length - 1 : maxWorkers, 0, maxWorkers);

            Task[] workers = workerCount > 0 ? new Task[workerCount] : [];
            for (var w = 0; w < workerCount; w++)
                workers[w] = Task.Run(WorkerLoop, CancellationToken.None);

            try
            {
                try
                {
                    // 优先消费 immediateFiles（游标所在目录余下部分）
                    if (_immediateFiles.Length > 0)
                    {
                        foreach (ref readonly var f in _immediateFiles.AsSpan())
                        {
                            _ct.ThrowIfCancellationRequested();
                            if (_page.Done) return;
                            var res = GrepFileScanner.Scan(f.Full, _matcher, _page.ScanOptions(), 0,
                                () => _page.Done, _stop.Token, consumerScratch, f.KnownSize, f.IsReparsePoint);
                            if (res.CursorInvalid) { _page.MarkCursorInvalid(); return; }
                            if (!_page.Accept(f.Display, res)) return;
                            if (!Replay(f.Full, f.Display, f.KnownSize, f.IsReparsePoint, res, _page, _matcher, consumerScratch, _ct))
                                return;
                        }
                    }

                    // 严格 DFS 顺序消费所有节点
                    for (var i = 0; i < _topNodes.Count; i++)
                    {
                        if (!ConsumeSubtree(_topNodes[i], consumerScratch))
                            break;
                    }
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _workerError) is { } err)
                {
                    err.Throw();
                }

                ThrowWorkerErrorIfAny();
            }
            finally
            {
                _aborted = true;
                _stop.Cancel();
                lock (_gate) Monitor.PulseAll(_gate);
                if (Volatile.Read(ref _consumerWaiting))
                {
                    lock (_waitGate) Monitor.PulseAll(_waitGate);
                }
                if (workers.Length > 0)
                    Task.WaitAll(workers);
            }
        }

        private bool ConsumeSubtree(DirNode node, GrepFileScanner.Scratch consumerScratch)
        {
            _ct.ThrowIfCancellationRequested();
            if (_page.Done) return false;
            ThrowWorkerErrorIfAny();

            if (!node.IsEnumerated)
            {
                if (node.TryClaimEnumerate())
                {
                    PopulateNode(node, consumerScratch);
                    lock (_gate)
                    {
                        EnqueueChildrenAndFrontierLocked(node);
                        Monitor.PulseAll(_gate);
                    }
                }
                else
                {
                    var ev = node.EnumEvent;
                    if (ev is null)
                    {
                        var created = new ManualResetEventSlim(false);
                        ev = Interlocked.CompareExchange(ref node.EnumEvent, created, null) ?? created;
                        if (!ReferenceEquals(ev, created)) created.Dispose();
                    }
                    if (!node.IsEnumerated)
                    {
                        while (!node.IsEnumerated)
                        {
                            ThrowWorkerErrorIfAny();
                            _ct.ThrowIfCancellationRequested();
                            if (_page.Done) return false;
                            if (ev.Wait(15, _ct)) break;
                        }
                    }
                }
            }

            _notes.Add(node.ExcludedDirectories, node.LinkedDirectories);
            _consumedDirsCount++;
            CheckUnlockEarlyStopProbe();

            var files = node.Files;
            for (var i = 0; i < files.Length; i++)
            {
                _ct.ThrowIfCancellationRequested();
                if (_page.Done) return false;

                var result = Volatile.Read(ref node.Results[i]);
                if (result is null)
                {
                    if (Interlocked.CompareExchange(ref node.FileClaimed[i], 1, 0) == 0)
                    {
                        ref readonly var cf = ref files[i];
                        result = GrepFileScanner.Scan(cf.Full, _matcher, _page.ScanOptions(), 0,
                            () => _page.Done, _stop.Token, consumerScratch, cf.KnownSize, cf.IsReparsePoint);
                        Volatile.Write(ref node.Results[i], result);
                    }
                    else
                    {
                        result = WaitForWorkerFileResult(node, i);
                    }
                }

                var remaining = Interlocked.Decrement(ref _unconsumedFiles);
                if (remaining == (MaxAheadFiles * 3) / 4)
                {
                    lock (_gate) Monitor.PulseAll(_gate);
                }
                _consumedFilesCount++;
                CheckUnlockEarlyStopProbe();

                // 消费完当前项立即断开结果引用以减轻长扫描堆压力（不置空 Files/FileClaimed，避免仍在扫描批量的工作线程越界）
                node.Results[i] = null;

                ref readonly var file = ref files[i];
                if (result.CursorInvalid) { _page.MarkCursorInvalid(); return false; }
                if (!_page.Accept(file.Display, result)) return false;
                if (result.More && !Replay(file.Full, file.Display, file.KnownSize, file.IsReparsePoint,
                        result, _page, _matcher, consumerScratch, _ct))
                    return false;
            }

            var children = node.Children;
            node.EnumEvent?.Dispose();
            node.EnumEvent = null;

            for (var c = 0; c < children.Length; c++)
            {
                if (!ConsumeSubtree(children[c], consumerScratch))
                    return false;
            }
            return !_page.Done;
        }

        private void CheckUnlockEarlyStopProbe()
        {
            if (Volatile.Read(ref _dirExpansionLimit) != int.MaxValue &&
                (_consumedFilesCount >= EarlyStopUnlockFileThreshold || _consumedDirsCount >= EarlyStopUnlockDirThreshold))
            {
                Volatile.Write(ref _dirExpansionLimit, int.MaxValue);
                lock (_gate) Monitor.PulseAll(_gate);
            }
        }

        private GrepFileResult WaitForWorkerFileResult(DirNode node, int index)
        {
            var spin = new SpinWait();
            GrepFileResult? res;
            while ((res = Volatile.Read(ref node.Results[index])) is null)
            {
                ThrowWorkerErrorIfAny();
                _ct.ThrowIfCancellationRequested();
                if (_page.Done || _aborted) return GrepFileResult.Empty;
                if (spin.NextSpinWillYield)
                {
                    lock (_waitGate)
                    {
                        _consumerWaiting = true;
                        try
                        {
                            res = Volatile.Read(ref node.Results[index]);
                            if (res is not null) break;
                            ThrowWorkerErrorIfAny();
                            if (_page.Done || _aborted) return GrepFileResult.Empty;
                            Monitor.Wait(_waitGate, 15);
                        }
                        finally
                        {
                            _consumerWaiting = false;
                        }
                    }
                }
                else
                {
                    spin.SpinOnce();
                }
            }
            return res;
        }

        private void WorkerLoop()
        {
            using var scratch = new GrepFileScanner.Scratch();
            try
            {
                while (!_aborted && !_page.Done && !_stop.IsCancellationRequested)
                {
                    // 1) 优先从前排活跃节点批量领取未扫描文件（避免全靠目录入队导致大目录单核卡死）
                    if (TryClaimFileBatch(out var fileNode, out var startIdx, out var endIdx))
                    {
                        ScanBatch(fileNode, startIdx, endIdx, scratch);
                        continue;
                    }

                    // 2) 弹出待枚举 DFS 目录
                    if (TryPopDirToExpand(out var dirNode))
                    {
                        try
                        {
                            if (dirNode.TryClaimEnumerate())
                            {
                                PopulateNode(dirNode, scratch);
                                lock (_gate)
                                {
                                    _inFlightDirs--;
                                    EnqueueChildrenAndFrontierLocked(dirNode);
                                    Monitor.PulseAll(_gate);
                                }
                                // 若当前目录只含少量小文件且无子目录（如叶子包），直接由本线程顺手扫完前几个以省掉队列跳跃
                                if (dirNode.Children.Length == 0 && dirNode.Files.Length is > 0 and <= 8)
                                {
                                    while (TryClaimSpecificNodeBatch(dirNode, out var s, out var e))
                                        ScanBatch(dirNode, s, e, scratch);
                                }
                            }
                            else
                            {
                                lock (_gate)
                                {
                                    _inFlightDirs--;
                                    Monitor.PulseAll(_gate);
                                }
                            }
                        }
                        catch
                        {
                            lock (_gate)
                            {
                                _inFlightDirs--;
                                Monitor.PulseAll(_gate);
                            }
                            throw;
                        }
                        continue;
                    }

                    // 3) 暂时没有可执行项：区分“全树已完成”与“临时背压/早停探测等待”
                    lock (_gate)
                    {
                        if (_aborted || _page.Done || _stop.IsCancellationRequested) return;
                        if (_fileFrontier.Count > 0) continue;
                        if (_dirStack.Count == 0 && _inFlightDirs == 0) return;
                        Monitor.Wait(_gate, 10);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常取消或页面写满早停
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _workerError, ExceptionDispatchInfo.Capture(ex), null);
                _aborted = true;
                _stop.Cancel();
                lock (_gate) Monitor.PulseAll(_gate);
                SignalWaiters();
            }
        }

        private void ScanBatch(DirNode node, int startIdx, int endIdx, GrepFileScanner.Scratch scratch)
        {
            var files = node.Files;
            for (var i = startIdx; i < endIdx; i++)
            {
                if (_aborted || _page.Done || _stop.IsCancellationRequested) break;
                if (Interlocked.CompareExchange(ref node.FileClaimed[i], 1, 0) != 0) continue;

                ref readonly var f = ref files[i];
                var options = _page.ScanOptions();
                var result = GrepFileScanner.Scan(f.Full, _matcher, options, 0,
                    () => _page.Done, _stop.Token, scratch, f.KnownSize, f.IsReparsePoint);
                Volatile.Write(ref node.Results[i], result);
                if (Volatile.Read(ref _consumerWaiting)) SignalWaiters();
            }
        }

        private void SignalWaiters()
        {
            lock (_waitGate) Monitor.PulseAll(_waitGate);
        }

        private void ThrowWorkerErrorIfAny()
        {
            if (Volatile.Read(ref _workerError) is { } err) err.Throw();
        }

        private void PopulateNode(DirNode node, GrepFileScanner.Scratch _)
        {
            var snapshot = _dispatcher.EnumerateDirectorySinglePass(
                node.Full, node.NormWithSlash, node.Ignore, _scope, _filter, _includeIgnored, _stop.Token);
            node.ExcludedDirectories = snapshot.ExcludedDirectories;
            node.LinkedDirectories = snapshot.LinkedDirectories;
            node.Files = snapshot.Files;
            if (snapshot.Files.Length > 0)
            {
                node.Results = new GrepFileResult?[snapshot.Files.Length];
                node.FileClaimed = new byte[snapshot.Files.Length];
                Interlocked.Add(ref _unconsumedFiles, snapshot.Files.Length);
            }
            if (snapshot.Children.Length > 0)
            {
                var children = new DirNode[snapshot.Children.Length];
                for (var i = 0; i < snapshot.Children.Length; i++)
                {
                    ref readonly var c = ref snapshot.Children[i];
                    children[i] = new DirNode(c.Full, c.NormWithSlash, c.Ignore, node.Depth + 1);
                }
                node.Children = children;
            }
            Volatile.Write(ref node.EnumState, 2);
            node.EnumEvent?.Set();
        }

        private void PushNodeContentsLocked(DirNode node)
        {
            EnqueueChildrenAndFrontierLocked(node);
        }

        private void EnqueueChildrenAndFrontierLocked(DirNode node)
        {
            if (node.BatchCursor < node.Files.Length)
                _fileFrontier.Enqueue(node);
            var children = node.Children;
            for (var c = children.Length - 1; c >= 0; c--)
                _dirStack.Push(children[c]);
        }

        private bool TryPopDirToExpand(out DirNode node)
        {
            lock (_gate)
            {
                if (_dirStack.Count > 0 &&
                    _expandedDirs < Volatile.Read(ref _dirExpansionLimit) &&
                    Volatile.Read(ref _unconsumedFiles) < MaxAheadFiles)
                {
                    while (_dirStack.Count > 0)
                    {
                        var candidate = _dirStack.Pop();
                        if (candidate.IsEnumerated) continue;
                        _expandedDirs++;
                        _inFlightDirs++;
                        node = candidate;
                        return true;
                    }
                }
            }
            node = null!;
            return false;
        }

        private bool TryClaimFileBatch(out DirNode node, out int startIdx, out int endIdx)
        {
            lock (_gate)
            {
                while (_fileFrontier.Count > 0)
                {
                    var head = _fileFrontier.Peek();
                    if (ClaimFromNodeLocked(head, out startIdx, out endIdx))
                    {
                        if (head.BatchCursor >= head.Files.Length)
                            _fileFrontier.Dequeue();
                        node = head;
                        return true;
                    }
                    _fileFrontier.Dequeue();
                }
            }
            node = null!;
            startIdx = endIdx = 0;
            return false;
        }

        private bool TryClaimSpecificNodeBatch(DirNode target, out int startIdx, out int endIdx)
        {
            lock (_gate)
            {
                return ClaimFromNodeLocked(target, out startIdx, out endIdx);
            }
        }

        private static bool ClaimFromNodeLocked(DirNode node, out int startIdx, out int endIdx)
        {
            var files = node.Files;
            var cur = node.BatchCursor;
            if (cur >= files.Length)
            {
                startIdx = endIdx = 0;
                return false;
            }
            startIdx = cur;
            long batchBytes = 0;
            var count = 0;
            while (cur < files.Length && count < 8 && (count == 0 || batchBytes < 128 * 1024))
            {
                var sz = files[cur].KnownSize;
                batchBytes += sz > 0 ? sz : 16 * 1024;
                cur++;
                count++;
            }
            node.BatchCursor = cur;
            endIdx = cur;
            return true;
        }

        public void Dispose() => _stop.Dispose();
    }
}
