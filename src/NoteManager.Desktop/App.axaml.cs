using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using NoteManager.App.Infrastructure;

namespace NoteManager.Desktop;

public partial class App : Application
{
    internal ApplicationOptions Options { get; init; } = new(null, null, null);
    internal string? StartupError { get; init; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = StartupError is { } error
                ? CreateStartupErrorWindow(error)
                : new MainWindow(Options);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static Window CreateStartupErrorWindow(string message)
    {
        var close = new Button
        {
            Classes = { "textOnly" },
            Content = "Close",
            IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var window = new Window
        {
            Title = "NoteManager could not start",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            CanMinimize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 16,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, close }
            }
        };
        close.Click += (_, _) => window.Close();
        return window;
    }
}
