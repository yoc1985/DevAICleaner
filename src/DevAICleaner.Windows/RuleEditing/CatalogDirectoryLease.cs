using System.Runtime.InteropServices;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32.SafeHandles;

namespace DevAICleaner.Windows.RuleEditing;

// Keep the verified directory path anchored while allowing changes to directory entries.
internal sealed partial class CatalogDirectoryLease : IDisposable
{
    private const uint ListDirectory = 0x0001, ShareReadWrite = 0x0003, OpenExisting = 3;
    private const uint BackupSemantics = 0x0200_0000, OpenReparsePoint = 0x0020_0000;
    private const uint ReplaceExisting = 0x0001;
    private readonly List<SafeFileHandle> handles = [];

    private CatalogDirectoryLease() { }

    internal static CatalogDirectoryLease Acquire(NodeChain directory)
    {
        directory.Leaf.GuardChain();
        var lease = new CatalogDirectoryLease();
        try
        {
            foreach (var node in directory.Nodes)
            {
                var handle = CreateFile(node.FinalPath, ListDirectory, ShareReadWrite, 0,
                    OpenExisting, BackupSemantics | OpenReparsePoint, 0);
                lease.handles.Add(handle);
                if (handle.IsInvalid)
                    throw Native.Error(Marshal.GetLastPInvokeError());
                if (!Native.FinalPath(handle).Equals(node.FinalPath, StringComparison.Ordinal))
                    throw new IOException("The settings directory changed.");
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void Publish(string source, string destination, bool replace)
    {
        // A single rename on the verified volume; deliberately do not allow copy/delete fallback.
        if (!MoveFileEx(source, destination, replace ? ReplaceExisting : 0))
            throw Native.Error(Marshal.GetLastPInvokeError());
    }

    public void Dispose()
    {
        for (var i = handles.Count - 1; i >= 0; i--)
            handles[i].Dispose();
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string source, string destination, uint flags);
}
