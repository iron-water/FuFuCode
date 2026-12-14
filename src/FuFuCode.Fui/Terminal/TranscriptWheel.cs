using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FuFuCode.Fui;

// Converts fullscreen SGR mouse wheel reports into transcript rows.
// On Windows (Windows Terminal / ConPTY), SGR mouse mode quantizes precision touchpad sub-deltas
// to a full WHEEL_DELTA (120) per report and discards overshoot, whereas native scrollback scales
// by SPI_GETWHEELSCROLLLINES (default 3 lines per 120 delta). We therefore read SPI_GETWHEELSCROLLLINES
// as the base step on Windows (3..12 rows with gesture velocity, preserving velocity across ConPTY
// sub-5ms bursts) while preserving the 1..6 row curve on non-Windows terminals.
internal sealed class TranscriptWheel
{
    internal const double RampGapMs = 40.0;
    internal const double RampStep = 0.3;
    internal const int MaxLines = 6;
    internal const double GestureGapMs = 200.0;
    internal const double WindowsGestureGapMs = 260.0;
    internal const double BurstGuardMs = 5.0;
    internal const double VelocityNumerator = 100.0;
    internal const double WindowsVelocityNumerator = 160.0;
    internal const int AltMultiplier = 5;
    internal const int DefaultWindowsBaseLines = 3;

    private static readonly Lazy<int> CachedSystemBaseLines = new(ReadSystemBaseLines);

    private readonly bool _accelerate;
    private readonly int _baseLines;
    private readonly int _maxLines;
    private double _lastMs = double.NegativeInfinity;
    private int _direction;
    private double _average;
    private double _fraction;
    private double _ramp = 1.0;
    private int _lastStep;

    internal TranscriptWheel() : this(DefaultAccelerate(), DefaultBaseLines()) { }

    internal TranscriptWheel(bool accelerate) : this(accelerate, DefaultBaseLines()) { }

    internal TranscriptWheel(bool accelerate, int baseLines)
    {
        _accelerate = accelerate;
        _baseLines = Math.Clamp(baseLines, 1, 12);
        _maxLines = Math.Max(MaxLines, _baseLines * 4);
        _ramp = _baseLines;
        _lastStep = _baseLines;
    }

    internal bool Accelerate => _accelerate;
    internal int BaseLines => _baseLines;
    internal int MaxLinesCap => _maxLines;

    internal static int DefaultBaseLines() => CachedSystemBaseLines.Value;

    internal static bool DefaultAccelerate() =>
        !(OperatingSystem.IsMacOS() &&
          string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) &&
          string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CLIENT")) &&
          string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_TTY")));

    internal static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    internal void Reset()
    {
        _lastMs = double.NegativeInfinity;
        _average = 0;
        _fraction = 0;
        _ramp = _baseLines;
        _lastStep = _baseLines;
    }

    internal int Lines(int direction, double nowMs, int fixedLines = 0)
    {
        if (fixedLines > 0)
        {
            Reset();
            return fixedLines;
        }

        var gap = nowMs - _lastMs;
        var sameGesture = direction == _direction && gap >= 0;
        _direction = direction;
        _lastMs = nowMs;

        if (!_accelerate)
        {
            _ramp = sameGesture && gap <= RampGapMs
                ? Math.Min(_maxLines, _ramp + RampStep * _baseLines)
                : _baseLines;
            _lastStep = (int)Math.Floor(_ramp);
            return _lastStep;
        }

        var gestureGap = _baseLines > 1 ? WindowsGestureGapMs : GestureGapMs;
        if (!sameGesture || gap > gestureGap)
        {
            _average = 0;
            _fraction = 0;
            _lastStep = _baseLines;
            return _baseLines;
        }

        if (gap < BurstGuardMs)
            return _baseLines > 1 ? Math.Max(_baseLines, _lastStep) : 1;

        _average = _average != 0 ? (_average + gap) / 2.0 : gap;
        var numerator = _baseLines > 1 ? WindowsVelocityNumerator : VelocityNumerator;
        var rawSpeed = _baseLines * (numerator / _average);
        var total = Math.Max(_baseLines, Math.Min(_maxLines, rawSpeed)) + _fraction;
        var lines = (int)Math.Floor(total);
        _fraction = total - lines;
        _lastStep = lines;
        return lines;
    }

    private static int ReadSystemBaseLines()
    {
        if (!OperatingSystem.IsWindows()) return 1;
        try
        {
            const uint spiGetWheelScrollLines = 0x0068;
            if (SystemParametersInfoW(spiGetWheelScrollLines, 0, out var lines, 0))
            {
                if (lines == uint.MaxValue) return 6; // WHEEL_PAGESCROLL: sensible terminal baseline
                if (lines > 0) return Math.Clamp((int)lines, 1, 12);
            }
        }
        catch (Exception)
        {
            // Fall back to standard Windows wheel scroll lines (3).
        }
        return DefaultWindowsBaseLines;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out uint pvParam, uint fWinIni);
}
