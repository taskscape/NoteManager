using System.ComponentModel;

namespace NoteManager.Plugins;

internal static class PluginFileLock
{
    public static async Task<FileStream?> TryAcquireAsync(string path, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // A finishing worker can release the lock before the next cycle starts.
            return await FileRetry.RunAsync(() => new FileStream(path, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, bufferSize: 1), token).ConfigureAwait(false);
        }
        catch (IOException exception) when (IsSharingContention(exception))
        {
            return null;
        }
    }

    internal static bool IsSharingContention(IOException exception)
    {
        // Managed streams may report Windows-style sharing HRESULTs on Unix.
        var code = exception.HResult & 0xFFFF;
        var native = exception.InnerException as Win32Exception;
        return code is 32 or 33 || (!OperatingSystem.IsWindows() && code is 11 or 35)
            || native?.NativeErrorCode is 32 or 33
            || (!OperatingSystem.IsWindows() && native?.NativeErrorCode is 11 or 35)
            || exception.Message.Contains("sharing violation", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("file is in use", StringComparison.OrdinalIgnoreCase);
    }
}
