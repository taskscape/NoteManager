using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NoteManager.App.Infrastructure;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using NoteManager.Desktop.Dialogs;
using NoteManager.Desktop.Services;
using NoteManager.Plugins;

namespace NoteManager.Desktop;

public partial class MainWindow : Window
{
    private enum FolderOpenSource
    {
        Other,
        UserSelection,
        PreviousSession
    }

    private static readonly FilePickerFileType PdfFileType = new("PDF documents")
    {
        Patterns = ["*.pdf"],
        MimeTypes = ["application/pdf"],
        AppleUniformTypeIdentifiers = ["com.adobe.pdf"]
    };

    private static readonly FilePickerFileType AttachmentFileType = new("Supported attachments")
    {
        Patterns = AttachmentDropImportService.SupportedExtensions.Select(extension => $"*{extension}").ToArray(),
        MimeTypes =
        [
            "application/pdf",
            "image/jpeg",
            "image/png",
            "image/gif",
            "application/msword",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "application/vnd.ms-excel",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "application/vnd.ms-powerpoint",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation"
        ],
        AppleUniformTypeIdentifiers =
        [
            "com.adobe.pdf",
            "public.jpeg",
            "public.png",
            "com.compuserve.gif",
            "com.microsoft.word.doc",
            "org.openxmlformats.wordprocessingml.document",
            "com.microsoft.excel.xls",
            "org.openxmlformats.spreadsheetml.sheet",
            "com.microsoft.powerpoint.ppt",
            "org.openxmlformats.presentationml.presentation"
        ]
    };

    private readonly ApplicationOptions _options;
    private readonly LastOpenedFolderService _lastOpenedFolderService = new();
    private readonly MainWindowSizeStore _windowSizeStore;
    private readonly ApplicationActivityLog _activityLog = new();
    private readonly PluginManager _pluginManager;
    private readonly CancellationTokenSource _updateCheckCancellation = new();
    private readonly MarkdownFontPreferenceStore markdownFontStore = new();
    private readonly string[] markdownFontFamilies;
    private MarkdownFontPreferences markdownFont = MarkdownFontPreferences.PlatformDefault;
    private UiAutomationServer? _automationServer;
    private Task? _updateCheckTask;
    private readonly ReleaseCheckState _releaseState = new();
    private string? _updateCheckMessage;
    private AboutDialog? _aboutDialog;
    private bool _started;
    private bool _storagePickerOpen;
    private bool _isCommittingTitleEdit;
    private bool _shutdownInProgress;
    private Task? _restartPlugins;
    private bool _shutdownCompleted;
    private PixelSize _lastNormalWindowSize;
    private PixelSize _currentNormalWindowSize;
    private NoteItem? _editorNote;
    private MainViewModel.NoteOperationTarget? _titleEditTarget;

    public MainWindow()
        : this(new ApplicationOptions(null, null, null))
    {
    }

    public MainWindow(ApplicationOptions options)
        : this(options, new MainWindowSizeStore())
    {
    }

    internal MainWindow(ApplicationOptions options, MainWindowSizeStore windowSizeStore)
    {
        _options = options;
        _windowSizeStore = windowSizeStore;
        InitializeComponent();
        RestoreWindowSize();
        markdownFontFamilies = GetMarkdownFontFamilies();
        ApplyMarkdownFont(LoadMarkdownFont());
        ViewModel = new MainViewModel();
        DataContext = ViewModel;
        ViewModel.UseDesktopNavigation();
        ViewModel.PropertyChanged += ViewModel_OnPropertyChanged;
        NotesList.SelectionChanged += NotesList_OnSelectionChanged;
        _pluginManager = new PluginManager(
            AppContext.BaseDirectory,
            SaveActiveNoteForPluginAsync,
            ReportPluginStatus,
            ReportPluginIndicatorStatus,
            ReportPluginIndicatorVisibility,
            RefreshDocumentsForPluginAsync)
        {
            InfostackerBaseUri = options.InfostackerBaseUri
        };
        _pluginManager.PublisherChanged += (vault, publisher) =>
        {
            if (IsCurrentPluginVault(vault))
            {
                ViewModel.SetPublisher(publisher);
            }
        };
        Opened += MainWindow_OnOpened;
        Closing += MainWindow_OnClosing;
        // Some window managers send the resize notification before the new window state.
        Resized += (_, _) => Dispatcher.UIThread.Post(RememberNormalWindowSize);
        KeyDown += MainWindow_OnKeyDown;
        NoteScrollViewer.AddHandler(
            PointerWheelChangedEvent,
            NoteScrollViewer_OnPointerWheelChanged,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        NoteScrollViewer.LayoutUpdated += (_, _) => FitEditorSurfaceToPane();
        DragDrop.AddDragOverHandler(this, MainWindow_OnDragOver);
        DragDrop.AddDropHandler(this, MainWindow_OnDrop);
        // Editor handlers preserve the caret only for drops that actually land in the editor.
        DragDrop.AddDragOverHandler(MarkdownEditor, MarkdownEditor_OnDragOver);
        DragDrop.AddDropHandler(MarkdownEditor, MarkdownEditor_OnDrop);
    }

    // Plugin callbacks may capture version counters on worker threads. Reading
    // Avalonia's DataContext there would access a UI-thread-only property.
    private MainViewModel ViewModel { get; }

    private void RestoreWindowSize()
    {
        _lastNormalWindowSize = _windowSizeStore.Load() ?? new PixelSize((int)Width, (int)Height);
        var target = _lastNormalWindowSize;
        var primary = Screens.Primary;
        if (primary is not null)
        {
            // CenterScreen chooses its display from Position before centering in the working area.
            var area = primary.WorkingArea;
            Position = area.Position;
            target = new PixelSize(Math.Min(target.Width, area.Width), Math.Min(target.Height, area.Height));
        }

        var scaling = primary?.Scaling ?? RenderScaling;
        var decorationSize = FrameSize is { } frame ? frame - ClientSize : default;
        Width = Math.Max(1, target.Width / scaling - decorationSize.Width);
        Height = Math.Max(1, target.Height / scaling - decorationSize.Height);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
    }

    private void RememberNormalWindowSize()
    {
        if (IsVisible && WindowState == WindowState.Normal)
        {
            var size = GetWindowSize();
            if (size != _currentNormalWindowSize)
            {
                _currentNormalWindowSize = size;
                _lastNormalWindowSize = size;
            }
        }
    }

    private PixelSize GetWindowSize()
    {
        var size = FrameSize ?? ClientSize;
        return new PixelSize(
            (int)Math.Round(size.Width * RenderScaling),
            (int)Math.Round(size.Height * RenderScaling));
    }

    private void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.SelectedNote) || ViewModel.SelectedNote is not { } note)
        {
            return;
        }

        if (_editorNote is { } previous && !ReferenceEquals(previous, note)
            && !string.Equals(previous.SourceFilePath, note.SourceFilePath, StringComparison.Ordinal)
            && MarkdownEditor.IsUndoEnabled)
        {
            // A different note can have identical text, so Avalonia may keep the previous undo stack.
            MarkdownEditor.IsUndoEnabled = false;
            MarkdownEditor.IsUndoEnabled = true;
        }

        _editorNote = note;
    }

    private void NotesList_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Wait until the binding has submitted the new row and the view model has accepted or rejected it.
        Dispatcher.UIThread.Post(() =>
        {
            if (_shutdownCompleted || ViewModel.IsSelectingNote || ViewModel.IsLoadingFolder)
            {
                // A background read owns the requested row until its result is known.
                return;
            }

            var note = ViewModel.SelectedNote;
            var visibleSelection = note is not null && ViewModel.NotesView.Contains(note) ? note : null;
            if (!ReferenceEquals(NotesList.SelectedItem, visibleSelection))
            {
                NotesList.SetCurrentValue(ListBox.SelectedItemProperty, visibleSelection);
            }
        }, DispatcherPriority.Send);
    }

    private void FitEditorSurfaceToPane()
    {
        // A note without attachments gets an editor that reaches the bottom of the pane instead of
        // leaving empty space below it. Notes with attachments keep the compact editor so the first
        // attachment starts within view.
        var minimumHeight = 0d;
        if (DataContext is MainViewModel { SelectedNote: { IsMarkdownFile: true, EmbeddedMediaReferences.Length: 0 } }
            && EditorSurface.IsEffectivelyVisible
            && EditorSurface.TranslatePoint(default, NoteScrollContent) is { } origin)
        {
            // Desired sizes are used because the scroll presenter stretches its content to the viewport.
            var trailingContentHeight = Math.Max(
                0,
                NoteScrollContent.DesiredSize.Height - origin.Y - EditorSurface.DesiredSize.Height);
            minimumHeight = Math.Max(
                0,
                Math.Floor(NoteScrollViewer.Viewport.Height - origin.Y - trailingContentHeight));
        }

        // Only a real change is applied, so the layout pass this triggers settles immediately.
        if (Math.Abs(EditorSurface.MinHeight - minimumHeight) >= 1)
        {
            EditorSurface.MinHeight = minimumHeight;
        }
    }

    private void NoteScrollViewer_OnPointerWheelChanged(
        object? sender,
        PointerWheelEventArgs e)
    {
        if (NoteScrollCoordinator.IsModifiedGesture(e.KeyModifiers)
            || e.Delta.Y == 0)
        {
            return;
        }

        if (NoteScrollCoordinator.ScrollBy(
                NoteScrollViewer,
                -e.Delta.Y,
                ScrollDeltaMode.Line))
        {
            e.Handled = true;
        }
    }

    private void SelectedNoteTitle_OnClick(
        object? sender,
        RoutedEventArgs e)
    {
        var note = ViewModel.SelectedNote;
        var target = ViewModel.CreateSelectedNoteOperationTarget();
        if (note is null || target is null || !ViewModel.CanDeleteSelectedNote)
        {
            return;
        }

        _titleEditTarget = target;
        SelectedNoteTitleEditor.Text = note.FileName;
        SelectedNoteTitle.IsVisible = false;
        SelectedNoteTitleEditor.IsVisible = true;
        SelectedNoteTitleEditor.Focus();
        SelectedNoteTitleEditor.SelectAll();
        e.Handled = true;
    }

    private void SelectedNoteTitleEditor_OnKeyDown(
        object? sender,
        KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = HandleUiActionAsync("Rename note", () => CommitTitleEditAsync(keepOpenOnFailure: true));
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            EndTitleEdit();
            e.Handled = true;
        }
    }

    private void SelectedNoteTitleEditor_OnLostFocus(
        object? sender,
        RoutedEventArgs e)
    {
        _ = HandleUiActionAsync("Rename note", () => CommitTitleEditAsync(keepOpenOnFailure: false));
    }

    private async Task CommitTitleEditAsync(bool keepOpenOnFailure)
    {
        if (_isCommittingTitleEdit || _titleEditTarget is null)
        {
            return;
        }

        _isCommittingTitleEdit = true;
        try
        {
            if (await ViewModel.RenameNoteTargetAsync(
                    _titleEditTarget,
                    SelectedNoteTitleEditor.Text ?? string.Empty))
            {
                EndTitleEdit();
            }
            else if (keepOpenOnFailure)
            {
                SelectedNoteTitleEditor.Focus();
                SelectedNoteTitleEditor.SelectAll();
            }
            else
            {
                EndTitleEdit();
            }
        }
        finally
        {
            _isCommittingTitleEdit = false;
        }
    }

    private void EndTitleEdit()
    {
        _titleEditTarget = null;
        SelectedNoteTitleEditor.IsVisible = false;
        SelectedNoteTitle.IsVisible = true;
    }

    private async void MainWindow_OnOpened(object? sender, EventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _ = MonitorForUpdatesAsync();
        // A smaller display can limit the launch size without changing the saved preference.
        _currentNormalWindowSize = GetWindowSize();
        try
        {
            StartAutomationServer();
            _activityLog.TryWriteApplicationOpened();
            var folderFromPreviousSession = _options.FolderPath is null
                                            ? _lastOpenedFolderService.ReadExistingFolder()
                                            : null;
            var folder = _options.FolderPath ?? folderFromPreviousSession;
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                await LoadFolderAsync(
                    folder,
                    folderFromPreviousSession is not null
                        ? FolderOpenSource.PreviousSession
                        : FolderOpenSource.Other);
            }
            else
            {
                await RequireFolderSelectionAsync();
            }
        }
        catch (Exception exception)
        {
            ReportUnhandled("MainWindow.Opened", exception);
        }
    }

    private async Task MonitorForUpdatesAsync()
    {
        using var cancellation = _updateCheckCancellation;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        Closed += CancelUpdateChecks;
        try
        {
            do
            {
                await CheckForUpdatesAsync();
            } while (await timer.WaitForNextTickAsync(cancellation.Token));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            Closed -= CancelUpdateChecks;
            if (_updateCheckTask is { IsCompleted: false } pendingCheck)
            {
                await pendingCheck;
            }
        }

        void CancelUpdateChecks(object? sender, EventArgs args) => cancellation.Cancel();
    }

    private Task CheckForUpdatesAsync()
        => _updateCheckTask is { IsCompleted: false } pendingCheck
            ? pendingCheck
            : _updateCheckTask = RefreshUpdateInformationAsync(_updateCheckCancellation.Token);

    private async Task RefreshUpdateInformationAsync(CancellationToken cancellationToken)
    {
        SetUpdateCheckMessage("Checking for updates…", isChecking: true);
        try
        {
            var result = await GitHubReleaseService.Default.CheckAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var installedVersion = typeof(MainWindow).Assembly.GetName().Version!;
            SetUpdateCheckMessage(_releaseState.Apply(result, installedVersion, DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException
            or OperationCanceledException)
        {
            var message = exception is JsonException
                ? "The release information is invalid. Try again." : "Couldn't check for updates. Try again.";
            SetUpdateCheckMessage(_releaseState.Failure(message));
        }
    }

    private void SetUpdateCheckMessage(string? message, bool isChecking = false)
    {
        UpdateAvailableLink.NavigateUri = _releaseState.Available?.ReleaseUri;
        UpdateAvailableLink.IsVisible = _releaseState.Available is not null;
        _updateCheckMessage = message;
        _aboutDialog?.SetUpdateCheckState(_releaseState.Available, message, isChecking);
    }

    private async void OpenFolder_OnClick(object? sender, RoutedEventArgs e)
        => await OpenPickedFolderAsync();

    private async Task OpenPickedFolderAsync()
    {
        try
        {
            var folder = await PickFolderAsync();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                await LoadFolderAsync(folder, FolderOpenSource.UserSelection);
            }
        }
        catch (Exception exception)
        {
            ReportPickerFailure("Open notes folder", "Could not open the notes folder", exception);
        }
    }

    private async Task<bool> LoadFolderAsync(
        string folder,
        FolderOpenSource source = FolderOpenSource.Other,
        CancellationToken cancellationToken = default)
    {
        if (_shutdownInProgress || _shutdownCompleted)
        {
            ViewModel.StatusText = "The notes folder cannot change while NoteManager is closing.";
            return false;
        }

        try
        {
            // The old vault and its plugins stay active if the requested load fails.
            if (!await ViewModel.TryLoadMarkdownFolderAsync(folder, cancellationToken: cancellationToken))
            {
                return false;
            }

            if (!ViewModel.IsOpenVault(folder) || _shutdownInProgress || _shutdownCompleted)
            {
                ViewModel.StatusText = "The requested folder is no longer active.";
                return false;
            }

            _lastOpenedFolderService.TrySave(ViewModel.CurrentFolderPath);
            if (source == FolderOpenSource.UserSelection)
            {
                _activityLog.TryWriteFolderSelected(ViewModel.CurrentFolderPath);
            }
            else if (source == FolderOpenSource.PreviousSession)
            {
                _activityLog.TryWriteFolderRestoredFromPreviousSession(ViewModel.CurrentFolderPath);
            }

            ViewModel.SetPublisher(null);
            ViewModel.GitStatusText = "GIT pending";
            var startPlugins = StartVaultPluginsAsync(ViewModel.CurrentFolderPath, ViewModel.VaultGeneration);
            if (!cancellationToken.CanBeCanceled)
            {
                await startPlugins;
            }

            return ViewModel.IsOpenVault(folder) && !_shutdownInProgress && !_shutdownCompleted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ReportUnhandled("folder open", exception);
            return false;
        }
    }

    private async Task StartVaultPluginsAsync(string vaultPath, long vaultGeneration)
    {
        try
        {
            await _pluginManager.SetVaultAsync(vaultPath);
        }
        catch (Exception exception)
        {
            _activityLog.TryWriteOperationFailure("Starting vault plugins", exception);
            if (ViewModel.IsCurrentVault(vaultPath, vaultGeneration))
            {
                ViewModel.StatusText = $"The notes folder opened, but its plugins could not start: {exception.Message}";
            }
        }
    }

    private void ReportPickerFailure(string operation, string message, Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return;
        }

        _activityLog.TryWriteOperationFailure(operation, exception);
        ViewModel.StatusText = $"{message}: {exception.Message}";
    }

    // Modal dialogs and their callbacks can fail after the originating event
    // returns. Keep these operational errors attached to the current window.
    private async Task HandleUiActionAsync(string operation, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // A cancelled picker or dialog does not require user action.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ReportUnhandled(operation, error);
        }
    }

    private void ReportUnhandled(string source, Exception exception)
    {
        _activityLog.TryWriteUnhandledException(source, exception);
        ViewModel.StatusText = $"NoteManager hit an unexpected error: {exception.Message}";
    }

    private async Task RequireFolderSelectionAsync()
    {
        ViewModel.StatusText = "Select a Markdown folder to begin.";
        var folder = await PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
        {
            ViewModel.StatusText =
                "A Markdown folder must be selected before you can work with notes.";
            return;
        }

        await LoadFolderAsync(folder, FolderOpenSource.UserSelection);
    }

    private async void ImportAttachments_OnClick(object? sender, RoutedEventArgs e)
    {
        var note = ViewModel.SelectedNote;
        var target = ViewModel.CreateSelectedNoteOperationTarget();
        if (note is null || target is null || !ViewModel.CanImportAttachmentsIntoNote(note))
        {
            ViewModel.StatusText = "Select a Markdown note before importing attachments";
            return;
        }

        try
        {
            var contentAtPickerOpen = note.PlainTextContent;
            var caret = ViewModel.IsEditingMarkdown ? MarkdownEditor.CaretIndex : contentAtPickerOpen.Length;
            var paths = await PickLocalPathsAsync("Import attachments", AttachmentFileType);
            if (paths.Length > 0)
            {
                await ViewModel.ImportPickedAttachmentsAsync(target, paths, caret, contentAtPickerOpen);
            }
        }
        catch (Exception exception)
        {
            ReportPickerFailure("Import attachments", "Could not import attachments", exception);
        }
    }

    private async void ImportPdfDocuments_OnClick(object? sender, RoutedEventArgs e)
        => await ShowPdfDocumentPickerAsync();

    private async Task ShowPdfDocumentPickerAsync()
    {
        if (!ViewModel.CanImportPdfDocuments)
        {
            ViewModel.StatusText = "Open a Markdown folder before importing PDF documents";
            return;
        }

        try
        {
            var vaultPath = ViewModel.CurrentFolderPath;
            var vaultGeneration = ViewModel.VaultGeneration;
            var paths = await PickLocalPathsAsync("Import PDF documents", PdfFileType);
            if (paths.Length == 0)
            {
                return;
            }

            if (_shutdownInProgress || _shutdownCompleted || !ViewModel.IsCurrentVault(vaultPath, vaultGeneration))
            {
                if (!_shutdownCompleted)
                {
                    ViewModel.StatusText = "PDF import cancelled because the notes folder is no longer active.";
                }
                return;
            }

            await ImportPdfDocumentsAsync(paths);
        }
        catch (Exception exception)
        {
            ReportPickerFailure("Import PDF documents", "Could not import PDF documents", exception);
        }
    }

    private async Task<string[]> PickLocalPathsAsync(string title, FilePickerFileType fileType)
    {
        if (_storagePickerOpen)
        {
            return [];
        }

        _storagePickerOpen = true;
        try
        {
            var results = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = title,
                    AllowMultiple = true,
                    FileTypeFilter = [fileType]
                });
            return results
                .Select(file => file.TryGetLocalPath())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Cast<string>()
                .ToArray();
        }
        finally
        {
            _storagePickerOpen = false;
        }
    }

    private async Task ImportPdfDocumentsAsync(IReadOnlyList<string> paths)
    {
        var vaultPath = ViewModel.CurrentFolderPath;
        var vaultGeneration = ViewModel.VaultGeneration;
        try
        {
            var importedPdfs = await ViewModel.ImportPdfDocumentsAsync(paths);
            if (importedPdfs.Length == 0 || _shutdownInProgress || _shutdownCompleted
                || !ViewModel.IsCurrentVault(vaultPath, vaultGeneration))
            {
                return;
            }

            if (!await _pluginManager.TriggerDocumentConversionAsync(vaultPath)
                && ViewModel.IsCurrentVault(vaultPath, vaultGeneration))
            {
                ViewModel.StatusText =
                    "PDF documents were imported. Enable Document Conversion to create their Markdown notes.";
            }
        }
        catch (OperationCanceledException)
        {
            // A vault switch, plugin deactivation, or shutdown ended the conversion session.
        }
        catch (Exception exception)
        {
            _activityLog.TryWriteUnhandledException("PDF document import", exception);
            if (ViewModel.IsCurrentVault(vaultPath, vaultGeneration))
            {
                ViewModel.StatusText = $"Could not import or convert PDFs: {exception.Message}";
            }
        }
    }

    private void MainWindow_OnDragOver(object? sender, DragEventArgs e)
    {
        SetAttachmentDragEffects(e, ViewModel.SelectedNote);
    }

    private async void MainWindow_OnDrop(object? sender, DragEventArgs e)
    {
        // A window-background drop appends to the current note; it must not reuse a stale editor caret.
        await HandleUiActionAsync("Drop attachments", () => HandleAttachmentDropAsync(e, ViewModel.SelectedNote, insertionIndex: null));
    }

    private void NoteRow_OnDragOver(object? sender, DragEventArgs e)
    {
        SetAttachmentDragEffects(e, (sender as Control)?.DataContext as NoteItem);
        e.Handled = true;
    }

    private async void NoteRow_OnDrop(object? sender, DragEventArgs e)
    {
        // A row has no caret, so pass null and let the import append to that row's note.
        await HandleUiActionAsync("Drop attachments", () => HandleAttachmentDropAsync(
            e, (sender as Control)?.DataContext as NoteItem, insertionIndex: null));
    }

    private void MarkdownEditor_OnDragOver(object? sender, DragEventArgs e)
    {
        SetAttachmentDragEffects(e, ViewModel.SelectedNote);
    }

    private async void MarkdownEditor_OnDrop(object? sender, DragEventArgs e)
    {
        // Only a direct editor drop is allowed to use the editor's current insertion point.
        await HandleUiActionAsync("Drop attachments", () => HandleAttachmentDropAsync(e, ViewModel.SelectedNote, MarkdownEditor.CaretIndex));
    }

    private void SetAttachmentDragEffects(DragEventArgs e, NoteItem? targetNote)
    {
        var canImport = targetNote is { IsMarkdownFile: true }
            ? ViewModel.CanTargetAttachmentNote(targetNote)
            : ViewModel.CanImportPdfDocuments;
        var hasSupportedFile = canImport && e.DataTransfer.TryGetFiles()?
            .Any(file => IsSupportedDropPath(file.TryGetLocalPath(), targetNote)) == true;
        e.DragEffects = hasSupportedFile ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async Task HandleAttachmentDropAsync(
        DragEventArgs e,
        NoteItem? targetNote,
        int? insertionIndex)
    {
        var paths = e.DataTransfer.TryGetFiles()?
            .Select(file => file.TryGetLocalPath())
            .Where(path => IsSupportedDropPath(path, targetNote))
            .Cast<string>()
            .ToArray() ?? [];
        if (paths.Length == 0)
        {
            ViewModel.StatusText = targetNote is { IsMarkdownFile: true }
                ? "Drop a supported file to attach it to the note"
                : "Drop one or more PDF files into NoteManager";
            return;
        }

        e.Handled = true;
        if (targetNote is { IsMarkdownFile: true })
        {
            // A drop on a note remains a note import even if the body cannot be loaded.
            await ViewModel.ImportDroppedAttachmentsAsync(
                targetNote,
                paths,
                insertionIndex);
            return;
        }

        // With no selected Markdown editor, a window drop imports documents for conversion.
        await ImportPdfDocumentsAsync(paths);
    }

    private static bool IsSupportedDropPath(string? path, NoteItem? targetNote)
        => targetNote is { IsMarkdownFile: true }
            ? AttachmentDropImportService.IsSupportedPath(path)
            : IsPdfPath(path);

    private static bool IsPdfPath(string? path)
        => path is not null
           && Path.GetExtension(path).Equals(
               ".pdf",
               StringComparison.OrdinalIgnoreCase);

    private void ViewMarkdown_OnClick(object? sender, RoutedEventArgs e)
        => ViewModel.IsEditingMarkdown = false;

    private void EditMarkdown_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.IsEditingMarkdown = true;
        MarkdownEditor.Focus();
    }

    private void BoldSelection_OnClick(object? sender, RoutedEventArgs e)
        => EmphasizeSelection("**");

    private void ItalicSelection_OnClick(object? sender, RoutedEventArgs e)
        => EmphasizeSelection("*");

    private void EmphasizeSelection(string marker)
    {
        if (MarkdownEditor.IsEffectivelyEnabled && MarkdownEditor.CanCut)
        {
            MarkdownEditor.SelectedText = MarkdownEditing.Emphasize(MarkdownEditor.SelectedText, marker);
        }
    }

    private void InsertTable_OnClick(object? sender, RoutedEventArgs e)
        => InsertAtCaret(MarkdownEditing.TableAt(
            MarkdownEditor.Text ?? string.Empty, MarkdownEditor.SelectionEnd, MarkdownEditor.NewLine));

    private void InsertLink_OnClick(object? sender, RoutedEventArgs e)
        => InsertAtCaret(MarkdownEditing.LinkTemplate);

    private void InsertAtCaret(string markdown)
    {
        if (!MarkdownEditor.IsEffectivelyEnabled || MarkdownEditor.IsReadOnly)
        {
            return;
        }

        // SelectionEnd follows the visible caret even when Shift+End leaves CaretIndex at the anchor.
        MarkdownEditor.SelectionStart = MarkdownEditor.SelectionEnd;
        MarkdownEditor.SelectedText = markdown;
    }

    private void Tags_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Assign tags", TagsAsync);

    private async Task TagsAsync()
    {
        var target = ViewModel.CreateSelectedNoteOperationTarget();
        var context = ViewModel.CreateTagAssignmentContext();
        if (target is null || context is null)
        {
            ViewModel.StatusText = "Select a Markdown note before assigning tags";
            return;
        }

        var dialog = new AssignTagsDialog(context);
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.ApplyTagsToNoteAsync(target, dialog.SelectedTags, context.SelectedTags);
        }
    }

    private async void Plugins_OnClick(object? sender, RoutedEventArgs e)
        => await HandleUiActionAsync("Open Plugins", ShowPluginsDialogAsync);

    private Task ShowPluginsDialogAsync()
    {
        var dialog = new PluginsDialog(_pluginManager, ViewModel.CurrentFolderPath);
        return dialog.ShowDialog(this);
    }

    private void Preferences_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Open Preferences", PreferencesAsync);

    private async Task PreferencesAsync()
    {
        // The modal returns settings only after it has saved them successfully.
        var dialog = new PreferencesDialog(markdownFontFamilies, markdownFont, markdownFontStore, _activityLog);
        if (await dialog.ShowDialog<MarkdownFontPreferences?>(this) is { } savedFont)
        {
            ApplyMarkdownFont(savedFont);
        }
    }

    private void About_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Open About", AboutAsync);

    private async Task AboutAsync()
    {
        var dialog = new AboutDialog();
        dialog.SetUpdateCheckState(_releaseState.Available, _updateCheckMessage, _updateCheckTask is { IsCompleted: false });
        dialog.CheckForUpdatesRequested += (_, _) => _ = HandleUiActionAsync("Check for updates", CheckForUpdatesAsync);
        _aboutDialog = dialog;
        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            _aboutDialog = null;
        }
    }

    private static string[] GetMarkdownFontFamilies()
    {
        // Query the regular face's metrics so every option preserves column alignment.
        var fontManager = FontManager.Current;
        return fontManager.SystemFonts
            .Where(family => fontManager.TryGetGlyphTypeface(new Typeface(family), out var glyphTypeface)
                && glyphTypeface.Metrics.IsFixedPitch)
            .Select(family => family.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private MarkdownFontPreferences LoadMarkdownFont()
    {
        var platformDefault = MarkdownFontPreferences.PlatformDefault;
        var storedFont = markdownFontStore.Load() ?? platformDefault;

        // If a saved face was removed, keep its size and use an available fixed-width face.
        var family = markdownFontFamilies.FirstOrDefault(name => name.Equals(storedFont.FontFamily, StringComparison.OrdinalIgnoreCase))
            ?? markdownFontFamilies.FirstOrDefault(name => name.Equals(platformDefault.FontFamily, StringComparison.OrdinalIgnoreCase))
            ?? markdownFontFamilies.FirstOrDefault()
            ?? platformDefault.FontFamily;
        return storedFont with { FontFamily = family };
    }

    private void ApplyMarkdownFont(MarkdownFontPreferences preferences)
    {
        // Avalonia measures font size in 1/96-inch units. Preferences use 1/72-inch points.
        markdownFont = preferences;
        Resources["MarkdownFontFamily"] = new FontFamily(preferences.FontFamily);
        Resources["MarkdownFontSize"] = (double)preferences.SizeInPoints * (96d / 72d);
    }

    private async void OpenNoteFile_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: NoteItem note }) return;
        try
        {
            if (!await ViewModel.TrySaveVaultDraftsAsync()) return;
            if (!File.Exists(note.SourceFilePath)) throw new FileNotFoundException("The note file no longer exists.");
            Process.Start(new ProcessStartInfo(note.SourceFilePath) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ViewModel.StatusText = $"Could not open {note.FileName}: {exception.Message}";
        }
    }

    private void OpenNotePath_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { CommandParameter: NoteItem note }) return;

        try
        {
            var path = note.SourceFilePath;
            if (!File.Exists(path)) throw new FileNotFoundException("The note file no longer exists.");
            ProcessStartInfo start;
            if (OperatingSystem.IsWindows())
            {
                start = new ProcessStartInfo("explorer.exe");
                start.ArgumentList.Add("/select,");
                start.ArgumentList.Add(path);
            }
            else if (OperatingSystem.IsMacOS())
            {
                start = new ProcessStartInfo("open");
                start.ArgumentList.Add("-R");
                start.ArgumentList.Add(path);
            }
            else
            {
                start = new ProcessStartInfo("xdg-open");
                start.ArgumentList.Add(Path.GetDirectoryName(path)!);
            }
            Process.Start(start);
        }
        catch (Exception exception)
        {
            ViewModel.StatusText = $"Could not open the file location for {note.FileName}: {exception.Message}";
        }
    }

    private void Delete_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Delete note", DeleteAsync);

    private async Task DeleteAsync()
    {
        var target = ViewModel.CreateSelectedNoteDeletionTarget();
        if (target is null)
        {
            return;
        }

        var dialog = new ConfirmDialog(
            "Delete note",
            "Delete this note?",
            $"Permanently delete “{Path.GetRelativePath(target.VaultPath, target.SourceFilePath)}”?\n\n"
            + "This removes the Markdown file from disk and cannot be undone.",
            "Delete note");
        if (await dialog.ShowDialog<bool>(this))
        {
            // Delete only the note named by this confirmation, even if selection changed during the modal dialog.
            await ViewModel.DeleteNoteAsync(target);
        }
    }

    private void RetryFolderRefresh_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Refresh notes", () => ViewModel.RefreshMarkdownFolderAsync());

    private async void RetryLoadSelectedNote_OnClick(object? sender, RoutedEventArgs e)
        => await HandleUiActionAsync("Retry note read", ViewModel.RetryLoadSelectedNoteAsync);

    private async void RetryDraftRecovery_OnClick(object? sender, RoutedEventArgs e)
        => await HandleUiActionAsync("Retry draft recovery", ViewModel.RetryDraftRecoveryAsync);

    private async void RetryConflictDiskCheck_OnClick(object? sender, RoutedEventArgs e)
        => await HandleUiActionAsync("Retry disk check", ViewModel.RetryConflictDiskCheckAsync);

    private void RetryDraft_OnClick(object? sender, RoutedEventArgs e)
        => ViewModel.RetryDraftCheckpoint();

    private void DiscardReviewedDraft_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Discard draft", () => DiscardReviewedDraftAsync(sender));

    private async Task DiscardReviewedDraftAsync(object? sender)
    {
        if (sender is Button { DataContext: MainViewModel.DraftAlternative alternative }
            && await new ConfirmDialog("Discard draft", "Discard this recovered draft?",
                "This removes the reviewed copy from local recovery.", "Discard draft").ShowDialog<bool>(this))
        {
            ViewModel.DismissReviewedDraft(alternative);
        }
    }

    private async void ExportDraft_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedNote is not { IsDirty: true } note)
        {
            return;
        }

        var text = note.PlainTextContent;
        try
        {
            var target = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export draft",
                SuggestedFileName = Path.GetFileNameWithoutExtension(note.FileName) + "-draft.md",
                DefaultExtension = "md"
            });
            if (target?.TryGetLocalPath() is { } path)
            {
                // A recovery export must never replace a saved note or another draft.
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(text);
                await writer.FlushAsync();
                ViewModel.StatusText = $"Exported draft to {path}";
            }
        }
        catch (Exception exception)
        {
            ReportPickerFailure("Export draft", "Could not export the draft. Choose a new filename", exception);
        }
    }

    private void ReloadConflictNote_OnClick(object? sender, RoutedEventArgs e)
        // The view model retains the draft until this deliberate reload action is invoked.
        => _ = HandleUiActionAsync("Reload note", () => ViewModel.ReloadConflictAsync());

    private void SaveMergedConflictDraft_OnClick(object? sender, RoutedEventArgs e)
        // The user can edit the preserved draft with the displayed disk text before this revalidated save.
        => _ = HandleUiActionAsync("Save merged draft", () => ViewModel.SaveConflictDraftAsync(ViewModel.PendingSaveConflict));

    private void OverwriteConflictNote_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Overwrite disk", OverwriteConflictNoteAsync);

    private async Task OverwriteConflictNoteAsync()
    {
        var conflict = ViewModel.PendingSaveConflict;
        if (conflict is null || !ViewModel.TryPrepareSaveConflictWrite())
        {
            return;
        }

        var path = Path.GetRelativePath(ViewModel.CurrentFolderPath, conflict.SourceFilePath);
        var dialog = conflict.Kind == NoteSaveConflictKind.ExternalDeletion
            ? new ConfirmDialog(
                "Recreate note",
                "Recreate this note?",
                $"Recreate “{path}” from your local draft? This will write the file back to disk.",
                "Recreate note")
            : new ConfirmDialog(
                "Overwrite external revision",
                "Overwrite the disk version?",
                $"Replace the current disk revision of “{path}” with your draft?\n\n"
                + "The disk revision will be replaced only if it has not changed again.",
                "Overwrite disk");
        if (await dialog.ShowDialog<bool>(this))
        {
            // Confirmation makes recreation after deletion and replacement after modification intentional.
            await ViewModel.SaveConflictDraftAsync(conflict);
        }
    }

    private void AcceptExternalDeletion_OnClick(object? sender, RoutedEventArgs e)
        => _ = HandleUiActionAsync("Accept deletion", AcceptExternalDeletionAsync);

    private async Task AcceptExternalDeletionAsync()
    {
        var conflict = ViewModel.PendingSaveConflict;
        if (conflict?.Kind != NoteSaveConflictKind.ExternalDeletion)
        {
            return;
        }

        var path = Path.GetRelativePath(ViewModel.CurrentFolderPath, conflict.SourceFilePath);
        var dialog = new ConfirmDialog(
            "Discard local draft",
            "Discard your local draft?",
            $"Accept the deletion of “{path}” and discard your unsaved draft? This cannot be undone.",
            "Accept deletion");
        if (await dialog.ShowDialog<bool>(this))
        {
            ViewModel.TryAcceptExternalDeletion(conflict);
        }
    }

    private async void Share_OnClick(object? sender, RoutedEventArgs e)
    {
        await HandleUiActionAsync("Open Share", ShowShareDialogAsync);
    }

    private async Task ShowShareDialogAsync()
    {
        if (ViewModel.IsSharePanelOpen || !ViewModel.CanPublishSelectedNote || _shutdownInProgress)
        {
            return;
        }

        ViewModel.IsSharePanelOpen = true;
        try
        {
            if (await ViewModel.CreatePublicationReviewAsync() is not { } review || _shutdownInProgress)
            {
                return;
            }

            var dialog = new ShareDialog(ViewModel, review);
            ViewModel.PropertyChanged += CloseWhenSharingStops;
            try
            {
                await dialog.ShowDialog(this);
            }
            finally
            {
                ViewModel.PropertyChanged -= CloseWhenSharingStops;
            }

            void CloseWhenSharingStops(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MainViewModel.IsSharingAvailable) && !ViewModel.IsSharingAvailable)
                {
                    dialog.Close();
                }
            }
        }
        finally
        {
            ViewModel.IsSharePanelOpen = false;
        }
    }

    private void Find_OnClick(object? sender, RoutedEventArgs e) => FocusSearch();

    private void SearchBox_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !ViewModel.IsSearchAvailable)
        {
            return;
        }

        ViewModel.SearchText = SearchBox.Text ?? string.Empty;
        ViewModel.SubmitSearch();
        e.Handled = true;
    }

    private void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void Exit_OnClick(object? sender, RoutedEventArgs e) => Close();

    private async void MainWindow_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsCommandShortcut(e.KeyModifiers))
        {
            return;
        }

        switch (e.Key)
        {
            case Key.F:
                FocusSearch();
                e.Handled = true;
                break;
            case Key.N:
                ViewModel.NewNoteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.O:
                e.Handled = true;
                await HandleUiActionAsync("Choose folder", OpenPickedFolderAsync);
                break;
        }
    }

    private static bool IsCommandShortcut(KeyModifiers modifiers)
    {
        // AltGr is reported as Ctrl+Alt on Windows.  Excluding Alt ensures
        // Polish characters such as AltGr+O (ó) are handled by the editor.
        return !modifiers.HasFlag(KeyModifiers.Alt)
               && (modifiers.HasFlag(KeyModifiers.Control)
                   || modifiers.HasFlag(KeyModifiers.Meta));
    }

    private async Task<string?> PickFolderAsync()
    {
        if (_storagePickerOpen)
        {
            return null;
        }

        _storagePickerOpen = true;
        try
        {
            var results = await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = "Open Markdown notes folder",
                    AllowMultiple = false
                });
            return results.FirstOrDefault()?.TryGetLocalPath();
        }
        finally
        {
            _storagePickerOpen = false;
        }
    }

    private async void MainWindow_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownCompleted)
        {
            return;
        }

        e.Cancel = true;
        if (_shutdownInProgress)
        {
            return;
        }

        _shutdownInProgress = true;
        var stoppingPlugins = false;
        IsEnabled = false;
        try
        {
            var imports = ViewModel.PauseAndWaitForPdfImportsAsync();
            if (!await ViewModel.TrySaveVaultDraftsAsync())
            {
                return;
            }

            ViewModel.CancelPendingPdfImports();
            try
            {
                await imports.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (TimeoutException)
            {
                ViewModel.StatusText = "Drafts saved. An attachment is still stopping. Check its drive or connection, then try closing again.";
                return;
            }

            stoppingPlugins = true;
            if (!await _pluginManager.TryStopForShutdownAsync(TimeSpan.FromSeconds(10)))
            {
                ViewModel.StatusText = "A plugin is still stopping. The window remains open. Try closing again shortly.";
                return;
            }

            if (!await ViewModel.TrySaveVaultDraftsAsync())
            {
                return;
            }

            _automationServer?.Dispose();
            _automationServer = null;
            ViewModel.Dispose();
            RememberNormalWindowSize();
            try
            {
                _windowSizeStore.Save(_lastNormalWindowSize);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _activityLog.TryWriteOperationFailure("Save main window size", exception);
            }

            _shutdownCompleted = true;
            Close();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ReportUnhandled("Close NoteManager", error);
        }
        finally
        {
            _shutdownInProgress = false;
            if (!_shutdownCompleted)
            {
                ViewModel.ResumePdfImports();
                IsEnabled = true;
                if (stoppingPlugins && ViewModel.IsFolderMode && _restartPlugins is not { IsCompleted: false })
                {
                    // Rebind after the old session drains, even when the final
                    // draft save vetoed closing after a successful plugin stop.
                    _restartPlugins = StartVaultPluginsAsync(ViewModel.CurrentFolderPath, ViewModel.VaultGeneration);
                }
            }
        }
    }

    private void StartAutomationServer()
    {
        if (_options.AutomationPipeName is null)
        {
            return;
        }

        _automationServer = new UiAutomationServer(
            _options.AutomationPipeName,
            (folder, cancellationToken) => RunOnUiThreadAsync(
                async () =>
                {
                    if (!await LoadFolderAsync(folder, cancellationToken: cancellationToken))
                    {
                        throw new InvalidOperationException(ViewModel.StatusText);
                    }
                },
                cancellationToken),
            (pdfPath, cancellationToken) => RunOnUiThreadAsync(
                async () =>
                {
                    var note = ViewModel.SelectedNote
                        ?? throw new InvalidOperationException(
                            "Select a Markdown note before importing a PDF.");
                    if (!await ViewModel.TryImportPdfFilesAsync(
                        note,
                        [pdfPath],
                        ViewModel.IsEditingMarkdown ? MarkdownEditor.CaretIndex : null))
                    {
                        throw new InvalidOperationException(ViewModel.StatusText);
                    }
                },
                cancellationToken),
            cancellationToken => RunOnUiThreadAsync(
                () =>
                {
                    if (!ViewModel.IsSharingAvailable)
                    {
                        throw new NotSupportedException("Sharing is unavailable for this folder.");
                    }
                    _ = HandleUiActionAsync("Open Share", ShowShareDialogAsync);
                    return Task.CompletedTask;
                },
                cancellationToken),
            showPlugins: cancellationToken => RunOnUiThreadAsync(
                () =>
                {
                    // The client drives the modal dialog after receiving the pipe response.
                    _ = HandleUiActionAsync("Open Plugins", ShowPluginsDialogAsync);
                    return Task.CompletedTask;
                },
                cancellationToken),
            showPdfPicker: cancellationToken => RunOnUiThreadAsync(
                () =>
                {
                    // This opens the File menu's picker. The client still chooses the documents.
                    _ = HandleUiActionAsync("Open PDF picker", ShowPdfDocumentPickerAsync);
                    return Task.CompletedTask;
                },
                cancellationToken));
        _automationServer.Start();
    }

    private static async Task RunOnUiThreadAsync(
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dispatched = await Dispatcher.UIThread.InvokeAsync(
            action,
            DispatcherPriority.Normal,
            cancellationToken);
        await dispatched;
    }

    private async Task<bool> SaveActiveNoteForPluginAsync(
        string vaultPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var save = await Dispatcher.UIThread.InvokeAsync(
            () => IsCurrentPluginVault(vaultPath)
                ? ViewModel.TrySaveSelectedNoteAsync(updateSearchIndex: true)
                : Task.FromResult(false),
            DispatcherPriority.Normal,
            cancellationToken);
        return await save;
    }

    private Task RefreshDocumentsForPluginAsync(
        string vaultPath,
        CancellationToken cancellationToken)
        => RunOnUiThreadAsync(
            () => !_shutdownInProgress && !_shutdownCompleted && IsCurrentPluginVault(vaultPath)
                // Never allow a plugin from an old vault to reload documents into the current vault.
                ? ViewModel.RefreshPluginDocumentsAsync(cancellationToken)
                : Task.CompletedTask,
            cancellationToken);

    private void ReportPluginStatus(string vaultPath, string message)
    {
        // Queue only the latest message for this run. An intervening editor action
        // or a switch away and back to the same folder supersedes the callback.
        var generation = _pluginManager.ActivationGeneration;
        var vaultGeneration = ViewModel.VaultGeneration;
        var statusVersion = ViewModel.StatusVersion;
        var sequence = Interlocked.Increment(ref _pluginStatusSequence);
        Dispatcher.UIThread.Post(
            () =>
            {
                if (generation == _pluginManager.ActivationGeneration
                    && ViewModel.IsCurrentVault(vaultPath, vaultGeneration)
                    && statusVersion == ViewModel.StatusVersion
                    && sequence == Interlocked.Read(ref _pluginStatusSequence))
                {
                    ViewModel.StatusText = message;
                }
            },
            DispatcherPriority.Normal);
    }

    private long _pluginStatusSequence;

    private void ReportPluginIndicatorStatus(string vaultPath, PluginIndicatorStatus status)
    {
        if (!status.PluginId.Equals("git-integration", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                // A queued indicator update must not overwrite the status of a newly opened vault.
                if (IsCurrentPluginVault(vaultPath))
                {
                    ViewModel.GitStatusText = status.Text;
                }
            },
            DispatcherPriority.Normal);
    }

    private void ReportPluginIndicatorVisibility(
        string vaultPath,
        string pluginId,
        bool isVisible)
    {
        if (!pluginId.Equals("git-integration", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                // Visibility is also scoped so an old scheduler cannot reveal Git state in a new vault.
                if (IsCurrentPluginVault(vaultPath))
                {
                    ViewModel.IsGitStatusVisible = isVisible;
                }
            },
            DispatcherPriority.Normal);
    }

    private bool IsCurrentPluginVault(string vaultPath)
        => !string.IsNullOrEmpty(vaultPath) && ViewModel.IsOpenVault(vaultPath);

}
