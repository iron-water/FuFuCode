using FuFuCode.Core;

namespace FuFuCode.Fui;

/// <summary>FUI 实时输出速率适配器：复用 <see cref="TokenSpeedTracker"/> 共享实现。</summary>
internal sealed class FuiTokenSpeedTracker
{
    private readonly TokenSpeedTracker _inner = new();

    internal double? LiveTokensPerSecond => _inner.LiveTokensPerSecond;
    internal double? PeakTokensPerSecond => _inner.PeakTokensPerSecond;
    internal double? LastTurnTokensPerSecond => _inner.LastTurnTokensPerSecond;

    internal void Reset() => _inner.Reset();
    internal void BeginTurn(double nowSec, long? currentAuthoritativeOutput = null) => _inner.BeginTurn(nowSec, currentAuthoritativeOutput);
    internal void RecordDelta(string text, double nowSec) => _inner.RecordDelta(text, nowSec);
    internal void RecordFinalFallback(string text, double nowSec) => _inner.RecordFinalFallback(text, nowSec);
    internal void CompleteTurn(double nowSec, long? currentAuthoritativeOutput = null) => _inner.CompleteTurn(nowSec, currentAuthoritativeOutput);
    internal static double EstimateTokens(string text) => TokenSpeedTracker.EstimateTokens(text);
    internal static string? FormatSpeed(double? tokensPerSecond) => TokenSpeedTracker.FormatSpeed(tokensPerSecond);
}
