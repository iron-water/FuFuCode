using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Integration;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.App.Views;

/// <summary>
/// 通用声明式侧栏面板渲染器（App 端）：把任意本地 <see cref="ExtensionPanel"/> 或
/// <c>FumoHost</c> 远端侧栏面板快照（Metrics / Lines / Rows / Actions / Badge）投影为原生 Fluent 侧栏页。
/// 若扩展同时提供同名 <c>faces.app</c> 的 <see cref="ExtensionPage"/>，宿主自动以原生富视图覆写本控件。
/// </summary>
internal sealed class DeclarativeSidebarPanelView : UserControl, IWorkspacePage
{
    private readonly SidebarPanelDescriptor _descriptor;
    private readonly AppExtensionHost _host;
    private readonly AppExtensionHost.WindowBindings? _bindings;
    private readonly TextBlock _titleBlock;
    private readonly Border _badgePill;
    private readonly TextBlock _badgeBlock;
    private readonly WrapPanel _metricsPanel;
    private readonly StackPanel _linesPanel;
    private readonly WrapPanel _actionsPanel;
    private readonly StackPanel _astPanel;
    private readonly Border _scopePill;
    private readonly TextBlock _scopeBlock;
    private readonly Button _lockBtn;
    private readonly Button _unmountBtn;
    private readonly TextBlock _feedbackBlock;
    private readonly CancellationTokenSource _lifetime = new();
    private string? _projectPath;
    private bool _refreshing;
    private bool _refreshRequested;
    private bool _disposed;

    public DeclarativeSidebarPanelView(SidebarPanelDescriptor descriptor, AppExtensionHost host,
        AppExtensionHost.WindowBindings? bindings = null)
    {
        _bindings = bindings;
        _descriptor = descriptor;
        _host = host;

        _titleBlock = new TextBlock
        {
            Text = descriptor.Title,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _titleBlock.Classes.Add("bodyStrong");

        _badgeBlock = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _badgePill = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _badgeBlock,
        };
        _badgePill.Classes.Add("badge");

        _scopeBlock = new TextBlock { FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
        _scopeBlock.Classes.Add("caption");
        _scopePill = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _scopeBlock,
        };
        _scopePill.Classes.Add("badge");

        _lockBtn = new Button
        {
            IsVisible = false,
            Content = "未锁",
            Padding = new Thickness(6, 2),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _lockBtn.Classes.Add("subtle");
        _lockBtn.Click += (_, _) => ToggleSurfaceLock();

        _unmountBtn = new Button
        {
            IsVisible = false,
            Content = "卸载",
            Padding = new Thickness(6, 2),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _unmountBtn.Classes.Add("subtle");
        _unmountBtn.Click += (_, _) => _ = UnmountDynamicSurfaceAsync();

        var refreshBtn = new Button
        {
            Content = "刷新",
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        refreshBtn.Classes.Add("subtle");
        refreshBtn.Click += (_, _) => _ = RefreshAsync();

        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _titleBlock, _badgePill, _scopePill },
        };
        var headerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _lockBtn, _unmountBtn, refreshBtn },
        };
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(12, 10, 10, 6),
        };
        Grid.SetColumn(headerLeft, 0);
        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerLeft);
        header.Children.Add(headerRight);

        _metricsPanel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(12, 0, 12, 8) };
        _astPanel = new StackPanel { Spacing = 8, Margin = new Thickness(12, 0, 12, 8), IsVisible = false };
        _linesPanel = new StackPanel { Spacing = 3, Margin = new Thickness(12, 0, 12, 8) };
        _actionsPanel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(12, 0, 12, 8) };
        _feedbackBlock = new TextBlock
        {
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 0, 12, 10),
        };
        _feedbackBlock.Classes.Add("caption");

        var bodyStack = new StackPanel
        {
            Children = { _astPanel, _metricsPanel, _linesPanel, _actionsPanel, _feedbackBlock },
        };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = bodyStack,
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(scroll, 1);
        root.Children.Add(header);
        root.Children.Add(scroll);
        Content = root;

        if (_bindings is not null) _bindings.Sidebar.Changed += OnHostStateChanged;
        else _host.SidebarStateChanged += OnHostStateChanged;
        _host.SurfaceSnapshotChanged += OnHostStateChanged;
        AttachedToVisualTree += (_, _) => _ = RefreshAsync();
        _ = RefreshAsync();
    }

    public string PageId => _descriptor.Id;
    public Control View => this;
    public new bool IsVisible { get; private set; } = true;
    public event EventHandler? StateChanged { add { } remove { } }

    public void Show()
    {
        IsVisible = true;
        _ = RefreshAsync();
    }

    public void Hide() => IsVisible = false;

    public void SetProject(string? projectPath, bool useMock)
    {
        _projectPath = projectPath;
        _ = RefreshAsync();
    }

    private void OnHostStateChanged()
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) _ = RefreshAsync();
        });
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;
        if (_refreshing) { _refreshRequested = true; return; }
        _refreshing = true;
        try
        {
            if (_descriptor.Source == SidebarPanelSource.LocalExtension)
            {
                var panel = _host.Runtime.Panels.Entries
                    .Select(e => e.Item)
                    .LastOrDefault(p => string.Equals(p.PanelId, _descriptor.Id, StringComparison.OrdinalIgnoreCase));
                if (panel is null)
                {
                    RenderEmpty("面板暂不可用");
                    return;
                }
                var snap = await Task.Run(() =>
                {
                    using var scope = _bindings?.Enter();
                    return panel.BuildSnapshot();
                }, _lifetime.Token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed) RenderLocalSnapshot(panel, snap);
                });
                return;
            }

            if (_descriptor.Source == SidebarPanelSource.HostExtension &&
                !string.IsNullOrWhiteSpace(_descriptor.ExtensionId) &&
                _descriptor.ExtensionId.StartsWith("surface:", StringComparison.OrdinalIgnoreCase))
            {
                var surfaceId = _descriptor.ExtensionId["surface:".Length..];
                var (spec, surfSnap, _) = _host.ResolveSurface(surfaceId);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    if (spec is null)
                    {
                        _scopePill.IsVisible = false;
                        _lockBtn.IsVisible = false;
                        _unmountBtn.IsVisible = false;
                        RenderEmpty("动态表面已卸载或不在当前作用域");
                    }
                    else
                    {
                        RenderDynamicSurface(spec, surfSnap);
                    }
                });
                return;
            }

            if (_descriptor.Source == SidebarPanelSource.HostExtension &&
                !string.IsNullOrWhiteSpace(_descriptor.ExtensionId))
            {
                try
                {
                    var panels = await _host.HostClient.ExtensionPanelsAsync(_descriptor.ExtensionId, _lifetime.Token)
                        .ConfigureAwait(false);
                    var snap = panels.FirstOrDefault(p => string.Equals(p.PanelId, _descriptor.Id, StringComparison.OrdinalIgnoreCase));
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed) return;
                        if (snap is null) RenderEmpty("宿主面板暂无数据");
                        else RenderHostSnapshot(_descriptor.ExtensionId, snap);
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed) RenderEmpty("宿主暂未连接：" + ex.GetBaseException().Message);
                    });
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Dispatcher.UIThread.Post(() => { if (!_disposed) RenderEmpty("面板读取失败：" + error.GetBaseException().Message); });
        }
        finally
        {
            // 插件在工作线程构建快照，期间到达的宿主推送合并为最后一次刷新，不能直接丢弃。
            Dispatcher.UIThread.Post(() =>
            {
                _refreshing = false;
                if (_disposed || !_refreshRequested) return;
                _refreshRequested = false;
                _ = RefreshAsync();
            });
        }
    }

    private void RenderEmpty(string message)
    {
        _astPanel.IsVisible = false;
        _astPanel.Children.Clear();
        _metricsPanel.Children.Clear();
        _linesPanel.Children.Clear();
        _actionsPanel.Children.Clear();
        _badgePill.IsVisible = false;
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        text.Classes.Add("caption");
        _linesPanel.Children.Add(text);
    }

    private void RenderDynamicSurface(MetaSurfaceSpec spec, MetaSurfaceSnapshot? snap)
    {
        _titleBlock.Text = string.IsNullOrWhiteSpace(spec.Title) ? _descriptor.Title : spec.Title;
        ApplyBadge(snap?.Badge);
        _scopeBlock.Text = MetaSurfaceAstRenderer.FormatScopeLabel(spec.Scope);
        _scopePill.IsVisible = true;
        UpdateSurfaceLockVisual(spec.Id);
        _unmountBtn.IsVisible = true;

        _metricsPanel.IsVisible = false;
        _metricsPanel.Children.Clear();
        _linesPanel.Children.Clear();
        _actionsPanel.IsVisible = false;
        _actionsPanel.Children.Clear();

        if (snap is null)
        {
            _astPanel.IsVisible = false;
            RenderEmpty("正在渲染动态表面…");
            return;
        }

        _astPanel.IsVisible = true;
        MetaSurfaceAstRenderer.Render(
            this,
            _astPanel,
            snap.Nodes,
            snap.Metrics,
            snap.Lines,
            snap.Actions,
            (actionId, value, values) => ExecuteDynamicSurfaceActionAsync(spec.Id, actionId, value, values));

        if (!string.IsNullOrWhiteSpace(snap.Feedback))
            ShowFeedback(snap.Feedback);
    }

    private void UpdateSurfaceLockVisual(string surfaceId)
    {
        var lockStore = _host.CreateSurfaceLockStore(_projectPath);
        var res = lockStore.Resolve("ui.surface." + surfaceId.ToLowerInvariant());
        _lockBtn.IsVisible = true;
        _lockBtn.Content = res.IsLocked ? "已锁" : res.IsBounded ? "受限" : "未锁";
        ToolTip.SetTip(_lockBtn, res.IsLocked
            ? $"ui.surface.{surfaceId} 已由人类锁定（点击解锁）"
            : $"点击锁定 ui.surface.{surfaceId}（锁定后模型不可修改）");
    }

    private void ToggleSurfaceLock()
    {
        if (_descriptor.ExtensionId?.StartsWith("surface:", StringComparison.OrdinalIgnoreCase) != true) return;
        var surfaceId = _descriptor.ExtensionId["surface:".Length..];
        var lockStore = _host.CreateSurfaceLockStore(_projectPath);
        var key = "ui.surface." + surfaceId.ToLowerInvariant();
        var current = lockStore.Resolve(key);
        lockStore.SetHumanLocked(key, !current.IsLocked);
        UpdateSurfaceLockVisual(surfaceId);
        ShowFeedback(!current.IsLocked ? $"已锁定 ui.surface.{surfaceId}" : $"已解锁 ui.surface.{surfaceId}");
    }

    private async Task UnmountDynamicSurfaceAsync()
    {
        if (_descriptor.ExtensionId?.StartsWith("surface:", StringComparison.OrdinalIgnoreCase) != true) return;
        var surfaceId = _descriptor.ExtensionId["surface:".Length..];
        var res = await _host.ExecuteSurfaceCommandAsync(new SurfaceCommand
        {
            Action = "unmount",
            Id = surfaceId,
        }, _lifetime.Token).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) ShowFeedback(res.Message);
        });
    }

    private async Task ExecuteDynamicSurfaceActionAsync(string surfaceId, string actionId, string? value, string[]? values)
    {
        try
        {
            var res = await _host.RunSurfaceActionAsync(surfaceId, actionId, value, values, _lifetime.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                ShowFeedback(res.Message);
                _ = RefreshAsync();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) ShowFeedback("执行失败：" + ex.GetBaseException().Message);
            });
        }
    }

    private void RenderLocalSnapshot(ExtensionPanel panel, ExtensionPanelSnapshot snap)
    {
        _astPanel.IsVisible = false;
        _scopePill.IsVisible = false;
        _lockBtn.IsVisible = false;
        _unmountBtn.IsVisible = false;
        _titleBlock.Text = string.IsNullOrWhiteSpace(snap.Title) ? _descriptor.Title : snap.Title;
        ApplyBadge(snap.Badge);
        RenderMetrics(snap.Metrics.Select(m => (m.Label, m.Value)));
        RenderLines(snap.Lines, snap.Rows, actionId => ExecuteLocalActionAsync(panel, snap, actionId));
        RenderActions(snap.Actions.Select(a => (a.Id, a.Label)), actionId => ExecuteLocalActionAsync(panel, snap, actionId));
    }

    private void RenderHostSnapshot(string extensionId, HostExtensionPanelSnapshot snap)
    {
        _astPanel.IsVisible = false;
        _scopePill.IsVisible = false;
        _lockBtn.IsVisible = false;
        _unmountBtn.IsVisible = false;
        _titleBlock.Text = string.IsNullOrWhiteSpace(snap.Title) ? _descriptor.Title : snap.Title;
        ApplyBadge(snap.Badge);
        RenderMetrics(snap.Metrics.Select(m => (m.Label, m.Value)));
        RenderLines(snap.Lines, snap.Rows, actionId => ExecuteHostActionAsync(extensionId, snap, actionId));
        RenderActions(snap.Actions.Select(a => (a.Id, a.Label)), actionId => ExecuteHostActionAsync(extensionId, snap, actionId));
    }

    private void ApplyBadge(string? badge)
    {
        if (string.IsNullOrWhiteSpace(badge))
        {
            _badgePill.IsVisible = false;
            return;
        }
        _badgeBlock.Text = badge;
        _badgePill.IsVisible = true;
    }

    private void RenderMetrics(IEnumerable<(string Label, string Value)> metrics)
    {
        _metricsPanel.Children.Clear();
        foreach (var (label, value) in metrics)
        {
            var labelTb = new TextBlock { Text = label, FontSize = 11 };
            labelTb.Classes.Add("caption");
            var valTb = new TextBlock { Text = value, FontSize = 13 };
            valTb.Classes.Add("bodyStrong");
            var card = new Border
            {
                Padding = new Thickness(8, 5),
                Child = new StackPanel { Spacing = 1, Children = { labelTb, valTb } },
            };
            card.Classes.Add("card");
            _metricsPanel.Children.Add(card);
        }
        _metricsPanel.IsVisible = _metricsPanel.Children.Count > 0;
    }

    private void RenderLines(
        IReadOnlyList<SidebarPanelLine>? lines,
        IReadOnlyList<string> rows,
        Func<string, Task> onAction)
    {
        _linesPanel.Children.Clear();
        if (lines is { Count: > 0 })
        {
            foreach (var line in lines)
            {
                if (string.IsNullOrEmpty(line.Text))
                {
                    _linesPanel.Children.Add(new Border { Height = 6 });
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(line.ActionId))
                {
                    var actionId = line.ActionId;
                    var btn = new Button
                    {
                        Content = new TextBlock
                        {
                            Text = line.Text,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = ToneBrush(line.Tone) ?? Brushes.Transparent,
                        },
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(6, 4),
                    };
                    if (ToneBrush(line.Tone) is null && btn.Content is TextBlock tb)
                        tb.ClearValue(TextBlock.ForegroundProperty);
                    btn.Classes.Add("subtle");
                    btn.Click += (_, _) => _ = onAction(actionId);
                    _linesPanel.Children.Add(btn);
                }
                else
                {
                    var tb = new TextBlock
                    {
                        Text = line.Text,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = line.Tone == SidebarPanelTone.Quiet ? 12 : 13,
                    };
                    if (ToneBrush(line.Tone) is { } brush) tb.Foreground = brush;
                    _linesPanel.Children.Add(tb);
                }
            }
            return;
        }

        foreach (var row in rows)
        {
            var tb = new TextBlock { Text = row, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            _linesPanel.Children.Add(tb);
        }
    }

    private void RenderActions(IEnumerable<(string Id, string Label)> actions, Func<string, Task> onAction)
    {
        _actionsPanel.Children.Clear();
        foreach (var (id, label) in actions)
        {
            var actionId = id;
            var btn = new Button { Content = label, Padding = new Thickness(10, 4) };
            btn.Classes.Add("subtle");
            btn.Click += (_, _) => _ = onAction(actionId);
            _actionsPanel.Children.Add(btn);
        }
        _actionsPanel.IsVisible = _actionsPanel.Children.Count > 0;
    }

    private IBrush? ToneBrush(SidebarPanelTone tone)
    {
        var key = tone switch
        {
            SidebarPanelTone.Accent => "AppAccentText",
            SidebarPanelTone.Quiet => "AppTextSecondary",
            SidebarPanelTone.Success => "AppSuccessForeground",
            SidebarPanelTone.Warning => "SystemFillColorAttentionBrush",
            SidebarPanelTone.Error => "AppCriticalForeground",
            _ => null,
        };
        if (key is null) return null;
        return this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;
    }

    private async Task ExecuteLocalActionAsync(ExtensionPanel panel, ExtensionPanelSnapshot snap, string actionId)
    {
        try
        {
            using var scope = _bindings?.Enter();
            var action = snap.Actions.FirstOrDefault(a => string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
            string message;
            if (action is not null)
                message = await action.ExecuteAsync(_lifetime.Token).ConfigureAwait(false);
            else
                message = await _host.ExecuteSidebarActionAsync(actionId, _lifetime.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                ShowFeedback(message);
                _ = RefreshAsync();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() => ShowFeedback("执行失败：" + ex.GetBaseException().Message));
        }
    }

    private async Task ExecuteHostActionAsync(string extensionId, HostExtensionPanelSnapshot snap, string actionId)
    {
        try
        {
            using var scope = _bindings?.Enter();
            var hasPanelAction = snap.Actions.Any(a => string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
            string message;
            if (hasPanelAction)
                message = await _host.HostClient.RunExtensionPanelActionAsync(extensionId, _descriptor.Id, actionId, _lifetime.Token).ConfigureAwait(false);
            else
                message = await _host.ExecuteSidebarActionAsync(actionId, _lifetime.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                ShowFeedback(message);
                _ = RefreshAsync();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() => ShowFeedback("执行失败：" + ex.GetBaseException().Message));
        }
    }

    private void ShowFeedback(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _feedbackBlock.IsVisible = false;
            return;
        }
        _feedbackBlock.Text = message;
        _feedbackBlock.IsVisible = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_bindings is not null) _bindings.Sidebar.Changed -= OnHostStateChanged;
        else _host.SidebarStateChanged -= OnHostStateChanged;
        _host.SurfaceSnapshotChanged -= OnHostStateChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
