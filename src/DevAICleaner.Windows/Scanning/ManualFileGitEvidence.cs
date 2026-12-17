using DevAICleaner.Core;

namespace DevAICleaner.Windows.Scanning;

// Local repository observation only; neither an authorization nor a lock.
internal sealed record ManualFileGitEvidence(FileIdentity Project, FileIdentity Worktree, FileIdentity Candidate,
    string RepositoryRelativePath, string MetadataDigest);
