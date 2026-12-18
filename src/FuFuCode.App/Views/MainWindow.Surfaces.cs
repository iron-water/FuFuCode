using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.App;

public partial class MainWindow
{
    private RemoteSurfaceClient? _surfaces;
    private Task? _surfaceWatch;
    private long _lastAppliedSurfaceRevision = -1;
    private readonly Dictionary<string, SidebarZone> _remoteSurfaceZones = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _remoteSurfaceHidden = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SidebarZone, string> _remoteSurfaceActive = [];

    private void StartSurfaceClient()
    {
        if (_closed || _host is not { HasLiveSession: true } host) return;
        _surfaces ??= new RemoteSurfaceClient(new RemoteSessionOptions(host.Manager.Layout, "app")
        {
            ClientId = host.ClientId + "-surfaces",
            StartHost = false,
        });
        _extensionHost?.BindSurfaceCallbacks(
            (args, ct) => _surfaces.RunActionAsync(args, ct),
            (cmd, ct) => _surfaces.ExecuteAsync(cmd, CurrentSessionId, _host?.ProjectPath, ct));
        if (_surfaceWatch is null || _surfaceWatch.IsCompleted)
            _surfaceWatch = WatchSurfacesAsync(_surfaces, _bootstrapCts.Token);
        SyncSurfaceScope();
    }

    private void SyncSurfaceScope()
    {
        if (_closed || _surfaces is not { } client || _host is not { HasLiveSession: true } host) return;
        _ = client.SetScopeAsync(CurrentSessionId, host.ProjectPath, _bootstrapCts.Token);
    }

    private async Task WatchSurfacesAsync(RemoteSurfaceClient client, CancellationToken token)
    {
        try
        {
            await foreach (var frame in client.WatchAsync(token).ConfigureAwait(false))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closed || token.IsCancellationRequested) return;
                    ApplyRemoteSurfaceFrame(frame);
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Meta-surface 订阅失败：" + error.Message);
        }
    }

    private void ApplyRemoteSurfaceFrame(HostSurfaceStateSnapshot frame)
    {
        if (_extensionHost is { } extHost)
        {
            extHost.BindSurfaceCallbacks(
                (args, ct) => _surfaces is not null
                    ? _surfaces.RunActionAsync(args, ct)
                    : Task.FromResult(new SurfaceMutationResult(false, "元界面客户端未就绪。")),
                (cmd, ct) => _surfaces is not null
                    ? _surfaces.ExecuteAsync(cmd, CurrentSessionId, _host?.ProjectPath, ct)
                    : Task.FromResult(new SurfaceMutationResult(false, "元界面客户端未就绪。")));
            extHost.AcceptSurfaceSnapshot(frame);
        }

        // 决策 #1 = A：同步语义布局意图（分区/隐藏页签/激活引导），严格保留 App 端独立的宽度与三区开关习惯。
        if (frame.Revision != _lastAppliedSurfaceRevision)
        {
            _lastAppliedSurfaceRevision = frame.Revision;
            ApplySemanticSurfaceLayoutDelta(frame.Layout);
        }

        RefreshIsland();
    }

    private void ApplySemanticSurfaceLayoutDelta(SurfaceLayoutState remote)
    {
        var dockChanged = false;
        foreach (var (tabId, zone) in remote.Zones)
        {
            if (!_remoteSurfaceZones.TryGetValue(tabId, out var prevZone) || prevZone != zone)
            {
                _remoteSurfaceZones[tabId] = zone;
                if (_workbenchPages.ContainsKey(tabId))
                {
                    var dockZone = ToDockZone(zone);
                    if (_dockLayout.Find(tabId) != dockZone)
                    {
                        _dockLayout.Move(tabId, dockZone);
                        dockChanged = true;
                    }
                }
            }
        }

        foreach (var tab in remote.HiddenTabs)
        {
            if (!_remoteSurfaceHidden.Contains(tab) && _workbenchPages.ContainsKey(tab))
            {
                _dockLayout.Close(tab);
                dockChanged = true;
            }
        }
        _remoteSurfaceHidden.Clear();
        foreach (var tab in remote.HiddenTabs) _remoteSurfaceHidden.Add(tab);

        foreach (var (zone, tabId) in remote.ActiveTabs)
        {
            if (!_remoteSurfaceActive.TryGetValue(zone, out var prevActive) ||
                !string.Equals(prevActive, tabId, StringComparison.OrdinalIgnoreCase))
            {
                _remoteSurfaceActive[zone] = tabId;
                if (_workbenchPages.ContainsKey(tabId) && !remote.HiddenTabs.Contains(tabId))
                {
                    _dockLayout.Open(tabId, ToDockZone(zone));
                    dockChanged = true;
                }
            }
        }

        if (dockChanged)
        {
            Dock.RenderDockPages();
            Dock.SaveWorkspaceDimensions();
        }
    }

    private static DockZone ToDockZone(SidebarZone zone) => zone switch
    {
        SidebarZone.Left => DockZone.Left,
        SidebarZone.Bottom => DockZone.Bottom,
        _ => DockZone.Right,
    };

    private async Task StopSurfaceClientAsync()
    {
        if (_surfaces is not { } client) return;
        _surfaces = null;
        try
        {
            await client.DisposeAsync();
            if (_surfaceWatch is not null) await _surfaceWatch;
        }
        catch (Exception error) { Trace.TraceWarning("Meta-surface 连接释放失败：" + error.Message); }
    }
}
