using System.Collections.Immutable;
using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Directory shape at scan time only; neither producer provenance nor cleanup authority.
internal sealed record DotnetRestoreFolderObservation(string FullPath, string SearchRoot);

internal sealed record ManualProjectScanResult(ScanResult Scan, ImmutableArray<DotnetRestoreFolderObservation> ProjectFolders);
