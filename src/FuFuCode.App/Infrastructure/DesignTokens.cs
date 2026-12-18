using Avalonia.Markup.Xaml.MarkupExtensions;

namespace FuFuCode.App.Infrastructure;

/// <summary>
/// C# facade for Fluent 2 (Windows) non-color design tokens defined in <c>Styles/DesignTokens.axaml</c>.
/// Use <see cref="Bind"/> for values that may change with theme or density customization.
/// </summary>
internal static class DesignTokens
{
    // Corner radii
    public const double RadiusNone = 0;
    public const double RadiusSmall = 2;
    public const double RadiusControl = 4;
    public const double RadiusCard = 8;
    public const double RadiusOverlay = 8;

    // Spacing ladder
    public const double GapHair = 2;
    public const double GapTight = 4;
    public const double GapItem = 8;
    public const double GapInline = 12;
    public const double GapSection = 24;

    // Type ramp
    public const double FontSizeCaption = 12;
    public const double FontSizeCode = 13;
    public const double FontSizeBody = 14;
    public const double FontSizeBodyLarge = 18;
    public const double FontSizeSubtitle = 20;
    public const double FontSizeTitle = 28;
    public const double FontSizeTitleLarge = 40;

    // Icon sizes
    public const double IconSmall = 12;
    public const double IconMedium = 16;
    public const double IconLarge = 20;
    public const double IconXLarge = 24;

    // Control sizes
    public const double SizeSmall = 24;
    public const double SizeMedium = 32;
    public const double SizeLarge = 40;
    public const double RowHeight = 40;
    public const double CardRowMinHeight = 68;
    public const double CardRowCompactMinHeight = 48;
    public const double StatusBarHeight = 24;

    public static DynamicResourceExtension Bind(string resourceKey) => new(resourceKey);
}
