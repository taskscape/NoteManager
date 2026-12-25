using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using NoteManager.App.Services;
using SkiaSharp;

namespace NoteManager.Desktop.Controls;

public partial class ImageViewer : UserControl
{
    private const int PreviewDecodeWidth = 1920;
    private const int PreviewDecodeHeight = 1440;
    private const long MaximumSourcePixels = 32_000_000;
    private static readonly SemaphoreSlim DecodeSlots = new(2);
    private Bitmap? _bitmap;
    private CancellationTokenSource? _loadCancellation;

    public static readonly StyledProperty<string?> ImagePathProperty =
        AvaloniaProperty.Register<ImageViewer, string?>(nameof(ImagePath));

    public ImageViewer()
    {
        InitializeComponent();
    }

    public string? ImagePath
    {
        get => GetValue(ImagePathProperty);
        set => SetValue(ImagePathProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ImagePathProperty && this.IsAttachedToVisualTree())
        {
            LoadImage(ImagePath);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LoadImage(ImagePath);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearImage();
        base.OnDetachedFromVisualTree(e);
    }

    private void LoadImage(string? path)
    {
        ClearImage();
        FileNameText.Text = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(path))
        {
            StatusText.Text = "No image available";
            return;
        }

        StatusText.Text = "Loading image…";
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        _ = LoadImageAsync(path, cancellation);
    }

    private async Task LoadImageAsync(string path, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var bitmap = await Task.Run(() => DecodeImageAsync(path, token), token);
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _bitmap = bitmap;
                PreviewImage.Source = bitmap;
                StatusText.Text = $"Image ready · {bitmap.PixelSize.Width:N0} × {bitmap.PixelSize.Height:N0}";
            }
            else
            {
                bitmap.Dispose();
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException)
        {
            // A newer image owns the preview.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            new ApplicationActivityLog().TryWriteOperationFailure("Preview image", error);
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                StatusText.Text = $"Could not display image: {error.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private static async Task<Bitmap> DecodeImageAsync(string path, CancellationToken token)
    {
        await DecodeSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var stream = VaultRegularFile.OpenRead(path, share: FileShare.ReadWrite | FileShare.Delete);
            return DecodePreview(stream, token);
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    internal static Bitmap DecodePreview(Stream stream, CancellationToken cancellationToken = default)
    {
        var probe = new SKManagedStream(stream, disposeManagedStream: false);
        SKImageInfo imageInfo;
        using (var codec = SKCodec.Create(probe) ?? throw new IOException("This image format could not be decoded."))
        {
            imageInfo = codec.Info;
        }

        if (imageInfo.Width <= 0 || imageInfo.Height <= 0
            || (long)imageInfo.Width * imageInfo.Height > MaximumSourcePixels)
        {
            throw new IOException("This image is too large to preview. Open it externally to view it.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        stream.Position = 0;
        if (imageInfo.Width <= PreviewDecodeWidth && imageInfo.Height <= PreviewDecodeHeight)
        {
            return new Bitmap(stream);
        }

        return (long)imageInfo.Width * PreviewDecodeHeight >= (long)imageInfo.Height * PreviewDecodeWidth
            ? Bitmap.DecodeToWidth(stream, PreviewDecodeWidth, BitmapInterpolationMode.HighQuality)
            : Bitmap.DecodeToHeight(stream, PreviewDecodeHeight, BitmapInterpolationMode.HighQuality);
    }

    private void ClearImage()
    {
        _loadCancellation?.Cancel();
        _loadCancellation = null;
        PreviewImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private async void OpenExternally_OnClick(object? sender, RoutedEventArgs e)
    {
        var path = ImagePath;
        var error = await AttachmentFileLauncher.OpenExternallyAsync(TopLevel.GetTopLevel(this), path, "Image");
        if (error is not null && path == ImagePath)
        {
            StatusText.Text = error;
        }
    }
}
