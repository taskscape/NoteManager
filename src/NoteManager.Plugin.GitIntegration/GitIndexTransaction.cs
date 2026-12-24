using System.Security.Cryptography;
using System.Text.Json;

namespace NoteManager.Plugin.GitIntegration;

internal sealed class GitIndexTransaction : IDisposable
{
    private readonly string _indexPath;
    private readonly string _lockPath;
    private readonly FileStream _checkoutLock;
    private bool _published;

    // The index, the worktree and HEAD are separate writes. A restart needs enough
    // evidence to distinguish a completed checkout from a user's later staging.
    internal sealed record Pending(
        string Branch, string Base, string? Target, string Upstream,
        Dictionary<string, DateTimeOffset> EditTimes, string? IndexName,
        string? OriginalHash, string? PreparedHash, bool IsIntegration,
        string[] Resolutions);

    private string JournalPath => Path.Combine(Path.GetDirectoryName(_indexPath)!, "notemanager-sync.json");

    internal static bool HasPending(string journal)
    {
        try
        {
            // Access errors must never be treated as an absent recovery record.
            _ = File.GetAttributes(journal);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    internal Pending? ReadPending()
    {
        try
        {
            using var stream = File.OpenRead(JournalPath);
            var pending = JsonSerializer.Deserialize<Pending>(stream);
            if (pending is null || pending.EditTimes is null || pending.Resolutions is null
                || string.IsNullOrEmpty(pending.Base) || string.IsNullOrEmpty(pending.Upstream)
                || pending.IndexName is null && (pending.IsIntegration || pending.Target is null || pending.EditTimes.Count == 0)
                || !GitConflictResolver.IsObjectId(pending.Base)
                || !GitConflictResolver.IsObjectId(pending.Upstream)
                || pending.Target is not null && !GitConflictResolver.IsObjectId(pending.Target)
                || pending.IndexName is { } name && (!name.StartsWith("notemanager-checkout-", StringComparison.Ordinal)
                    || !name.EndsWith(".index", StringComparison.Ordinal) || name != Path.GetFileName(name)))
            {
                throw new IOException($"Invalid Git recovery record '{JournalPath}'.");
            }

            return pending;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (JsonException exception)
        {
            throw new IOException($"Cannot read Git recovery record '{JournalPath}'.", exception);
        }
    }

    private void SavePending(Pending pending)
    {
        var temporary = JournalPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, pending);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, JournalPath, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static string? HashFile(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(input));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal Pending Begin(string branch, string baseline, string? target, string upstream,
        Dictionary<string, DateTimeOffset> times, bool integration, string[] resolutions)
    {
        if (HashFile(_indexPath) != _originalHash)
        {
            throw new IOException("The live Git index changed during preparation.");
        }

        var record = new Pending(branch, baseline, target, upstream, times, Path.GetFileName(TemporaryIndexPath),
            _originalHash, null, integration, resolutions);
        SavePending(record);
        RetainTemporaryIndex();
        return record;
    }

    internal void Complete(Pending pending, string target)
    {
        var hash = HashFile(TemporaryIndexPath) ?? throw new IOException("The prepared Git index is missing.");
        pending = pending with { Target = target, PreparedHash = hash };
        SavePending(pending);
        Install(pending, TemporaryIndexPath);
        _retainTemporaryIndex = false;
    }

    internal Pending? Recover(Pending pending, string branch, string head)
    {
        if (pending.Branch != branch || pending.Target != head)
        {
            throw new IOException($"The checked-out branch or revision changed. Review '{JournalPath}' before syncing.");
        }

        if (pending.IndexName is null)
        {
            return pending;
        }

        var prepared = Path.Combine(Path.GetDirectoryName(_indexPath)!, pending.IndexName);
        if (pending.PreparedHash is null || HashFile(prepared) != pending.PreparedHash)
        {
            throw new IOException($"The Git operation was interrupted. Inspect '{prepared}' and '{JournalPath}'.");
        }

        Install(pending, prepared);
        TryDelete(prepared);
        return ReadPending();
    }

    private void Install(Pending pending, string prepared)
    {
        var liveHash = HashFile(_indexPath);
        if (liveHash != pending.PreparedHash)
        {
            if (liveHash != pending.OriginalHash)
            {
                throw new IOException($"The live Git index changed. Preserve it and review '{prepared}' and '{JournalPath}'.");
            }

            Publish(prepared);
        }

        if (HashFile(_indexPath) != pending.PreparedHash)
        {
            throw new IOException($"Could not verify the installed Git index. Review '{prepared}'.");
        }

        if (pending.IsIntegration || pending.Target == pending.Upstream || pending.EditTimes.Count == 0)
        {
            File.Delete(JournalPath);
        }
        else
        {
            SavePending(pending with { IndexName = null, OriginalHash = null, PreparedHash = null });
        }
    }

    private readonly string? _originalHash;
    private bool _retainTemporaryIndex;

    public GitIndexTransaction(string gitDirectory)
    {
        gitDirectory = Path.GetFullPath(gitDirectory);
        _indexPath = Path.Combine(gitDirectory, "index");
        _lockPath = _indexPath + ".lock";
        TemporaryIndexPath = Path.Combine(gitDirectory, $"notemanager-checkout-{Guid.NewGuid():N}.index");

        // Git checkout and other writers must claim the live index lock. Our Git commands
        // use the private index while we own that same lock, including the final mutation.
        _checkoutLock = new FileStream(_lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            if (File.Exists(_indexPath))
            {
                File.Copy(_indexPath, TemporaryIndexPath);
                _originalHash = HashFile(TemporaryIndexPath);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string TemporaryIndexPath { get; }

    public void RetainTemporaryIndex() => _retainTemporaryIndex = true;

    private void Publish(string prepared)
    {
        try
        {
            using (var updatedIndex = File.OpenRead(prepared))
            {
                updatedIndex.CopyTo(_checkoutLock);
            }

            _checkoutLock.Flush(flushToDisk: true);
            _checkoutLock.Dispose();
            File.Move(_lockPath, _indexPath, overwrite: true);
            _published = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RetainTemporaryIndex();
            throw new IOException($"Git updated the checkout, but could not publish the prepared index. "
                                  + $"The recovery index is '{prepared}': {exception.Message}", exception);
        }
    }

    public void Dispose()
    {
        _checkoutLock.Dispose();
        if (!_published)
        {
            TryDelete(_lockPath);
        }

        if (!_retainTemporaryIndex)
        {
            TryDelete(TemporaryIndexPath);
            TryDelete(TemporaryIndexPath + ".lock");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cleanup preserves the original operation outcome.
        }
    }
}
