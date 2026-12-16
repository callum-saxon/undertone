using System.Windows;
using Undertone.Desktop.Platform;

namespace Undertone.Desktop;

internal static class Program
{
    private const string RunningName = @"Local\Undertone.Running";
    private const string ShowName = @"Local\Undertone.ShowSettings";

    [STAThread]
    private static int Main(string[] args)
    {
        if (SelfTest.Wants(args)) return SelfTest.Run(args);

        // One copy at a time: opening it again shows the running one's settings.
        using var running = new Mutex(true, RunningName, out var first);
        if (!first)
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowName);
                show.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The other copy is still starting.
            }
            return 0;
        }

        var app = CreateApplication();
        var model = new AppModel(app.Dispatcher);
        using var showRequests = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
        ThreadPool.RegisterWaitForSingleObject(showRequests,
            (_, _) => app.Dispatcher.BeginInvoke(() => model.ShowSettings()), null, Timeout.Infinite, executeOnlyOnce: false);
        app.Startup += (_, _) => model.Launch(background: args.Contains("--background"));
        return app.Run();
    }

    /// <summary>The WPF application with the dark Fluent theme and Undertone's colours.</summary>
    /// <param name="interactive">False for the self-tests: problems are logged, never shown in a dialog that would wait for a click.</param>
    public static Application CreateApplication(bool interactive = true)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
#pragma warning disable WPF0001 // The Fluent theme is new in WPF and marked experimental.
        app.ThemeMode = ThemeMode.Dark;
#pragma warning restore WPF0001
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Undertone;component/Theme.xaml") });
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Write($"Unhandled: {e.Exception}");
            if (interactive) MessageBox.Show(e.Exception.Message, "Undertone", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Crash: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write($"Background error: {e.Exception}");
            e.SetObserved();
        };
        return app;
    }
}
