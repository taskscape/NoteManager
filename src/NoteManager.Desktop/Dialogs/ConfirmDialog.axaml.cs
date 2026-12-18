using Avalonia.Controls;
using Avalonia.Interactivity;

namespace NoteManager.Desktop.Dialogs;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
        : this("Confirm", "Continue?", string.Empty, "Confirm")
    {
    }

    public ConfirmDialog(string title, string heading, string message, string confirmLabel)
    {
        InitializeComponent();
        Title = title;
        HeadingText.Text = heading;
        MessageText.Text = message;
        ConfirmButton.Content = confirmLabel;
    }

    private void Confirm_OnClick(object? sender, RoutedEventArgs e) => Close(true);

    private void Cancel_OnClick(object? sender, RoutedEventArgs e) => Close(false);
}
