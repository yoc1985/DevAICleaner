using System.Collections.Immutable;
using System.Text.Json;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;

namespace DevAICleaner.Mcp;

internal sealed record CleanupScope(OpaqueId SessionId, OpaqueId ScanOwner, OpaqueId ScanId, bool IsLive,
    bool IsComplete, ImmutableArray<OpaqueId> RecycleCandidates, ImmutableArray<OpaqueId> PermanentCandidates);
internal sealed record CleanupStatusSnapshot(OpaqueId SessionId, CleanupStatus Status);

internal static class CleanupRequestAdmission
{
    internal static CleanupCall Parse(string operation, JsonElement payload) =>
        CleanupRequestContract.ReadArguments(operation, payload);

    // The host-side snapshot supplies action-specific candidates already proven within the
    // granted roots. Never derive these facts from a submitted payload, even in a draft.
    internal static bool CanSubmit(CleanupScope? scope, CleanupSubmission call)
    {
        if (!CleanupRequestContract.IsValid(call) || scope is not { IsLive: true, IsComplete: true }
            || !ContractValidation.IsId(scope.SessionId.Value) || scope.ScanOwner != scope.SessionId
            || scope.ScanId != call.ScanId)
            return false;
        var admitted = call.Action == CleanupAction.Recycle ? scope.RecycleCandidates : scope.PermanentCandidates;
        return !admitted.IsDefaultOrEmpty && call.CandidateIds.All(admitted.Contains);
    }

    internal static CleanupStatus? ReadStatus(CleanupScope? scope, CleanupStatusQuery call, CleanupStatusSnapshot? snapshot) =>
        scope is { IsLive: true } && snapshot is { Status: { } status } && ContractValidation.IsId(scope.SessionId.Value)
        && scope.SessionId == snapshot.SessionId && call.RequestId == status.RequestId
        && CleanupRequestContract.IsValid(status) ? status : null;
}
