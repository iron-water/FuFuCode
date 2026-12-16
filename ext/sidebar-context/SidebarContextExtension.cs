using System.Globalization;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.SidebarContext;

/// <summary>上下文窗口、缓存估算、会话用量与待发附件侧栏扩展（跨端共用）。</summary>
public sealed class SidebarContextExtension : IExtension
{
    public IReadOnlyList<Type> Optional => [typeof(ISidebarSessionStateProvider)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var provider = scope.Get<ISidebarSessionStateProvider>();
        scope.AddPanel(new ExtensionPanel(
            PanelId: "context",
            Title: "上下文",
            BuildSnapshot: () => BuildSnapshot(provider),
            Sidebar: new SidebarPanelOptions(
                ShowInSidebar: true,
                Icon: "◈",
                AppIconKey: "DataHistogram",
                ShortTitle: "上",
                DefaultZone: SidebarZone.Right,
                Order: 20,
                FullscreenCommand: "context",
                Aliases: ["ctx"])));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(ISidebarSessionStateProvider? provider)
    {
        var snap = provider?.ReadSnapshot() ?? SidebarSessionSnapshot.Empty;
        var lines = new List<SidebarPanelLine>();
        var metrics = new List<ExtensionPanelMetric>();
        var actions = new List<ExtensionPanelAction>();
        void Line(string text, SidebarPanelTone tone = SidebarPanelTone.Plain, string? action = null) =>
            lines.Add(new SidebarPanelLine(text, tone, action));

        var round = snap.Round;
        var window = snap.ContextWindow ?? round?.Request?.CapacityTokens;
        var usedTokens = round?.PromptTokens ?? snap.ContextTokens;
        var threshold = Math.Clamp(snap.CompactionThreshold, 0.1, 1.0);
        var compactionPoint = window is > 0 ? (long)Math.Round(window.Value * threshold) : (long?)null;

        Line("上下文窗口", SidebarPanelTone.Header, "context");
        if (window is > 0 && usedTokens is >= 0)
        {
            var ratio = Math.Clamp(usedTokens.Value / (double)window.Value, 0.0, 1.0);
            var barTone = compactionPoint is > 0 && usedTokens.Value >= compactionPoint.Value ? SidebarPanelTone.Error
                : ratio >= 0.70 ? SidebarPanelTone.Warning : SidebarPanelTone.Success;
            Line($"{RenderBar(ratio)} {FmtPct(ratio)}", barTone, "context");
            Line($"已用 {FmtTok(usedTokens.Value)} / {FmtTok(window.Value)}", SidebarPanelTone.Plain, "context");
            metrics.Add(new("已用 / 容量", $"{FmtTok(usedTokens.Value)} / {FmtTok(window.Value)} ({FmtPct(ratio)})"));
            if (compactionPoint is > 0)
                Line($"压缩点 {FmtTok(compactionPoint.Value)} ({Math.Round(threshold * 100):0}%)", SidebarPanelTone.Quiet, "context");
            var remain = Math.Max(0, window.Value - usedTokens.Value);
            var src = string.IsNullOrWhiteSpace(snap.ContextWindowSource) ? "" : " · " + snap.ContextWindowSource;
            Line($"剩余 {FmtTok(remain)}{src}", SidebarPanelTone.Quiet, "context");
            if (ratio >= 0.75)
                Line("⚡ 占用偏高 · 压缩 (/compact)", SidebarPanelTone.Warning, "compact");
        }
        else if (window is > 0)
        {
            var src = string.IsNullOrWhiteSpace(snap.ContextWindowSource) ? "" : " · " + snap.ContextWindowSource;
            Line($"容量：{FmtTok(window.Value)}{src}", SidebarPanelTone.Plain, "context");
            metrics.Add(new("窗口容量", FmtTok(window.Value)));
            if (compactionPoint is > 0)
                Line($"压缩点：{FmtTok(compactionPoint.Value)} ({Math.Round(threshold * 100):0}%)", SidebarPanelTone.Quiet, "context");
            Line(snap.ContextSampling ? "本轮占用：采集中…" : "本轮占用：待回合采样", SidebarPanelTone.Quiet, "context");
        }
        else if (usedTokens is >= 0)
        {
            Line($"本轮输入：{FmtTok(usedTokens.Value)}（容量未知）", SidebarPanelTone.Plain, "context");
            metrics.Add(new("本轮输入", FmtTok(usedTokens.Value)));
            if (!string.IsNullOrWhiteSpace(snap.ContextWindowUnknownReason))
                Line(snap.ContextWindowUnknownReason, SidebarPanelTone.Quiet, "context");
        }
        else
        {
            Line("窗口：未知", SidebarPanelTone.Quiet, "context");
            if (!string.IsNullOrWhiteSpace(snap.ContextWindowUnknownReason))
                Line(snap.ContextWindowUnknownReason, SidebarPanelTone.Quiet, "context");
            else if (snap.ContextSampling)
                Line("正在采集上下文快照…", SidebarPanelTone.Quiet, "context");
        }

        if (round is not null)
        {
            var hasRoundMetrics = round.HitRate.HasValue || round.Usage?.OutputTokens is > 0 ||
                round.Request is { Parts.Count: > 0 } || round.Generation is > 0;
            if (hasRoundMetrics)
            {
                Line("");
                Line("本轮采样与缓存", SidebarPanelTone.Header, "context");
                if (round.HitRate is { } hitRate)
                {
                    var hitTone = hitRate >= 0.50 ? SidebarPanelTone.Success : SidebarPanelTone.Info;
                    Line($"缓存命中：{FmtPct(hitRate)} ({FmtOptTok(round.CachedTokens)}/{FmtOptTok(round.PromptTokens)})", hitTone, "context");
                    metrics.Add(new("缓存命中", FmtPct(hitRate)));
                }
                else if (round.State == ContextUsageState.Measured && !string.IsNullOrWhiteSpace(round.CacheUnknownReason))
                {
                    Line($"缓存：{round.CacheUnknownReason}", SidebarPanelTone.Quiet, "context");
                }
                if (round.Usage?.OutputTokens is { } roundOut && roundOut > 0)
                    Line($"本轮输出：{FmtTok(roundOut)} tokens", SidebarPanelTone.Plain, "context");
                if (round.Generation is > 0 || !string.IsNullOrWhiteSpace(round.Request?.Prefix))
                {
                    var genPart = round.Generation is > 0 ? $"第 {round.Generation} 代" : "";
                    var prefixPart = !string.IsNullOrWhiteSpace(round.Request?.Prefix)
                        ? $"前缀 {(round.Request.Prefix.Length > 8 ? round.Request.Prefix[..8] : round.Request.Prefix)}"
                        : "";
                    var meta = string.Join(" · ", new[] { genPart, prefixPart }.Where(s => s.Length > 0));
                    if (meta.Length > 0) Line(meta, SidebarPanelTone.Quiet, "context");
                }
                if (round.Request is { Parts.Count: > 0 } req)
                {
                    var estTotal = req.Parts.Sum(p => Math.Max(0L, p.Tokens));
                    Line($"构成估算（共 {FmtTok(estTotal)}）", SidebarPanelTone.Info, "context");
                    foreach (var part in req.Parts)
                    {
                        var share = estTotal > 0 ? $" ({part.Tokens * 100.0 / estTotal:0}%)" : "";
                        Line($"· {part.Name}：{FmtTok(part.Tokens)}{share}", SidebarPanelTone.Plain, "context");
                    }
                }
            }
        }

        Line("");
        Line("会话用量与速率", SidebarPanelTone.Header, "usage");
        if (snap.Usage is { } usage && (usage.Input is > 0 || usage.Output is > 0 || usage.Total is > 0))
        {
            Line($"输入 {FmtOptTok(usage.Input)} · 输出 {FmtOptTok(usage.Output)}", SidebarPanelTone.Plain, "usage");
            if (usage.Total is > 0)
            {
                Line($"累计总计：{FmtTok(usage.Total.Value)}", SidebarPanelTone.Quiet, "usage");
                metrics.Add(new("累计用量", FmtTok(usage.Total.Value)));
            }
            if (usage.CacheRead is > 0 || usage.CacheWrite is > 0)
            {
                var cumHit = usage.Input is > 0 && usage.CacheRead is >= 0 && usage.CacheRead <= usage.Input
                    ? $" · 命中 {usage.CacheRead.Value * 100.0 / usage.Input.Value:0.0}%"
                    : "";
                Line($"缓存读 {FmtOptTok(usage.CacheRead)} · 写 {FmtOptTok(usage.CacheWrite)}{cumHit}", SidebarPanelTone.Quiet, "usage");
            }
        }
        else if (!string.IsNullOrWhiteSpace(snap.Usage?.Summary))
        {
            Line($"输入/输出：{snap.Usage.Summary}", SidebarPanelTone.Plain, "usage");
        }
        else
        {
            Line("尚无模型用量", SidebarPanelTone.Quiet, "usage");
        }

        if (snap.IsBusy && FmtSpeed(snap.LiveTokensPerSecond) is { } liveSpd)
        {
            var peakSuffix = snap.PeakTokensPerSecond is { } pk &&
                snap.LiveTokensPerSecond is { } cur && pk > cur + 1.0 &&
                FmtSpeed(pk) is { } pkText
                ? $"（峰值 {pkText}）"
                : "";
            Line($"实时速率：{liveSpd}{peakSuffix}", SidebarPanelTone.Info, "stats");
        }
        else if (FmtSpeed(snap.LastTurnTokensPerSecond) is { } lastSpd)
        {
            Line($"上轮速率：{lastSpd}", SidebarPanelTone.Quiet, "stats");
        }

        Line("");
        Line("对话分布", SidebarPanelTone.Header, "stats");
        Line($"轮次 {snap.UserTurns} · 消息 {snap.UserMessages + snap.AssistantMessages} (用{snap.UserMessages}/助{snap.AssistantMessages})",
            SidebarPanelTone.Plain, "stats");
        Line($"思考 {snap.ThinkingBlocks} · 工具 {snap.ToolCalls} · 错误 {snap.Errors}",
            snap.Errors > 0 ? SidebarPanelTone.Error : SidebarPanelTone.Plain, "stats");
        if (snap.TopTools.Count > 0)
            Line("常用：" + string.Join(" · ", snap.TopTools.Select(t => $"{t.Name}×{t.Count}")), SidebarPanelTone.Quiet, "transcript");
        if (snap.ImageCount > 0)
            Line($"历史图片：{snap.ImageCount} 张", SidebarPanelTone.Quiet, "context");
        if (snap.HistoryPartial)
            Line("提示：历史仅读取可读部分", SidebarPanelTone.Warning, "context");

        var queuedCount = Math.Max(snap.QueuedItems.Count, snap.ExternalQueuedCount);
        if (queuedCount > 0 || snap.RecoverableQueueCount > 0)
        {
            Line("");
            Line($"待发队列 ({queuedCount + snap.RecoverableQueueCount})", SidebarPanelTone.Header, "queue");
            foreach (var entry in snap.QueuedItems.Take(4))
            {
                var tag = entry.Steering ? "↳ 插队：" : "⇥ 排队：";
                var clean = SingleLine(entry.Text);
                if (clean.Length > 24) clean = clean[..24] + "…";
                Line(tag + clean, entry.Steering ? SidebarPanelTone.Header : SidebarPanelTone.Info, "queue");
            }
            if (snap.QueuedItems.Count == 0 && queuedCount > 0)
                Line($"排队中：{queuedCount} 条", SidebarPanelTone.Info, "queue");
            if (snap.RecoverableQueueCount > 0)
                Line($"可恢复取消项：{snap.RecoverableQueueCount} 条", SidebarPanelTone.Quiet, "queue");
        }

        Line("");
        Line($"待发附件 ({snap.Attachments.Count})", SidebarPanelTone.Header, snap.Attachments.Count > 0 ? "detach" : "attach");
        if (snap.Attachments.Count == 0)
        {
            Line("暂无（点击添加）", SidebarPanelTone.Quiet, "attach");
        }
        else
        {
            foreach (var file in snap.Attachments)
            {
                var kind = file.MimeType is not null ? "📷" : "📄";
                var name = Path.GetFileName(file.Path);
                if (string.IsNullOrEmpty(name)) name = file.Path;
                var size = file.ByteCount is > 0 ? $" ({FmtBytes(file.ByteCount.Value)})" : "";
                Line($"{kind} {name}{size}", SidebarPanelTone.Info, "detach");
            }
        }

        Line("");
        Line("◈ 完整上下文 (/context)", SidebarPanelTone.Info, "context");
        Line("⚡ 压缩上下文 (/compact)", SidebarPanelTone.Plain, "compact");
        if (snap.CanInspectContext)
            Line("↻ 刷新采样 (按 r)", SidebarPanelTone.Quiet, "context-refresh");

        if (provider is not null)
        {
            actions.Add(new("context-refresh", "刷新采样", ct => provider.ExecuteActionAsync("context-refresh", ct)));
            actions.Add(new("compact", "压缩上下文", ct => provider.ExecuteActionAsync("compact", ct)));
        }

        var badge = snap.Attachments.Count > 0 ? snap.Attachments.Count.ToString(CultureInfo.InvariantCulture) : null;
        var rows = lines.Where(l => !string.IsNullOrEmpty(l.Text)).Select(l => l.Text).ToArray();
        return new ExtensionPanelSnapshot("上下文", metrics, rows, actions, Badge: badge, Lines: lines);
    }

    private static string FmtTok(long value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };

    private static string FmtOptTok(long? value) => value is { } v ? FmtTok(v) : "未知";

    private static string FmtPct(double ratio) =>
        (ratio * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string? FmtSpeed(double? tps) =>
        tps is > 0.05 ? $"{tps.Value:0.0} tok/s" : null;

    private static string FmtBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.1} MB",
        >= 1024 => $"{bytes / 1024.0:0.1} KB",
        _ => $"{bytes} B",
    };

    private static string RenderBar(double ratio, int slots = 10)
    {
        var filled = Math.Clamp((int)Math.Round(ratio * slots), 0, slots);
        return "[" + new string('█', filled) + new string('░', slots - filled) + "]";
    }

    private static string SingleLine(string text) =>
        (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
}
