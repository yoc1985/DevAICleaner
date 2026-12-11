using System.Runtime.InteropServices;
using System.Text;
using DevAICleaner.Core;
using Microsoft.Win32.SafeHandles;

namespace DevAICleaner.Windows.Scanning;

internal sealed class ScanIoException(SkipReason reason, bool notFound = false, int nativeError = 0) : Exception
{
    internal SkipReason Reason { get; } = reason;
    internal bool NotFound { get; } = notFound;
    internal int NativeError { get; } = nativeError;
}

internal readonly record struct DirectoryEntry(string Name, Guid Id, FileAttributes Attributes)
{
    internal bool Directory => (Attributes & FileAttributes.Directory) != 0;
    internal bool Reparse => (Attributes & FileAttributes.ReparsePoint) != 0;
}

internal readonly record struct FileStamp(long Created, long Written, long Changed, long Size,
    FileAttributes Attributes, uint Links)
{
    internal DateTimeOffset LastWriteUtc => new(DateTime.FromFileTimeUtc(Written));
}

internal enum NodeAccess { Read, PermanentFile, ReviewedFolderFile, ReviewedFolderDirectory, FolderDeleteSharingProbe }

internal sealed class WindowsNode : IDisposable
{
    internal const FileAttributes UnsafeAttributes = FileAttributes.System | FileAttributes.Offline
        | FileAttributes.Encrypted | FileAttributes.Device | (FileAttributes)0x0044_0000; // recall on open/data
    internal const FileAttributes UnsafeFileAttributes = UnsafeAttributes | FileAttributes.Hidden | FileAttributes.ReadOnly;

    private readonly SafeFileHandle handle;
    private readonly bool metadataOnly;
    internal WindowsNode? Parent { get; }
    internal string FullPath { get; }
    internal string Name { get; }
    internal string FinalPath { get; }
    internal FileIdentity Identity { get; }
    internal FileStamp Initial { get; }
    internal int Depth { get; }
    internal bool Directory => (Initial.Attributes & FileAttributes.Directory) != 0;

    private WindowsNode(SafeFileHandle handle, WindowsNode? parent, string name, string fullPath, Guid volume,
        Guid? expectedId, bool exactName, bool metadataOnly)
    {
        this.handle = handle;
        this.metadataOnly = metadataOnly;
        Parent = parent;
        Depth = (parent?.Depth ?? -1) + 1;
        RejectTags(ReadInfo<Native.AttributeTag>(9).Attributes);
        FinalPath = Native.FinalPath(handle);
        var id = ReadInfo<Native.FileId>(18);
        if (id.Id == Guid.Empty)
            throw new ScanIoException(SkipReason.ObjectUnavailable);
        Identity = new(volume, id.Serial, id.Id);
        if (parent is null)
        {
            if (!FinalPath.Equals(Native.VolumePath(volume), StringComparison.OrdinalIgnoreCase))
                throw new ScanIoException(SkipReason.UnsupportedVolume);
            Name = name;
            FullPath = fullPath;
        }
        else
        {
            var actualName = Path.GetFileName(FinalPath);
            if (id.Serial != parent.Identity.VolumeSerial || expectedId is { } known && known != id.Id
                || !actualName.Equals(name, exactName ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                || !FinalPath.Equals(Join(parent.FinalPath, actualName), StringComparison.Ordinal))
                throw new ScanIoException(SkipReason.ObjectChanged);
            if (!ScanPath.ValidName(actualName))
                throw new ScanIoException(SkipReason.AmbiguousPath);
            Name = actualName;
            FullPath = Join(parent.FullPath, actualName);
        }
        Initial = ReadStamp();
        if (Directory && Native.IsCaseSensitive(handle))
            throw new ScanIoException(SkipReason.AmbiguousPath);
    }

    internal static WindowsNode OpenVolume(string drive, Guid volume, bool metadataOnly = false)
    {
        var handle = Native.OpenVolumeRoot(Native.VolumePath(volume), metadataOnly);
        try
        {
            if (!Native.IsNtfs(handle))
                throw new ScanIoException(SkipReason.UnsupportedVolume);
            var node = new WindowsNode(handle, null, drive, drive, volume, null, false, metadataOnly);
            if (!node.Directory || Native.ResolveVolume(drive) != volume)
                throw new ScanIoException(SkipReason.UnsupportedVolume);
            return node;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal WindowsNode Open(string name, Guid? expectedId = null, bool exactName = false)
        => OpenChild(name, expectedId, exactName, NodeAccess.Read);

    internal WindowsNode OpenForPermanentDelete(string name, Guid expectedId)
        => OpenChild(name, expectedId, exactName: true, NodeAccess.PermanentFile);

    internal WindowsNode OpenForProjectFolderDisposition(string name, DotnetCleanupEntry entry) =>
        OpenChild(name, entry.Identity.FileId, exactName: true,
            entry.Directory ? NodeAccess.ReviewedFolderDirectory : NodeAccess.ReviewedFolderFile);

    internal bool ProbeProjectFolderDeleteSharing(string name, DotnetCleanupEntry entry)
    {
        try
        {
            using var probe = OpenChild(name, entry.Identity.FileId, exactName: true, NodeAccess.FolderDeleteSharingProbe);
            if (probe.Identity != entry.Identity || probe.Directory != entry.Directory || probe.Initial != entry.Stamp)
                throw new ScanIoException(SkipReason.SnapshotChanged);
            return true;
        }
        catch (Native.DeleteSharingViolation)
        {
            // A failed open has no handle with which to prove identity. The caller must
            // recheck the complete original after this result.
            return false;
        }
    }

    private WindowsNode OpenChild(string name, Guid? expectedId, bool exactName, NodeAccess access)
    {
        if (!Directory || !ScanPath.ValidName(name))
            throw new ScanIoException(SkipReason.AmbiguousPath);
        if (Depth >= ScanPath.MaxDepth || Join(FullPath, name).Length > ScanPath.MaxLength)
            throw new ScanIoException(SkipReason.TraversalCapacity);

        GuardChain();
        var child = Native.OpenRelative(handle, name, exactName, metadataOnly, access);
        try
        {
            var node = new WindowsNode(child, this, name, string.Empty, Identity.VolumeId, expectedId, exactName, metadataOnly);
            GuardChain();
            return node;
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    internal void RequireLiveFileIdentity()
    {
        var id = ReadInfo<Native.FileId>(18);
        if (id.Id != Identity.FileId || id.Serial != Identity.VolumeSerial)
            throw new ScanIoException(SkipReason.ObjectChanged);
    }

    internal void SetPermanentDisposition() => Native.SetPermanentDisposition(handle);

    internal void GuardChain()
    {
        // All parents stay open while observed. The next open uses a one-component, parent-relative
        // name: even if a namespace race occurs, it cannot redirect enumeration or reads by pathname.
        for (WindowsNode? node = this; node is not null; node = node.Parent)
        {
            var attributes = node.ReadInfo<Native.AttributeTag>(9).Attributes;
            node.RejectTags(attributes);
            if (attributes != (uint)node.Initial.Attributes
                || !Native.FinalPath(node.handle).Equals(node.FinalPath, StringComparison.Ordinal)
                || node.Directory && Native.IsCaseSensitive(node.handle))
                throw new ScanIoException(SkipReason.ObjectChanged);
        }
    }

    // Unlike GuardChain, this verifies only this retained directory. Its original parent handles
    // have been closed; the caller checks containment on a separate, still-open traversal chain.
    internal FileIdentity ReadLiveAnchor(Action checkpoint)
    {
        checkpoint();
        var stamp = ReadStamp();
        if (!stamp.Attributes.HasFlag(FileAttributes.Directory) || stamp.Attributes != Initial.Attributes)
            throw new ScanIoException(SkipReason.ObjectChanged);
        checkpoint();
        if (Native.IsCaseSensitive(handle))
            throw new ScanIoException(SkipReason.ObjectChanged);
        checkpoint();
        if (!Native.FinalPath(handle).Equals(FinalPath, StringComparison.Ordinal))
            throw new ScanIoException(SkipReason.ObjectChanged);
        checkpoint();
        var id = ReadInfo<Native.FileId>(18);
        var identity = new FileIdentity(Identity.VolumeId, id.Serial, id.Id);
        if (identity != Identity)
            throw new ScanIoException(SkipReason.ObjectChanged);
        return identity;
    }

    internal FileStamp ReadStamp()
    {
        var basic = ReadInfo<Native.Basic>(0);
        var standard = ReadInfo<Native.Standard>(1);
        var attributes = (FileAttributes)basic.Attributes;
        RejectTags(basic.Attributes);
        if (standard.DeletePending != 0 || standard.Links == 0 || standard.Size < 0 ||
            (standard.Directory != 0) != attributes.HasFlag(FileAttributes.Directory) ||
            basic.Created <= 0 || basic.Written <= 0 || basic.Changed <= 0 ||
            basic.Written > DateTime.MaxValue.ToFileTimeUtc())
            throw new ScanIoException(SkipReason.ObjectChanged);
        return new(basic.Created, basic.Written, basic.Changed, standard.Size, attributes, standard.Links);
    }

    internal byte[] ReadStableBytes(int maximum, Action checkpoint)
    {
        if (Directory || Initial.Links != 1 || Initial.Size < 0 || Initial.Size > maximum)
            throw new ScanIoException(SkipReason.UnsafeFile);
        GuardChain();
        RequireUnnamedStream();
        var bytes = new byte[(int)Initial.Size];
        try
        {
            for (var offset = 0; offset < bytes.Length;)
            {
                checkpoint();
                var read = RandomAccess.Read(handle, bytes.AsSpan(offset, Math.Min(16_384, bytes.Length - offset)), offset);
                if (read == 0)
                    throw new ScanIoException(SkipReason.ObjectChanged);
                offset += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ScanIoException(SkipReason.AccessDenied);
        }
        GuardChain();
        if (ReadStamp() != Initial)
            throw new ScanIoException(SkipReason.ObjectChanged);
        return bytes;
    }

    internal unsafe void RequireUnnamedStream()
    {
        // A bounded query suffices: unfamiliar streams or an incomplete stream listing are unsafe.
        // FILE_STREAM_INFO fields: NextEntryOffset (0), StreamNameLength (4), StreamName (24).
        var buffer = stackalloc ulong[128];
        if (Native.GetFileInformationByHandleEx(handle, 7, buffer, 1024) == 0)
            throw new ScanIoException(SkipReason.UnsafeFile);
        var ints = (uint*)buffer;
        if (ints[0] != 0 || ints[1] != 14 || !new ReadOnlySpan<char>((byte*)buffer + 24, 7).SequenceEqual("::$DATA"))
            throw new ScanIoException(SkipReason.UnsafeFile);
    }

    internal unsafe void RequireNoDirectoryDataStreams()
    {
        // NTFS directories have no default data stream. A successful query means at
        // least one named stream; an incomplete query is not evidence of absence.
        const int fileStreamInfo = 7, errorHandleEof = 38;
        var buffer = stackalloc ulong[128];
        if (!Directory || Native.GetFileInformationByHandleEx(handle, fileStreamInfo, buffer, 1024) != 0
            || Marshal.GetLastPInvokeError() != errorHandleEof)
            throw new ScanIoException(SkipReason.UnsafeFile);
    }

    internal IEnumerable<DirectoryEntry> Entries(Action checkpoint, FileStamp? enumerationStart = null)
    {
        if (!Directory)
            throw new ScanIoException(SkipReason.ObjectUnavailable);
        var buffer = new byte[16_384];
        var info = 20; // FileIdExtdDirectoryRestartInfo, then FileIdExtdDirectoryInfo
        while (true)
        {
            checkpoint();
            GuardChain();
            if (!Native.FillEntries(handle, info, buffer))
                break;
            info = 19;
            var offset = 0;
            while (true)
            {
                checkpoint();
                var (next, entry) = ParseEntry(buffer, offset);
                if (entry.Name is not ("." or ".."))
                    yield return entry;
                if (next == 0)
                    break;
                offset += next;
            }
        }
        GuardChain();
        if (ReadStamp() != (enumerationStart ?? Initial))
            throw new ScanIoException(SkipReason.ObjectChanged);
    }

    private static (int Next, DirectoryEntry Entry) ParseEntry(byte[] buffer, int offset)
    {
        // FILE_ID_EXTD_DIR_INFO, offsets independent of architecture (little-endian on Windows).
        const int nameOffset = 88;
        var span = buffer.AsSpan(offset);
        if (span.Length < nameOffset)
            throw new ScanIoException(SkipReason.ObjectUnavailable);
        var next = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span[60..]);
        if (length is <= 0 or > 510 || (length & 1) != 0 || length > span.Length - nameOffset
            || next != 0 && (next < nameOffset + length || next > span.Length - nameOffset || (next & 7) != 0))
            throw new ScanIoException(SkipReason.ObjectUnavailable);
        var name = new string(MemoryMarshal.Cast<byte, char>(span.Slice(nameOffset, length)));
        var attributes = (FileAttributes)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span[56..]);
        return (next, new(name, new Guid(span.Slice(72, 16)), attributes));
    }

    private unsafe T ReadInfo<T>(int informationClass) where T : unmanaged
    {
        T value;
        if (Native.GetFileInformationByHandleEx(handle, informationClass, &value, (uint)sizeof(T)) == 0)
            throw Native.Error(Marshal.GetLastPInvokeError());
        return value;
    }

    private void RejectTags(uint attributes)
    {
        if (((FileAttributes)attributes & FileAttributes.ReparsePoint) != 0)
            throw new ScanIoException(SkipReason.ReparsePoint);
        // A pinned volume directory can carry the System bit. Only a verified manual plan
        // may traverse that root; the directory itself is never a candidate.
        var mask = Parent is null || metadataOnly ? UnsafeAttributes & ~FileAttributes.System : UnsafeAttributes;
        if (((FileAttributes)attributes & mask) != 0)
            throw new ScanIoException(SkipReason.UnsafeFile);
    }

    internal static string Join(string parent, string name) =>
        parent[^1] == '\\' ? parent + name : parent + '\\' + name;

    public void Dispose() => handle.Dispose();
}

internal static unsafe partial class Native
{
    internal sealed class DeleteSharingViolation : Exception;

    private const uint ReadAndSynchronize = 0x0010_0081; // data/list, attributes, synchronize
    private const uint AttributesAndSynchronize = 0x0010_0080;
    private const uint ShareReadOnly = 1;
    private const uint OpenReparsePoint = 0x0020_0000;
    private const uint OpenNoRecall = 0x0010_0000;
    private const uint BackupSemantics = 0x0200_0000;
    private const uint ObjDontReparse = 0x1000;
    private const uint ObjCaseInsensitive = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    internal struct AttributeTag { public uint Attributes; public uint Tag; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Basic { public long Created, Accessed, Written, Changed; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Standard
    {
        public long AllocationSize, Size;
        public uint Links;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileId { public ulong Serial; public Guid Id; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public char* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* Name;
        public uint Attributes;
        public nint SecurityDescriptor, QualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public nint Status; public nuint Information; }

    internal static Guid ResolveVolume(string drive)
    {
        var name = stackalloc char[64];
        if (GetDriveType(drive) != 3 || GetVolumeNameForVolumeMountPoint(drive, name, 64) == 0 ||
            !TryVolumeGuid(new string(name), out var volume) || GetDriveType(VolumePath(volume)) != 3)
            throw new ScanIoException(SkipReason.UnsupportedVolume);
        return volume;
    }

    internal static string VolumePath(Guid volume) => $@"\\?\Volume{{{volume:D}}}\";

    private static bool TryVolumeGuid(string path, out Guid volume)
    {
        volume = default;
        return path.Length == 49 && path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("}\\", StringComparison.Ordinal) && Guid.TryParseExact(path.AsSpan(11, 36), "D", out volume)
            && volume != Guid.Empty;
    }

    internal static SafeFileHandle OpenVolumeRoot(string path, bool metadataOnly)
    {
        var handle = CreateFile(path, metadataOnly ? AttributesAndSynchronize : ReadAndSynchronize, ShareReadOnly, 0, 3,
            OpenReparsePoint | OpenNoRecall | BackupSemantics, 0);
        if (!handle.IsInvalid)
            return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw Error(error);
    }

    internal static SafeFileHandle OpenRelative(SafeFileHandle parent, string component, bool exactName, bool metadataOnly,
        NodeAccess purpose)
    {
        fixed (char* name = component)
        {
            var length = checked((ushort)(component.Length * sizeof(char)));
            var text = new UnicodeString { Buffer = name, Length = length, MaximumLength = length };
            var attributes = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = parent.DangerousGetHandle(), Name = &text,
                Attributes = ObjDontReparse | (exactName ? 0u : ObjCaseInsensitive)
            };
            const uint FileOpen = 1, SynchronousIoNonalert = 0x20, CompleteIfOplocked = 0x100, OpenNoRecallNt = 0x0040_0000;
            const uint Delete = 0x0001_0000, NonDirectoryFile = 0x40;
            const uint ShareReadWriteDelete = 7, StatusSharingViolation = 0xC0000043;
            var access = purpose switch
            {
                NodeAccess.PermanentFile or NodeAccess.FolderDeleteSharingProbe => Delete | AttributesAndSynchronize,
                NodeAccess.ReviewedFolderFile or NodeAccess.ReviewedFolderDirectory => Delete | ReadAndSynchronize,
                _ => metadataOnly ? AttributesAndSynchronize : ReadAndSynchronize
            };
            // Action handles stay exclusive. A sharing probe offers all share modes
            // and requests DELETE access only to test compatibility; no delete-on-close.
            var share = purpose switch
            {
                NodeAccess.Read => ShareReadOnly,
                NodeAccess.FolderDeleteSharingProbe => ShareReadWriteDelete,
                _ => 0u
            };
            var status = NtCreateFile(out var value, access,
                &attributes, out _, 0,
                0, share, FileOpen,
                SynchronousIoNonalert | OpenReparsePoint | OpenNoRecallNt | CompleteIfOplocked |
                (purpose is NodeAccess.PermanentFile or NodeAccess.ReviewedFolderFile ? NonDirectoryFile : 0u), 0, 0);
            GC.KeepAlive(parent);
            if (status == 0x00000108) // STATUS_OPLOCK_BREAK_IN_PROGRESS: alternate success with a handle.
            {
                // A later query/read could wait for the other owner. Never pass this handle to a caller.
                using var unused = new SafeFileHandle(value, ownsHandle: true);
                throw new ScanIoException(SkipReason.OplockUnavailable);
            }
            if (status < 0)
            {
                if (purpose == NodeAccess.FolderDeleteSharingProbe && unchecked((uint)status) == StatusSharingViolation)
                    throw new DeleteSharingViolation();
                if (unchecked((uint)status) == 0xC000050B) // STATUS_REPARSE_POINT_ENCOUNTERED
                    throw new ScanIoException(SkipReason.ReparsePoint);
                if (unchecked((uint)status) == 0xC0000034) // STATUS_OBJECT_NAME_NOT_FOUND (single component)
                    throw new ScanIoException(SkipReason.ObjectUnavailable, notFound: true);
                throw Error((int)RtlNtStatusToDosError(status));
            }
            return new SafeFileHandle(value, ownsHandle: true);
        }
    }

    internal static bool IsNtfs(SafeFileHandle handle)
    {
        var name = stackalloc char[16];
        return GetVolumeInformationByHandle(handle, 0, 0, 0, 0, 0, name, 16) != 0 &&
            new string(name).Equals("NTFS", StringComparison.Ordinal);
    }

    internal static bool IsCaseSensitive(SafeFileHandle handle)
    {
        const int fileCaseSensitiveInformation = 71;
        uint flags;
        var status = NtQueryInformationFile(handle, out _, &flags, sizeof(uint), fileCaseSensitiveInformation);
        if (status < 0)
            throw Error((int)RtlNtStatusToDosError(status));
        return flags != 0;
    }

    internal static string FinalPath(SafeFileHandle handle)
    {
        var buffer = stackalloc char[ScanPath.MaxLength + 64];
        var length = GetFinalPathNameByHandle(handle, buffer, ScanPath.MaxLength + 64, 1); // normalized + volume GUID
        if (length == 0)
            throw Error(Marshal.GetLastPInvokeError());
        if (length >= ScanPath.MaxLength + 64)
            throw new ScanIoException(SkipReason.TraversalCapacity);
        return new string(buffer, 0, (int)length);
    }

    internal static bool FillEntries(SafeFileHandle handle, int informationClass, byte[] buffer)
    {
        fixed (byte* bytes = buffer)
        {
            if (GetFileInformationByHandleEx(handle, informationClass, bytes, (uint)buffer.Length) != 0)
                return true;
            var error = Marshal.GetLastPInvokeError();
            if (error == 18) // ERROR_NO_MORE_FILES
                return false;
            throw Error(error);
        }
    }

    internal static string ProfilesDirectory()
    {
        var path = stackalloc char[ScanPath.MaxLength + 1];
        uint length = ScanPath.MaxLength + 1;
        if (GetProfilesDirectory(path, ref length) == 0)
            throw Error(Marshal.GetLastPInvokeError());
        return new string(path);
    }

    internal static ScanIoException Error(int error) => new(error switch
    {
        5 or 32 or 33 or 65 or 1314 => SkipReason.AccessDenied,
        1920 or 1921 or 4390 or 4392 => SkipReason.ReparsePoint,
        _ => SkipReason.ObjectUnavailable
    }, nativeError: error);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveType(string root);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetVolumeNameForVolumeMountPoint(string drive, char* result, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW")]
    private static partial int GetVolumeInformationByHandle(SafeFileHandle handle, nint label, uint labelLength,
        nint serial, nint maximum, nint flags, char* fileSystem, uint fileSystemLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        void* output, uint outputLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle handle, char* result, uint length, uint flags);

    [LibraryImport("ntdll.dll")]
    private static partial int NtCreateFile(out nint handle, uint access, ObjectAttributes* attributes,
        out IoStatusBlock status, nint size, uint fileAttributes, uint share, uint disposition, uint options,
        nint ea, uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int status);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock status,
        void* output, uint length, int informationClass);

    [LibraryImport("userenv.dll", EntryPoint = "GetProfilesDirectoryW", SetLastError = true)]
    private static partial int GetProfilesDirectory(char* path, ref uint length);
}
