using System.Collections.Immutable;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Directory shape at scan time only; neither producer provenance nor cleanup authority.
internal abstract record ProjectFolderObservation(string FullPath, string SearchRoot);
internal sealed record DotnetRestoreFolderObservation(string FullPath, string SearchRoot)
    : ProjectFolderObservation(FullPath, SearchRoot);
internal sealed record DotnetBuildFolderObservation(string FullPath, string SearchRoot)
    : ProjectFolderObservation(FullPath, SearchRoot);
internal sealed record NpmFolderObservation(string FullPath, string SearchRoot)
    : ProjectFolderObservation(FullPath, SearchRoot);

internal sealed record NpmScopeObservation(ImmutableArray<NpmFolderObservation> Folders,
    ImmutableDictionary<SkipReason, int> Omissions);

// Exact file bytes at inspection time, not producer identity or cleanup authority.
internal sealed record BuiltObjImportEvidence(string FullPath, string Sha256);
internal sealed record BuiltObjFrameworkAttributeEvidence(string FullPath, string Sha256);

internal sealed record ManualProjectScanResult(ScanResult Scan, ImmutableArray<ProjectFolderObservation> ProjectFolders)
{
    internal ImmutableDictionary<SkipReason, int> BuildOmissions { get; init; } = ImmutableDictionary<SkipReason, int>.Empty;
    internal NpmScopeObservation? Npm { get; init; }
    internal ImmutableArray<BuiltObjImportEvidence> BuiltObjImports { get; init; } = [];
    internal ImmutableArray<BuiltObjFrameworkAttributeEvidence> BuiltObjFrameworkAttributes { get; init; } = [];
}
