using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NoteManager.App.Services;

internal sealed class DraftRecoveryStore : IDisposable
{
    private const int MaximumCheckpointBytes = 128 * 1024 * 1024;
    private readonly Lock _writeLock = new();
    private readonly string _root;
    private readonly string _session = Guid.NewGuid().ToString("N");
    private FileStream? _ownerLock;
    private bool _disposed;

    internal DraftRecoveryStore(string? root = null)
    {
        _root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NoteManager", "Drafts");
    }

    internal IReadOnlyList<StoredDraft> ReadVault(string vaultPath)
    {
        var folder = GetVaultFolder(vaultPath);
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var drafts = new List<StoredDraft>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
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
                using var input = VaultRegularFile.OpenRead(path, share: FileShare.Read | FileShare.Delete);
                if (input.Length > MaximumCheckpointBytes)
                {
                    continue;
                }

                var draft = JsonSerializer.Deserialize<RecoveryDraft>(input);
                if (draft is null || draft.Markdown is null || draft.Baseline is null || draft.BaselineHash?.Length != 32
                    || string.IsNullOrWhiteSpace(draft.VaultPath) || string.IsNullOrWhiteSpace(draft.NotePath)
                    || !FileSystemPathIdentity.AreSameDirectoryPath(draft.VaultPath, vaultPath)
                    || !Path.GetExtension(draft.NotePath).Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(draft.VaultPath, draft.NotePath);
                if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal)
                    || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                input.Position = 0;
                drafts.Add(new StoredDraft(path, SHA256.HashData(input),
                    draft with { VaultPath = vaultPath, NotePath = Path.GetFullPath(relative, vaultPath) }));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or NotSupportedException)
            {
                // A damaged checkpoint must not prevent opening other notes or checking other drafts.
            }
        }

        return drafts.OrderByDescending(item => item.Draft.UpdatedAt).ToArray();
    }

    internal void Write(RecoveryDraft draft, CancellationToken cancellationToken)
    {
        lock (_writeLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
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

                using (var stream = new FileStream(stagedPath, options))
                {
                    JsonSerializer.Serialize(stream, draft);
                    stream.Flush(flushToDisk: true);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(stagedPath, destination, overwrite: true);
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

    internal void Discard(string vaultPath, string notePath, StoredDraft? loaded)
    {
        lock (_writeLock)
        {
            var own = GetSessionPath(vaultPath, notePath);
            if (File.Exists(own))
            {
                File.Delete(own);
            }
            if (loaded is not null && File.Exists(loaded.Path))
            {
                // Another open instance may have checkpointed more edits after we read its draft.
                // Only discard the exact checkpoint that was reviewed in this instance.
                AtomicNoteFile.DeleteIfUnchanged(loaded.Path, loaded.Hash, File.Delete);
            }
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

    internal sealed record StoredDraft(string Path, byte[] Hash, RecoveryDraft Draft);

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
