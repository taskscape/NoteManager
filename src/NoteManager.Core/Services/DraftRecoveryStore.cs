using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NoteManager.Plugins;

namespace NoteManager.App.Services;

internal sealed class DraftRecoveryStore : IDisposable
{
    private const int MaximumCheckpointBytes = 128 * 1024 * 1024;
    private readonly int _maximumBytes;
    internal string? ReadWarning { get; private set; }
    private readonly Lock _writeLock = new();
    // The writer knows the exact bytes it published even when a later exclusive
    // reader prevents reopening the JSON during a successful note save.
    private readonly Dictionary<string, byte[]> _published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _pendingResolution = new(StringComparer.Ordinal);
    internal bool HasPendingResolution
    {
        get { lock (_writeLock) return _pendingResolution.Count > 0; }
    }
    private readonly string _root;
    private readonly string _session = Guid.NewGuid().ToString("N");
    private FileStream? _ownerLock;
    private bool _disposed;

    internal DraftRecoveryStore(string? root = null, int maximumBytes = MaximumCheckpointBytes)
    {
        _maximumBytes = maximumBytes;
        _root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NoteManager", "Drafts");
    }

    internal IReadOnlyList<StoredDraft> ReadVault(string vaultPath)
    {
        ReadWarning = null;
        var folder = GetVaultFolder(vaultPath);
        string[] paths;
        try
        {
            // Directory.Exists hides access errors. A failed enumeration
            // needs the same recovery action as a locked checkpoint.
            paths = FileRetry.Run(() => Directory.GetFiles(folder, "*.json"));
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReadWarning = $"Could not read the draft folder '{folder}'. {error.Message}";
            return [];
        }

        var drafts = new List<StoredDraft>();
        foreach (var path in paths)
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            var separator = fileName.LastIndexOf('-');
            var session = fileName[(separator + 1)..];
            if (separator <= 0 || !Guid.TryParseExact(session, "N", out _) || session == _session
                || IsSessionActive(session))
            {
                continue;
            }

            try
            {
                using var input = FileRetry.Run(() => VaultRegularFile.OpenRead(path, share: FileShare.Read | FileShare.Delete));
                if (input.Length > _maximumBytes)
                {
                    ReadWarning = $"An oversized draft needs manual recovery at '{path}'.";
                    continue;
                }

                var hash = SHA256.HashData(input);
                input.Position = 0;
                if (File.Exists(Marker(path, hash, "resolved")))
                {
                    input.Dispose();
                    CleanupResolved(path, hash);
                    continue;
                }

                var draft = JsonSerializer.Deserialize<RecoveryDraft>(input);
                if (draft is null || draft.Markdown is null || draft.Baseline is null || draft.BaselineHash?.Length != 32
                    || string.IsNullOrWhiteSpace(draft.VaultPath) || string.IsNullOrWhiteSpace(draft.NotePath)
                    || !FileSystemPathIdentity.AreSameDirectoryPath(draft.VaultPath, vaultPath)
                    || !Path.GetExtension(draft.NotePath).Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    ReadWarning = $"An invalid draft needs manual recovery at '{path}'.";
                    continue;
                }

                var relative = Path.GetRelativePath(draft.VaultPath, draft.NotePath);
                if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal)
                    || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                // Match a case-only rename to the actual directory entry without
                // merging distinct case-sensitive names or changing the checkpoint key.
                var notePath = Path.GetFullPath(relative, vaultPath);
                if (File.Exists(notePath) && VaultFilePath.IsUnlinkedDescendant(vaultPath, notePath))
                {
                    var folderPath = Path.GetDirectoryName(notePath)!;
                    notePath = Directory.EnumerateFiles(folderPath)
                        .FirstOrDefault(candidate => FileSystemPathIdentity.AreSameFilePath(candidate, notePath))
                        ?? notePath;
                }
                drafts.Add(new StoredDraft(path, hash,
                    draft with { VaultPath = vaultPath, NotePath = notePath })
                {
                    ReviewOnly = File.Exists(Marker(path, hash, "review"))
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or NotSupportedException)
            {
                ReadWarning = $"Could not read the draft at '{path}'. {exception.Message}";
            }
        }

        var ordered = drafts.OrderByDescending(item => item.Draft.UpdatedAt).ToArray();
        var firstByPath = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < ordered.Length; index++)
        {
            var draft = ordered[index];
            if (draft.ReviewOnly || firstByPath.Add(draft.Draft.NotePath))
            {
                continue;
            }

            // An older session remains available for review after the newest draft is saved.
            // Bind the marker to the bytes so a later revision at the same path can recover.
            try
            {
                WriteMarker(Marker(draft.Path, draft.Hash, "review"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ReadWarning = $"Could not record the competing draft at '{draft.Path}'. {exception.Message}";
            }
            ordered[index] = draft with { ReviewOnly = true };
        }

        return ordered;
    }

    internal void Write(RecoveryDraft draft, CancellationToken cancellationToken)
    {
        lock (_writeLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            CheckTextBudget(draft, cancellationToken);
            Directory.CreateDirectory(_root);
            _ownerLock ??= new FileStream(GetOwnerPath(_session), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var destination = GetSessionPath(draft.VaultPath, draft.NotePath);
            var folder = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(folder);
            var stagedPath = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.WriteThrough
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                options.Access = FileAccess.ReadWrite;
                byte[] hash;
                using (var stream = new FileStream(stagedPath, options))
                {
                    // Bound the encoded JSON, including escaping, before replacing the known-good copy.
                    using var writer = new Utf8JsonWriter(stream);
                    JsonSerializer.Serialize(writer, draft);
                    writer.Flush();
                    if (stream.Length > _maximumBytes)
                    {
                        throw new DraftTooLargeException();
                    }
                    stream.Flush(flushToDisk: true);
                    stream.Position = 0;
                    hash = SHA256.HashData(stream);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(stagedPath, destination, overwrite: true);
                _published[destination] = hash;
            }
            finally
            {
                try
                {
                    File.Delete(stagedPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Keep the original write outcome when a temporary file remains recoverable.
                }
            }
        }
    }

    private void CheckTextBudget(RecoveryDraft draft, CancellationToken token)
    {
        // Preflight large strings in small pieces. A single JSON string can expand
        // sixfold and otherwise force the serializer to allocate a huge buffer.
        long bytes = 0;
        foreach (var text in new[] { draft.Markdown, draft.Baseline })
        {
            for (var start = 0; start < text.Length;)
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(8192, text.Length - start);
                if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
                {
                    length--;
                }

                bytes += JsonEncodedText.Encode(text.AsSpan(start, length)).EncodedUtf8Bytes.Length;
                if (bytes > _maximumBytes)
                {
                    throw new DraftTooLargeException();
                }
                start += length;
            }
        }
    }

    internal void Discard(string vaultPath, string notePath, StoredDraft? loaded)
    {
        lock (_writeLock)
        {
            var own = GetSessionPath(vaultPath, notePath);
            if (_published.Remove(own, out var hash))
            {
                _pendingResolution[own] = hash;
            }
            if (loaded is not null)
            {
                _pendingResolution[loaded.Path] = loaded.Hash;
            }
            RetryResolutions();
        }
    }

    internal void RetryResolutions()
    {
        lock (_writeLock)
        {
            Exception? failure = null;
            foreach (var (path, hash) in _pendingResolution.ToArray())
            {
                try
                {
                    FileRetry.Run(() => Resolve(path, hash));
                    _pendingResolution.Remove(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A blocked marker must not prevent resolving another session's copy.
                    failure ??= error;
                }
            }

            if (failure is not null)
            {
                throw new IOException("Could not record draft cleanup. " + failure.Message, failure);
            }
        }
    }

    private static string Marker(string path, byte[] hash, string kind)
        => $"{path}.{Convert.ToHexString(hash)}.{kind}";

    private static void WriteMarker(string marker)
    {
        using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        stream.Flush(flushToDisk: true);
    }

    internal static void Resolve(string path, byte[] hash)
    {
        // A locked JSON file can outlive a successful save. Record the decision
        // first so reopening cannot silently revive that exact checkpoint.
        WriteMarker(Marker(path, hash, "resolved"));
        CleanupResolved(path, hash);
    }

    private static void CleanupResolved(string path, byte[] hash)
    {
        try
        {
            AtomicNoteFile.DeleteIfUnchanged(path, hash, File.Delete);
            File.Delete(Marker(path, hash, "review"));
            File.Delete(Marker(path, hash, "resolved"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Retry on the next read. A changed checkpoint has a different hash.
        }
    }

    private string GetSessionPath(string vaultPath, string notePath)
        => Path.Combine(GetVaultFolder(vaultPath), $"{HashPath(notePath)}-{_session}.json");

    private string GetOwnerPath(string session) => Path.Combine(_root, $"{session}.owner");

    private bool IsSessionActive(string session)
    {
        try
        {
            using var owner = new FileStream(GetOwnerPath(session), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A live writer holds the owner file exclusively. Treat unclear owner state conservatively.
            return true;
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            _disposed = true;
            if (_pendingResolution.Count > 0)
            {
                try
                {
                    RetryResolutions();
                }
                catch (IOException)
                {
                    // Leave unresolved copies available for manual recovery.
                }
            }
            if (_ownerLock is null)
            {
                return;
            }

            _ownerLock.Dispose();
            _ownerLock = null;
            try
            {
                File.Delete(GetOwnerPath(_session));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A released owner marker still allows the checkpoint to be recovered.
            }
        }
    }

    private string GetVaultFolder(string vaultPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(vaultPath));
        return Path.Combine(_root, HashPath(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? normalized.ToUpperInvariant()
            : normalized));
    }

    private static string HashPath(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));

    internal sealed record StoredDraft(string Path, byte[] Hash, RecoveryDraft Draft)
    {
        internal bool ReviewOnly { get; init; }
    }

    internal sealed class DraftTooLargeException()
        : IOException("This draft exceeds the recovery size limit. Export the text to keep a separate copy.");

    internal sealed record RecoveryDraft(string VaultPath, string NotePath, string Markdown, string Baseline,
        byte[] BaselineHash, int CodePage, bool HasPreamble, DateTimeOffset UpdatedAt)
    {
        internal static RecoveryDraft Capture(string vaultPath, string notePath, string markdown, MarkdownFileRevision baseline)
            => new(vaultPath, notePath, markdown, baseline.Content, baseline.Hash, baseline.Encoding.CodePage,
                !baseline.Encoding.Preamble.IsEmpty, DateTimeOffset.UtcNow);

        internal MarkdownFileRevision GetBaseline()
        {
            Encoding encoding = CodePage switch
            {
                65001 when HasPreamble => new UTF8Encoding(true, true),
                1200 => new UnicodeEncoding(false, true, true),
                1201 => new UnicodeEncoding(true, true, true),
                12000 => new UTF32Encoding(false, true, true),
                12001 => new UTF32Encoding(true, true, true),
                _ => MarkdownFileRevision.Utf8
            };
            return new MarkdownFileRevision(Baseline, encoding, BaselineHash);
        }
    }
}
