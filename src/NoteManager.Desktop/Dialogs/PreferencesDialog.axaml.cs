using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using NoteManager.App.Services;

namespace NoteManager.Desktop.Dialogs;

public partial class PreferencesDialog : Window
{
    private readonly MarkdownFontPreferenceStore preferenceStore;
    private readonly ApplicationActivityLog activityLog;

    /// <summary>Allows the Avalonia XAML loader to construct the dialog.</summary>
    public PreferencesDialog()
        : this([], MarkdownFontPreferences.PlatformDefault, new MarkdownFontPreferenceStore(), new ApplicationActivityLog())
    {
    }

    internal PreferencesDialog(
        IReadOnlyList<string> installedFamilies,
        MarkdownFontPreferences preferences,
        MarkdownFontPreferenceStore preferenceStore,
        ApplicationActivityLog activityLog)
    {
        this.preferenceStore = preferenceStore;
        this.activityLog = activityLog;
        InitializeComponent();

        // Keep the platform default selectable even when the OS reports no fixed-pitch families.
        MarkdownFontFamily.ItemsSource = installedFamilies.Count > 0 ? installedFamilies : [preferences.FontFamily];
        MarkdownFontFamily.SelectedItem = preferences.FontFamily;
        MarkdownFontSize.Text = preferences.SizeInPoints.ToString(CultureInfo.CurrentCulture);
    }

    private void Save_OnClick(object? sender, RoutedEventArgs e)
    {
        // Parse the text using the same decimal separator shown when opening the dialog.
        if (MarkdownFontFamily.SelectedItem is not string family
            || !decimal.TryParse(MarkdownFontSize.Text?.Trim(), NumberStyles.AllowDecimalPoint,
                CultureInfo.CurrentCulture, out var sizeInPoints)
            || sizeInPoints is < MarkdownFontPreferences.MinimumSizeInPoints or > MarkdownFontPreferences.MaximumSizeInPoints)
        {
            PreferencesError.Text = $"Enter a font size from {MarkdownFontPreferences.MinimumSizeInPoints} to {MarkdownFontPreferences.MaximumSizeInPoints} pt.";
            PreferencesError.IsVisible = true;
            MarkdownFontSize.Focus();
            return;
        }

        var preferences = new MarkdownFontPreferences(family, sizeInPoints);
        try
        {
            preferenceStore.Save(preferences);
            Close(preferences);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Leave the dialog open so the user can retry or cancel after a write failure.
            activityLog.TryWriteOperationFailure("Save Markdown font preferences", exception);
            PreferencesError.Text = "Could not save your preferences. Try again.";
            PreferencesError.IsVisible = true;
        }
    }

    private void Cancel_OnClick(object? sender, RoutedEventArgs e)
    {
        // Dismiss pending edits without writing them or changing the editor.
        Close();
    }
}
