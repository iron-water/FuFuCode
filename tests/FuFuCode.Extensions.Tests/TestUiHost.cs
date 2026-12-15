using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;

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
        AppBuilder.Configure<TestApp>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .WithInterFont()
            .WithAppTypography()
            .SetupWithoutStarting();
        AppTypography.Initialize();
        ExtensionHostEnvironment.Configure(new AppExtensionHostEnvironment(() =>
            FuFuCode.App.Program.SelfTestDataRoot ?? System.IO.Path.GetTempPath()));
        _uiContext = SynchronizationContext.Current;
        _initialized = true;
    }

    public static void RestoreUiSync()
    {
        if (_uiContext is not null) SynchronizationContext.SetSynchronizationContext(_uiContext);
    }

    public static void PumpTask(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    public static T PumpTask<T>(Task<T> task)
    {
        PumpTask((Task)task);
        return task.GetAwaiter().GetResult();
    }
}
