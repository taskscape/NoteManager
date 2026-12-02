namespace NoteManager.App.Services;

/// <summary>
/// Resolves path identity using the filesystem's directory-specific case rules.
/// </summary>
public static class FileSystemPathIdentity
{
    internal static bool AreSameDirectoryPath(string firstPath, string secondPath)
        => AreSameEntry(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(firstPath)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(secondPath)),
            Directory.Exists);

    internal static bool AreSameFilePath(string firstPath, string secondPath)
        => AreSameEntry(firstPath, secondPath, File.Exists);

    private static bool AreSameEntry(string firstPath, string secondPath, Func<string, bool> exists)
    {
        if (string.Equals(firstPath, secondPath, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.Equals(firstPath, secondPath, StringComparison.OrdinalIgnoreCase)
            || !exists(firstPath)
            || !exists(secondPath))
        {
            return false;
        }

        try
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            while (!string.Equals(firstPath, secondPath, StringComparison.Ordinal))
            {
                var firstParent = Path.GetDirectoryName(firstPath);
                var secondParent = Path.GetDirectoryName(secondPath);
                if (firstParent is null || secondParent is null)
                {
                    // Windows drive letters and UNC roots permit alternate casing.
                    return OperatingSystem.IsWindows() && firstParent is null && secondParent is null;
                }

                var name = Path.GetFileName(firstPath);
                var alternateName = Path.GetFileName(secondPath);
                if (!name.Equals(alternateName, StringComparison.Ordinal))
                {
                    // A case-sensitive ancestor can have two real entries even when the
                    // leaf directory itself uses case-insensitive naming.
                    var variants = Directory.EnumerateFileSystemEntries(firstParent, "*", options)
                        .Count(entry => name.Equals(Path.GetFileName(entry), StringComparison.OrdinalIgnoreCase));
                    if (variants != 1)
                    {
                        return false;
                    }
                }

                firstPath = firstParent;
                secondPath = secondParent;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Uses a short-lived probe because case rules can vary between filesystems
    /// and between directories on the same filesystem.
    /// </summary>
    public static StringComparer GetComparer(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        var rootPath = Path.GetFullPath(folderPath);
        var probeName = $".notemanager-case-probe-{Guid.NewGuid():N}.tmp";
        var probePath = Path.Combine(rootPath, probeName);
        try
        {
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            var alternateCasePath = Path.Combine(rootPath, probeName.ToUpperInvariant());
            // A differently cased spelling resolving to this probe proves the directory ignores case.
            return File.Exists(alternateCasePath)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            // Prefer the non-merging fallback when probing is unavailable so distinct paths are never collapsed by guesswork.
            return StringComparer.Ordinal;
        }
        finally
        {
            try
            {
                File.Delete(probePath);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
            {
                // The probe is best-effort cleanup; a later index run can safely continue if it cannot be removed now.
            }
        }
    }

    /// <summary>
    /// Applies the supplied volume-aware comparer to prefix checks as well as maps and sets.
    /// </summary>
    public static bool StartsWith(string path, string prefix, StringComparer comparer)
        => path.StartsWith(
            prefix,
            comparer.Equals(StringComparer.OrdinalIgnoreCase)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
}
