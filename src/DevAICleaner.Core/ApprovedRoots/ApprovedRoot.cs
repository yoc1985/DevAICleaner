namespace DevAICleaner.Core.ApprovedRoots;

/// <summary>Saved inspection selection, not authority to traverse or modify the filesystem.</summary>
internal sealed record ApprovedRoot(Guid Id, string Path, FileIdentity Identity, long Created);
