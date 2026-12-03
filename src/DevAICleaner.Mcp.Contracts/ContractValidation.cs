namespace DevAICleaner.Mcp.Contracts.V1;

public static class ContractValidation
{
    public static bool IsId(string? value) => IsHex(value, Limits.IdLength);
    public static bool IsNonce(string? value) => IsHex(value, Limits.NonceLength);

    // Display aliases only. Reject path punctuation, controls, bidi formatting and multiline text.
    public static bool IsLabel(string? value) => value is { Length: > 0 and <= Limits.LabelLength }
        && char.IsLetterOrDigit(value[0]) && char.IsLetterOrDigit(value[^1])
        && value.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-');

    public static Operation OperationOf(IArguments args) => args switch
    {
        ListRootsArgs => Operation.ListRoots,
        StartScanArgs => Operation.StartScan,
        ScanStatusArgs => Operation.ScanStatus,
        ListCandidatesArgs => Operation.ListCandidates,
        CancelScanArgs => Operation.CancelScan,
        PrepareCleanupArgs => Operation.PrepareCleanup,
        _ => throw new System.Text.Json.JsonException("Unsupported argument type.")
    };

    public static ErrorCode? Check(IArguments? args) => args switch
    {
        ListRootsArgs => null,
        StartScanArgs a => CheckIds(a.RootIds, Limits.SharedRoots)
            ?? (Enum.IsDefined(a.Mode) ? null : ErrorCode.INVALID_ARGUMENT),
        ScanStatusArgs a when IsId(a.ScanId.Value) => null,
        ListCandidatesArgs a when IsId(a.ScanId.Value) && (a.Cursor is null || IsId(a.Cursor.Value.Value)) => null,
        CancelScanArgs a when IsId(a.ScanId.Value) => null,
        PrepareCleanupArgs a when IsId(a.ScanId.Value) => CheckIds(a.CandidateIds, Limits.ProposalIds),
        _ => ErrorCode.INVALID_ARGUMENT
    };

    public static bool IsResult(Operation operation, IResult? result, DateTimeOffset now) => (operation, result) switch
    {
        (Operation.ListRoots, ListRootsResult { Roots: { Length: <= Limits.SharedRoots } roots }) =>
            roots.All(r => r is not null && IsId(r.Id.Value) && IsLabel(r.Label))
            && roots.Select(r => r.Id).Distinct().Count() == roots.Length,
        (Operation.StartScan, StartScanResult s) => IsId(s.ScanId.Value),
        (Operation.ScanStatus, ScanStatusResult { Scan: { } s }) => IsId(s.ScanId.Value) && Enum.IsDefined(s.State)
            && s.Visited is >= 0 and <= Limits.VisitedEntries && s.Candidates is >= 0 and <= Limits.Candidates
            && s.Omitted >= 0 && s.Omitted <= s.Visited && s.Candidates <= s.Visited - s.Omitted,
        (Operation.ListCandidates, ListCandidatesResult { Candidates: { Length: <= Limits.PageSize } items } c) =>
            (c.NextCursor is null || (items.Length > 0 && IsId(c.NextCursor.Value.Value)))
            && items.All(i => i is not null && IsId(i.Id.Value) && i.EstimatedBytes >= 0 && !i.RecyclingAvailable
                && Enum.IsDefined(i.Risk) && Enum.IsDefined(i.Rule) && Enum.IsDefined(i.Reason))
            && items.Select(i => i.Id).Distinct().Count() == items.Length,
        (Operation.CancelScan, CancelScanResult) => true,
        (Operation.PrepareCleanup, PrepareCleanupResult p) => IsId(p.ProposalId.Value)
            && p.SubmittedCount is > 0 and <= Limits.ProposalIds && p.ReviewableCount >= 0
            && p.ReviewableCount <= p.SubmittedCount && p.ExpiresAtUtc.Offset == TimeSpan.Zero
            && p.ExpiresAtUtc > now && p.ExpiresAtUtc - now <= Limits.ProposalLifetime,
        _ => false
    };

    public static bool MatchesRequest(IArguments args, IResult result) => (args, result) switch
    {
        (ScanStatusArgs a, ScanStatusResult s) => s.Scan.ScanId == a.ScanId,
        (PrepareCleanupArgs a, PrepareCleanupResult p) => p.SubmittedCount == a.CandidateIds.Length,
        _ => true
    };

    private static bool IsHex(string? value, int length) =>
        value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static ErrorCode? CheckIds(OpaqueId[]? ids, int max) => ids switch
    {
        { Length: > 0 } when ids.Length > max => ErrorCode.LIMIT_EXCEEDED,
        { Length: > 0 } when ids.All(id => IsId(id.Value)) && ids.Distinct().Count() == ids.Length => null,
        _ => ErrorCode.INVALID_ARGUMENT
    };
}
