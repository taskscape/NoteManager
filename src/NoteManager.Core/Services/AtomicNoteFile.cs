using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NoteManager.App.Models;
using NoteManager.Plugins;

namespace NoteManager.App.Services;

internal static class AtomicNoteFile
{
    private const uint MacRenameSwap = 2;
    private const uint MacRenameExclusive = 4;
    private const uint LinuxRenameNoReplace = 1;
    private const uint LinuxRenameExchange = 2;
    private const int LinuxCurrentDirectory = -100;
    private const int FileNotFound = 2;

    public static MarkdownFileRevision Replace(
        string path,
        string content,
        MarkdownFileRevision expectedRevision,
        Action? beforeCommit = null,
        Action? retrying = null)
    {
        // Each attempt must validate the original bytes again. Recovery exceptions
        // after an exchange have a separate type and are never retried.
        return FileRetry.Run(() => ReplaceOnce(path, content, expectedRevision, beforeCommit), retrying);
    }

    private static MarkdownFileRevision ReplaceOnce(
        string path, string content, MarkdownFileRevision expectedRevision, Action? beforeCommit)
    {
        path = Path.GetFullPath(path);
        string? stagedPath = null;
        string displacedPath;
        MarkdownFileRevision replacement;
        var exchanged = false;
        try
        {
            // Keep Windows' write sharing closed while checking and exchanging the name.
            using (var source = OpenForRevisionRead(path))
            {
                MarkdownFileRevision.CheckSize(source.Length);
                if (!expectedRevision.Matches(SHA256.HashData(source)))
                {
                    throw CreateRevisionConflict(ReadContents(source));
                }

                if (GetLinkCount(source.SafeFileHandle) > 1)
                {
                    throw new IOException("The file has other hard links. Save the draft to a separate file or remove the extra link before saving here.");
                }

                (stagedPath, replacement) = Stage(path, content, expectedRevision.Encoding, source.SafeFileHandle);
                displacedPath = GetDisplacedPath(path, stagedPath);
                beforeCommit?.Invoke();
                Exchange(stagedPath, path, displacedPath);
                exchanged = true;
            }

            // The precheck might have read a handle whose name another process replaced.
            // Validate the revision actually displaced by the exchange.
            var displaced = ReadRecoveryFile(displacedPath);
            if (expectedRevision.Matches(SHA256.HashData(displaced)))
            {
                TryDelete(displacedPath);
                return replacement;
            }

            throw RestoreAfterConflict(path, replacement, displacedPath, displaced);
        }
        finally
        {
            if (stagedPath is not null && (!exchanged || OperatingSystem.IsWindows()))
            {
                TryDelete(stagedPath);
            }
        }
    }

    public static MarkdownFileRevision CreateIfMissing(string path, string content, Encoding encoding)
    {
        path = Path.GetFullPath(path);
        var (stagedPath, revision) = Stage(path, content, encoding);
        try
        {
            FileRetry.Run(() => MoveWithoutReplacement(stagedPath, path));
            return revision;
        }
        catch (IOException) when (File.Exists(path))
        {
            throw CreateRevisionConflict(MarkdownFileRevision.ReadBytes(path));
        }
        finally
        {
            TryDelete(stagedPath);
        }
    }

    public static byte[] ReadDeletionRevision(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new IOException("The note is no longer an ordinary file.");
        }

        using var source = OpenForRevisionRead(path);
        return SHA256.HashData(source);
    }

    public static string RenameIfUnchanged(string path, byte[] reviewedHash, Func<string> renameFile)
    {
        return FileRetry.Run(() => RenameOnce(path, reviewedHash, renameFile));
    }

    private static string RenameOnce(string path, byte[] reviewedHash, Func<string> renameFile)
    {
        const string changedMessage = "The note changed. Review the current revision before renaming.";
        if (!reviewedHash.AsSpan().SequenceEqual(ReadDeletionRevision(path)))
        {
            throw new IOException(changedMessage);
        }

        var destination = renameFile();
        try
        {
            if (!reviewedHash.AsSpan().SequenceEqual(ReadDeletionRevision(destination)))
            {
                throw new IOException(changedMessage);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            RestoreMovedEntry(destination, path, exception);
            throw;
        }

        return destination;
    }

    public static void DeleteIfUnchanged(
        string path, byte[] confirmedHash, Action<string> deleteFile, Action? beforeMove = null)
    {
        FileRetry.Run(() => DeleteOnce(path, confirmedHash, deleteFile, beforeMove));
    }

    private static void DeleteOnce(string path, byte[] confirmedHash, Action<string> deleteFile, Action? beforeMove)
    {
        const string changedMessage = "The note changed. Review it before confirming deletion again.";
        if (!confirmedHash.AsSpan().SequenceEqual(ReadDeletionRevision(path)))
        {
            throw new IOException(changedMessage);
        }

        // Validate the entry that was actually moved, because the path can change after the first check.
        var heldPath = CreateSiblingPath(path);
        beforeMove?.Invoke();
        MoveWithoutReplacement(path, heldPath);
        try
        {
            if (!confirmedHash.AsSpan().SequenceEqual(ReadDeletionRevision(heldPath)))
            {
                throw new IOException(changedMessage);
            }

            // The quarantined file is owned by this attempt. If deletion fails,
            // restore it before retrying against the original name.
            deleteFile(heldPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            RestoreMovedEntry(heldPath, path, exception);
            throw;
        }
    }

    private static void RestoreMovedEntry(string heldPath, string path, Exception operationFailure)
    {
        try
        {
            MoveWithoutReplacement(heldPath, path);
        }
        catch (Exception restoreException) when (restoreException is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A failed rollback has an uncertain outcome and must stop retries.
            throw new NoteSaveRecoveryException($"Check the competing revision at '{heldPath}'. {operationFailure.Message}", restoreException);
        }
    }

    private static NoteSaveConflictException RestoreAfterConflict(
        string path, MarkdownFileRevision draft, string displacedPath, byte[] external)
    {
        var rollbackDisplacedPath = GetDisplacedPath(path, displacedPath);
        try
        {
            using var source = OpenForRevisionRead(path);
            if (!draft.Matches(SHA256.HashData(source)))
            {
                return CreateRevisionConflict(ReadContents(source), displacedPath);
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
        if (draft.Matches(SHA256.HashData(rollbackDisplaced)))
        {
            TryDelete(rollbackDisplacedPath);
            return CreateRevisionConflict(external);
        }

        return CreateRevisionConflict(external, rollbackDisplacedPath);
    }

    private static NoteSaveConflictException CreateRevisionConflict(byte[] external, string? recoveryPath = null)
    {
        try
        {
            return new(NoteSaveConflictKind.ExternalModification, MarkdownFileRevision.Decode(external), recoveryPath);
        }
        catch (InvalidMarkdownEncodingException)
        {
            // The external bytes have been preserved. They cannot be safely presented as editable text.
            return new(NoteSaveConflictKind.ExternalModification, null, recoveryPath);
        }
    }

    private static byte[] ReadContents(Stream source)
    {
        MarkdownFileRevision.CheckSize(source.Length);
        source.Position = 0;
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static FileStream OpenForRevisionRead(string path)
        => VaultRegularFile.OpenRead(path, share: FileShare.Read | FileShare.Delete);

    internal static string FileIdentity(string path)
    {
        using var source = OpenForRevisionRead(path);
        if (OperatingSystem.IsWindows() && GetFileInformationByHandle(source.SafeFileHandle, out var info))
        {
            return $"{info.Volume:X8}-{info.IndexHigh:X8}{info.IndexLow:X8}";
        }

        return File.GetCreationTimeUtc(source.SafeFileHandle).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static uint GetLinkCount(SafeFileHandle file)
    {
        if (!OperatingSystem.IsWindows())
        {
            return UnixNoteFileMetadata.GetLinkCount(file);
        }

        if (GetFileInformationByHandle(file, out var information))
        {
            return information.LinkCount;
        }

        throw new IOException("Could not check the note for hard links.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    private static byte[] ReadRecoveryFile(string path)
    {
        try
        {
            return MarkdownFileRevision.ReadBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new NoteSaveRecoveryException($"Could not validate the preserved revision at '{path}'. {exception.Message}", exception);
        }
    }

    private static string GetDisplacedPath(string path, string stagedPath)
        => OperatingSystem.IsWindows() ? CreateSiblingPath(path) : stagedPath;

    public static void MoveWithoutReplacement(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(source, destination, overwrite: false);
        }
        else
        {
            RenameUnix(source, destination, exchange: false);
        }
    }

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

    private static (string Path, MarkdownFileRevision Revision) Stage(
        string path, string content, Encoding encoding, SafeFileHandle? original = null)
    {
        MarkdownFileRevision.CheckSize((long)encoding.GetByteCount(content) + encoding.Preamble.Length);
        var stagedPath = CreateSiblingPath(path);
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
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

            using (var writer = new StreamWriter(stream, encoding, leaveOpen: true))
            {
                writer.Write(content);
            }
            if (preserveUnixMetadata && !OperatingSystem.IsWindows())
            {
                UnixNoteFileMetadata.Preserve(original!, stream.SafeFileHandle);
            }

            stream.Flush(flushToDisk: true);
            stream.Position = 0;
            return (stagedPath, new MarkdownFileRevision(content, encoding, SHA256.HashData(stream)));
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

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInformation
    {
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(40)] public uint LinkCount;
        [FieldOffset(44)] public uint IndexHigh;
        [FieldOffset(48)] public uint IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInformation information);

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
    MarkdownFileRevision? externalRevision,
    string? recoveryPath = null)
    : IOException("The note changed outside NoteManager.")
{
    public NoteSaveConflictKind Kind { get; } = kind;
    public MarkdownFileRevision? ExternalRevision { get; } = externalRevision;
    public string? ExternalContent => ExternalRevision?.Content;
    public string? RecoveryPath { get; } = recoveryPath;
}
