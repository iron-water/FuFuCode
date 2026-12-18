using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.IslandTokenMeter;

/// <summary>
/// 灵动岛「输出 Token 实时看板」插件：通过 <see cref="ExtensionIslandWidget"/> 向灵动岛注入波形与速率卡片。
/// </summary>
public sealed class TokenMeterExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddIslandWidget(new ExtensionIslandWidget(
            WidgetId: "token-meter",
            Title: "输出 Token 实时看板",
            Create: () => new TokenMeterWidget(provider),
            Order: 10));
        return Task.CompletedTask;
    }

    private sealed class TokenMeterWidget : Border
    {
        private readonly ISidebarSessionStateProvider? _provider;
        private readonly TextBlock _title;
        private readonly TextBlock _subtitle;
        private readonly TextBlock _speedBadge;
        private readonly IslandWaveform _waveform;
        private readonly Border _dot;
        private readonly TextBlock _footer;
        private readonly DispatcherTimer _sampleTimer;
        private bool _subscribed;

        public TokenMeterWidget(ISidebarSessionStateProvider? provider)
        {
            _provider = provider;
            Tag = "输出 Token 实时看板";
            Classes.Add("islandWidget");

            _title = new TextBlock { FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            _subtitle = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            _subtitle.Classes.Add("meta");
            var who = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _title, _subtitle } };

            _speedBadge = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _speedBadge.Classes.Add("meta");

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
            header.Children.Add(who);
            Grid.SetColumn(_speedBadge, 1);
            header.Children.Add(_speedBadge);

            _waveform = new IslandWaveform { Height = 48 };
            global::Avalonia.Automation.AutomationProperties.SetAutomationId(_waveform, "island-waveform");

            _dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
            _dot.Classes.Add("islandStatusDot");
            _footer = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            _footer.Classes.Add("meta");
            var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Bottom };
            statusRow.Children.Add(_dot);
            Grid.SetColumn(_footer, 1);
            statusRow.Children.Add(_footer);

            var body = new Grid { RowDefinitions = new RowDefinitions("Auto,48,Auto"), RowSpacing = 8 };
            body.Children.Add(header);
            Grid.SetRow(_waveform, 1);
            body.Children.Add(_waveform);
            Grid.SetRow(statusRow, 2);
            body.Children.Add(statusRow);

            Child = body;
            _sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _sampleTimer.Tick += (_, _) => SampleTick();

            AttachedToVisualTree += (_, _) =>
            {
                Subscribe();
                RefreshFromSnapshot();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                _sampleTimer.Stop();
                Unsubscribe();
            };
            RefreshFromSnapshot();
        }

        private void Subscribe()
        {
            if (_subscribed || _provider is null) return;
            _subscribed = true;
            _provider.Changed += OnSnapshotChanged;
        }

        private void Unsubscribe()
        {
            if (!_subscribed || _provider is null) return;
            _subscribed = false;
            _provider.Changed -= OnSnapshotChanged;
        }

        private void OnSnapshotChanged() =>
            Dispatcher.UIThread.Post(RefreshFromSnapshot, DispatcherPriority.Background);

        private void SampleTick()
        {
            if (_provider is null) return;
            var snap = _provider.ReadSnapshot();
            if (!snap.IsBusy)
            {
                _sampleTimer.Stop();
                return;
            }
            PushWaveformSample(snap);
        }

        private void RefreshFromSnapshot()
        {
            var snap = _provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
            var title = string.IsNullOrWhiteSpace(snap.SessionTitle) ? "当前会话" : snap.SessionTitle!;
            _title.Text = title;

            var dirName = string.IsNullOrWhiteSpace(snap.ProjectPath)
                ? null
                : Path.GetFileName(snap.ProjectPath.TrimEnd('\\', '/'));
            var subParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(snap.Model)) subParts.Add(snap.Model!);
            if (!string.IsNullOrWhiteSpace(dirName)) subParts.Add(dirName!);
            if (!string.IsNullOrWhiteSpace(snap.BranchName) && snap.BranchName != "未查询") subParts.Add(snap.BranchName!);
            _subtitle.Text = subParts.Count > 0 ? string.Join("  ", subParts) : "未选择模型";

            var liveText = TokenSpeedTracker.FormatSpeed(snap.LiveTokensPerSecond);
            var peakText = TokenSpeedTracker.FormatSpeed(snap.PeakTokensPerSecond);
            var lastText = TokenSpeedTracker.FormatSpeed(snap.LastTurnTokensPerSecond);

            if (snap.IsBusy)
            {
                _speedBadge.Text = liveText is not null
                    ? liveText + (peakText is not null ? $"\n峰值 {peakText}" : "")
                    : snap.StatusText;
                if (!_sampleTimer.IsEnabled) _sampleTimer.Start();
            }
            else
            {
                _sampleTimer.Stop();
                _speedBadge.Text = lastText is not null
                    ? "上轮 " + lastText + (peakText is not null ? $"\n峰值 {peakText}" : "")
                    : snap.StatusText;
            }

            _dot.Classes.Set("running", snap.IsBusy);
            _dot.Classes.Set("failed", !snap.IsBusy && snap.Failed);
            _dot.Classes.Set("idle", !snap.IsBusy && !snap.Failed);

            var usage = snap.Usage?.Summary?.Replace("会话累计：", "");
            _footer.Text = snap.IsBusy
                ? (liveText is not null ? $"{snap.StatusText} · 实时解码 {liveText}" : snap.StatusText)
                : snap.Failed && !string.IsNullOrWhiteSpace(snap.OutcomeText)
                    ? snap.OutcomeText!
                    : string.IsNullOrWhiteSpace(usage)
                        ? snap.StatusText
                        : "累计 " + usage;

            _waveform.State = snap.WaitingForApproval ? IslandWaveformState.Waiting
                : snap.IsBusy ? IslandWaveformState.Running
                : snap.Failed ? IslandWaveformState.Failed
                : IslandWaveformState.Idle;
            PushWaveformSample(snap);
        }

        private void PushWaveformSample(SidebarSessionSnapshot snap)
        {
            if (_waveform.State == IslandWaveformState.Running)
            {
                var norm = snap.LiveTokensPerSecond is { } rate && rate > 0
                    ? Math.Clamp(rate / 120.0, 0.22, 0.96)
                    : 0.48 + (Random.Shared.NextDouble() - 0.5) * 0.08;
                _waveform.Push(norm);
            }
            else if (_waveform.State == IslandWaveformState.Idle)
            {
                _waveform.Push(0);
            }
        }
    }
}
