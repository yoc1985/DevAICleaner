using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Core.ManualSelection;
using DevAICleaner.Windows.ApprovedRoots;

namespace DevAICleaner.Windows.ManualSelection;

/// <summary>
/// A point-in-time read for a caller-picked file, separate from scan findings. No cleanup authority.
/// The local Git check does not establish that the file is unversioned.
/// </summary>
public sealed class ManualFileEvidence
{
    internal ManualFileEvidence(ScanResult observation, ApprovedRootSelection source, string fullPath,
        ImmutableArray<ManualPathComponent> ancestors, ManualFileMetadata metadata) =>
        (Observation, Source, FullPath, Ancestors, Metadata) = (observation, source, fullPath, ancestors, metadata);

    public ScanResult Observation { get; }
    public ApprovedRootSelection Source { get; }
    public string FullPath { get; }
    public ImmutableArray<ManualPathComponent> Ancestors { get; }
    public ManualFileMetadata Metadata { get; }
}

public readonly record struct ManualFileCheck(ManualFileEvidence? Evidence, SkipReason? Failure);
