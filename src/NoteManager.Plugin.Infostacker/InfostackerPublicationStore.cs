using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NoteManager.App.Services;
using NoteManager.Plugins;

namespace NoteManager.Plugin.Infostacker;

// A path locates the record. A verified save or a marker establishes continuity
// before the client can reuse a previous publication's conditional update.
internal sealed class InfostackerPublicationStore(Uri endpoint, string? directory)
{
    private readonly ConcurrentDictionary<string, PublicationState> _memory = new();
    private readonly ConcurrentDictionary<string, byte> _active = new();

    public static bool IsStrongTag(string? value)
        => EntityTagHeaderValue.TryParse(value, out var tag)
           && !tag.IsWeak && tag.Tag != "*" && tag.Tag.Length > 2;

    public string Location(string notePath)
    {
        try
        {
            return FileRetry.Run(() => ResolveLocation(notePath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Guessing a spelling here could create a second untracked publication.
            throw new PublishingException("Cannot verify the note path. Reopen Share after access is restored.", error);
        }
    }

    private string ResolveLocation(string notePath)
    {
        var path = Path.GetFullPath(notePath);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            // Recover the actual spelling without collapsing distinct case-sensitive entries.
            var folder = Path.GetDirectoryName(path)!;
            var name = Path.GetFileName(path);
            if (File.Exists(path))
            {
                var spelling = Directory.EnumerateFiles(folder)
                    .FirstOrDefault(candidate => Path.GetFileName(candidate).Equals(name, StringComparison.OrdinalIgnoreCase)
                        && FileSystemPathIdentity.AreSameFilePath(path, candidate));
                path = spelling ?? path;
            }
        }

        return RequestedLocation(path);
    }

    // A case-only move still has the old spelling until the file is renamed.
    internal string RequestedLocation(string path)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri + "\0" + Path.GetFullPath(path))));
    }

    public IDisposable Acquire(string location)
    {
        if (!_active.TryAdd(location, 0))
        {
            throw Busy();
        }

        try
        {
            FileStream? handle = null;
            if (directory is not null)
            {
                Directory.CreateDirectory(directory);
                try
                {
                    handle = File.Open(Path.Combine(directory, location + ".lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException exception) when (PluginFileLock.IsSharingContention(exception))
                {
                    throw Busy(exception);
                }
            }
            return new Lease(handle, () => _active.TryRemove(location, out _));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _active.TryRemove(location, out _);
            throw new PublishingException($"Cannot access the local publication record in '{directory}'. {exception.Message}", exception);
        }
        catch
        {
            _active.TryRemove(location, out _);
            throw;
        }
    }

    private static PublishingException Busy(Exception? cause = null)
        => new("Cannot lock the publication record. Check for another upload and try again.", cause);

    private sealed class Lease(FileStream? handle, Action release) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                handle?.Dispose();
            }
            finally
            {
                release();
            }
        }
    }

    public PublicationState Read(string location, InfostackerNote note)
    {
        var saved = ReadLocal(location);
        if (saved.Removed)
        {
            if (note.PublishedId == saved.Id && saved.Id is not null
                || note.PendingKey is not null && note.PendingKey.Equals(saved.Key, StringComparison.OrdinalIgnoreCase))
            {
                throw new PublishingException(
                    "This publication was removed. Remove its old marker and reopen Share to create a new link.")
                    { PublicationRemoved = true };
            }

            return note.PublishedId is { } replacement ? new(Id: replacement) : new();
        }
        if (note.PublishedId is { } id && saved.Id is null)
        {
            // A synced device may have finished our pending publication.
            return new(Id: id);
        }
        if ((note.PublishedId is not null && saved.Id != note.PublishedId)
            || (note.PendingKey is not null && (saved.Id is not null || saved.Key is not null) && saved.Key != note.PendingKey))
        {
            throw new PublishingException(
                "The Infostacker marker conflicts with the local link. Check the synced note before sharing.");
        }
        return saved.Key is null && note.PendingKey is not null ? new(Key: note.PendingKey) : saved;
    }

    internal PublicationState ReadLocal(string location)
    {
        if (directory is null)
        {
            return _memory.GetValueOrDefault(location) ?? new();
        }

        try
        {
            using var stream = FileRetry.Run(() => File.Open(Path.Combine(directory, location + ".json"),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
            var saved = JsonSerializer.Deserialize<PublicationState>(stream);
            if (saved is null || saved.Id == Guid.Empty
                || saved.Original is { } original && (saved.PendingHash is null || original.Markdown is null
                    || original.Fingerprint is not { Length: 64 } || original.Attachments is null
                    || original.Attachments.Any(file => file is null || string.IsNullOrWhiteSpace(file.RelativePath)
                        || string.IsNullOrWhiteSpace(file.UploadName) || file.ContentHash is not { Length: 64 }))
                || saved.ETag is not null && !IsStrongTag(saved.ETag)
                || saved.Key is not null && (saved.Key.Length != 32 || !saved.Key.All(char.IsAsciiHexDigit))
                || !saved.Removed && saved.Id is null && (saved.Key is null || saved.PendingHash is not { Length: 64 } || saved.ETag is not null)
                || saved.Removed && saved.Id is null && saved.Key is null
                || saved.Id is not null && saved.PendingHash is not null)
            {
                throw new JsonException();
            }
            return saved;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new PublishingException("Cannot read the local publication record. Try again.", error);
        }
        catch (JsonException exception)
        {
            throw new PublishingException(
                "The local Infostacker record is invalid. Restore it before sharing this note again.", exception);
        }
    }

    public void Save(string location, PublicationState? state, bool overwrite = true)
    {
        if (directory is null)
        {
            if (state is null)
            {
                _memory.TryRemove(location, out _);
            }
            else
            {
                _memory[location] = state;
            }
            return;
        }

        var path = Path.Combine(directory, location + ".json");
        if (state is null)
        {
            FileRetry.Run(() => File.Delete(path));
            return;
        }

        // The server may already have accepted the upload. Retry only the
        // receipt rename, and clean up its private temporary file on failure.
        DurableFile.WriteText(path, JsonSerializer.Serialize(state), overwrite);
    }

    internal void TryRemoveAfterMove(string location)
    {
        try
        {
            Save(location, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // If cleanup is blocked, the original identity check still
            // prevents another file from inheriting this receipt.
        }
    }

    // Earlier NoteManager versions left an empty file for ambiguous unkeyed
    // uploads. Such a request cannot be safely replayed on the new endpoint.
    public bool HasLegacyAttempt(string payloadHash)
        => directory is not null && File.Exists(Path.Combine(directory, payloadHash));
}
