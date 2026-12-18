using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
/// Fluent 会话侧栏视图：消费宿主通过 <see cref="ISessionHostService"/> 提供的当前项目会话注意力列表，
/// 支持快速新建、切换、内联重命名、分叉及二次确认安全删除。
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

        var key = string.Join("|", filtered.Select(s => $"{s.Id}:{s.Title}:{s.IsCurrent}:{s.LastOpened.Ticks}")) +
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
                    ? "当前项目暂无历史会话；发送首条消息或点击上方 + 新建。"
                    : "没有匹配的会话。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 12),
                FontSize = 12.5,
            };
            empty.Classes.Add("caption");
            empty[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextDim");
            ListHost.Children.Add(empty);
            return;
        }

        foreach (var entry in filtered)
            ListHost.Children.Add(BuildRow(entry));

        if (animateReveal)
            AnimateRevealList();
    }

    private Control BuildRow(SessionListEntry entry)
    {
        if (string.Equals(_editingSessionId, entry.Id, StringComparison.Ordinal))
            return BuildRenameRow(entry);

        var dot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            VerticalAlignment = VerticalAlignment.Center,
            [!Border.BackgroundProperty] = new DynamicResourceExtension(entry.IsCurrent ? "AppAccent" : "AppTextDim"),
        };

        var titleTb = new TextBlock
        {
            Text = entry.Title,
            FontSize = 13.5,
            FontWeight = entry.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextPrimary"),
        };

        var timeTb = new TextBlock
        {
            Text = SidebarSessionsExtension.FormatRelativeTime(entry.LastOpened),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextDim"),
        };

        var renameBtn = CreateRowActionButton("Icon.Edit", "重命名会话", "sessions-rename-" + entry.Id);
        renameBtn.Click += (_, e) =>
        {
            e.Handled = true;
            _confirmDeleteSessionId = null;
            _editingSessionId = entry.Id;
            RenderList(animateReveal: false);
        };

        var headerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { renameBtn },
        };

        if (!entry.IsCurrent)
        {
            var isConfirming = string.Equals(_confirmDeleteSessionId, entry.Id, StringComparison.Ordinal);
            if (isConfirming)
            {
                var confirmBtn = new Button
                {
                    Content = "确认删",
                    FontSize = 11,
                    Padding = new Thickness(6, 2),
                    FocusAdorner = null,
                };
                confirmBtn.Classes.Add("subtle");
                confirmBtn[!Button.ForegroundProperty] = new DynamicResourceExtension("AppCriticalForeground");
                confirmBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    if (_sessionHost is null || _busy) return;
                    await RunHostActionAsync("删除会话失败", ct => _sessionHost.DeleteSessionAsync(entry.Id, ct));
                };

                var cancelDelBtn = new Button
                {
                    Content = "取消",
                    FontSize = 11,
                    Padding = new Thickness(5, 2),
                    FocusAdorner = null,
                };
                cancelDelBtn.Classes.Add("subtle");
                cancelDelBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    _confirmDeleteSessionId = null;
                    RenderList(animateReveal: false);
                };
                headerActions.Children.Add(confirmBtn);
                headerActions.Children.Add(cancelDelBtn);
            }
            else
            {
                var delBtn = CreateRowActionButton("Icon.DismissCircle", "删除会话", "sessions-delete-" + entry.Id);
                delBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    _editingSessionId = null;
                    _confirmDeleteSessionId = entry.Id;
                    RenderList(animateReveal: false);
                };
                headerActions.Children.Add(delBtn);
            }
        }

        var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6 };
        topGrid.Children.Add(dot);
        Grid.SetColumn(titleTb, 1);
        topGrid.Children.Add(titleTb);
        Grid.SetColumn(timeTb, 2);
        topGrid.Children.Add(timeTb);
        Grid.SetColumn(headerActions, 3);
        topGrid.Children.Add(headerActions);

        var body = new StackPanel { Spacing = 3 };
        body.Children.Add(topGrid);

        if (!string.IsNullOrWhiteSpace(entry.Preview))
        {
            var previewText = entry.Preview!.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var previewTb = new TextBlock
            {
                Text = previewText,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Margin = new Thickness(13, 0, 0, 0),
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppTextSecondary"),
            };
            body.Children.Add(previewTb);
        }

        var rowBtn = new Button
        {
            Content = body,
            FocusAdorner = null,
        };
        rowBtn.Classes.Add("sessionRow");
        if (entry.IsCurrent) rowBtn.Classes.Add("active");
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

        return rowBtn;
    }

    private Control BuildRenameRow(SessionListEntry entry)
    {
        var input = new TextBox
        {
            Text = entry.Title,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "输入新名称后按 Enter 保存",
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

        var saveBtn = new Button { Content = "保存", Padding = new Thickness(8, 3), FontSize = 12, FocusAdorner = null };
        saveBtn.Classes.Add("subtle");
        saveBtn.Click += (_, _) => _ = CommitAsync();

        var cancelBtn = new Button { Content = "取消", Padding = new Thickness(8, 3), FontSize = 12, FocusAdorner = null };
        cancelBtn.Classes.Add("subtle");
        cancelBtn.Click += (_, _) =>
        {
            _editingSessionId = null;
            RenderList(animateReveal: false);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { saveBtn, cancelBtn },
        };

        var card = new Border
        {
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(1),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("AppCardBackground"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("AppAccent"),
            [!Border.CornerRadiusProperty] = new DynamicResourceExtension("ControlCornerRadius"),
            Child = new StackPanel { Spacing = 6, Children = { input, buttons } },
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
            Width = 12.5,
            Height = 12.5,
            [!PathIcon.DataProperty] = new DynamicResourceExtension(iconKey),
        };
        var btn = new Button
        {
            Content = icon,
            Padding = new Thickness(4),
            MinWidth = 22,
            MinHeight = 22,
            FocusAdorner = null,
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
