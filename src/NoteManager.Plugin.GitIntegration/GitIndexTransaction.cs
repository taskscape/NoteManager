using System.Security.Cryptography;
using System.Text.Json;

namespace NoteManager.Plugin.GitIntegration;

internal sealed class GitIndexTransaction : IDisposable
{
    private readonly string _indexPath;
    private readonly string _lockPath;
    private readonly FileStream _checkoutLock;
    private static readonly byte[] Owner = "NoteManager checkout lock v1\n"u8.ToArray();
    private readonly string _installPath;

    // The index, the worktree and HEAD are separate writes. A restart needs enough
    // evidence to distinguish a completed checkout from a user's later staging.
    internal sealed record Pending(
        string Branch, string Base, string? Target, string Upstream,
        Dictionary<string, DateTimeOffset> EditTimes, string? IndexName,
        string? OriginalHash, string? PreparedHash, bool IsIntegration,
        string[] Resolutions)
    {
        public string? BeforeTree { get; init; }
        public Pending? PreviousIntegration { get; init; }
    }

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
        Dictionary<string, DateTimeOffset> times, bool integration, string[] resolutions, string beforeTree)
    {
        if (HashFile(_indexPath) != _originalHash)
        {
            throw new IOException("The live Git index changed during preparation.");
        }

        var record = new Pending(branch, baseline, target, upstream, times, Path.GetFileName(TemporaryIndexPath),
            _originalHash, null, integration, resolutions)
        {
            BeforeTree = beforeTree,
            // A rejected merge must retain the edit times of a preceding local commit.
            PreviousIntegration = integration ? ReadPending() : null
        };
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

    internal bool CanVerifyRejection(Pending pending, string branch, string head)
        => pending.Branch == branch && pending.Base == head && pending.PreparedHash is null
            && pending.BeforeTree is not null && pending.IndexName is not null
            && HashFile(_indexPath) == pending.OriginalHash;

    internal string PreparedPath(Pending pending)
        => Path.Combine(Path.GetDirectoryName(_indexPath)!, pending.IndexName!);

    internal Pending? RetireRejected(Pending pending)
    {
        // The caller has proved that the branch, live index and worktree still
        // match the recorded pre-operation state under the checkout lock.
        var prior = pending.PreviousIntegration;
        if (prior is null)
        {
            File.Delete(JournalPath);
        }
        else
        {
            if (prior.Branch != pending.Branch || prior.Target != pending.Base || prior.IndexName is not null
                || prior.Upstream != pending.Upstream || prior.IsIntegration || prior.EditTimes is null)
            {
                throw new IOException($"Invalid preceding transaction in '{JournalPath}'.");
            }
            SavePending(prior);
        }
        TryDelete(PreparedPath(pending));
        return prior;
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
        _installPath = TemporaryIndexPath + ".install";

        // Git checkout and other writers must claim the live index lock. Our Git commands
        // use the private index while we own that same lock, including the final mutation.
        _checkoutLock = new FileStream(_lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            // Keep the ownership marker intact through publication. An empty
            // or ordinary Git lock is never evidence of a dead NoteManager.
            _checkoutLock.Write(Owner);
            _checkoutLock.Flush(flushToDisk: true);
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

    internal static bool TryRecoverOwnedLock(string gitDirectory)
    {
        var path = Path.Combine(gitDirectory, "index.lock");
        try
        {
            // The vault synchronization lock excludes another NoteManager cycle.
            // Delete only a complete marker and only while holding its handle.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            if (stream.Length != Owner.Length)
            {
                return false;
            }
            var marker = new byte[Owner.Length];
            stream.ReadExactly(marker);
            if (!marker.AsSpan().SequenceEqual(Owner))
            {
                return false;
            }
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public string TemporaryIndexPath { get; }

    public void RetainTemporaryIndex() => _retainTemporaryIndex = true;

    private void Publish(string prepared)
    {
        try
        {
            using (var updatedIndex = File.OpenRead(prepared))
            using (var destination = new FileStream(_installPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                updatedIndex.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }
            // Publish the prepared bytes atomically while the Git lock is still held.
            File.Move(_installPath, _indexPath, overwrite: true);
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
        TryDelete(_lockPath);
        TryDelete(_installPath);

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
