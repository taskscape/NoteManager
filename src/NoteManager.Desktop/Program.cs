using Avalonia;
using Avalonia.Threading;
using NoteManager.App.Infrastructure;
using NoteManager.App.Services;

namespace NoteManager.Desktop;

internal static class Program
{
    private static readonly ApplicationActivityLog ActivityLog = new();

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            ApplicationOptions options;
            try
            {
                options = ApplicationOptions.Parse(args);
            }
            catch (ArgumentException exception)
            {
                var message = $"{exception.Message}{Environment.NewLine}{ApplicationOptions.Usage}";
                if (ReferenceEquals(Console.OpenStandardError(), Stream.Null))
                {
                    ConfigureAvalonia(AppBuilder.Configure(() => new App { StartupError = message }))
                        .StartWithClassicDesktopLifetime([]);
                }
                else
                {
                    Console.Error.WriteLine(message);
                }

                return 2;
            }

            return ConfigureAvalonia(AppBuilder.Configure(() => new App { Options = options }))
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            ActivityLog.TryWriteUnhandledException("Program.Main", exception);
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => ConfigureAvalonia(AppBuilder.Configure<App>());

    private static AppBuilder ConfigureAvalonia(AppBuilder builder)
        => builder.UsePlatformDetect()
            .WithInterFont()
#if DEBUG
            .WithDeveloperTools()
#endif
            .AfterSetup(_ =>
            {
                Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
            })
            .LogToTrace();

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        => ActivityLog.TryWriteUnhandledException(
            e.IsTerminating
                ? "AppDomain.UnhandledException (terminating)"
                : "AppDomain.UnhandledException",
            e.ExceptionObject);

    private static void OnUnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e)
    {
        ActivityLog.TryWriteUnhandledException(
            "TaskScheduler.UnobservedTaskException",
            e.Exception);
        e.SetObserved();
    }

    private static void OnDispatcherUnhandledException(
        object? sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        ActivityLog.TryWriteUnhandledException("UI dispatcher", e.Exception);
        e.Handled = UnhandledUiExceptionPolicy.ShouldKeepApplicationRunning(e.Exception);
    }
}
