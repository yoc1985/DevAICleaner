using System.Collections.Immutable;
using System.Diagnostics;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

/// <summary>A read-only age observation, not provenance or cleanup authority.</summary>
public sealed record HarnessTemporaryFolder(string FullPath, DateTimeOffset NewestWriteTimeUtc, int FileCount);

public sealed record HarnessTemporaryFolderResult(ScanStatus Status, ImmutableArray<HarnessTemporaryFolder> Folders,
    int UnverifiedFolders, SkipReason? Reason = null);

public sealed class HarnessTemporaryFolderScan(ScanProtectionContext? context = null, ScanLimits? limits = null)
{
    private readonly ScanLimits budget = limits ?? new(12_000, 1_000, TimeSpan.FromSeconds(15));
    private readonly SemaphoreSlim worker = new(1, 1);

    public async Task<HarnessTemporaryFolderResult> InspectAsync(string root, DateTimeOffset cutoff,
        ScanSettings? restrictions = null, CancellationToken cancellationToken = default)
    {
        await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Inspect(root, cutoff, restrictions, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally { worker.Release(); }
    }

    private HarnessTemporaryFolderResult Inspect(string root, DateTimeOffset cutoff, ScanSettings? restrictions,
        CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var visited = 0;
        var unverified = 0;
        var folders = new List<HarnessTemporaryFolder>();
        if (!OperatingSystem.IsWindows())
            return Refuse(SkipReason.UnsupportedVolume);
        if (!ScanPath.TryParse(root, allowVolume: false, out var path))
            return Refuse(SkipReason.InvalidRoot);

        var ancestors = new Stack<WindowsNode>();
        try
        {
            Checkpoint();
            var volume = Native.ResolveVolume(path.Drive);
            Native.RequireManualDrive(path.Drive, volume);
            var environment = new ScanEnvironment(context, Checkpoint, scoped: true);
            var protection = environment.LoadPolicy(restrictions).Protection;
            // Only the existing exact Temp exception can pass profile protections. Everywhere
            // else both the explicit root and its descendants use the stricter profile policy.
            var requested = new PhysicalPath(volume, path.Parts);
            var mode = protection.TempRoot.Contains(requested) ? CleanMode.General : CleanMode.AiDev;
            if (protection.CheckRoot(requested, mode) is { } blocked)
                return Refuse(blocked);

            var parent = WindowsNode.OpenVolume(path.Drive, volume);
            ancestors.Push(parent);
            foreach (var part in path.Parts)
            {
                Checkpoint();
                parent = parent.Open(part);
                ancestors.Push(parent);
                if (!parent.Directory)
                    return Refuse(SkipReason.InvalidRoot);
                if (protection.IsHiddenScanComponent(parent, mode))
                    return Refuse(SkipReason.UnsafeFile);
            }
            if (protection.CheckRoot(PhysicalPath.Of(parent), mode) is { } physicalBlock)
                return Refuse(physicalBlock);
            Native.RequireManualDrive(path.Drive, parent.Identity.VolumeId);
            parent.RequireNoDirectoryDataStreams();
            foreach (var entry in parent.Entries(Checkpoint))
            {
                CountEntry();
                if (!entry.Directory)
                    continue;

                var fileCount = 0;
                var newest = DateTimeOffset.MinValue;
                try
                {
                    InspectEntry(parent, entry, ref fileCount, ref newest);
                }
                catch (ScanIoException ex)
                {
                    if (ex.Reason != SkipReason.NotOldEnough)
                        unverified++;
                    continue;
                }

                if (fileCount == 0)
                    continue;
                if (folders.Count == budget.MaxCandidates)
                    throw new BudgetExceeded(SkipReason.CandidateLimit);
                folders.Add(new(WindowsNode.Join(parent.FullPath, entry.Name), newest, fileCount));
            }
            Checkpoint();
            Native.RequireManualDrive(path.Drive, parent.Identity.VolumeId);
            parent.RequireNoDirectoryDataStreams();
            return new(ScanStatus.Complete, [.. folders.OrderBy(folder => folder.FullPath, StringComparer.OrdinalIgnoreCase)], unverified);

            void InspectEntry(WindowsNode directory, DirectoryEntry entry, ref int fileCount, ref DateTimeOffset newest)
            {
                Checkpoint();
                if (protection.CheckEntry(directory, entry, mode) is { } rejected)
                    throw new ScanIoException(rejected);
                using var node = directory.Open(entry.Name, entry.Id, exactName: true);
                if (node.Initial.Attributes != entry.Attributes)
                    throw new ScanIoException(SkipReason.ObjectChanged);

                if (node.Directory)
                {
                    node.RequireNoDirectoryDataStreams();
                    foreach (var descendant in node.Entries(Checkpoint))
                    {
                        CountEntry();
                        InspectEntry(node, descendant, ref fileCount, ref newest);
                    }
                    node.RequireNoDirectoryDataStreams();
                    return;
                }

                if (node.Initial.Links != 1)
                    throw new ScanIoException(SkipReason.UnsafeFile);
                node.RequireUnnamedStream();
                node.GuardChain();
                if (node.ReadStamp() != node.Initial)
                    throw new ScanIoException(SkipReason.ObjectChanged);
                var written = node.Initial.LastWriteUtc;
                if (written > cutoff)
                    throw new ScanIoException(SkipReason.NotOldEnough);
                if (written > newest)
                    newest = written;
                fileCount++;
            }
        }
        catch (BudgetExceeded ex)
        {
            token.ThrowIfCancellationRequested();
            return new(ScanStatus.Partial, [], unverified, ex.Reason);
        }
        catch (ScanPolicyException ex) { return Refuse(ex.Reason); }
        catch (ScanIoException ex) { return Refuse(ex.Reason); }
        finally
        {
            while (ancestors.TryPop(out var ancestor))
                ancestor.Dispose();
        }

        void Checkpoint()
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) >= budget.MaxElapsed)
                throw new BudgetExceeded(SkipReason.ElapsedLimit);
        }

        void CountEntry()
        {
            Checkpoint();
            if (++visited > budget.MaxEntries)
                throw new BudgetExceeded(SkipReason.EntryLimit);
        }

        HarnessTemporaryFolderResult Refuse(SkipReason reason)
        {
            token.ThrowIfCancellationRequested();
            return new(ScanStatus.Refused, [], 0, reason);
        }
    }

    private sealed class BudgetExceeded(SkipReason reason) : Exception
    {
        internal SkipReason Reason { get; } = reason;
    }
}
