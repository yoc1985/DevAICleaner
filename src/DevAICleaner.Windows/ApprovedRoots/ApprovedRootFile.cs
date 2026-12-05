using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Windows.ApprovedRoots;

internal sealed record RegistryContents(RegistryRevision Revision, ImmutableArray<ApprovedRoot> Roots);

internal sealed class ApprovedRootFile
{
    private const string RegistryName = "approved-roots.json";
    private const string LockName = "approved-roots.lock";
    private readonly ScanPath settings;

    internal ApprovedRootFile(string settingsDirectory)
    {
        if (!ApprovedRootJson.TryCanonical(settingsDirectory, out settings) ||
            settings.Value.Length > ScanPath.MaxLength - 64 || settings.Parts.Length >= ScanPath.MaxDepth)
            throw new ArgumentException("Expected a bounded canonical settings directory.", nameof(settingsDirectory));
    }

    internal string Location => settings.Value;

    internal NodeChain? OpenDirectory(Action checkpoint)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        Native.RequireManualDrive(settings.Drive);
        var volume = Native.ResolveVolume(settings.Drive);
        try { return OpenExactDirectory(settings, volume, checkpoint); }
        catch (ScanIoException ex) when (ex.NotFound)
        {
            // Only a missing leaf qualifies as first use. A missing/moved ancestor, alias
            // or reparse is an unavailable location, not an empty authority source.
            using var parent = OpenExactDirectory(ParentPath(), volume, checkpoint);
            using var leaf = OpenChild(parent.Leaf, settings.Parts[^1]);
            if (leaf is not null)
                throw new IOException("The registry directory changed.");
            return null;
        }
    }

    internal NodeChain CreateDirectory(Action checkpoint)
    {
        Native.RequireManualDrive(settings.Drive);
        var volume = Native.ResolveVolume(settings.Drive);
        using var parent = OpenExactDirectory(ParentPath(), volume, checkpoint);
        parent.Leaf.GuardChain();
        checkpoint();
        Directory.CreateDirectory(WindowsNode.Join(parent.Leaf.FinalPath, settings.Parts[^1]));
        return OpenExactDirectory(settings, volume, checkpoint);
    }

    private ScanPath ParentPath() => new(Path.GetDirectoryName(settings.Value)!, settings.Parts[..^1]);

    private static NodeChain OpenExactDirectory(ScanPath path, Guid volume, Action checkpoint)
    {
        var chain = NodeChain.Open(path, volume, checkpoint);
        if (chain.Leaf.Directory && chain.Leaf.FullPath == path.Value)
            return chain;
        chain.Dispose();
        throw new IOException("Expected an unambiguous directory for the registry.");
    }

    internal DirectoryEvidence EvidenceOf(NodeChain directory)
    {
        Native.RequireManualDrive(settings.Drive, directory.Leaf.Identity.VolumeId);
        directory.Leaf.GuardChain();
        directory.Leaf.RequireLiveFileIdentity();
        return new(directory.Leaf.Identity, directory.Leaf.Initial.Created);
    }

    internal RegistryContents Read(NodeChain? directory, Action checkpoint)
    {
        checkpoint();
        if (directory is null)
            return new(default, []);
        var evidence = EvidenceOf(directory);
        using var file = OpenChild(directory.Leaf, RegistryName);
        if (file is null)
            return new(new(evidence, null, null), []);
        var bytes = ReadFile(file, RegistryName, checkpoint);
        return new(new(evidence, file.Identity, Fingerprint(bytes)), ApprovedRootJson.Read(bytes));
    }

    internal RegistryRevision? Write(NodeChain directory, RegistryRevision expected, ImmutableArray<ApprovedRoot> roots,
        Action beforeCommit, Action checkpoint)
    {
        using var anchors = CatalogDirectoryLease.Acquire(directory);
        var folder = directory.Leaf;
        EvidenceOf(directory);
        // CREATE_NEW under the pinned parent cannot open a preexisting link/file. Only
        // the winning handle can release this lock; it is removed on handle close.
        using var writeLock = new FileStream(WindowsNode.Join(folder.FinalPath, LockName), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        if (Read(directory, checkpoint).Revision != expected)
            return null;
        var bytes = ApprovedRootJson.Write(roots);
        var tempName = $"approvals-{Guid.NewGuid():N}.tmp";
        var temporary = WindowsNode.Join(folder.FinalPath, tempName);
        var destination = WindowsNode.Join(folder.FinalPath, RegistryName);
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            beforeCommit();
            if (Read(directory, checkpoint).Revision != expected)
                return null;
            FileIdentity id;
            using (var temp = folder.Open(tempName, exactName: true))
            {
                if (!ReadFile(temp, tempName, checkpoint).AsSpan().SequenceEqual(bytes))
                    throw new IOException("The staged registry changed.");
                id = temp.Identity;
            }
            EvidenceOf(directory);
            checkpoint();
            // Release scanner sharing before rename; the write-sharing, no-delete
            // ancestor lease and cooperative lock remain held through publication.
            directory.Dispose();
            CatalogDirectoryLease.Publish(temporary, destination, replace: expected.File is not null);
            created = false;
            return new(expected.Directory, id, Fingerprint(bytes));
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ApprovedRootRegistry.IsUnavailable(ex)) { }
            }
        }
    }

    private static WindowsNode? OpenChild(WindowsNode parent, string name)
    {
        try { return parent.Open(name); }
        catch (ScanIoException ex) when (ex.NotFound) { return null; }
    }

    private static byte[] ReadFile(WindowsNode file, string name, Action checkpoint)
    {
        if (!file.Name.Equals(name, StringComparison.Ordinal) ||
            (file.Initial.Attributes & WindowsNode.UnsafeFileAttributes) != 0)
            throw new IOException("Unsafe registry file.");
        if (file.Initial.Size > ApprovedRootJson.MaxBytes)
            throw new JsonException();
        return file.ReadStableBytes(ApprovedRootJson.MaxBytes, checkpoint);
    }

    private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
