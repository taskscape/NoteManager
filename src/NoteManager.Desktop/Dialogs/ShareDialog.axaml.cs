using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using NoteManager.App.ViewModels;

namespace NoteManager.Desktop.Dialogs;

public partial class ShareDialog : Window
{
    private readonly MainViewModel.PublicationReview? _review;

    public ShareDialog()
    {
        InitializeComponent();
    }

    public ShareDialog(MainViewModel viewModel, MainViewModel.PublicationReview review)
        : this()
    {
        _review = review;
        DataContext = viewModel;
        SharedNotePath.Text = review.NotePath;
        Opened += (_, _) => PublishPublicLinkButton.Focus();
        Closing += ShareDialog_OnClosing;
        KeyDown += ShareDialog_OnKeyDown;
    }

    private MainViewModel ViewModel => (MainViewModel)DataContext!;

    private async void Publish_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_review is not { } review)
        {
            return;
        }

        try
        {
            if (await ViewModel.PublishReviewedNoteAsync(review) is not null)
            {
                await CopyPublishedLinkAsync(review);
            }
        }
        catch (Exception exception)
        {
            // Async event handlers cannot return faults to their caller, so contain unexpected upload failures here.
            ViewModel.ReportUnexpectedPublishingFailure(exception);
        }
    }

    private async void CopyLink_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_review is { } review)
        {
            await CopyPublishedLinkAsync(review);
        }
    }

    private Task CopyPublishedLinkAsync(MainViewModel.PublicationReview review)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        return ViewModel.CopyPublishedPublicLinkAsync(
            review, clipboard is null ? null : clipboard.SetTextAsync);
    }

    private void Close_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsPublishing)
        {
            Close();
        }
    }

    private void CancelPublishing_OnClick(object? sender, RoutedEventArgs e)
    {
        // Cancel before dismissing so a stalled HTTP body cannot keep this modal visible.
        ViewModel.CancelPublishing();
        Close();
    }

    private void ShareDialog_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (ViewModel.IsPublishing)
        {
            // Window controls, Alt+F4, and Escape must share the explicit Cancel action's safe exit behavior.
            ViewModel.CancelPublishing();
        }
    }

    private void ShareDialog_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            // Escape closes the dialog during publishing; its Closing handler cancels the active operation first.
            Close();
        }
    }
}
