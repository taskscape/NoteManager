using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NoteManager.App.Services;

internal static class VaultRegularFile
{
    private const int Interrupted = 4;
    private const int NoEntry = 2;
    private const int AccessDenied = 13;
    private const int MacNonBlockingNoFollowCloseOnExec = 0x00000004 | 0x00000100 | 0x01000000;
    private const int LinuxNonBlockingCloseOnExec = (1 << 11) | (1 << 19);
    private const int SharedLock = 1;
    private const int ExclusiveLock = 2;
    private const int NonBlockingLock = 4;
    private const int BufferSize = 4096;

    public static FileStream OpenRead(string path, bool asynchronous = false, FileShare share = FileShare.Read)
    {
        if (OperatingSystem.IsWindows() || !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            var options = asynchronous ? FileOptions.Asynchronous : FileOptions.None;
            return new FileStream(path, FileMode.Open, FileAccess.Read, share, BufferSize, options);
        }

        // Open without waiting on a pipe or following a final symlink. Verify the opened
        // handle so replacing a directory entry between discovery and open cannot block.
        int descriptor;
        int error;
        do
        {
            descriptor = OperatingSystem.IsMacOS()
                ? OpenMac(path, MacNonBlockingNoFollowCloseOnExec)
                : OpenLinux(path, LinuxNonBlockingCloseOnExec
                    | (RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 1 << 15 : 1 << 17));
            error = Marshal.GetLastPInvokeError();
        }
        while (descriptor < 0 && error == Interrupted);

        if (descriptor < 0)
        {
            var cause = new Win32Exception(error);
            throw error switch
            {
                NoEntry => new FileNotFoundException(cause.Message, path, cause),
                AccessDenied => new UnauthorizedAccessException(cause.Message, cause),
                _ => new IOException($"Could not open '{path}'. {cause.Message}", cause)
            };
        }

        var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        try
        {
            if (!UnixNoteFileMetadata.IsRegularFile(handle))
            {
                throw new IOException($"The vault entry '{path}' is not a regular file.");
            }

            CheckFileSharing(handle, path, share);
            // Unix async reads use the thread pool. A raw Unix descriptor has no
            // FileOptions.Asynchronous flag on its managed SafeFileHandle.
            return new FileStream(handle, FileAccess.Read, BufferSize);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void CheckFileSharing(SafeFileHandle handle, string path, FileShare share)
    {
        var disabled = AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disableLocking)
            ? disableLocking
            : Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING") is "1" or "true";
        if (disabled)
        {
            return;
        }

        var operation = (share == FileShare.None ? ExclusiveLock : SharedLock) | NonBlockingLock;
        int result;
        int error;
        do
        {
            result = OperatingSystem.IsMacOS() ? LockMac(handle, operation) : LockLinux(handle, operation);
            error = Marshal.GetLastPInvokeError();
        }
        while (result < 0 && error == Interrupted);

        // A filesystem that refuses flock cannot guarantee a stable shared read.
        if (result < 0)
        {
            var cause = new Win32Exception(error);
            throw new IOException($"Could not lock the vault file '{path}'. {cause.Message}", cause);
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "flock", SetLastError = true)]
    private static extern int LockMac(SafeFileHandle handle, int operation);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int LockLinux(SafeFileHandle handle, int operation);
}
