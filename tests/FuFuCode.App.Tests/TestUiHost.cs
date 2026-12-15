using System;
using System.Threading;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;

namespace FuFuCode.App.Tests;

internal sealed class CheckFailed(string name) : Exception("FAIL " + name);

internal sealed class Checks
{
    public int Passed { get; private set; }

    public void Check(bool condition, string name)
    {
        if (!condition) throw new CheckFailed(name);
        Passed++;
        Console.WriteLine("PASS " + name);
    }

    public void Equal<T>(T expected, T actual, string name)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailed($"{name} (expected={expected}, actual={actual})");
        Passed++;
        Console.WriteLine("PASS " + name);
    }
}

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
    }
}

internal static class TestUiHost
{
    private static bool _initialized;
    private static SynchronizationContext? _uiContext;

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        // Must touch FuFuCode.App before SetupWithoutStarting so avares shortest-prefix resolution hits FuFuCode.App.
        _ = typeof(FuFuCode.App.MainWindow).Assembly;
        AppBuilder.Configure<TestApp>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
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

    public static bool Pump(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    public static void PumpTicks(int rounds = 4)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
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

    private sealed class RestoreSync(SynchronizationContext? previous) : IDisposable
    {
        public void Dispose() => SynchronizationContext.SetSynchronizationContext(previous);
    }
}
