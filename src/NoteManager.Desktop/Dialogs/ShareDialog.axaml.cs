using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;

namespace NoteManager.Desktop.Dialogs;

public partial class ShareDialog : Window
{
    private readonly MainViewModel.PublicationReview? _review;
    private readonly AttachmentRow[] _attachmentRows = [];

    public ShareDialog()
    {
        InitializeComponent();
    }

    public ShareDialog(MainViewModel viewModel, MainViewModel.PublicationReview review)
        : this()
    {
        _review = review;
        DataContext = viewModel;
        _attachmentRows = viewModel.PublishAttachments.Select(attachment => new AttachmentRow(attachment, viewModel.CurrentFolderPath)).ToArray();
        ReviewAttachments.ItemsSource = _attachmentRows;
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
            var approvedSuggestions = _attachmentRows
                .Where(row => row.Attachment.IsImplicit && row.CanChoose && row.Include)
                .Select(row => row.Attachment.ResolvedPath!)
                .ToArray();
            var omittedOptionalAttachments = _attachmentRows
                .Where(row => !row.Attachment.IsImplicit && row.CanChoose && !row.Include)
                .Select(row => row.Attachment.ResolvedPath!)
                .ToArray();
            if (await ViewModel.PublishReviewedNoteAsync(review, approvedSuggestions, omittedOptionalAttachments) is not null)
            {
                await CopyPublishedLinkAsync(review);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Async event handlers cannot return faults to their caller, so contain unexpected upload failures here.
            ViewModel.ReportUnexpectedPublishingFailure(exception);
        }
    }

    private async void RetryOriginal_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_review is not { } review || review.Publication.Original is not { } original)
        {
            return;
        }

        var files = string.Join(", ", original.Attachments.Select(item => item.UploadName));
        var dialog = new ConfirmDialog("Recover publication", "Retry the original upload?",
            $"This sends the previously reviewed text and attachments. Your current edits stay in the editor. Files: {files}",
            "Retry original");
        // A window can close while the confirmation is open. Keep the
        // review available and surface a failed dialog or recovery locally.
        try
        {
            if (await dialog.ShowDialog<bool>(this)
                && await ViewModel.RetryOriginalPublicationAsync(review) is not null)
            {
                await CopyPublishedLinkAsync(review);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ViewModel.ReportUnexpectedPublishingFailure(exception);
        }
    }

    private async void RetirePublication_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_review is not { } review)
        {
            return;
        }

        var prompt = review.Publication.PendingHash is null
            ? "The existing public link will keep its contents. Reopen Share to create a separate link."
            : "Check Infostacker first. Confirm only if the previous upload did not publish. Reopen Share to start a new upload.";
        try
        {
            if (await new ConfirmDialog("New link", "Start a separate publication?", prompt, "Confirm")
                    .ShowDialog<bool>(this) && ViewModel.RetirePublication(review))
            {
                Close();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ViewModel.ReportUnexpectedPublishingFailure(error);
        }
    }

    private async void SaveLink_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_review is { } review)
        {
            try
            {
                await ViewModel.SavePublicLinkInNoteAsync(review);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                ViewModel.ReportUnexpectedPublishingFailure(error);
            }
        }
    }

    private async void CopyLink_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_review is { } review)
        {
            try
            {
                await CopyPublishedLinkAsync(review);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                ViewModel.ReportUnexpectedPublishingFailure(error);
            }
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

    private sealed class AttachmentRow(PublicationAttachment attachment, string vaultRoot)
    {
        public PublicationAttachment Attachment { get; } = attachment;
        public bool CanChoose => !Attachment.IsRequired && Attachment.IsAvailable;
        public string Description { get; } = attachment.ResolvedPath is { } path
            ? Path.GetRelativePath(vaultRoot, path) + attachment.DisplayText[attachment.FileName.Length..]
            : attachment.DisplayText;
        public bool Include { get; set; } = attachment.IncludedByDefault;
    }
}
