namespace DevAICleaner.Core.ManualSelection;

/// <summary>Names and identities from a volume-root-to-parent, no-follow walk.</summary>
public readonly record struct ManualPathComponent(string Name, FileIdentity Identity, long CreationFileTime);

/// <summary>Metadata, not contents. Times are Windows file times.</summary>
public readonly record struct ManualFileMetadata(FileIdentity Identity, long CreationFileTime, long LastWriteFileTime,
    long ChangeFileTime, long Length, FileAttributes Attributes, uint LinkCount);
