using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using FuFuCode.App.Infrastructure;
using FuFuCode.Extensions.Terminal.Views;

namespace FuFuCode.Extensions.Tests;

internal sealed class TestApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://FuFuCode.App/"))
        {
            Source = new Uri("avares://FuFuCode.App/Styles/FuFuCodeTheme.axaml"),
        });
        Styles.Add(new StyleInclude(new Uri("avares://FuFuCode.App/"))
        {
            Source = new Uri("avares://FuFuCode.App/Styles/WorkbenchStyles.axaml"),
        });
        Styles.Add(new StyleInclude(new Uri("avares://FuFuCode.App/"))
        {
            Source = new Uri("avares://FuFuCode.App/Styles/SearchInputStyles.axaml"),
        });
        Styles.Add(new StyleInclude(new Uri("avares://FuFuCode.App/"))
        {
            Source = new Uri("avares://FuFuCode.App/Styles/BrowserStyles.axaml"),
        });
    }
}

internal static class TestUiHost
{
    private static bool _initialized;
    private static SynchronizationContext? _uiContext;

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        _ = typeof(FuFuCode.App.MainWindow).Assembly;
        _ = typeof(TerminalScreenControl).Assembly;
        AppBuilder.Configure<TestApp>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .WithInterFont()
            .WithAppTypography()
            .SetupWithoutStarting();
        AppTypography.Initialize();
        _uiContext = SynchronizationContext.Current;
        _initialized = true;
    }

    public static IDisposable UseBackgroundSync()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        return new RestoreSync(previous);
    }

    public static void RestoreUiSync()
    {
        if (_uiContext is not null) SynchronizationContext.SetSynchronizationContext(_uiContext);
    }

    private sealed class RestoreSync(SynchronizationContext? previous) : IDisposable
    {
        public void Dispose() => SynchronizationContext.SetSynchronizationContext(previous);
    }
}
