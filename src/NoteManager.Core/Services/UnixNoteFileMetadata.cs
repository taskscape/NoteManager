using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace NoteManager.App.Services;

[UnsupportedOSPlatform("windows")]
internal static class UnixNoteFileMetadata
{
    private const string MacSystem = "/usr/lib/libSystem.B.dylib";
    private const int MacExtendedAcl = 0x100;
    private const int MacNoEntry = 2;
    private const int MacNotSupported = 45;
    private const int MacNoAttribute = 93;
    private const int MacOperationNotSupported = 102;
    private const uint MacOwnerAndGroupAttributes = 0x00018000;
    private const uint MacObjectType = 0x00000008;
    private const uint MacRegularFile = 1;
    private const string LinuxAccessAcl = "system.posix_acl_access";
    private const int LinuxEmptyPath = 0x1000;
    private const uint LinuxOwnerAndGroupFields = 0x0018;
    private const uint LinuxFileTypeField = 0x0001;
    private const ushort LinuxFileTypeMask = 0xf000;
    private const ushort LinuxRegularFile = 0x8000;
    private const int LinuxNoAttribute = 61;
    private const int LinuxNotSupported = 95;

    public static bool IsRegularFile(SafeFileHandle file)
    {
        if (OperatingSystem.IsMacOS())
        {
            var request = new MacAttributeList { BitmapCount = 5, Common = MacObjectType };
            if (MacReadObjectType(file, ref request, out var item, (nuint)Marshal.SizeOf<MacObjectTypeResult>(), 0) == 0)
            {
                return item.Type == MacRegularFile;
            }
        }
        else if (LinuxStat(file, "", LinuxEmptyPath, LinuxFileTypeField, out var item) == 0)
        {
            return (item.Fields & LinuxFileTypeField) != 0 && (item.Mode & LinuxFileTypeMask) == LinuxRegularFile;
        }

        throw MetadataError("read the file type");
    }

    public static void Preserve(SafeFileHandle source, SafeFileHandle destination)
    {
        var sourceOwner = ReadOwnership(source);
        var destinationOwner = ReadOwnership(destination);
        if (sourceOwner != destinationOwner)
        {
            // Passing -1 for an unchanged field avoids requesting permission to change it.
            var user = sourceOwner.User == destinationOwner.User ? uint.MaxValue : sourceOwner.User;
            var group = sourceOwner.Group == destinationOwner.Group ? uint.MaxValue : sourceOwner.Group;
            var status = OperatingSystem.IsMacOS()
                ? MacChangeOwner(destination, user, group)
                : LinuxChangeOwner(destination, user, group);
            if (status != 0)
            {
                throw MetadataError("preserve the owner and group");
            }
        }

        File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        if (OperatingSystem.IsMacOS())
        {
            File.SetCreationTimeUtc(destination, File.GetCreationTimeUtc(source));
        }
        else
        {
            // Linux has no general API to set an inode's birth time. Setting .NET's
            // creation time there can instead change the file's modification time.
            CopyLinuxAcl(source, destination);
        }
    }

    public static void CopyMacAcl(SafeFileHandle source, SafeFileHandle destination)
    {
        var acl = MacGetAcl(source, MacExtendedAcl);
        if (acl == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is MacNotSupported or MacOperationNotSupported)
            {
                return;
            }

            if (error is not (MacNoEntry or MacNoAttribute))
            {
                throw MetadataError("read the source ACL", error);
            }

            var inheritedAcl = MacGetAcl(destination, MacExtendedAcl);
            if (inheritedAcl == IntPtr.Zero)
            {
                error = Marshal.GetLastPInvokeError();
                if (error is MacNoEntry or MacNoAttribute or MacNotSupported or MacOperationNotSupported)
                {
                    return;
                }

                throw MetadataError("read the staging ACL", error);
            }

            MacFreeAcl(inheritedAcl);
            acl = MacAllocateAcl(0);
            if (acl == IntPtr.Zero)
            {
                throw MetadataError("allocate an empty ACL");
            }
        }

        try
        {
            if (MacSetAcl(destination, acl, MacExtendedAcl) != 0)
            {
                throw MetadataError("preserve the ACL");
            }
        }
        finally
        {
            MacFreeAcl(acl);
        }
    }

    private static void CopyLinuxAcl(SafeFileHandle source, SafeFileHandle destination)
    {
        var length = LinuxReadAttribute(source, LinuxAccessAcl, null, 0);
        if (length < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == LinuxNotSupported)
            {
                return;
            }

            if (error != LinuxNoAttribute)
            {
                throw MetadataError("read the source ACL", error);
            }

            // The staging inode may have inherited the directory's default ACL.
            if (LinuxRemoveAttribute(destination, LinuxAccessAcl) != 0
                && Marshal.GetLastPInvokeError() is not (LinuxNoAttribute or LinuxNotSupported))
            {
                throw MetadataError("remove the inherited ACL");
            }

            return;
        }

        var acl = new byte[checked((int)length)];
        var read = LinuxReadAttribute(source, LinuxAccessAcl, acl, (nuint)acl.Length);
        if (read < 0 || LinuxWriteAttribute(destination, LinuxAccessAcl, acl, (nuint)read, 0) != 0)
        {
            throw MetadataError("preserve the ACL");
        }
    }

    private static (uint User, uint Group) ReadOwnership(SafeFileHandle file)
    {
        if (OperatingSystem.IsMacOS())
        {
            var request = new MacAttributeList { BitmapCount = 5, Common = MacOwnerAndGroupAttributes };
            if (MacReadAttributes(file, ref request, out var owner, (nuint)Marshal.SizeOf<MacOwnership>(), 0) == 0)
            {
                return (owner.User, owner.Group);
            }
        }
        else if (LinuxStat(file, "", LinuxEmptyPath, LinuxOwnerAndGroupFields, out var owner) == 0)
        {
            return (owner.User, owner.Group);
        }

        throw MetadataError("read the file owner and group");
    }

    private static IOException MetadataError(string action, int? error = null)
    {
        var cause = new Win32Exception(error ?? Marshal.GetLastPInvokeError());
        return new IOException($"Could not {action} for the note. {cause.Message}", cause);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttributeList
    {
        public ushort BitmapCount;
        public ushort Reserved;
        public uint Common;
        public uint Volume;
        public uint Directory;
        public uint File;
        public uint Fork;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacOwnership
    {
        public uint Length;
        public uint User;
        public uint Group;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacObjectTypeResult
    {
        public uint Length;
        public uint Type;
    }

    // statx has the same layout on Linux architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStatus
    {
        [FieldOffset(0)] public uint Fields;
        [FieldOffset(20)] public uint User;
        [FieldOffset(24)] public uint Group;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport(MacSystem, EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int MacReadAttributes(SafeFileHandle file, ref MacAttributeList request,
        out MacOwnership owner, nuint bufferSize, uint options);

    [DllImport(MacSystem, EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int MacReadObjectType(SafeFileHandle file, ref MacAttributeList request,
        out MacObjectTypeResult item, nuint bufferSize, uint options);

    [DllImport(MacSystem, EntryPoint = "fchown", SetLastError = true)]
    private static extern int MacChangeOwner(SafeFileHandle file, uint user, uint group);

    [DllImport(MacSystem, EntryPoint = "acl_get_fd_np", SetLastError = true)]
    private static extern IntPtr MacGetAcl(SafeFileHandle file, int type);

    [DllImport(MacSystem, EntryPoint = "acl_init", SetLastError = true)]
    private static extern IntPtr MacAllocateAcl(int entries);

    [DllImport(MacSystem, EntryPoint = "acl_set_fd_np", SetLastError = true)]
    private static extern int MacSetAcl(SafeFileHandle file, IntPtr acl, int type);

    [DllImport(MacSystem, EntryPoint = "acl_free")]
    private static extern int MacFreeAcl(IntPtr acl);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStat(SafeFileHandle file, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint fields, out LinuxFileStatus status);

    [DllImport("libc", EntryPoint = "fchown", SetLastError = true)]
    private static extern int LinuxChangeOwner(SafeFileHandle file, uint user, uint group);

    [DllImport("libc", EntryPoint = "fgetxattr", SetLastError = true)]
    private static extern nint LinuxReadAttribute(SafeFileHandle file,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[]? buffer, nuint size);

    [DllImport("libc", EntryPoint = "fsetxattr", SetLastError = true)]
    private static extern int LinuxWriteAttribute(SafeFileHandle file,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

    [DllImport("libc", EntryPoint = "fremovexattr", SetLastError = true)]
    private static extern int LinuxRemoveAttribute(SafeFileHandle file,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
