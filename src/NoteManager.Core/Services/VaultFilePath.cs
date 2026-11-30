namespace NoteManager.App.Services;

internal static class VaultFilePath
{
    // The selected root is the boundary. Linked entries below it are excluded even
    // when the link currently points back into the same vault.
    public static bool IsUnlinkedDescendant(string root, string path, bool allowMissingFile = false)
    {
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var pathToCheck = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var rootPrefix = Path.EndsInDirectorySeparator(rootPath)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;
        if (!pathToCheck.StartsWith(rootPrefix, StringComparison.Ordinal)
            || pathToCheck.Length == rootPrefix.Length)
        {
            return false;
        }

        // Inspect each directory before accessing any entry beneath it.
        var segments = pathToCheck[rootPrefix.Length..].Split(Path.DirectorySeparatorChar);
        var entry = rootPath;
        for (var index = 0; index < segments.Length; index++)
        {
            entry = Path.Combine(entry, segments[index]);
            try
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
            catch (FileNotFoundException) when (allowMissingFile && index == segments.Length - 1)
            {
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return true;
    }
}
