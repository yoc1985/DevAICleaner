using System.Runtime.InteropServices;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Only the internal fixture inventory may map a volume label to a disposable subdirectory.
internal readonly record struct ManualVolume(string Label, string? Root);
internal sealed record ManualMountedVolume(string VolumeName, Guid? VolumeId, IReadOnlyList<string> Paths);
internal sealed record ManualVolumeSnapshot(IReadOnlyList<ManualVolume> Drives, IReadOnlyList<ManualMountedVolume> Mounts)
{
    internal const int Limit = 128;
}

internal static unsafe partial class Native
{
    private const int NoMoreVolumes = 18;

    internal static ManualVolumeSnapshot SnapshotManualVolumes(Action checkpoint)
    {
        List<ManualVolume> drives = [];
        List<ManualMountedVolume> mounts = [];
        // Logical drives include inaccessible, removable, and network entries. Keep the labels
        // for the preview; never open a non-fixed DOS mapping during root validation.
        foreach (var drive in DriveInfo.GetDrives())
        {
            checkpoint();
            drives.Add(new(drive.Name, drive.Name));
        }

        // Keep Mount Manager's records separate from the process's DOS drives. A mount
        // path (even a drive letter) is only metadata, never a path to open from this list.
        var name = stackalloc char[64];
        var paths = new char[32_768];
        var handle = FindFirstVolume(name, 64);
        if (handle == -1)
        {
            if (Marshal.GetLastPInvokeError() == NoMoreVolumes)
                return new(drives, mounts);
            throw new ScanIoException(SkipReason.ObjectUnavailable);
        }

        try
        {
            for (var index = 0; ; index++)
            {
                checkpoint();
                if (index >= ManualVolumeSnapshot.Limit)
                    throw new ScanIoException(SkipReason.TraversalCapacity);
                var volumeName = new string(name);
                string[] mappings = [];
                fixed (char* buffer = paths)
                {
                    if (GetVolumePathNamesForVolumeName(volumeName, buffer, (uint)paths.Length, out var length) != 0
                        && length <= (uint)paths.Length)
                        mappings = new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                            .Take(ManualVolumeSnapshot.Limit + 1).ToArray();
                }
                // With missing or unreadable path metadata, retain at least the volume name.
                mounts.Add(new(volumeName, TryVolumeGuid(volumeName, out var id) ? id : null, mappings));
                checkpoint();
                if (FindNextVolume(handle, name, 64) != 0)
                    continue;
                if (Marshal.GetLastPInvokeError() != NoMoreVolumes)
                    throw new ScanIoException(SkipReason.ObjectUnavailable);
                break;
            }
        }
        finally { FindVolumeClose(handle); }

        return new(drives, mounts);
    }

    internal static void RequireManualDrive(string drive, Guid? expected = null)
    {
        var volume = ResolveVolume(drive);
        if (expected is { } known && volume != known)
            throw new ScanIoException(SkipReason.ObjectChanged);

        // The DOS device for a real root and that for its volume GUID must name the same
        // device. This also rejects SUBST to a folder, including aliases on a fixed disk.
        var alias = CurrentDosDevice(drive[..2]);
        var target = CurrentDosDevice($"Volume{{{volume:D}}}");
        if (!alias.Equals(target, StringComparison.OrdinalIgnoreCase))
            throw new ScanIoException(SkipReason.UnsupportedVolume);
    }

    private static string CurrentDosDevice(string name)
    {
        var buffer = stackalloc char[4096];
        var count = QueryDosDevice(name, buffer, 4096);
        if (count == 0 || count > 4096)
            throw new ScanIoException(SkipReason.UnsupportedVolume);
        var mapping = new ReadOnlySpan<char>(buffer, (int)count);
        var end = mapping.IndexOf('\0'); // first mapping is current, others may be prior mappings
        if (end <= 0)
            throw new ScanIoException(SkipReason.UnsupportedVolume);
        return mapping[..end].ToString();
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", SetLastError = true)]
    private static partial nint FindFirstVolume(char* volumeName, uint size);
    [LibraryImport("kernel32.dll", EntryPoint = "FindNextVolumeW", SetLastError = true)]
    private static partial int FindNextVolume(nint handle, char* volumeName, uint size);
    [LibraryImport("kernel32.dll", EntryPoint = "FindVolumeClose")]
    private static partial int FindVolumeClose(nint handle);
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetVolumePathNamesForVolumeName(string volumeName, char* paths, uint size, out uint used);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDevice(string name, char* path, uint size);
}
