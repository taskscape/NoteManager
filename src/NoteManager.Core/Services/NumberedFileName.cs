using System.ComponentModel;
using NoteManager.Plugins;

namespace NoteManager.App.Services;

internal static class NumberedFileName
{
    private const int MaximumSuffix = 10_000;

    // The operation must exclusively claim the name. An existence check alone cannot
    // reserve it or distinguish a racing file from a racing directory.
    public static string Claim(string folder, string fileName, Action<string> claim, bool useParentheses = true)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var suffix = 0; suffix <= MaximumSuffix; suffix++)
        {
            var name = suffix == 0 ? fileName
                : useParentheses ? $"{stem} ({suffix}){extension}" : $"{stem} {suffix}{extension}";
            var candidate = Path.Combine(folder, name);
            if (FileRetry.Run(() => GetEntryAttributes(candidate)) is not null)
            {
                continue;
            }

            try
            {
                // The caller supplies an exclusive claim, never an overwrite.
                FileRetry.Run(() => claim(candidate));
                return candidate;
            }
            catch (Exception exception) when (IsNameCollision(exception, candidate))
            {
                // Another process claimed the candidate before the exclusive operation.
            }
        }

        throw new IOException($"No available file name was found for {fileName}.");
    }

    private static FileAttributes? GetEntryAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException error)
        {
            throw new DirectoryNotFoundException($"The destination folder '{Path.GetDirectoryName(path)}' is missing.", error);
        }
        catch (UnauthorizedAccessException) when (Directory.Exists(Path.GetDirectoryName(path)))
        {
            // Treat an inaccessible entry as occupied, even when its type is unknown.
            return FileAttributes.ReadOnly;
        }
    }

    private static bool IsNameCollision(Exception exception, string candidate)
    {
        var nativeError = exception.InnerException is Win32Exception native
            ? native.NativeErrorCode
            : exception.HResult & 0xFFFF;

        if (exception is IOException && (OperatingSystem.IsWindows() ? nativeError is 80 or 183 : nativeError == 17))
        {
            // EEXIST, ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS.
            return true;
        }

        // A directory can be reported as access denied on Windows or EISDIR on Unix.
        var directoryError = OperatingSystem.IsWindows() ? nativeError == 5 : nativeError == 21;
        return (exception is UnauthorizedAccessException || (exception is IOException && directoryError))
               && Directory.Exists(candidate);
    }
}
