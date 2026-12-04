namespace NoteManager.Plugin.GitIntegration;

internal sealed class GitIndexTransaction : IDisposable
{
    private readonly string _indexPath;
    private readonly string _lockPath;
    private readonly FileStream _checkoutLock;
    private bool _published;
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

    public void Publish()
    {
        try
        {
            using (var updatedIndex = File.OpenRead(TemporaryIndexPath))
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
                                  + $"The recovery index is '{TemporaryIndexPath}': {exception.Message}", exception);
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
