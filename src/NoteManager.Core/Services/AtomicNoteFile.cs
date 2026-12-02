using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NoteManager.App.Models;

namespace NoteManager.App.Services;

internal static class AtomicNoteFile
{
    private const uint MacRenameSwap = 2;
    private const uint MacRenameExclusive = 4;
    private const uint LinuxRenameNoReplace = 1;
    private const uint LinuxRenameExchange = 2;
    private const int LinuxCurrentDirectory = -100;
    private const int FileNotFound = 2;

    public static void Replace(
        string path,
        string content,
        Func<string, bool> matchesExpectedRevision,
        Action? beforeCommit = null)
    {
        path = Path.GetFullPath(path);
        string? stagedPath = null;
        string displacedPath;
        var exchanged = false;
        try
        {
            // Keep Windows' write sharing closed while checking and exchanging the name.
            using (var source = OpenForRevisionRead(path))
            using (var reader = new StreamReader(source))
            {
                var current = reader.ReadToEnd();
                if (!matchesExpectedRevision(current))
                {
                    throw new NoteSaveConflictException(NoteSaveConflictKind.ExternalModification, current);
                }

                stagedPath = Stage(path, content, source.SafeFileHandle);
                displacedPath = GetDisplacedPath(path, stagedPath);
                beforeCommit?.Invoke();
                Exchange(stagedPath, path, displacedPath);
                exchanged = true;
            }

            // The precheck might have read a handle whose name another process replaced.
            // Validate the revision actually displaced by the exchange.
            var displaced = ReadRecoveryFile(displacedPath);
            if (matchesExpectedRevision(displaced))
            {
                TryDelete(displacedPath);
                return;
            }

            RestoreAfterConflict(path, content, displacedPath, displaced);
        }
        finally
        {
            if (stagedPath is not null && (!exchanged || OperatingSystem.IsWindows()))
            {
                TryDelete(stagedPath);
            }
        }
    }

    public static void CreateIfMissing(string path, string content)
    {
        path = Path.GetFullPath(path);
        var stagedPath = Stage(path, content);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.Move(stagedPath, path, overwrite: false);
            }
            else
            {
                RenameUnix(stagedPath, path, exchange: false);
            }
        }
        catch (IOException) when (File.Exists(path))
        {
            throw new NoteSaveConflictException(NoteSaveConflictKind.ExternalModification, File.ReadAllText(path));
        }
        finally
        {
            TryDelete(stagedPath);
        }
    }

    private static void RestoreAfterConflict(string path, string draft, string displacedPath, string external)
    {
        var rollbackDisplacedPath = GetDisplacedPath(path, displacedPath);
        string current;
        try
        {
            using var source = OpenForRevisionRead(path);
            using var reader = new StreamReader(source);
            current = reader.ReadToEnd();
            if (!current.Equals(draft, StringComparison.Ordinal))
            {
                throw new NoteSaveConflictException(NoteSaveConflictKind.ExternalModification, current, displacedPath);
            }

            Exchange(displacedPath, path, rollbackDisplacedPath);
        }
        catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException)
                                          && exception is not NoteSaveConflictException)
        {
            throw new NoteSaveRecoveryException($"A competing revision was preserved at '{displacedPath}'. {exception.Message}", exception);
        }

        // A third writer can also race the rollback. Retain that revision if it was displaced.
        var rollbackDisplaced = ReadRecoveryFile(rollbackDisplacedPath);
        if (rollbackDisplaced.Equals(draft, StringComparison.Ordinal))
        {
            TryDelete(rollbackDisplacedPath);
            throw new NoteSaveConflictException(NoteSaveConflictKind.ExternalModification, external);
        }

        throw new NoteSaveConflictException(NoteSaveConflictKind.ExternalModification, external, rollbackDisplacedPath);
    }

    private static FileStream OpenForRevisionRead(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static string ReadRecoveryFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new NoteSaveRecoveryException($"Could not validate the preserved revision at '{path}'. {exception.Message}", exception);
        }
    }

    private static string GetDisplacedPath(string path, string stagedPath)
        => OperatingSystem.IsWindows() ? CreateSiblingPath(path) : stagedPath;

    private static void Exchange(string stagedPath, string path, string displacedPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Replace(stagedPath, path, displacedPath);
            }
            catch (IOException exception) when (File.Exists(displacedPath))
            {
                throw new NoteSaveRecoveryException($"The existing revision was preserved at '{displacedPath}'. {exception.Message}", exception);
            }
        }
        else
        {
            // Unix File.Replace backs up and renames in separate syscalls. Swap the names in one operation.
            RenameUnix(stagedPath, path, exchange: true);
        }
    }

    private static void RenameUnix(string source, string destination, bool exchange)
    {
        int result;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                result = RenameMac(source, destination, exchange ? MacRenameSwap : MacRenameExclusive);
            }
            else if (OperatingSystem.IsLinux())
            {
                result = RenameLinux(LinuxCurrentDirectory, source, LinuxCurrentDirectory, destination,
                    exchange ? LinuxRenameExchange : LinuxRenameNoReplace);
            }
            else
            {
                throw new PlatformNotSupportedException("The platform does not support safe note replacement.");
            }
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            throw new PlatformNotSupportedException("The native operation for safe note replacement is unavailable.", exception);
        }

        if (result != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == FileNotFound)
            {
                throw new FileNotFoundException("The note path disappeared during save.", destination);
            }

            var cause = new Win32Exception(error);
            throw new IOException($"The filesystem could not safely rename the note. {cause.Message}", cause);
        }
    }

    private static string Stage(string path, string content, SafeFileHandle? original = null)
    {
        var stagedPath = CreateSiblingPath(path);
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough
            };
            var preserveUnixMetadata = original is not null && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux());
            if (preserveUnixMetadata && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var stream = new FileStream(stagedPath, options);
            if (original is not null && OperatingSystem.IsMacOS())
            {
                // Inherited macOS ACL entries can grant access even when the file mode is private.
                UnixNoteFileMetadata.CopyMacAcl(original, stream.SafeFileHandle);
            }

            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            writer.Write(content);
            writer.Flush();
            if (preserveUnixMetadata && !OperatingSystem.IsWindows())
            {
                UnixNoteFileMetadata.Preserve(original!, stream.SafeFileHandle);
            }

            stream.Flush(flushToDisk: true);
            return stagedPath;
        }
        catch
        {
            TryDelete(stagedPath);
            throw;
        }
    }

    private static string CreateSiblingPath(string path)
        => Path.Combine(Path.GetDirectoryName(path)!, $".notemanager-{Guid.NewGuid():N}.recovery");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Recovery files can be removed later when the filesystem becomes writable.
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameMac(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination,
        uint flags);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameLinux(
        int sourceDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int destinationDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination,
        uint flags);
}

internal sealed class NoteSaveRecoveryException(string message, Exception innerException)
    : IOException(message, innerException);

internal sealed class NoteSaveConflictException(
    NoteSaveConflictKind kind,
    string? externalContent,
    string? recoveryPath = null)
    : IOException("The note changed outside NoteManager.")
{
    public NoteSaveConflictKind Kind { get; } = kind;
    public string? ExternalContent { get; } = externalContent;
    public string? RecoveryPath { get; } = recoveryPath;
}
