using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NoteManager.App.Services;

namespace NoteManager.Plugin.Infostacker;

// Keep retry keys and version tags outside the vault. The location, not the
// text of a particular revision, identifies the publication across edits.
internal sealed class InfostackerPublicationStore(Uri endpoint, string? directory)
{
    private readonly ConcurrentDictionary<string, PublicationState> _memory = new();
    private readonly ConcurrentDictionary<string, byte> _active = new();

    public static bool IsStrongTag(string? value)
        => EntityTagHeaderValue.TryParse(value, out var tag)
           && !tag.IsWeak && tag.Tag != "*" && tag.Tag.Length > 2;

    public string Location(string notePath)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri + "\0" + notePath)));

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
                handle = File.Open(Path.Combine(directory, location + ".lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            return new Lease(handle, () => _active.TryRemove(location, out _));
        }
        catch (IOException exception)
        {
            _active.TryRemove(location, out _);
            throw Busy(exception);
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
            handle?.Dispose();
            release();
        }
    }

    public PublicationState Read(string location, InfostackerNote note)
    {
        var saved = ReadLocal(location);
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

    private PublicationState ReadLocal(string location)
    {
        if (directory is null)
        {
            return _memory.GetValueOrDefault(location) ?? new();
        }

        try
        {
            using var stream = File.Open(Path.Combine(directory, location + ".json"),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var saved = JsonSerializer.Deserialize<PublicationState>(stream);
            if (saved is null || saved.Id == Guid.Empty
                || saved.ETag is not null && !IsStrongTag(saved.ETag)
                || saved.Key is not null && (saved.Key.Length != 32 || !saved.Key.All(char.IsAsciiHexDigit))
                || saved.Id is null && (saved.Key is null || saved.PendingHash is not { Length: 64 } || saved.ETag is not null)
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
        catch (JsonException exception)
        {
            throw new PublishingException(
                "The local Infostacker record is invalid. Restore it before sharing this note again.", exception);
        }
    }

    public void Save(string location, PublicationState? state)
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
            File.Delete(path);
            return;
        }

        var temporary = path + ".tmp";
        using (var stream = File.Open(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    // Earlier NoteManager versions left an empty file for ambiguous unkeyed
    // uploads. Such a request cannot be safely replayed on the new endpoint.
    public bool HasLegacyAttempt(string payloadHash)
        => directory is not null && File.Exists(Path.Combine(directory, payloadHash));
}
