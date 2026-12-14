using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal static class FuiThinkingLevels
{
    internal static readonly string[] All = [.. ThinkingLevels.Baseline];

    internal static string Normalize(string? value) => ThinkingLevels.Normalize(value);

    internal static string ChineseLabel(string? value) => ThinkingLevels.ChineseLabel(value);

    internal static string Format(string? value) => ThinkingLevels.Format(value);

    internal static IReadOnlyList<string> OrderWithOff(IEnumerable<string>? providerLevels) =>
        ThinkingLevels.OrderWithOff(providerLevels);

    internal static string ResolveDefault(IEnumerable<string>? supportedLevels, string? explicitDefault = null) =>
        ThinkingLevels.ResolveDefault(supportedLevels, explicitDefault);
}
