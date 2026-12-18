using System.Globalization;

namespace FuFuCode.Core;

/// <summary>
/// 实时模型输出速率（<c>tok/s</c>）统计器（App 与 FUI 共享）：
/// <list type="bullet">
///   <item>剔除 TTFT：直到收到首段输出增量才开启解码计时。</item>
///   <item>剔除工具执行等空闲间隔：超过 <see cref="BurstGapSeconds"/> 的空隙单独分段累计有效解码时长。</item>
///   <item>实时速率使用无篱笆偏差的 3.0s 滑动窗口 + 轻度 EMA 平滑。</item>
///   <item>回合收尾优先以服务端权威 output tokens / 有效解码时长对账，缺失时回退 BPE 校准估算。</item>
/// </list>
/// </summary>
public sealed class TokenSpeedTracker
{
    private const double WindowSeconds = 3.0;
    private const double BurstGapSeconds = 1.5;
    private const double MinWindowSpanSeconds = 0.25;
    private const double MinActiveDurationSeconds = 0.15;
    private const double EmaAlpha = 0.35;

    private readonly Queue<(double TimeSec, double Tokens)> _window = new();
    private double _windowTokens;
    private double _turnStartSec = -1;
    private double _burstStartSec = -1;
    private double _lastDeltaSec = -1;
    private double _activeGenerationSec;
    private double _turnEstimatedTokens;
    private long? _turnStartAuthoritativeOutput;
    private double? _liveSpeed;
    private double? _peakSpeed;
    private double? _lastTurnSpeed;
    private bool _turnActive;

    public double? LiveTokensPerSecond => _liveSpeed;
    public double? PeakTokensPerSecond => _peakSpeed;
    public double? LastTurnTokensPerSecond => _lastTurnSpeed;

    public void Reset()
    {
        _window.Clear();
        _windowTokens = 0;
        _turnStartSec = -1;
        _burstStartSec = -1;
        _lastDeltaSec = -1;
        _activeGenerationSec = 0;
        _turnEstimatedTokens = 0;
        _turnStartAuthoritativeOutput = null;
        _liveSpeed = null;
        _peakSpeed = null;
        _lastTurnSpeed = null;
        _turnActive = false;
    }

    public void BeginTurn(double nowSec, long? currentAuthoritativeOutput = null)
    {
        if (_turnActive)
        {
            if (_turnStartAuthoritativeOutput is null && currentAuthoritativeOutput is not null)
                _turnStartAuthoritativeOutput = currentAuthoritativeOutput;
            return;
        }
        _turnActive = true;
        _window.Clear();
        _windowTokens = 0;
        _turnStartSec = nowSec;
        _burstStartSec = -1;
        _lastDeltaSec = -1;
        _activeGenerationSec = 0;
        _turnEstimatedTokens = 0;
        _turnStartAuthoritativeOutput = currentAuthoritativeOutput;
        _liveSpeed = null;
        _peakSpeed = null;
    }

    public void RecordDelta(string text, double nowSec)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!_turnActive) BeginTurn(nowSec);
        var tokens = EstimateTokens(text);
        if (tokens <= 0) return;

        if (_burstStartSec < 0)
        {
            _burstStartSec = nowSec;
            _lastDeltaSec = nowSec;
        }
        else if (nowSec - _lastDeltaSec > BurstGapSeconds)
        {
            _activeGenerationSec += Math.Max(0.0, _lastDeltaSec - _burstStartSec);
            _window.Clear();
            _windowTokens = 0;
            _burstStartSec = nowSec;
            _lastDeltaSec = nowSec;
        }
        else
        {
            if (nowSec < _lastDeltaSec) nowSec = _lastDeltaSec;
            _lastDeltaSec = nowSec;
        }

        _turnEstimatedTokens += tokens;
        _window.Enqueue((nowSec, tokens));
        _windowTokens += tokens;

        while (_window.Count > 2 && nowSec - _window.Peek().TimeSec > WindowSeconds)
            _windowTokens -= _window.Dequeue().Tokens;

        if (_window.Count >= 2)
        {
            var oldest = _window.Peek();
            var span = nowSec - oldest.TimeSec;
            if (span >= MinWindowSpanSeconds)
            {
                var deltaTokens = _windowTokens - oldest.Tokens;
                if (deltaTokens > 0)
                    UpdateLiveSpeed(deltaTokens / span);
            }
        }
    }

    public void RecordFinalFallback(string text, double nowSec)
    {
        if (!_turnActive || _turnEstimatedTokens > 0 || string.IsNullOrEmpty(text)) return;
        var tokens = EstimateTokens(text);
        if (tokens <= 0) return;
        var elapsed = _turnStartSec >= 0 ? Math.Max(0.0, nowSec - _turnStartSec) : 0.0;
        _turnEstimatedTokens = tokens;
        if (elapsed >= MinWindowSpanSeconds)
        {
            _activeGenerationSec = elapsed;
            UpdateLiveSpeed(tokens / elapsed);
        }
    }

    public void CompleteTurn(double nowSec, long? currentAuthoritativeOutput = null)
    {
        if (!_turnActive) return;
        _turnActive = false;

        if (_burstStartSec >= 0 && _lastDeltaSec >= _burstStartSec)
            _activeGenerationSec += Math.Max(0.0, _lastDeltaSec - _burstStartSec);

        double? finalSpeed = null;
        var activeSec = _activeGenerationSec;
        if (activeSec >= MinActiveDurationSeconds)
        {
            if (_turnStartAuthoritativeOutput is { } startOut &&
                currentAuthoritativeOutput is { } endOut &&
                endOut > startOut)
            {
                finalSpeed = (endOut - startOut) / activeSec;
            }
            else if (_turnEstimatedTokens > 0)
            {
                finalSpeed = _turnEstimatedTokens / activeSec;
            }
        }
        else if (_liveSpeed is > 0)
        {
            finalSpeed = _liveSpeed;
        }
        else if (_turnStartSec >= 0 && nowSec - _turnStartSec >= MinWindowSpanSeconds)
        {
            var wall = nowSec - _turnStartSec;
            if (_turnStartAuthoritativeOutput is { } startOut &&
                currentAuthoritativeOutput is { } endOut &&
                endOut > startOut)
            {
                finalSpeed = (endOut - startOut) / wall;
            }
            else if (_turnEstimatedTokens > 0)
            {
                finalSpeed = _turnEstimatedTokens / wall;
            }
        }

        if (finalSpeed is > 0 and < 100_000)
        {
            _lastTurnSpeed = finalSpeed;
            _peakSpeed = _peakSpeed is { } pk ? Math.Max(pk, finalSpeed.Value) : finalSpeed.Value;
        }

        _window.Clear();
        _windowTokens = 0;
        _burstStartSec = -1;
        _lastDeltaSec = -1;
        _liveSpeed = null;
    }

    private void UpdateLiveSpeed(double rawRate)
    {
        if (!double.IsFinite(rawRate) || rawRate <= 0 || rawRate >= 100_000) return;
        _liveSpeed = _liveSpeed is { } prev
            ? prev * (1.0 - EmaAlpha) + rawRate * EmaAlpha
            : rawRate;
        _peakSpeed = _peakSpeed is { } pk
            ? Math.Max(pk, _liveSpeed.Value)
            : _liveSpeed.Value;
    }

    /// <summary>多语种 BPE 校准流式 Token 估算器（ASCII ~4 char/tok，中日韩 ~1.33 char/tok）。</summary>
    public static double EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double tokens = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if (v == '\n')
                tokens += 0.50;
            else if (v < 0x80)
                tokens += 0.25;
            else if ((v >= 0x3000 && v <= 0x9FFF) ||
                     (v >= 0xAC00 && v <= 0xD7AF) ||
                     (v >= 0xF900 && v <= 0xFAFF) ||
                     (v >= 0xFF00 && v <= 0xFFEF) ||
                     (v >= 0x20000 && v <= 0x2FA1F))
                tokens += 0.75;
            else
                tokens += 1.0;
        }
        return tokens;
    }

    public static string? FormatSpeed(double? tokensPerSecond)
    {
        if (tokensPerSecond is not { } rate || !double.IsFinite(rate) || rate < 0.05) return null;
        return rate >= 100
            ? rate.ToString("0", CultureInfo.InvariantCulture) + " tok/s"
            : rate.ToString("0.0", CultureInfo.InvariantCulture) + " tok/s";
    }
}
