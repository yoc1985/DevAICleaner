using System.Collections.Immutable;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.V1;

namespace DevAICleaner.Mcp.Contracts.CleanupDraft;

public enum CleanupAction { Recycle = 1, PermanentDelete }
public abstract record CleanupCall;
public sealed record CleanupSubmission(CleanupAction Action, OpaqueId ScanId, ImmutableArray<OpaqueId> CandidateIds) : CleanupCall;
public sealed record CleanupStatusQuery(OpaqueId RequestId) : CleanupCall;
public abstract record CleanupReply;
public sealed record CleanupReceipt(OpaqueId RequestId) : CleanupReply;
public sealed record CleanupCounts(int Succeeded, int Omitted, int Failed, int NotProcessed);
public sealed record CleanupStatus(OpaqueId RequestId, string State, CleanupCounts? Counts) : CleanupReply;

/// <summary>Provisional contract for isolated checks. This is not a negotiated production protocol.</summary>
public static class CleanupRequestContract
{
    private const string Submit = "cleaner_request_cleanup";
    private const string Status = "cleaner_cleanup_request_status";
    private const int CandidateLimit = Limits.ProposalIds;
    private sealed record SubmissionFields(string Action, OpaqueId ScanId, OpaqueId[] CandidateIds);

    public static CleanupCall ReadArguments(string operation, JsonElement payload)
    {
        CleanupCall call = operation switch
        {
            Submit => ReadSubmission(payload),
            Status => StrictJson.Read<CleanupStatusQuery>(payload),
            _ => throw Invalid()
        };
        Require(IsValid(call));
        return call;
    }

    public static bool IsValid(CleanupCall? call) => call switch
    {
        CleanupSubmission request => Enum.IsDefined(request.Action) && ContractValidation.IsId(request.ScanId.Value)
            && !request.CandidateIds.IsDefaultOrEmpty && request.CandidateIds.Length <= CandidateLimit
            && request.CandidateIds.All(id => ContractValidation.IsId(id.Value))
            && request.CandidateIds.Distinct().Count() == request.CandidateIds.Length,
        CleanupStatusQuery query => ContractValidation.IsId(query.RequestId.Value),
        _ => false
    };

    public static bool IsValid(CleanupStatus? status) => status is not null && ContractValidation.IsId(status.RequestId.Value) &&
        (status.State switch
        {
            "pending" or "expired" or "rejected" => status.Counts is null,
            "completed" => status.Counts is { Succeeded: >= 0, Omitted: >= 0, Failed: >= 0, NotProcessed: >= 0 } counts
                && (long)counts.Succeeded + counts.Omitted + counts.Failed + counts.NotProcessed is > 0 and <= CandidateLimit,
            _ => false
        });

    internal static string Operation(CleanupCall call) => call switch
    {
        CleanupSubmission => Submit,
        CleanupStatusQuery => Status,
        _ => throw Invalid()
    };

    internal static JsonElement WriteArguments(CleanupCall call)
    {
        Require(IsValid(call));
        return call switch
        {
            CleanupSubmission request => StrictJson.Element(new SubmissionFields(
                request.Action == CleanupAction.Recycle ? "recycle" : "permanentDelete",
                request.ScanId, request.CandidateIds.ToArray())),
            CleanupStatusQuery query => StrictJson.Element(query),
            _ => throw Invalid()
        };
    }

    internal static CleanupReply ReadResult(CleanupCall call, JsonElement payload)
    {
        CleanupReply reply = call switch
        {
            CleanupSubmission => StrictJson.Read<CleanupReceipt>(payload),
            CleanupStatusQuery => StrictJson.Read<CleanupStatus>(payload),
            _ => throw Invalid()
        };
        Require(Matches(call, reply));
        return reply;
    }

    internal static bool Matches(CleanupCall call, CleanupReply reply) => IsValid(call)
        && ((call, reply) switch
        {
            (CleanupSubmission, CleanupReceipt receipt) => ContractValidation.IsId(receipt.RequestId.Value),
            (CleanupStatusQuery query, CleanupStatus status) => query.RequestId == status.RequestId && IsValid(status),
            _ => false
        });

    internal static void Require(bool condition)
    {
        if (!condition)
            throw Invalid();
    }

    private static CleanupSubmission ReadSubmission(JsonElement payload)
    {
        // Check the list bound before materializing its IDs.
        Require(payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("candidateIds", out var ids)
            && ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() is > 0 and <= CandidateLimit);
        var fields = StrictJson.Read<SubmissionFields>(payload);
        var action = fields.Action switch
        {
            "recycle" => CleanupAction.Recycle,
            "permanentDelete" => CleanupAction.PermanentDelete,
            _ => throw Invalid()
        };
        return new(action, fields.ScanId, [.. fields.CandidateIds]);
    }

    private static JsonException Invalid() => new("Invalid draft cleanup message.");
}
