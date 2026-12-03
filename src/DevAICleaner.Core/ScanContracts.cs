using System.Collections.Immutable;

namespace DevAICleaner.Core;

public enum CleanMode { AiDev, General }
public enum RiskLevel { Low, Medium, High }
public enum CandidateKind { RecognizedDotnetIntermediate, StaleUserTemporaryFile, InspectionOnly }
public enum ScanStatus { Complete, Partial, Cancelled, Refused }

public enum SkipReason
{
    InvalidRoot, UnsupportedVolume, OutsideRuleScope, ProtectedPath, RuleDisabled, SettingsUnavailable,
    CatalogUnavailable, ProtectionUnavailable, DuplicateRoot, DuplicateObject, AmbiguousPath, ReparsePoint,
    AccessDenied, ObjectUnavailable, ObjectChanged, UnsafeFile, UnsupportedTemporaryName, NotOldEnough,
    GitMetadata, GitUnverified, TrackedByGit, NestedRepository, MissingProjectContext, UnclassifiedArtifact,
    EntryLimit, CandidateLimit, ElapsedLimit, Cancelled, SnapshotChanged, IncompleteScan,
    TraversalCapacity, OplockUnavailable, ArtifactProvenanceUnverified, ScanBusy, CustomRuleInspection
}

public sealed class ScanLimits
{
    public static ScanLimits Default { get; } = new(100_000, 5_000, TimeSpan.FromMinutes(10));

    public ScanLimits(int maxEntries, int maxCandidates, TimeSpan maxElapsed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEntries, 100_000);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCandidates);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxCandidates, 5_000);
        if (maxElapsed <= TimeSpan.Zero || maxElapsed > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(maxElapsed));
        MaxEntries = maxEntries;
        MaxCandidates = maxCandidates;
        MaxElapsed = maxElapsed;
    }

    public int MaxEntries { get; }
    public int MaxCandidates { get; }
    public TimeSpan MaxElapsed { get; }
}

public sealed class ScanRequest
{
    public ScanRequest(CleanMode mode, IEnumerable<string> roots, ScanSettings? settings = null, ScanLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        Roots = [.. roots.Take(129)];
        if (Roots.Length is 0 or > 128)
            throw new ArgumentException("Supply between 1 and 128 explicit roots.", nameof(roots));
        Mode = mode;
        Settings = settings;
        Limits = limits ?? ScanLimits.Default;
    }

    public CleanMode Mode { get; }
    public ImmutableArray<string> Roots { get; }
    public ScanSettings? Settings { get; }
    public ScanLimits Limits { get; }
}

public readonly record struct FileIdentity(Guid VolumeId, ulong VolumeSerial, Guid FileId);

/// <summary>An observation, not an authorization or a capability to recycle.</summary>
public sealed class CleanItem
{
    internal CleanItem(string fullPath, ScanRule rule, CandidateKind kind, FileIdentity identity,
        long estimatedBytes, DateTimeOffset lastWriteTimeUtc, string snapshot, SkipReason? inspectionReason,
        bool isDirectory = false)
    {
        FullPath = fullPath;
        Rule = rule;
        Kind = kind;
        Identity = identity;
        EstimatedBytes = estimatedBytes;
        LastWriteTimeUtc = lastWriteTimeUtc;
        Snapshot = snapshot;
        InspectionReason = inspectionReason;
        IsDirectory = isDirectory;
    }

    public string Name => Path.GetFileName(FullPath);
    public string FullPath { get; }
    public ScanRule Rule { get; }
    public CandidateKind Kind { get; }
    public FileIdentity Identity { get; }
    public long EstimatedBytes { get; }
    public DateTimeOffset LastWriteTimeUtc { get; }
    public SkipReason? InspectionReason { get; }
    public bool IsDirectory { get; }
    public bool RecyclingAvailable => false;
    internal string Snapshot { get; }
}

public readonly record struct ScanProgress(int EntriesVisited, int CandidatesFound, TimeSpan Elapsed);

public enum ManualScopeKind { Folders, Volumes, WholeComputer }

/// <summary>Local inspection only. Selections are folders or DOS volume roots, never agent grants.</summary>
public sealed class ManualScanRequest
{
    public ManualScanRequest(CleanMode mode, ManualScopeKind scope, IEnumerable<string>? selections = null,
        ScanSettings? settings = null, ScanLimits? limits = null)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope));
        Selections = selections is null ? [] : [.. selections.Take(129)];
        if (scope == ManualScopeKind.WholeComputer ? !Selections.IsEmpty : Selections.Length is 0 or > 128)
            throw new ArgumentException("Supply 1–128 explicit selections, or none for the whole computer.", nameof(selections));
        Mode = mode;
        Scope = scope;
        Settings = settings;
        Limits = limits ?? ScanLimits.Default;
    }

    public CleanMode Mode { get; }
    public ManualScopeKind Scope { get; }
    public ImmutableArray<string> Selections { get; }
    public ScanSettings? Settings { get; }
    public ScanLimits Limits { get; }
}

public readonly record struct ManualRootSelection(string Selection, string? SearchPath, SkipReason? Omission);
public readonly record struct ManualScanProgress(ScanProgress Totals, string? Selection, int RootIndex, int RootCount);

public sealed class ScanResult
{
    internal ScanResult(ScanStatus status, ImmutableArray<CleanItem> items, ImmutableDictionary<SkipReason, int> omissions,
        ScanProgress progress, long estimatedBytes)
    {
        Status = status;
        Items = items;
        Omissions = omissions;
        Progress = progress;
        EstimatedBytes = estimatedBytes;
    }

    public ScanStatus Status { get; }
    public ImmutableArray<CleanItem> Items { get; }
    public ImmutableDictionary<SkipReason, int> Omissions { get; }
    public ScanProgress Progress { get; }
    public int EntriesVisited => Progress.EntriesVisited;
    public long EstimatedBytes { get; }
}

public readonly record struct ScanRevalidation(bool IsCurrent, SkipReason? Reason);

public interface IReadOnlyScanner
{
    Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default,
        IProgress<ScanProgress>? progress = null);

    Task<ScanRevalidation> RevalidateAsync(ScanRequest request, CleanItem item,
        CancellationToken cancellationToken = default);
}
