using System.ComponentModel;

namespace NoteManager.Plugins;

internal static class PluginFileLock
{
    public static FileStream? TryAcquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        }
        catch (IOException exception) when (IsSharingContention(exception))
        {
            return null;
        }
    }

    internal static bool IsSharingContention(IOException exception)
    {
        var nativeError = exception.InnerException is Win32Exception native
            ? native.NativeErrorCode
            : exception.HResult & 0xFFFF;

        // Windows reports sharing/lock violations. Unix uses an advisory flock.
        return OperatingSystem.IsWindows()
            ? nativeError is 32 or 33
            : nativeError == (OperatingSystem.IsMacOS() ? 35 : 11);
    }
}
