using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using NoteManager.Desktop.Services;

namespace NoteManager.Desktop.Dialogs;

public partial class PluginsDialog : Window
{
    private readonly PluginManager? _pluginManager;
    private readonly string? _vaultPath;
    private readonly long _activationGeneration;
    private bool _changingActivation;

    public PluginsDialog()
    {
        InitializeComponent();
        VaultPathText.Text = "Open a notes folder to activate plugins.";
    }

    public PluginsDialog(PluginManager pluginManager)
        : this(pluginManager, pluginManager.VaultPath)
    {
    }

    internal PluginsDialog(PluginManager pluginManager, string? vaultPath)
    {
        _pluginManager = pluginManager;
        _vaultPath = vaultPath;
        _activationGeneration = pluginManager.ActivationGeneration;
        InitializeComponent();
        PluginItems.ItemsSource = pluginManager.Plugins;
        PluginItems.IsEnabled = CanChangeVaultActivation();
        VaultPathText.Text = PluginItems.IsEnabled
            ? $"Configuration: {Path.Combine(vaultPath!, ".note", "plugins")}"
            : "Open the Plugins dialog after the notes folder and its plugins finish loading.";
    }

    private async void PluginActivation_OnClick(
        object? sender,
        RoutedEventArgs e)
    {
        if (_pluginManager is null
            || sender is not CheckBox checkBox
            || checkBox.DataContext is not PluginListItemViewModel plugin)
        {
            return;
        }

        var enabled = checkBox.IsChecked == true;
        checkBox.SetCurrentValue(ToggleButton.IsCheckedProperty, plugin.IsEnabled);
        if (_changingActivation)
        {
            return;
        }

        _changingActivation = true;
        PluginItems.IsEnabled = false;
        try
        {
            await _pluginManager.SetEnabledAsync(
                plugin,
                enabled,
                _vaultPath,
                _activationGeneration);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
            or IOException
            or UnauthorizedAccessException
            or System.Text.Json.JsonException)
        {
            if (CanChangeVaultActivation())
            {
                plugin.Status = exception.Message;
            }
            else
            {
                VaultPathText.Text = exception.Message;
            }
        }
        finally
        {
            _changingActivation = false;
            PluginItems.IsEnabled = CanChangeVaultActivation();
        }
    }

    private bool CanChangeVaultActivation()
        => _pluginManager is not null
           && _vaultPath is not null
           && string.Equals(_vaultPath, _pluginManager.VaultPath, StringComparison.Ordinal)
           && _activationGeneration == _pluginManager.ActivationGeneration;

    private void Close_OnClick(object? sender, RoutedEventArgs e) => Close();
}
