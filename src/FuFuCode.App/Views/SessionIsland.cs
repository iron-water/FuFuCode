using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Integration;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.App.Views;

/// <summary>会话岛一帧要显示的内容；由主窗从视图模型汇总。</summary>
internal sealed record SessionIslandState(
    string Title,
    string Activity,
    bool Running,
    bool Failed,
    string? Model,
    string? Usage,
    bool HasQueue,
    string? Queued,
    string? Outcome,
    string? Project,
    string? Branch,
    DateTimeOffset TurnStarted,
    string? BackendId,
    string? BackendName);

internal sealed record SessionIslandTile(
    string Id,
    string Title,
    string IconKey,
    ICommand? Command,
    Func<Task>? ExecuteAsync = null);

/// <summary>
/// 模块化会话灵动岛（决策 #4）：
/// 1) IslandChipSlot：紧凑胶囊尾端受限单行状态芯片（由 ui.island.chip / ui.island.control 控制，绝不抢焦点）；
/// 2) IslandCardSlot：状态卡片 + 真实上下文/会话卡 + Labmen 拓扑卡 + 最多 3 张模型热挂载卡；
/// 3) QuickActionTiles：实时投影 UiActionPosition.SessionIsland 与 island.action 动态表面磁贴；
/// 4) 岛设置齿轮弹层：直控内置卡显隐、ui.island.chip/control 开关与锁定、动态表面逐项锁定/卸载。
/// </summary>
internal sealed class SessionIsland(
    Window window,
    Panel host,
    Panel overlay,
    ContentControl overlayHost,
    Control brandFallback,
    Func<string, ICommand?> command,
    Func<SessionIslandState> state,
    Func<IReadOnlyList<SessionIslandTile>>? actionTiles = null,
    Func<AppExtensionHost?>? extensionHost = null,
    Func<string?>? dataRootProvider = null,
    Func<string?>? projectRootProvider = null,
    Action? openContextPanel = null)
{
    private const int MaxDynamicCards = 3;

    private readonly Window _window = window;
    private readonly Panel _host = host;
    private readonly Panel _overlay = overlay;
    private readonly ContentControl _overlayHost = overlayHost;
    private readonly Control _brandFallback = brandFallback;
    private readonly Func<string, ICommand?> _command = command;
    private readonly Func<SessionIslandState> _state = state;
    private readonly Func<IReadOnlyList<SessionIslandTile>>? _actionTiles = actionTiles;
    private readonly Func<AppExtensionHost?>? _extensionHost = extensionHost;
    private readonly Func<string?>? _dataRootProvider = dataRootProvider;
    private readonly Func<string?>? _projectRootProvider = projectRootProvider;
    private readonly Action? _openContextPanel = openContextPanel;

    private Border? _islandPill;
    private Border? _islandDot;
    private TextBlock? _islandTitle;
    private TextBlock? _islandModel;
    private Border? _islandChipPill;
    private TextBlock? _islandChipText;
    private Avalonia.Controls.Shapes.Path? _islandBackend;
    private Border? _islandBackendCircle;
    private Border? _islandSatellite;
    private TextBlock? _islandSatCount;
    private StackPanel? _pluginWidgetsHost;
    private StackPanel? _dynamicCardsHost;
    private WrapPanel? _tilesRow;
    private Button? _gearBtn;
    private string? _lastWidgetSignature;
    private readonly List<(string WidgetId, string Title, Control Host)> _renderedWidgets = [];
    private readonly HashSet<string> _hiddenWidgetIds = new(StringComparer.OrdinalIgnoreCase);
    private long _lastRenderedSurfaceRevision = -1;

    /// <summary>构建/重建会话岛：接管顶栏中央（隐藏"品牌+裸标题"回退块）。</summary>
    public void Build()
    {
        if (!_islandMotionInitialized)
        {
            _islandMotionInitialized = true;
            _overlayHost.RenderTransform = _islandScale;
            _overlayHost.RenderTransformOrigin = new RelativePoint(0.5, 0, RelativeUnit.Relative);
            _window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key != Key.Escape || !_islandExpanded) return;
                SetIslandExpanded(false);
                e.Handled = true;
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            _window.Closed += (_, _) => SetIslandExpanded(false, animate: false);
            _overlay.DetachedFromVisualTree += (_, _) => SetIslandExpanded(false, animate: false);
            _window.PropertyChanged += (_, change) =>
            {
                if (change.Property == Visual.IsVisibleProperty && !_window.IsVisible)
                    SetIslandExpanded(false, animate: false);
            };
        }
        SetIslandExpanded(false, animate: false);
        _host.Children.Clear();
        _overlayHost.Content = null;
        _overlay.IsVisible = false;
        _islandPill = null;
        _islandDot = _islandSatellite = null;
        _islandTitle = _islandModel = _islandSatCount = null;
        _islandChipPill = null;
        _islandChipText = null;
        _islandBackend = null;
        _islandBackendCircle = null;
        _pluginWidgetsHost = null;
        _dynamicCardsHost = null;
        _tilesRow = null;
        _gearBtn = null;
        _lastWidgetSignature = null;
        _renderedWidgets.Clear();
        _lastRenderedSurfaceRevision = -1;

        _brandFallback.IsVisible = false;

        // ── 紧凑胶囊：● 后端图标 · 会话名 · 模型 · [IslandChipSlot] ─────────────
        _islandDot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };
        _islandBackend = new Avalonia.Controls.Shapes.Path
        {
            Width = 16, Height = 16, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _islandBackend.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, new DynamicResourceExtension("AppTextSecondary"));
        var fumoLetter = new TextBlock { Text = "F", FontSize = 10.5, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        fumoLetter.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppTextSecondary"));
        _islandBackendCircle = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1.2),
            VerticalAlignment = VerticalAlignment.Center, Child = fumoLetter, IsVisible = false,
        };
        _islandBackendCircle.Classes.Add("islandBackendCircle");
        _islandBackendCircle.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppTextSecondary"));
        var backendHost = new Panel { VerticalAlignment = VerticalAlignment.Center, Children = { _islandBackendCircle, _islandBackend } };
        _islandTitle = new TextBlock
        {
            FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis
        };
        _islandModel = new TextBlock
        {
            FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis
        };
        _islandModel.Classes.Add("dim");

        // 模块化 IslandChipSlot：受控单行状态芯片，不偷焦点
        _islandChipText = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 140,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _islandChipPill = new Border
        {
            IsVisible = false,
            Focusable = false,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _islandChipText,
        };
        _islandChipPill.Classes.Add("badge");
        Avalonia.Automation.AutomationProperties.SetAutomationId(_islandChipPill, "island-chip-slot");

        var pillContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        pillContent.Children.Add(_islandDot);
        pillContent.Children.Add(backendHost);
        pillContent.Children.Add(_islandTitle);
        pillContent.Children.Add(_islandModel);
        pillContent.Children.Add(_islandChipPill);

        _islandPill = new Border
        {
            Child = pillContent,
            Padding = new Thickness(18, 0),
            Height = 48,
            CornerRadius = new CornerRadius(14),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        _islandPill.Classes.Add("sessionIsland");
        Avalonia.Automation.AutomationProperties.SetAutomationId(_islandPill, "session-island");
        Avalonia.Automation.AutomationProperties.SetName(_islandPill, "会话岛");
        _islandPill.PointerPressed += (_, e) => e.Handled = true;
        _islandPill.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != Avalonia.Input.MouseButton.Left) return;
            ToggleIslandPanel();
        };

        // ── 卫星点（次级活动：排队数）────────────────────────────
        _islandSatCount = new TextBlock { FontSize = 9, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _islandSatellite = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
            Child = _islandSatCount, Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _islandSatellite.Classes.Add("islandSatellite");

        var compact = new StackPanel { Orientation = Orientation.Horizontal, Children = { _islandPill, _islandSatellite } };
        _host.Children.Add(compact);

        _overlayHost.Content = BuildIslandPanel();

        Refresh();
    }

    private bool _islandExpanded;
    private int _islandMotionVersion;
    private double _islandProgress;
    private readonly ScaleTransform _islandScale = new(0.97, 0.97);
    private bool _islandMotionInitialized;

    private void ToggleIslandPanel() => SetIslandExpanded(!_islandExpanded);

    public void Collapse() => SetIslandExpanded(false);

    private void SetIslandExpanded(bool expanded, bool animate = true)
    {
        _islandExpanded = expanded;
        var version = ++_islandMotionVersion;
        var from = _islandProgress;
        var target = expanded ? 1d : 0d;
        _overlay.IsVisible = true;
        _overlayHost.IsHitTestVisible = expanded;
        void Apply(double progress)
        {
            _islandProgress = progress;
            _overlayHost.Opacity = progress;
            _islandScale.ScaleX = _islandScale.ScaleY = 0.97 + 0.03 * progress;
        }
        var reduced = Views.Motion.Reduced || Integration.MemoryProfile.DisableVisualEffects;
        if (!animate || reduced || Math.Abs(target - from) < 0.001)
        {
            Apply(target);
            _overlay.IsVisible = expanded;
            return;
        }
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var duration = (expanded ? Views.Motion.SlowDuration : Views.Motion.StandardDuration).TotalMilliseconds;
        void Frame(TimeSpan _)
        {
            if (version != _islandMotionVersion) return;
            var progress = Views.Motion.Reduced || Integration.MemoryProfile.DisableVisualEffects
                ? 1 : Math.Clamp(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / duration, 0, 1);
            Apply(from + (target - from) * (1 - Math.Pow(1 - progress, 3)));
            if (progress < 1) _window.RequestAnimationFrame(Frame);
            else _overlay.IsVisible = _islandExpanded;
        }
        _window.RequestAnimationFrame(Frame);
    }

    private Control BuildIslandPanel()
    {
        // ── 扩展模块卡片槽（由 island.* 插件通过 ExtensionIslandWidget 注入）──
        _pluginWidgetsHost = new StackPanel { Spacing = 10, IsVisible = false };
        Avalonia.Automation.AutomationProperties.SetAutomationId(_pluginWidgetsHost, "island-plugin-widgets");

        // ── 动态模型挂载卡片槽（最多 3 张）──────────────────────────
        _dynamicCardsHost = new StackPanel { Spacing = 8, IsVisible = false };
        Avalonia.Automation.AutomationProperties.SetAutomationId(_dynamicCardsHost, "island-dynamic-cards");

        // ── 快捷动作磁贴行（UiActionPosition.SessionIsland + island.action）────────
        _tilesRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        Avalonia.Automation.AutomationProperties.SetAutomationId(_tilesRow, "island-action-tiles");

        var gearIcon = new PathIcon { Width = 16, Height = 16 };
        Infrastructure.IconResources.Apply(gearIcon, "Icon.Settings");
        var gear = new Button
        {
            Width = 36, Height = 36, Content = gearIcon, FocusAdorner = null,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        _gearBtn = gear;
        gear.Classes.Add("islandGear");
        ToolTip.SetTip(gear, "岛设置");
        Avalonia.Automation.AutomationProperties.SetName(gear, "岛设置");
        gear.Click += (_, _) => ShowGearSettingsFlyout(gear);
        var bottomRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        bottomRow.Children.Add(_tilesRow);
        Grid.SetColumn(gear, 1); bottomRow.Children.Add(gear);

        var cards = new StackPanel { Spacing = 10 };
        cards.Children.Add(_pluginWidgetsHost);
        cards.Children.Add(_dynamicCardsHost);
        bottomRow.Margin = new Thickness(0, 8, 0, 0);
        var widgets = new StackPanel { Spacing = 0 };
        widgets.Children.Add(cards);
        widgets.Children.Add(bottomRow);

        var tail = new Border
        {
            Width = 11, Height = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            RenderTransform = new RotateTransform(45),
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            Margin = new Thickness(0, 0, 0, -6),
        };
        tail.Classes.Add("islandPanelTail");

        var card = new Border { Width = 396, Padding = new Thickness(12), Child = widgets };
        card.Classes.Add("islandPanel");

        var stack = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        stack.Children.Add(tail);
        stack.Children.Add(card);

        RebuildPluginWidgets(_extensionHost?.Invoke());
        RebuildQuickActionTiles(null);
        return stack;
    }

    /// <summary>每秒或表面快照更新时刷新岛与展开面板（绝不抢占焦点）。</summary>
    public void Refresh()
    {
        if (_islandPill is null) return;
        var s = _state();

        // ── 紧凑胶囊 ──
        var rawWidth = _window.Bounds.Width > 0 ? _window.Bounds.Width : _window.Width;
        var windowWidth = double.IsFinite(rawWidth) && rawWidth > 0 ? rawWidth : 1280d;
        var narrow = windowWidth < 1000;
        _islandPill.MaxWidth = Math.Max(170, windowWidth - 600);
        _islandTitle?.SetValue(TextBlock.TextProperty, s.Title);
        _islandModel?.SetValue(TextBlock.TextProperty, ShortModelName(s.Model));
        _islandModel?.SetValue(Visual.IsVisibleProperty, !string.IsNullOrEmpty(s.Model) && !narrow);
        if (_islandDot is not null)
        {
            _islandDot.Classes.Set("running", s.Running);
            _islandDot.Classes.Set("failed", !s.Running && s.Failed);
            _islandDot.Classes.Set("idle", !s.Running && !s.Failed);
        }
        UpdateIslandBackendIcon(s.BackendId, s.BackendName);

        _islandSatellite?.SetValue(Visual.IsVisibleProperty, s.HasQueue);
        _islandSatCount?.SetValue(TextBlock.TextProperty, s.Queued?.Replace("队列：", "") ?? "");

        // ── 扩展模块卡片 + 动态模型表面 + 快捷磁贴同步 ──
        var extHost = _extensionHost?.Invoke();
        RebuildPluginWidgets(extHost);
        var surfSnap = extHost?.SurfaceSnapshot;
        ApplyChipSlot(surfSnap, narrow);
        if (surfSnap is not null && surfSnap.Revision != _lastRenderedSurfaceRevision)
        {
            _lastRenderedSurfaceRevision = surfSnap.Revision;
            RebuildDynamicCards(surfSnap, extHost);
            RebuildQuickActionTiles(surfSnap);
        }
    }

    private void RebuildPluginWidgets(AppExtensionHost? extHost)
    {
        if (_pluginWidgetsHost is null) return;
        var entries = extHost is null
            ? []
            : extHost.IslandWidgets.Entries
                .OrderBy(e => e.Item.Order)
                .ThenBy(e => e.Item.WidgetId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        var signature = entries.Length == 0
            ? string.Empty
            : string.Join("\n", entries.Select(e => $"{e.ExtensionId}:{e.Item.WidgetId}:{e.Item.Order}"));

        if (!string.Equals(signature, _lastWidgetSignature, StringComparison.Ordinal))
        {
            _lastWidgetSignature = signature;
            _pluginWidgetsHost.Children.Clear();
            _renderedWidgets.Clear();
            foreach (var entry in entries)
            {
                var widget = entry.Item;
                Control hostControl;
                try
                {
                    var created = widget.Create() as Control ?? new TextBlock { Text = widget.Title };
                    if (created is Border border && border.Classes.Contains("islandWidget"))
                    {
                        hostControl = border;
                    }
                    else
                    {
                        var wrapped = new Border { Tag = widget.Title, Child = created };
                        wrapped.Classes.Add("islandWidget");
                        hostControl = wrapped;
                    }
                }
                catch (Exception ex)
                {
                    var errText = new TextBlock { Text = $"模块 {widget.Title} 加载失败：{ex.GetBaseException().Message}", TextWrapping = TextWrapping.Wrap };
                    var wrapped = new Border { Tag = widget.Title, Child = errText };
                    wrapped.Classes.Add("islandWidget");
                    hostControl = wrapped;
                }
                Avalonia.Automation.AutomationProperties.SetAutomationId(hostControl, "island-widget-" + widget.WidgetId);
                _renderedWidgets.Add((widget.WidgetId, widget.Title, hostControl));
                _pluginWidgetsHost.Children.Add(hostControl);
            }
        }

        var anyVisible = false;
        foreach (var (widgetId, _, host) in _renderedWidgets)
        {
            var visible = !_hiddenWidgetIds.Contains(widgetId);
            host.IsVisible = visible;
            if (visible) anyVisible = true;
        }
        _pluginWidgetsHost.IsVisible = anyVisible;
    }

    private void ApplyChipSlot(HostSurfaceStateSnapshot? surfSnap, bool narrow)
    {
        if (_islandChipPill is null || _islandChipText is null) return;
        var controls = LoadEffectiveControls(surfSnap);
        if (narrow || !controls.IslandChip || controls.IslandControl == SurfaceControlConfig.IslandOff || surfSnap is null)
        {
            _islandChipPill.IsVisible = false;
            return;
        }
        var chipSpec = surfSnap.Surfaces.FirstOrDefault(s => s.Target == SurfaceTarget.IslandChip && !s.Disabled);
        if (chipSpec is null)
        {
            _islandChipPill.IsVisible = false;
            return;
        }
        surfSnap.Snapshots.TryGetValue(chipSpec.Id, out var eval);
        var text = eval?.ChipText ?? eval?.Badge ?? chipSpec.ShortTitle;
        if (string.IsNullOrWhiteSpace(text)) text = chipSpec.Title;
        _islandChipText.Text = text;
        _islandChipPill.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    private void RebuildDynamicCards(HostSurfaceStateSnapshot surfSnap, AppExtensionHost? extHost)
    {
        if (_dynamicCardsHost is null) return;
        _dynamicCardsHost.Children.Clear();
        var controls = surfSnap.Controls;
        if (controls.IslandControl is SurfaceControlConfig.IslandOff or SurfaceControlConfig.IslandChipsOnly)
        {
            _dynamicCardsHost.IsVisible = false;
            return;
        }

        var cards = surfSnap.Surfaces
            .Where(s => s.Target == SurfaceTarget.IslandCard && !s.Disabled)
            .OrderBy(s => s.Order)
            .Take(MaxDynamicCards)
            .ToArray();

        if (cards.Length == 0)
        {
            _dynamicCardsHost.IsVisible = false;
            return;
        }

        var projectRoot = _projectRootProvider?.Invoke();
        var dataRoot = _dataRootProvider?.Invoke() ?? extHost?.DataRoot;
        var lockStore = !string.IsNullOrWhiteSpace(dataRoot) ? new PermissionLockStore(dataRoot, projectRoot) : null;

        foreach (var spec in cards)
        {
            surfSnap.Snapshots.TryGetValue(spec.Id, out var eval);
            var titleTb = new TextBlock
            {
                Text = spec.Title,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var scopeLbl = new TextBlock { Text = MetaSurfaceAstRenderer.FormatScopeLabel(spec.Scope), FontSize = 10.5 };
            scopeLbl.Classes.Add("caption");
            var scopePill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = scopeLbl,
            };
            scopePill.Classes.Add("badge");

            var lockKey = "ui.surface." + spec.Id.ToLowerInvariant();
            var lockBtn = new Button
            {
                Content = lockStore?.Resolve(lockKey).IsLocked == true ? "已锁" : "未锁",
                Padding = new Thickness(6, 2),
                FontSize = 11,
                FocusAdorner = null,
            };
            lockBtn.Classes.Add("subtle");
            lockBtn.Click += (_, _) =>
            {
                if (lockStore is null) return;
                var cur = lockStore.Resolve(lockKey).IsLocked;
                lockStore.SetHumanLocked(lockKey, !cur);
                lockBtn.Content = !cur ? "已锁" : "未锁";
            };

            var removeBtn = new Button
            {
                Content = "移除",
                Padding = new Thickness(6, 2),
                FontSize = 11,
                FocusAdorner = null,
            };
            removeBtn.Classes.Add("subtle");
            removeBtn.Click += (_, _) =>
            {
                if (extHost is null) return;
                _ = extHost.ExecuteSurfaceCommandAsync(new SurfaceCommand { Action = "unmount", Id = spec.Id });
            };

            var headLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { titleTb, scopePill } };
            var headRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { lockBtn, removeBtn } };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
            header.Children.Add(headLeft);
            Grid.SetColumn(headRight, 1);
            header.Children.Add(headRight);

            var body = new StackPanel { Spacing = 6 };
            if (eval is not null)
            {
                MetaSurfaceAstRenderer.Render(
                    _window,
                    body,
                    eval.Nodes,
                    eval.Metrics,
                    eval.Lines,
                    eval.Actions,
                    (actId, val, vals) => extHost is null
                        ? Task.CompletedTask
                        : extHost.RunSurfaceActionAsync(spec.Id, actId, val, vals),
                    compact: true);
            }

            var wrapper = new StackPanel { Spacing = 6, Children = { header, body } };
            var card = new Border { Tag = spec.Title, Child = wrapper };
            card.Classes.Add("islandWidget");
            _dynamicCardsHost.Children.Add(card);
        }

        _dynamicCardsHost.IsVisible = true;
    }

    private void RebuildQuickActionTiles(HostSurfaceStateSnapshot? surfSnap)
    {
        if (_tilesRow is null) return;
        _tilesRow.Children.Clear();
        var tiles = new List<SessionIslandTile>();
        if (_actionTiles?.Invoke() is { } builtIn)
            tiles.AddRange(builtIn);

        var controls = LoadEffectiveControls(surfSnap);
        var extHost = _extensionHost?.Invoke();
        if (surfSnap is not null && controls.IslandControl == SurfaceControlConfig.IslandFull && extHost is not null)
        {
            foreach (var spec in surfSnap.Surfaces.Where(s => s.Target == SurfaceTarget.IslandAction && !s.Disabled).OrderBy(s => s.Order))
            {
                surfSnap.Snapshots.TryGetValue(spec.Id, out var snap);
                var actionId = snap?.Actions.FirstOrDefault()?.Id ?? "trigger";
                tiles.Add(new SessionIslandTile(
                    "surface:" + spec.Id,
                    spec.Title,
                    spec.AppIconKey,
                    null,
                    () => extHost.RunSurfaceActionAsync(spec.Id, actionId)));
            }
        }

        foreach (var t in tiles.Take(5))
        {
            var icon = MakeIcon(t.IconKey, 18);
            var btn = new Button
            {
                Width = 52, Height = 52,
                Content = icon,
                FocusAdorner = null,
            };
            btn.Classes.Add("islandTileSmall");
            ToolTip.SetTip(btn, t.Title);
            Avalonia.Automation.AutomationProperties.SetName(btn, t.Title);
            Avalonia.Automation.AutomationProperties.SetAutomationId(btn, "island-tile-" + t.Id);
            if (t.Command is not null)
            {
                btn.Command = t.Command;
                btn.Click += (_, _) => Collapse();
            }
            else if (t.ExecuteAsync is { } exec)
            {
                btn.Click += (_, _) =>
                {
                    Collapse();
                    _ = exec();
                };
            }
            _tilesRow.Children.Add(btn);
        }
    }

    private void ShowGearSettingsFlyout(Button anchor)
    {
        var dataRoot = _dataRootProvider?.Invoke() ?? _extensionHost?.Invoke()?.DataRoot;
        var projectRoot = _projectRootProvider?.Invoke();
        var controls = !string.IsNullOrWhiteSpace(dataRoot)
            ? SurfaceControlsFile.Load(dataRoot)
            : new SurfaceControlConfig();
        var lockStore = !string.IsNullOrWhiteSpace(dataRoot) ? new PermissionLockStore(dataRoot, projectRoot) : null;
        var extHost = _extensionHost?.Invoke();
        var snap = extHost?.SurfaceSnapshot;

        var stack = new StackPanel { Spacing = 8, Width = 280 };
        var heading = new TextBlock { Text = "灵动岛模块设置", FontWeight = FontWeight.SemiBold };
        stack.Children.Add(heading);

        CheckBox CardToggle(string label, bool initial, Action<bool> onChange)
        {
            var cb = new CheckBox { Content = label, IsChecked = initial };
            cb.IsCheckedChanged += (_, _) =>
            {
                onChange(cb.IsChecked == true);
                Refresh();
            };
            return cb;
        }
        foreach (var (widgetId, title, _) in _renderedWidgets)
        {
            var visible = !_hiddenWidgetIds.Contains(widgetId);
            stack.Children.Add(CardToggle("显示 " + title, visible, v =>
            {
                if (v) _hiddenWidgetIds.Remove(widgetId);
                else _hiddenWidgetIds.Add(widgetId);
            }));
        }

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var chipCb = new CheckBox { Content = "显示顶栏状态胶囊 (ui.island.chip)", IsChecked = controls.IslandChip };
            chipCb.IsCheckedChanged += (_, _) =>
            {
                SurfaceControlsFile.Update(dataRoot, c => c with { IslandChip = chipCb.IsChecked == true });
                Refresh();
            };
            stack.Children.Add(chipCb);

            var modeLbl = new TextBlock { Text = "模型写入门控 (ui.island.control)" };
            modeLbl.Classes.Add("caption");
            var modeChoices = new[] { SurfaceControlConfig.IslandFull, SurfaceControlConfig.IslandCards, SurfaceControlConfig.IslandChipsOnly, SurfaceControlConfig.IslandOff };
            var modeCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { "full（全部放行）", "cards（仅卡片）", "chips-only（仅胶囊）", "off（关闭写入）" },
                SelectedIndex = Math.Max(0, Array.IndexOf(modeChoices, controls.IslandControl)),
            };
            modeCombo.SelectionChanged += (_, _) =>
            {
                var idx = modeCombo.SelectedIndex;
                if (idx >= 0 && idx < modeChoices.Length)
                    SurfaceControlsFile.Update(dataRoot, c => c with { IslandControl = modeChoices[idx] });
            };
            var lockCtrlBtn = new Button
            {
                Content = lockStore?.Resolve(CapabilityRegistry.UiIslandControl).IsLocked == true ? "已锁 ui.island.control" : "锁定 ui.island.control",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            lockCtrlBtn.Classes.Add("subtle");
            lockCtrlBtn.Click += (_, _) =>
            {
                if (lockStore is null) return;
                var cur = lockStore.Resolve(CapabilityRegistry.UiIslandControl).IsLocked;
                lockStore.SetHumanLocked(CapabilityRegistry.UiIslandControl, !cur);
                lockCtrlBtn.Content = !cur ? "已锁 ui.island.control" : "锁定 ui.island.control";
            };
            stack.Children.Add(modeLbl);
            stack.Children.Add(modeCombo);
            stack.Children.Add(lockCtrlBtn);
        }

        if (snap is not null)
        {
            var islandSpecs = snap.Surfaces.Where(s => s.IsIslandSurface).ToArray();
            if (islandSpecs.Length > 0)
            {
                var mountedLbl = new TextBlock { Text = $"动态灵动岛表面 ({islandSpecs.Length})" };
                mountedLbl.Classes.Add("caption");
                stack.Children.Add(mountedLbl);
                foreach (var item in islandSpecs)
                {
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
                    row.Children.Add(new TextBlock { Text = item.Title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                    var rm = new Button { Content = "卸载", Padding = new Thickness(6, 2) };
                    rm.Classes.Add("subtle");
                    rm.Click += (_, _) => _ = extHost?.ExecuteSurfaceCommandAsync(new SurfaceCommand { Action = "unmount", Id = item.Id });
                    Grid.SetColumn(rm, 1);
                    row.Children.Add(rm);
                    stack.Children.Add(row);
                }
            }
        }

        var openSettingsBtn = new Button
        {
            Content = "打开全局权限与界面设置",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        openSettingsBtn.Classes.Add("subtle");
        openSettingsBtn.Click += (_, _) =>
        {
            Collapse();
            _command("settings")?.Execute(null);
        };
        stack.Children.Add(openSettingsBtn);

        var flyout = new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedRight,
            Content = new Border { Padding = new Thickness(6), Child = stack },
        };
        flyout.ShowAt(anchor);
    }

    private SurfaceControlConfig LoadEffectiveControls(HostSurfaceStateSnapshot? surfSnap)
    {
        if (surfSnap is not null) return surfSnap.Controls;
        var root = _dataRootProvider?.Invoke() ?? _extensionHost?.Invoke()?.DataRoot;
        return !string.IsNullOrWhiteSpace(root) ? SurfaceControlsFile.Load(root) : new SurfaceControlConfig();
    }

    private PathIcon MakeIcon(string resourceKey, double size)
    {
        var key = resourceKey.StartsWith("Icon.", StringComparison.Ordinal) ? resourceKey : "Icon." + resourceKey;
        var icon = new PathIcon { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (FindGeometry(key) is { } geo) icon.Data = geo;
        else if (FindGeometry("Icon.Sparkle") is { } fallback) icon.Data = fallback;
        else Infrastructure.IconResources.Apply(icon, key);
        return icon;
    }

    private Geometry? FindGeometry(string key)
    {
        if (_window.TryGetResource(key, _window.ActualThemeVariant, out var local) && local is Geometry localGeometry)
            return localGeometry;
        var app = Avalonia.Application.Current;
        if (app is not null && app.TryGetResource(key, _window.ActualThemeVariant, out var shared) && shared is Geometry sharedGeometry)
            return sharedGeometry;
        return null;
    }

    private void UpdateIslandBackendIcon(string? backendId, string? backendName)
    {
        if (_islandBackend is null) return;
        var isFumo = string.IsNullOrWhiteSpace(backendId) || backendId == "fumo";
        if (_islandBackendCircle is not null) _islandBackendCircle.IsVisible = isFumo;
        if (_islandDot is not null)
        {
            _islandDot.IsVisible = !isFumo;
            if (_islandBackendCircle is not null)
                _islandBackendCircle.BorderBrush = _islandDot.Background;
        }
        _islandBackend.IsVisible = !isFumo;
        if (!isFumo)
            _islandBackend.SetValue(Avalonia.Controls.Shapes.Path.DataProperty, FindGeometry("Icon.Sparkle"));
        Avalonia.Automation.AutomationProperties.SetName(_islandBackendCircle ?? (Control)_islandBackend,
            "后端：" + (string.IsNullOrWhiteSpace(backendName) ? "FUMO" : backendName));
    }

    internal static string? ShortModelName(string? model)
    {
        if (string.IsNullOrEmpty(model)) return model;
        var slash = model.IndexOf('/');
        return slash >= 0 && slash + 1 < model.Length ? model[(slash + 1)..] : model;
    }
}
