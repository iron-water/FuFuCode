using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarSessions.Avalonia;

/// <summary>
/// Fluent 2 会话侧栏视图：消费宿主通过 <see cref="ISessionHostService"/> 提供的当前项目会话注意力列表，
/// 支持快速新建、切换、内联重命名、分叉及二次确认安全删除；运行中会话以中性色 <see cref="SessionOrbit"/> 环绕提示。
/// </summary>
public partial class SidebarSessionsView : UserControl
{
    private readonly ISessionHostService? _sessionHost;
    private readonly ISidebarSessionStateProvider? _stateProvider;

    private string _filter = string.Empty;
    private string? _editingSessionId;
    private string? _confirmDeleteSessionId;
    private string _lastRenderKey = string.Empty;
    private bool _subscribed;
    private bool _busy;

    private int _revealVersion;
    private long _revealStartTick;
    private double _revealStartHeight;
    private readonly RectangleGeometry _revealClip = new();

    public SidebarSessionsView() : this(null, null)
    {
    }

    public SidebarSessionsView(ISessionHostService? sessionHost, ISidebarSessionStateProvider? stateProvider)
    {
        _sessionHost = sessionHost;
        _stateProvider = stateProvider;
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => Unsubscribe();
        AttachedToVisualTree += (_, _) =>
        {
            Subscribe();
            RenderList(animateReveal: false);
        };
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        if (_sessionHost is not null) _sessionHost.Changed += OnHostChanged;
        if (_stateProvider is not null) _stateProvider.Changed += OnHostChanged;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        if (_sessionHost is not null) _sessionHost.Changed -= OnHostChanged;
        if (_stateProvider is not null) _stateProvider.Changed -= OnHostChanged;
        ++_revealVersion;
    }

    private void OnHostChanged()
    {
        Dispatcher.UIThread.Post(() => RenderList(animateReveal: false), DispatcherPriority.Background);
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _filter = SearchBox.Text?.Trim() ?? string.Empty;
        RenderList(animateReveal: true);
    }

    private async void OnNewClick(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null || _busy) return;
        await RunHostActionAsync("新建会话失败", ct => _sessionHost.NewSessionAsync(cancellationToken: ct));
    }

    private async void OnForkClick(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null || _busy) return;
        await RunHostActionAsync("分叉会话失败", ct => _sessionHost.ForkCurrentAsync(ct));
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        _confirmDeleteSessionId = null;
        _editingSessionId = null;
        _lastRenderKey = string.Empty;
        RenderList(animateReveal: true);
    }

    private async Task RunHostActionAsync(string errorPrefix, Func<CancellationToken, Task> work)
    {
        _busy = true;
        ShowNotice(null);
        try
        {
            await work(CancellationToken.None);
            _confirmDeleteSessionId = null;
            _editingSessionId = null;
            RenderList(animateReveal: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowNotice($"{errorPrefix}：{ex.GetBaseException().Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void ShowNotice(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            NoticeText.Text = string.Empty;
            NoticeText.IsVisible = false;
        }
        else
        {
            NoticeText.Text = text;
            NoticeText.IsVisible = true;
        }
    }

    private void RenderList(bool animateReveal)
    {
        var snap = _sessionHost?.ReadSnapshot() ?? SessionHostSnapshot.Empty;
        var currentBusy = _stateProvider?.ReadSnapshot().IsBusy == true;
        var filtered = string.IsNullOrEmpty(_filter)
            ? snap.Sessions
            : snap.Sessions.Where(s =>
                    s.Title.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                    s.Id.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                    (s.Preview?.Contains(_filter, StringComparison.OrdinalIgnoreCase) == true))
                .ToArray();

        CountBadge.Text = snap.Sessions.Count > 0
            ? snap.Sessions.Count.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        var key = string.Join("|", filtered.Select(s =>
                  $"{s.Id}:{s.Title}:{s.IsCurrent}:{s.IsRunning || (s.IsCurrent && currentBusy)}:{s.LastOpened.Ticks}")) +
                  $"|edit:{_editingSessionId}|del:{_confirmDeleteSessionId}|f:{_filter}";
        if (string.Equals(key, _lastRenderKey, StringComparison.Ordinal))
            return;
        _lastRenderKey = key;

        ListHost.Children.Clear();
        if (filtered.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = string.IsNullOrEmpty(_filter)
                    ? "当前项目暂无历史会话"
                    : "没有匹配的会话",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 16),
            };
            empty.Classes.Add("caption");
            empty[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextDim");
            ListHost.Children.Add(empty);
            return;
        }

        foreach (var entry in filtered)
            ListHost.Children.Add(BuildRow(entry, entry.IsRunning || (entry.IsCurrent && currentBusy)));

        if (animateReveal)
            AnimateRevealList();
    }

    private Control BuildRow(SessionListEntry entry, bool isRunning)
    {
        if (string.Equals(_editingSessionId, entry.Id, StringComparison.Ordinal))
            return BuildRenameRow(entry);

        var isConfirming = !entry.IsCurrent && string.Equals(_confirmDeleteSessionId, entry.Id, StringComparison.Ordinal);

        // 左侧指示条仅表达当前选中项（中性白色，不用主题色）。
        var indicator = new Border
        {
            Width = 3,
            Height = 16,
            CornerRadius = new CornerRadius(1.5),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-6, 0, 0, 0),
            Opacity = entry.IsCurrent ? 1 : 0,
            [!Border.BackgroundProperty] = new DynamicResourceExtension("AppTextPrimary"),
        };

        var titleTb = new TextBlock
        {
            Text = entry.Title,
            FontWeight = entry.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeBody"),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextPrimary"),
        };

        var timeTb = new TextBlock
        {
            Text = SidebarSessionsExtension.FormatRelativeTime(entry.LastOpened),
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeCaption"),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextDim"),
        };
        timeTb.Classes.Add("numeric");
        timeTb.Classes.Add("sessionRowTime");

        var renameBtn = CreateRowActionButton("Icon.Edit", "重命名会话", "sessions-rename-" + entry.Id);
        renameBtn.Click += (_, e) =>
        {
            e.Handled = true;
            _confirmDeleteSessionId = null;
            _editingSessionId = entry.Id;
            RenderList(animateReveal: false);
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        actions.Classes.Add("sessionRowActions");
        if (isConfirming) actions.Classes.Add("confirming");

        if (isConfirming)
        {
            var confirmBtn = new Button
            {
                Content = "删除",
                Padding = new Thickness(8, 2),
                MinHeight = 24,
            };
            confirmBtn.Classes.Add("danger");
            confirmBtn[!Button.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeCaption");
            confirmBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                if (_sessionHost is null || _busy) return;
                await RunHostActionAsync("删除会话失败", ct => _sessionHost.DeleteSessionAsync(entry.Id, ct));
            };

            var cancelDelBtn = new Button
            {
                Content = "取消",
                Padding = new Thickness(6, 2),
                MinHeight = 24,
            };
            cancelDelBtn.Classes.Add("subtle");
            cancelDelBtn[!Button.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeCaption");
            cancelDelBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _confirmDeleteSessionId = null;
                RenderList(animateReveal: false);
            };
            actions.Children.Add(confirmBtn);
            actions.Children.Add(cancelDelBtn);
        }
        else
        {
            actions.Children.Add(renameBtn);
            if (!entry.IsCurrent)
            {
                var delBtn = CreateRowActionButton("Icon.DismissCircle", "删除会话", "sessions-delete-" + entry.Id);
                delBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    _editingSessionId = null;
                    _confirmDeleteSessionId = entry.Id;
                    RenderList(animateReveal: false);
                };
                actions.Children.Add(delBtn);
            }
        }

        // 右侧时间与悬停操作按钮共享同一槽位，不挤占标题宽度。
        var rightSlot = new Panel { VerticalAlignment = VerticalAlignment.Center };
        rightSlot.Children.Add(timeTb);
        rightSlot.Children.Add(actions);

        var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6 };
        topGrid.Children.Add(indicator);
        Grid.SetColumn(titleTb, 1);
        topGrid.Children.Add(titleTb);
        Grid.SetColumn(rightSlot, 2);
        topGrid.Children.Add(rightSlot);

        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(topGrid);

        if (!string.IsNullOrWhiteSpace(entry.Preview))
        {
            var previewText = entry.Preview!.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var previewTb = new TextBlock
            {
                Text = previewText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Margin = new Thickness(3, 0, 0, 0),
                [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeCaption"),
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextSecondary"),
            };
            body.Children.Add(previewTb);
        }

        var rowBtn = new Button { Content = body };
        rowBtn.Classes.Add("sessionRow");
        if (entry.IsCurrent) rowBtn.Classes.Add("active");
        if (isConfirming) rowBtn.Classes.Add("confirming");
        global::Avalonia.Automation.AutomationProperties.SetName(rowBtn, entry.Title);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(rowBtn, "session-row-" + entry.Id);

        if (!entry.IsCurrent)
        {
            rowBtn.Click += async (_, _) =>
            {
                if (_sessionHost is null || _busy) return;
                await RunHostActionAsync("切换会话失败", ct => _sessionHost.SwitchSessionAsync(entry.Id, ct));
            };
        }

        if (!isRunning) return rowBtn;

        // 找回旧版 SessionOrbit：运行中会话用中性白/银色旋转圆角框包裹（不使用主题色）。
        var orbit = new SessionOrbit();
        orbit[!SessionOrbit.StrokeProperty] = new DynamicResourceExtension("AppTextSecondary");
        orbit[!SessionOrbit.CornerRadiusProperty] = new DynamicResourceExtension("ControlCornerRadius");
        var host = new Panel();
        host.Children.Add(rowBtn);
        host.Children.Add(orbit);
        return host;
    }

    private Control BuildRenameRow(SessionListEntry entry)
    {
        var input = new TextBox
        {
            Text = entry.Title,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "输入新名称",
            [!TextBox.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeBody"),
        };
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(input, "sessions-rename-input");

        async Task CommitAsync()
        {
            var nextTitle = input.Text?.Trim();
            if (string.IsNullOrEmpty(nextTitle) || string.Equals(nextTitle, entry.Title, StringComparison.Ordinal))
            {
                _editingSessionId = null;
                RenderList(animateReveal: false);
                return;
            }
            if (_sessionHost is null || _busy) return;
            await RunHostActionAsync("重命名失败", ct => _sessionHost.RenameSessionAsync(entry.Id, nextTitle, ct));
        }

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = CommitAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _editingSessionId = null;
                RenderList(animateReveal: false);
            }
        };

        var saveBtn = new Button { Content = "保存", Padding = new Thickness(12, 4), MinHeight = 28 };
        saveBtn.Classes.Add("accent");
        saveBtn[!Button.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeCaption");
        saveBtn.Click += (_, _) => _ = CommitAsync();

        var cancelBtn = new Button { Content = "取消", Padding = new Thickness(8, 4), MinHeight = 28 };
        cancelBtn.Classes.Add("subtle");
        cancelBtn[!Button.FontSizeProperty] = new DynamicResourceExtension("AppFontSizeCaption");
        cancelBtn.Click += (_, _) =>
        {
            _editingSessionId = null;
            RenderList(animateReveal: false);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelBtn, saveBtn },
        };

        var card = new Border
        {
            Margin = new Thickness(0, 2),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(1),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("AppCardBackground"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("ControlElevationBorderBrush"),
            [!Border.CornerRadiusProperty] = new DynamicResourceExtension("ControlCornerRadius"),
            Child = new StackPanel { Spacing = 8, Children = { input, buttons } },
        };

        Dispatcher.UIThread.Post(() =>
        {
            input.Focus();
            input.SelectAll();
        }, DispatcherPriority.Input);

        return card;
    }

    private static Button CreateRowActionButton(string iconKey, string tip, string automationId)
    {
        var icon = new PathIcon
        {
            Width = 12,
            Height = 12,
            [!PathIcon.DataProperty] = new DynamicResourceExtension(iconKey),
        };
        var btn = new Button
        {
            Content = icon,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
        };
        btn.Classes.Add("iconButton");
        ToolTip.SetTip(btn, tip);
        global::Avalonia.Automation.AutomationProperties.SetName(btn, tip);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(btn, automationId);
        return btn;
    }

    private void AnimateRevealList()
    {
        if (Motion.Reduced || TopLevel.GetTopLevel(this) is not { } root)
        {
            ListHost.Clip = null;
            return;
        }

        ListHost.Measure(new Size(Bounds.Width > 0 ? Bounds.Width : 280, double.PositiveInfinity));
        var targetHeight = ListHost.DesiredSize.Height;
        if (targetHeight <= 1)
        {
            ListHost.Clip = null;
            return;
        }

        var version = ++_revealVersion;
        _revealStartTick = Stopwatch.GetTimestamp();
        _revealStartHeight = Math.Min(targetHeight * 0.25, 24);
        var width = Bounds.Width > 0 ? Bounds.Width : 4000;
        _revealClip.Rect = new Rect(0, 0, width, _revealStartHeight);
        ListHost.Clip = _revealClip;

        void Step()
        {
            if (version != _revealVersion) return;
            var elapsed = Stopwatch.GetElapsedTime(_revealStartTick).TotalMilliseconds;
            var duration = Motion.Base.TotalMilliseconds;
            if (elapsed >= duration)
            {
                ListHost.Clip = null;
                return;
            }
            var t = Motion.Decelerate.Ease(Math.Clamp(elapsed / duration, 0, 1));
            var h = _revealStartHeight + (targetHeight - _revealStartHeight) * t;
            _revealClip.Rect = new Rect(0, 0, Bounds.Width > 0 ? Bounds.Width : 4000, Math.Max(1, h));
            root.RequestAnimationFrame(_ => Step());
        }

        root.RequestAnimationFrame(_ => Step());
    }
}
