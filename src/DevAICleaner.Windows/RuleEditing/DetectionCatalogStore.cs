using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Windows.RuleEditing;

public enum CatalogStatus { Ready, InvalidData, UnsupportedVersion, Unavailable, Conflict, InvalidEdit }
public enum CatalogSource { FactoryDefaults, LegacyV1, Version2 }

public sealed class CatalogStoreResult
{
    internal CatalogStoreResult(CatalogStatus status, CatalogSnapshot? snapshot = null) =>
        (Status, Snapshot) = (status, snapshot);

    public CatalogStatus Status { get; }
    /// <summary>Present only on success. Never substitute defaults for an error.</summary>
    public CatalogSnapshot? Snapshot { get; }
}

public sealed class CatalogSnapshot
{
    internal CatalogSnapshot(DetectionCatalog catalog, CatalogSource source, string directory, CatalogRevision revision) =>
        (Catalog, Source, Directory, Revision) = (catalog, source, directory, revision);

    public DetectionCatalog Catalog { get; }
    public CatalogSource Source { get; }

    /// <summary>Compares both preference files, not just the editable rules.</summary>
    public bool IsSameRevision(CatalogSnapshot? other) => other is not null && Revision == other.Revision
        && Directory.Equals(other.Directory, StringComparison.OrdinalIgnoreCase);

    internal string Directory { get; }
    internal CatalogRevision Revision { get; }
}

internal readonly record struct CatalogRevision(string? Legacy, string? Version2);

/// <summary>Per-user, manual-only preferences. The legacy settings file is read but never modified.</summary>
public sealed class DetectionCatalogStore
{
    public const int MaxCatalogBytes = 524_288;
    private const string LegacyName = "settings.json";
    private const string CatalogName = "detection-catalog.json";
    private const string LockName = "detection-catalog.lock";
    private static readonly Action NoCheckpoint = () => { };
    private readonly ScanPath settingsDirectory;

    /// <summary>Pass an absolute local settings directory for isolated fixtures.</summary>
    public DetectionCatalogStore(string settingsDirectory)
    {
        if (!ScanPath.TryParse(settingsDirectory, allowVolume: false, out this.settingsDirectory)
            || this.settingsDirectory.Value.Length > ScanPath.MaxLength - 64
            || this.settingsDirectory.Parts.Length >= ScanPath.MaxDepth)
            throw new ArgumentException("Expected a bounded absolute local settings directory.", nameof(settingsDirectory));
    }

    public static DetectionCatalogStore ForCurrentUser()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        return new(Path.Combine(local, "DevAICleaner"));
    }

    /// <summary>
    /// Opening never writes. Pass the last usable snapshot when refreshing: disappearance of
    /// previously loaded preferences is then a conflict, not a transition back to defaults.
    /// </summary>
    public CatalogStoreResult Open(CatalogSnapshot? previous = null) => ReportReadFailure(() =>
    {
        if (previous is not null && !previous.Directory.Equals(settingsDirectory.Value, StringComparison.OrdinalIgnoreCase))
            return new(CatalogStatus.Conflict);
        using var directory = OpenDirectory(create: false);
        var current = Read(directory, legacy: null);
        if (previous is not null && !PreservesPreviousRestrictions(previous, current))
            return new(CatalogStatus.Conflict);
        return new(CatalogStatus.Ready, current);
    });

    /// <summary>
    /// Saves a draft against the exact two-file revision it was opened from. All store writers
    /// cooperate via an exclusive file handle; the target is replaced by a single same-directory rename.
    /// </summary>
    public CatalogStoreResult Save(CatalogSnapshot expected, DetectionCatalog draft)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(draft);
        if (!string.Equals(expected.Directory, settingsDirectory.Value, StringComparison.OrdinalIgnoreCase))
            return new(CatalogStatus.Conflict);

        return ReportReadFailure(() => SaveCore(expected, draft));
    }

    private CatalogStoreResult SaveCore(CatalogSnapshot expected, DetectionCatalog draft)
    {
        using var directory = OpenDirectory(create: true)!;
        using var writeLock = AcquireWriteLock(directory.Leaf);
        using var legacy = OpenFile(directory, LegacyName);
        var current = Read(directory, legacy);
        if (!expected.IsSameRevision(current))
            return new(CatalogStatus.Conflict);

        // A draft only controls editor fields. Even a draft from another catalog cannot discard
        // the exclusion floor loaded under the lock.
        DetectionCatalog validated;
        byte[] bytes;
        try
        {
            validated = current.Catalog.WithAdditionalProtectedPaths(draft.AdditionalProtectedPaths)
                .WithRules(draft.Rules);
            bytes = CatalogJson.Write(validated);
            if (bytes.Length > MaxCatalogBytes)
                return new(CatalogStatus.InvalidEdit);
        }
        catch (ArgumentException)
        {
            return new(CatalogStatus.InvalidEdit);
        }

        var temp = WindowsNode.Join(directory.Leaf.FinalPath, $"catalog-{Guid.NewGuid():N}.tmp");
        var destination = WindowsNode.Join(directory.Leaf.FinalPath, CatalogName);
        var published = new CatalogSnapshot(validated, CatalogSource.Version2, settingsDirectory.Value,
            new(current.Revision.Legacy, Fingerprint(bytes)));
        using var anchors = CatalogDirectoryLease.Acquire(directory);
        var tempCreated = false;
        try
        {
            directory.Leaf.GuardChain();
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tempCreated = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            // Detect changes during the write as well. The lease on a present v1 file disallows
            // write/delete; v2 must be closed immediately before the atomic rename on Windows.
            if (!current.IsSameRevision(Read(directory, legacy)))
                return new(CatalogStatus.Conflict);
            directory.Leaf.GuardChain();
            // The scanner's stricter read-only sharing blocks rename in this directory.
            // Keep the write-sharing, no-delete ancestor handles across publication.
            directory.Dispose();
            CatalogDirectoryLease.Publish(temp, destination, replace: current.Revision.Version2 is not null);
            tempCreated = false;
            return new(CatalogStatus.Ready, published);
        }
        finally
        {
            if (tempCreated)
                TryRemoveTemp(temp);
        }
    }

    private CatalogSnapshot Read(NodeChain? directory, WindowsNode? legacy)
    {
        // If v1 was absent when the caller obtained its lease, check again on every read so
        // an arriving legacy preference cannot be overlooked in the pre-publication check.
        using var newlyPresent = legacy is null ? OpenFile(directory, LegacyName) : null;
        var legacyBytes = ReadBytes(legacy ?? newlyPresent, ScanSettings.MaxJsonBytes);
        var restrictions = legacyBytes is null ? ScanSettings.Default : CatalogJson.ReadLegacy(legacyBytes);
        using var version2 = OpenFile(directory, CatalogName);
        var bytes = ReadBytes(version2, MaxCatalogBytes);
        var catalog = bytes is null ? DetectionCatalog.FromLegacy(restrictions) : CatalogJson.Read(bytes, restrictions);
        var source = bytes is not null ? CatalogSource.Version2 :
            legacyBytes is not null ? CatalogSource.LegacyV1 : CatalogSource.FactoryDefaults;
        return new(catalog, source, settingsDirectory.Value, new(Fingerprint(legacyBytes), Fingerprint(bytes)));
    }

    private static bool PreservesPreviousRestrictions(CatalogSnapshot previous, CatalogSnapshot current)
    {
        if (current.Source < previous.Source)
            return false;
        var before = previous.Catalog.InheritedRestrictions;
        var after = current.Catalog.InheritedRestrictions;
        return !before.ProtectedPaths.Except(after.ProtectedPaths, StringComparer.OrdinalIgnoreCase).Any()
            && !before.DisabledRuleIds.Except(after.DisabledRuleIds, StringComparer.Ordinal).Any();
    }

    private static CatalogStoreResult ReportReadFailure(Func<CatalogStoreResult> operation)
    {
        try { return operation(); }
        catch (UnsupportedCatalogVersionException) { return new(CatalogStatus.UnsupportedVersion); }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return new(CatalogStatus.InvalidData); }
        catch (Exception ex) when (IsIoFailure(ex)) { return new(CatalogStatus.Unavailable); }
    }

    private NodeChain? OpenDirectory(bool create)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var volume = Native.ResolveVolume(settingsDirectory.Drive);
        return OpenDirectory(settingsDirectory, volume, create);
    }

    private static NodeChain? OpenDirectory(ScanPath path, Guid volume, bool create)
    {
        NodeChain chain;
        try { chain = NodeChain.Open(path, volume, NoCheckpoint); }
        catch (ScanIoException ex) when (ex.NotFound)
        {
            if (!create || path.Parts.Length == 0)
                return null;
            var parentPath = new ScanPath(Path.GetDirectoryName(path.Value)!, path.Parts[..^1]);
            using var parent = OpenDirectory(parentPath, volume, create: true)!;
            parent.Leaf.GuardChain();
            Directory.CreateDirectory(WindowsNode.Join(parent.Leaf.FinalPath, path.Parts[^1]));
            chain = NodeChain.Open(path, volume, NoCheckpoint);
        }
        if (chain.Leaf.Directory)
            return chain;
        chain.Dispose();
        throw new IOException("The settings directory is not a directory.");
    }

    private static WindowsNode? OpenFile(NodeChain? directory, string name)
    {
        try { return directory?.Leaf.Open(name); }
        catch (ScanIoException ex) when (ex.NotFound) { return null; }
    }

    private static byte[]? ReadBytes(WindowsNode? file, int maximum)
    {
        if (file is null)
            return null;
        if (file.Initial.Size > maximum)
            throw new JsonException("Settings exceed the size limit.");
        return file.ReadStableBytes(maximum, NoCheckpoint);
    }

    private static FileStream AcquireWriteLock(WindowsNode directory)
    {
        directory.GuardChain();
        var path = WindowsNode.Join(directory.FinalPath, LockName);
        try { CheckLockAttributes(path); }
        catch (FileNotFoundException) { }
        var handle = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            CheckLockAttributes(path);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void CheckLockAttributes(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | WindowsNode.UnsafeAttributes)) != 0)
            throw new IOException("Unsafe catalog lock file.");
    }

    private static void TryRemoveTemp(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (IsIoFailure(ex)) { /* Unique temp files are never read as settings. */ }
    }

    private static bool IsIoFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ScanIoException or PlatformNotSupportedException;

    private static string? Fingerprint(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
}
