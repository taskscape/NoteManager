using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using NoteManager.Desktop.Services;

namespace NoteManager.Desktop.Dialogs;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        var assembly = typeof(AboutDialog).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString();
        InstalledVersionText.Text = $"Version {version}";
    }

    internal event EventHandler? CheckForUpdatesRequested;

    internal void SetUpdateCheckState(GitHubRelease? release, string? message, bool isChecking)
    {
        CheckForUpdatesButton.IsEnabled = !isChecking;
        UpdateCheckStatusText.Text = message;
        UpdateCheckStatusText.IsVisible = message is not null;
        AvailableVersionText.Text = release is null ? null : $"Version {release.Version} is available.";
        ReleaseLink.NavigateUri = release?.ReleaseUri;
        AvailableReleasePanel.IsVisible = release is not null;
    }

    private void CheckForUpdates_OnClick(object? sender, RoutedEventArgs e)
        => CheckForUpdatesRequested?.Invoke(this, EventArgs.Empty);

    private void Close_OnClick(object? sender, RoutedEventArgs e) => Close();
}
