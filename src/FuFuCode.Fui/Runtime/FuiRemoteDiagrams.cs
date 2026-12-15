using System.Security.Cryptography;
using System.Text;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>把宿主声明的图表格式投影给同步排版器。未命中时先显示源码，在后台请求宿主，绝不在排版线程等 RPC。</summary>
internal sealed class FuiRemoteDiagrams : IDisposable
{
    private const int MaxEntries = 64;
    private const int MaxBytes = 24 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly Func<HostDiagramRenderArgs, CancellationToken, Task<HostDiagramRenderResult>> _render;
    private readonly Action _changed;
    private readonly Dictionary<CacheKey, DiagramRenderResult> _entries = [];
    private readonly HashSet<CacheKey> _usedThisLayout = [];
    private int _bytes;
    private int _pendingBytes;
    private bool _disposed;

    private readonly record struct CacheKey(string Format, string? Path, bool Dark, int Width, int Height, string Hash);
    internal static readonly DiagramRenderResult Pending = new(false, "", [], null);
    internal IReadOnlyList<(string ExtensionId, DiagramRenderer Renderer)> Renderers { get; }

    internal FuiRemoteDiagrams(IReadOnlyList<HostDiagramRendererInfo> formats,
        Func<HostDiagramRenderArgs, CancellationToken, Task<HostDiagramRenderResult>> render, Action changed)
    {
        _render = render;
        _changed = changed;
        Renderers = formats.Select(info => (info.ExtensionId, new DiagramRenderer(info.Fences, info.FileSuffixes, Resolve))).ToArray();
    }

    // 仅淘汰本次排版尚未使用的旧项，否则长会话超出缓存后，每张图完成都会触发下一轮互相淘汰和重新请求。
    internal void BeginLayout()
    {
        lock (_gate) _usedThisLayout.Clear();
    }

    private DiagramRenderResult Resolve(DiagramRenderRequest request)
    {
        var weight = (request.SourceBytes?.Length ?? 0) + 2L * (request.SourceText?.Length ?? 0);
        if (weight > MaxBytes * 2) return DiagramRenderResult.Fail("图表源数据过大。");
        var hash = SHA256.HashData(request.SourceBytes ?? Encoding.UTF8.GetBytes(request.SourceText ?? ""));
        var key = new CacheKey(request.Format, request.FilePath, request.IsDark, request.MaxWidthPx, request.MaxHeightPx,
            Convert.ToHexString(hash));
        lock (_gate)
        {
            if (_disposed) return Pending;
            if (_entries.TryGetValue(key, out var cached))
            {
                _usedThisLayout.Add(key);
                return cached;
            }
            if (_pendingBytes + weight > MaxBytes * 2 || _entries.Count >= MaxEntries && !DiscardCompleted()) return Pending;
            _entries.Add(key, Pending);
            _usedThisLayout.Add(key);
            _pendingBytes += (int)weight;
            var token = _lifetime.Token;
            _ = Task.Run(() => RenderAsync(key, request, (int)weight, token), token);
            return Pending;
        }
    }

    private bool DiscardCompleted()
    {
        foreach (var (key, result) in _entries)
        {
            if (ReferenceEquals(result, Pending) || _usedThisLayout.Contains(key)) continue;
            _entries.Remove(key);
            _bytes -= result.Data.Length;
            return true;
        }
        return false;
    }

    private async Task RenderAsync(CacheKey key, DiagramRenderRequest request, int weight, CancellationToken ct)
    {
        DiagramRenderResult outcome;
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var args = new HostDiagramRenderArgs(request.Format, request.SourceText,
                    request.SourceBytes is { } bytes ? Convert.ToBase64String(bytes) : null, request.FilePath,
                    request.IsDark, request.MaxWidthPx, request.MaxHeightPx);
                var result = await _render(args, ct).ConfigureAwait(false);
                outcome = result.Supported && result.Ok && !string.IsNullOrEmpty(result.DataBase64)
                    ? new(true, result.MediaType, Convert.FromBase64String(result.DataBase64), null)
                    : DiagramRenderResult.Fail(result.Error ?? "宿主未提供此图表格式的渲染结果。");
                if (outcome.Data.Length > MaxBytes) outcome = DiagramRenderResult.Fail("图表渲染结果过大。");
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            outcome = DiagramRenderResult.Fail(TerminalText.SingleLine(ex.GetBaseException().Message));
        }
        lock (_gate)
        {
            if (_disposed) return;
            _pendingBytes -= weight;
            while (_bytes + outcome.Data.Length > MaxBytes && DiscardCompleted()) { }
            if (_bytes + outcome.Data.Length > MaxBytes) outcome = DiagramRenderResult.Fail("图表缓存已满，显示源码。");
            _entries[key] = outcome;
            _bytes += outcome.Data.Length;
        }
        _changed();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _entries.Clear();
            _usedThisLayout.Clear();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
