namespace DevAICleaner.Mcp.Contracts.V1;

public static class Limits
{
    public const int Version = 1;
    public const string PipeName = "DevAICleaner.AgentAccess.v1";
    public const int FrameBytes = 64 * 1024;
    public const int RequestsPerWindow = 60;
    public const int AuthorizedChannels = 1;
    public const int ActiveScans = 1;
    public const int VisitedEntries = 100_000;
    public const int Candidates = 5_000;
    public const int RetainedResults = 1;
    public const int PageSize = 100;
    public const int PendingProposals = 1;
    public const int ProposalIds = 200;
    public const int SharedRoots = 100;
    public const int LabelLength = 48;
    public const int IdLength = 32;
    public const int NonceLength = 64;

    public static readonly TimeSpan RequestWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan PairingTime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ChallengeTime = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ExchangeTime = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ScanTime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ProposalLifetime = TimeSpan.FromMinutes(10);
}

public enum ErrorCode { APP_UNAVAILABLE, ACCESS_DENIED, INVALID_ARGUMENT, STALE_SCAN, LIMIT_EXCEEDED }
public enum ScanMode { Development, General }
public enum ScanState { Running, Complete, Partial, Cancelled, Failed }
public enum CandidateRisk { Low, Medium, High, Unverified }
public enum CandidateRule { DotnetObj, UserTempFiles }
public enum CandidateReason { InspectionOnly, RecognizedArtifact, StaleTemporaryFile }
public enum Operation { ListRoots, StartScan, ScanStatus, ListCandidates, CancelScan, PrepareCleanup }
public enum FrameKind { Hello, Accepted, Rejected, Challenge, ChallengeResponse, Ready, Request, Reply }

// Minted by the desktop; the gateway only checks canonical syntax. IDs carry no authority.
public readonly record struct OpaqueId(string Value);
public sealed record Root(OpaqueId Id, string Label);
public sealed record Scan(OpaqueId ScanId, ScanState State, int Visited, int Candidates, int Omitted);
public sealed record Candidate(OpaqueId Id, long EstimatedBytes, CandidateRisk Risk, CandidateRule Rule,
    CandidateReason Reason, bool RecyclingAvailable);

public interface IArguments;
public sealed record ListRootsArgs : IArguments;
public sealed record StartScanArgs(OpaqueId[] RootIds, ScanMode Mode) : IArguments;
public sealed record ScanStatusArgs(OpaqueId ScanId) : IArguments;
public sealed record ListCandidatesArgs(OpaqueId ScanId, OpaqueId? Cursor = null) : IArguments;
public sealed record CancelScanArgs(OpaqueId ScanId) : IArguments;
public sealed record PrepareCleanupArgs(OpaqueId ScanId, OpaqueId[] CandidateIds) : IArguments;

public interface IResult;
public sealed record ListRootsResult(Root[] Roots) : IResult;
public sealed record StartScanResult(OpaqueId ScanId) : IResult;
public sealed record ScanStatusResult(Scan Scan) : IResult;
public sealed record ListCandidatesResult(Candidate[] Candidates, OpaqueId? NextCursor) : IResult;
public sealed record CancelScanResult(bool CancellationRequested) : IResult;
public sealed record PrepareCleanupResult(OpaqueId ProposalId, int SubmittedCount, int ReviewableCount,
    DateTimeOffset ExpiresAtUtc) : IResult;

public sealed class Outcome<T> where T : class, IResult
{
    private Outcome(T? value, ErrorCode? error) => (Value, Error) = (value, error);
    public T? Value { get; }
    public ErrorCode? Error { get; }
    public static Outcome<T> Success(T value) => new(value, null);
    public static Outcome<T> Failure(ErrorCode error) => new(null, error);
}

// PrepareCleanup only submits IDs for local review. It does not select, grant, authorize or execute.
public interface IAppGateway
{
    Task<Outcome<ListRootsResult>> ListRootsAsync(ListRootsArgs args, CancellationToken token);
    Task<Outcome<StartScanResult>> StartScanAsync(StartScanArgs args, CancellationToken token);
    Task<Outcome<ScanStatusResult>> ScanStatusAsync(ScanStatusArgs args, CancellationToken token);
    Task<Outcome<ListCandidatesResult>> ListCandidatesAsync(ListCandidatesArgs args, CancellationToken token);
    Task<Outcome<CancelScanResult>> CancelScanAsync(CancelScanArgs args, CancellationToken token);
    Task<Outcome<PrepareCleanupResult>> PrepareCleanupAsync(PrepareCleanupArgs args, CancellationToken token);
}
