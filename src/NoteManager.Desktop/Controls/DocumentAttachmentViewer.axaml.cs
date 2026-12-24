using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NoteManager.Desktop.Services;

namespace NoteManager.Desktop.Controls;

/// <summary>
/// Shows a local Office excerpt when available and keeps the original file openable.
/// </summary>
public partial class DocumentAttachmentViewer : UserControl
{
    private CancellationTokenSource? _preview;

    public static readonly StyledProperty<string?> DocumentPathProperty =
        AvaloniaProperty.Register<DocumentAttachmentViewer, string?>(
            nameof(DocumentPath));

    public DocumentAttachmentViewer()
    {
        InitializeComponent();
    }

    public string? DocumentPath
    {
        get => GetValue(DocumentPathProperty);
        set => SetValue(DocumentPathProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentPathProperty && this.IsAttachedToVisualTree())
        {
            ShowDocument(DocumentPath);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ShowDocument(DocumentPath);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _preview?.Cancel();
        base.OnDetachedFromVisualTree(e);
    }

    private async void ShowDocument(string? path)
    {
        _preview?.Cancel();
        PreviewText.IsVisible = false;
        PreviewText.Text = null;
        FileNameText.Text = Path.GetFileName(path);
        // A control can receive a null path while bindings are changing, so use
        // an empty extension until a concrete related document is assigned.
        var extension = Path.GetExtension(path)?.TrimStart('.') ?? string.Empty;
        FileTypeText.Text = extension.Length == 0
            ? "Related document"
            : $"{extension.ToUpperInvariant()} document";
        if (path is null || !OfficeTextPreview.Supports(path))
        {
            return;
        }

        using var request = new CancellationTokenSource();
        _preview = request;
        try
        {
            var text = await OfficeTextPreview.ReadAsync(path, request.Token);
            if (!request.IsCancellationRequested && !string.IsNullOrEmpty(text))
            {
                PreviewText.Text = text;
                PreviewText.IsVisible = true;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // The user selected another note or switched between View and Edit.
        }
        finally
        {
            if (ReferenceEquals(_preview, request))
            {
                _preview = null;
            }
        }
    }

    /// <summary>
    /// Uses Avalonia's platform launcher so related files open consistently in
    /// their default application on every supported desktop platform.
    /// </summary>
    private async void OpenExternally_OnClick(object? sender, RoutedEventArgs e)
    {
        var path = DocumentPath;
        var error = await AttachmentFileLauncher.OpenExternallyAsync(TopLevel.GetTopLevel(this), path, "Document");
        if (error is not null && path == DocumentPath)
        {
            FileTypeText.Text = error;
        }
    }
}
