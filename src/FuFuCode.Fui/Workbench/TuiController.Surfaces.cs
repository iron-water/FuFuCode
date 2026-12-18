using System.Globalization;
using System.Text;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string SurfaceActionPrefix = "surface-action:";
    private const string SurfaceInputPrefix = "surface-input:";
    private const string SurfaceLockPrefix = "surface-lock:";
    private const string SurfaceUnmountPrefix = "surface-unmount:";

    private FuiSurfaceFeed? _surfaceFeed;
    private HostSurfaceStateSnapshot? _hostSurfaceSnapshot;
    private long _lastAppliedSurfaceRevision = -1;
    private readonly Dictionary<SidebarZone, string> _remoteSurfaceActive = [];

    private void ObserveSurfaces()
    {
        var client = (_active as IFuiExtensionSession)?.SurfaceClient;
        if (_surfaceFeed?.Client != client)
        {
            if (_surfaceFeed is { } old) _closingTabs.Add(old.DisposeAsync().AsTask());
            _hostSurfaceSnapshot = null;
            _lastAppliedSurfaceRevision = -1;
            _remoteSurfaceActive.Clear();
            _surfaceFeed = client is null ? null : new(client, _wake, token);
        }
        if (_surfaceFeed is not { } feed) return;
        feed.SetScope(string.IsNullOrWhiteSpace(_active.Id) ? null : _active.Id, _active.Project);
        if (feed.TakeSnapshot() is { } snapshot)
            ApplySurfaceSnapshot(snapshot);
    }

    private void ApplySurfaceSnapshot(HostSurfaceStateSnapshot snapshot)
    {
        _hostSurfaceSnapshot = snapshot;
        var hostPanels = snapshot.Panels
            .Where(p => p.Source == SidebarPanelSource.HostExtension)
            .ToArray();
        SidebarRegistry.ReplaceHostPanels(hostPanels);

        // 决策 #1 = A：仅在修订递增时同步语义布局意图（分区/隐藏页签/激活页签），不改动 FUI 宽度比例与左右折叠习惯。
        if (snapshot.Revision != _lastAppliedSurfaceRevision)
        {
            _lastAppliedSurfaceRevision = snapshot.Revision;
            if (snapshot.Layout.HiddenTabs.Count > 0 || _settings.HiddenSidePanelTabs.Count > 0)
            {
                var mergedHidden = snapshot.Layout.HiddenTabs
                    .Where(id => SidebarRegistry.Find(id) is not null)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (!mergedHidden.SequenceEqual(_settings.HiddenSidePanelTabs, StringComparer.OrdinalIgnoreCase))
                    _settings = _settings with { HiddenSidePanelTabs = mergedHidden };
            }

            foreach (var (zone, tabId) in snapshot.Layout.ActiveTabs)
            {
                if (_remoteSurfaceActive.TryGetValue(zone, out var prev) &&
                    string.Equals(prev, tabId, StringComparison.OrdinalIgnoreCase))
                    continue;
                _remoteSurfaceActive[zone] = tabId;
                if (SidebarRegistry.Find(tabId) is null || snapshot.Layout.HiddenTabs.Contains(tabId))
                    continue;
                if (zone == SidebarZone.Left) _sidePanelId = tabId;
                else _rightPanelId = tabId;
            }
        }

        NormalizeActiveSidebarIds();
        Dirty = true;
    }

    private async Task StopSurfaceFeedAsync()
    {
        if (_surfaceFeed is { } feed) await feed.DisposeAsync();
        _surfaceFeed = null;
    }

    private string? ResolveDynamicSurfaceBadge(string? extensionId)
    {
        if (_hostSurfaceSnapshot is not { } root ||
            string.IsNullOrWhiteSpace(extensionId) ||
            !extensionId.StartsWith("surface:", StringComparison.OrdinalIgnoreCase))
            return null;
        var surfaceId = extensionId["surface:".Length..];
        return root.Snapshots.TryGetValue(surfaceId, out var snap) ? snap.Badge : null;
    }

    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions) BuildDynamicSurfaceLines(SidebarPanelDescriptor desc)
    {
        var surfaceId = desc.ExtensionId is { Length: > 8 } ext && ext.StartsWith("surface:", StringComparison.OrdinalIgnoreCase)
            ? ext["surface:".Length..]
            : desc.Id;
        var root = _hostSurfaceSnapshot;
        var spec = root?.Surfaces.FirstOrDefault(s => string.Equals(s.Id, surfaceId, StringComparison.OrdinalIgnoreCase));
        if (spec is null)
            return ([new("动态表面暂未挂载或已随会话清理。", Ink.Quiet)], [null]);

        MetaSurfaceSnapshot? snap = null;
        root?.Snapshots.TryGetValue(spec.Id, out snap);

        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? act = null) { lines.Add(row); actions.Add(act); }

        var scopeText = spec.Scope switch
        {
            SurfaceScope.Project => "项目",
            SurfaceScope.Global => "全局",
            _ => "会话",
        };
        Add(new($"{spec.Title} · [{scopeText}]", Ink.Header));
        if (!string.IsNullOrWhiteSpace(snap?.Badge))
            Add(new($"状态：{snap.Badge}", MapTone(snap.Tone)));

        if (snap is null)
        {
            Add(new("正在渲染动态表面…", Ink.Quiet));
        }
        else if (snap.Nodes.Length > 0)
        {
            foreach (var node in snap.Nodes)
                RenderMetaNodeTui(spec.Id, node, Add, indent: 0);
        }
        else
        {
            if (snap.Metrics.Length > 0)
            {
                Add(new("指标", Ink.Header));
                foreach (var m in snap.Metrics)
                    Add(new($"  {m.Label}: {m.Value}", MapTone(m.Tone)));
            }
            if (snap.Lines.Length > 0)
            {
                foreach (var l in snap.Lines)
                    Add(new(l.Text, MapTone(l.Tone)), l.ActionId is { Length: > 0 } aid ? $"{SurfaceActionPrefix}{spec.Id}|{aid}|" : null);
            }
            if (snap.Actions.Length > 0)
            {
                foreach (var a in snap.Actions)
                    Add(new($"▸ {a.Label}", a.Disabled ? Ink.Quiet : Ink.Info), a.Disabled ? null : $"{SurfaceActionPrefix}{spec.Id}|{a.Id}|");
            }
        }

        if (!string.IsNullOrWhiteSpace(snap?.Feedback))
        {
            Add(new(""));
            Add(new(TerminalText.SingleLine(snap.Feedback), Ink.Quiet));
        }

        Add(new(""));
        var locks = new PermissionLockStore(_settingsStore.DataRoot, _active.Project);
        var lockRes = locks.Resolve("ui.surface." + spec.Id.ToLowerInvariant());
        var lockLabel = lockRes.IsLocked ? "已锁 (Enter 解锁)" : lockRes.IsBounded ? "受限 (Enter 锁定)" : "未锁 (Enter 锁定)";
        Add(new($"▸ 权限锁：{lockLabel}", Ink.Quiet), $"{SurfaceLockPrefix}{spec.Id}");
        Add(new("▸ 卸载动态表面", Ink.ToolWarn), $"{SurfaceUnmountPrefix}{spec.Id}");
        return (lines, actions);
    }

    private static void RenderMetaNodeTui(
        string surfaceId,
        MetaSurfaceNode node,
        Action<ScreenRow, string?> add,
        int indent)
    {
        var pad = indent > 0 ? new string(' ', indent * 2) : "";
        var kind = (node.Kind ?? "text").Trim().ToLowerInvariant();
        switch (kind)
        {
            case "section":
                if (!string.IsNullOrWhiteSpace(node.Title))
                    add(new(pad + node.Title, node.Tone == SidebarPanelTone.Plain ? Ink.Header : MapTone(node.Tone)), null);
                if (node.Children is { Length: > 0 } children)
                {
                    foreach (var child in children)
                        RenderMetaNodeTui(surfaceId, child, add, indent + 1);
                }
                break;

            case "metrics" or "kv":
                if (node.Items is { Length: > 0 } items)
                {
                    foreach (var item in items)
                        add(new($"{pad}{item.Label}：{item.Value}", MapTone(item.Tone)), null);
                }
                break;

            case "badge":
                add(new($"{pad}[{node.Text ?? node.Label}]", MapTone(node.Tone)), null);
                break;

            case "progress":
            {
                var max = node.Max is > 0 ? node.Max.Value : 100d;
                var val = Math.Clamp(node.NumberValue ?? 0d, 0d, max);
                var ratio = Math.Clamp(val / max, 0d, 1d);
                var filled = (int)Math.Round(ratio * 10);
                var bar = new string('█', filled) + new string('░', 10 - filled);
                var label = string.IsNullOrWhiteSpace(node.Text) ? $"{Math.Round(ratio * 100)}%" : node.Text;
                add(new($"{pad}{node.Label} [{bar}] {label}", MapTone(node.Tone)), null);
                break;
            }

            case "sparkline":
            {
                var vals = node.Values ?? [];
                var glyph = FormatSparkline(vals);
                var unit = string.IsNullOrWhiteSpace(node.Unit) ? "" : " " + node.Unit;
                var tail = vals.Length > 0 ? $" {vals[^1]:0.##}{unit}" : "";
                add(new($"{pad}{node.Label}: {glyph}{tail}", MapTone(node.Tone)), null);
                break;
            }

            case "table":
            {
                var cols = node.Columns ?? [];
                var rows = node.Rows ?? [];
                if (cols.Length > 0)
                    add(new(pad + string.Join(" │ ", cols), Ink.Header), null);
                foreach (var row in rows.Take(20))
                    add(new(pad + string.Join(" │ ", row), Ink.Plain), null);
                break;
            }

            case "code" or "markdown":
            {
                var text = node.Text ?? "";
                foreach (var raw in text.Split('\n').Take(20))
                    add(new(pad + "  " + raw.TrimEnd('\r'), Ink.Quiet), null);
                break;
            }

            case "button":
            {
                var label = node.Label ?? node.Text ?? node.ActionId ?? "执行";
                var act = !node.Disabled && !string.IsNullOrWhiteSpace(node.ActionId)
                    ? $"{SurfaceActionPrefix}{surfaceId}|{node.ActionId}|"
                    : null;
                add(new($"{pad}▸ {label}", node.Disabled ? Ink.Quiet : Ink.Info), act);
                break;
            }

            case "actions":
                if (node.Actions is { Length: > 0 } acts)
                {
                    foreach (var a in acts)
                    {
                        var act = !a.Disabled ? $"{SurfaceActionPrefix}{surfaceId}|{a.Id}|" : null;
                        add(new($"{pad}▸ {a.Label}", a.Disabled ? Ink.Quiet : Ink.Info), act);
                    }
                }
                break;

            case "toggle":
            {
                var isOn = node.Checked == true;
                var mark = isOn ? "[✓]" : "[ ]";
                var nextVal = isOn ? "false" : "true";
                var act = !node.Disabled && !string.IsNullOrWhiteSpace(node.ActionId)
                    ? $"{SurfaceActionPrefix}{surfaceId}|{node.ActionId}|{nextVal}"
                    : null;
                add(new($"{pad}{mark} {node.Label ?? node.Title}", node.Disabled ? Ink.Quiet : Ink.Info), act);
                break;
            }

            case "slider":
            {
                var min = node.Min ?? 0d;
                var max = node.Max ?? 100d;
                var step = node.Step is > 0 ? node.Step.Value : 1d;
                var cur = Math.Clamp(node.NumberValue ?? min, min, max);
                var down = Math.Max(min, cur - step).ToString("0.##", CultureInfo.InvariantCulture);
                var up = Math.Min(max, cur + step).ToString("0.##", CultureInfo.InvariantCulture);
                add(new($"{pad}{node.Label}: {cur:0.##} ({min:0.##}–{max:0.##})", Ink.Header), null);
                if (!node.Disabled && !string.IsNullOrWhiteSpace(node.ActionId))
                {
                    add(new($"{pad}  ▸ 减少 (-{step:0.##})", Ink.Info), $"{SurfaceActionPrefix}{surfaceId}|{node.ActionId}|{down}");
                    add(new($"{pad}  ▸ 增加 (+{step:0.##})", Ink.Info), $"{SurfaceActionPrefix}{surfaceId}|{node.ActionId}|{up}");
                }
                break;
            }

            case "select":
            {
                var opts = node.Options ?? [];
                var curIdx = Array.FindIndex(opts, o => string.Equals(o.Value, node.Value, StringComparison.OrdinalIgnoreCase));
                var curLabel = curIdx >= 0 ? opts[curIdx].Label : node.Value ?? (opts.Length > 0 ? opts[0].Label : "-");
                string? act = null;
                if (!node.Disabled && opts.Length > 0 && !string.IsNullOrWhiteSpace(node.ActionId))
                {
                    var nextIdx = (curIdx + 1) % opts.Length;
                    act = $"{SurfaceActionPrefix}{surfaceId}|{node.ActionId}|{opts[nextIdx].Value}";
                }
                add(new($"{pad}{node.Label}: [{curLabel} ▾]", node.Disabled ? Ink.Quiet : Ink.Info), act);
                break;
            }

            case "input":
            {
                var lbl = string.IsNullOrWhiteSpace(node.Label) ? "输入" : node.Label;
                var hint = !string.IsNullOrWhiteSpace(node.Value) ? node.Value : (node.Placeholder ?? "点击输入");
                var act = !node.Disabled && !string.IsNullOrWhiteSpace(node.ActionId)
                    ? $"{SurfaceInputPrefix}{surfaceId}|{node.ActionId}|{lbl}"
                    : null;
                add(new($"{pad}▸ {lbl}: [{hint}] ↵", node.Disabled ? Ink.Quiet : Ink.Info), act);
                break;
            }

            case "divider":
                add(new(pad + "────────────────────", Ink.Quiet), null);
                break;

            default:
            {
                var text = node.Text ?? node.Label ?? "";
                var act = !string.IsNullOrWhiteSpace(node.ActionId)
                    ? $"{SurfaceActionPrefix}{surfaceId}|{node.ActionId}|"
                    : null;
                add(new(pad + text, MapTone(node.Tone)), act);
                break;
            }
        }
    }

    private static string FormatSparkline(double[] vals)
    {
        if (vals.Length == 0) return "";
        const string blocks = "▁▂▃▄▅▆▇█";
        var min = vals.Min();
        var max = vals.Max();
        var span = Math.Max(0.0001, max - min);
        var sb = new StringBuilder(vals.Length);
        foreach (var v in vals)
        {
            var idx = (int)Math.Clamp(Math.Round(((v - min) / span) * (blocks.Length - 1)), 0, blocks.Length - 1);
            sb.Append(blocks[idx]);
        }
        return sb.ToString();
    }

    private bool HandleDynamicSurfaceSidebarAction(string action)
    {
        if (action.StartsWith(SurfaceActionPrefix, StringComparison.Ordinal))
        {
            var parts = action[SurfaceActionPrefix.Length..].Split('|', 3);
            if (parts.Length >= 2)
                ExecuteSurfaceActionAsync(parts[0], parts[1], parts.Length >= 3 && parts[2].Length > 0 ? parts[2] : null);
            return true;
        }
        if (action.StartsWith(SurfaceInputPrefix, StringComparison.Ordinal))
        {
            var parts = action[SurfaceInputPrefix.Length..].Split('|', 3);
            if (parts.Length >= 2)
            {
                var title = parts.Length >= 3 && parts[2].Length > 0 ? parts[2] : parts[1];
                var savedDraft = _composer.ExportDraft();
                _composer.Clear();
                _inlineEdit = new("surface-input", title, $"{title} · Enter 提交 · Esc 取消", $"{parts[0]}|{parts[1]}", null, savedDraft);
                Dirty = true;
            }
            return true;
        }
        if (action.StartsWith(SurfaceLockPrefix, StringComparison.Ordinal))
        {
            var surfaceId = action[SurfaceLockPrefix.Length..].Trim().ToLowerInvariant();
            var locks = new PermissionLockStore(_settingsStore.DataRoot, _active.Project);
            var key = "ui.surface." + surfaceId;
            var current = locks.Resolve(key);
            locks.SetHumanLocked(key, !current.IsLocked);
            _status = !current.IsLocked ? $"已锁定 {key}" : $"已解锁 {key}";
            Dirty = true;
            return true;
        }
        if (action.StartsWith(SurfaceUnmountPrefix, StringComparison.Ordinal))
        {
            var surfaceId = action[SurfaceUnmountPrefix.Length..].Trim().ToLowerInvariant();
            ExecuteSurfaceCommandAsync(new SurfaceCommand { Action = "unmount", Id = surfaceId });
            return true;
        }
        return false;
    }

    private void ExecuteSurfaceActionAsync(string surfaceId, string actionId, string? value)
    {
        if (_active is not IFuiExtensionSession { SurfaceClient: { } client }) return;
        _status = $"正在执行 {actionId}…";
        Dirty = true;
        var sid = _active.Id;
        var proj = _active.Project;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await client.RunActionAsync(new HostSurfaceActionArgs(surfaceId, actionId, value, SessionId: sid, ProjectRoot: proj), token)
                    .ConfigureAwait(false);
                _status = TerminalText.SingleLine(res.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _status = "操作失败：" + ex.GetBaseException().Message;
            }
            Dirty = true;
            _wake?.Invoke();
        }, token);
    }

    private void ExecuteSurfaceCommandAsync(SurfaceCommand command)
    {
        if (_active is not IFuiExtensionSession { SurfaceClient: { } client }) return;
        _status = $"正在执行 {command.Action}…";
        Dirty = true;
        var sid = _active.Id;
        var proj = _active.Project;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await client.ExecuteAsync(command, sid, proj, token).ConfigureAwait(false);
                _status = TerminalText.SingleLine(res.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _status = "操作失败：" + ex.GetBaseException().Message;
            }
            Dirty = true;
            _wake?.Invoke();
        }, token);
    }
}
