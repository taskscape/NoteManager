namespace NoteManager.Plugin.GitIntegration;

public sealed class GitSynchronizationLog(string configurationDirectory)
{
    public const int RetentionMonths = 12;
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private readonly string _logDirectory = Path.Combine(configurationDirectory, "logs");

    public async Task WriteAsync(
        string message,
        CancellationToken cancellationToken = default)
    {
        await WriteLock.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_logDirectory);
            DeleteExpiredLogs();
            var path = Path.Combine(
                _logDirectory,
                $"GitSync-{DateTime.Today:yyyy-MM-dd}.log");
            var line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
            await File.AppendAllTextAsync(path, line, cancellationToken);
        }
        finally
        {
            WriteLock.Release();
        }
    }

    internal async Task TryWriteAsync(string message, CancellationToken cancellationToken)
    {
        try
        {
            await WriteAsync(message, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // An unavailable diagnostic log must not interrupt repository synchronization.
        }
    }

    private void DeleteExpiredLogs()
    {
        var threshold = DateTime.Today.AddMonths(-RetentionMonths);
        foreach (var path in Directory.EnumerateFiles(_logDirectory, "GitSync-*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length == "GitSync-yyyy-MM-dd".Length
                && DateTime.TryParseExact(
                    name["GitSync-".Length..],
                    "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var date)
                && date < threshold)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Leave a locked log for the next retention pass and still write the current log.
                }
            }
        }
    }
}
