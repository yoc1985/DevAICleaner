using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DevAICleaner.Mcp.ReviewV2;

internal sealed record ClientReviewPath(OpaqueId Id, string Path);
// The host supplies both the checked IDs and the reviewed rows. Neither is populated from a form reply.
internal sealed record ClientReviewSnapshot(OpaqueId SessionId, CleanupSubmission Marked,
    ImmutableArray<ClientReviewPath> ReviewedPaths);

internal enum ClientReviewStatus
{
    ReportedAffirmative, Declined, Cancelled, InvalidReply, Unavailable, ContextMismatch, Busy, Interrupted
}

internal sealed record ClientReportedReviewInput(ClientReviewStatus Status)
{
    // Not an approval, grant or proof of a human gesture.
    internal const string Source = "client-reported-review-input";
    internal bool IsAffirmative => Status == ClientReviewStatus.ReportedAffirmative;
}

// One instance per isolated review session. Unregistered; this does not change the V1 ingress.
internal sealed class ClientSelectionReview
{
    private const string Reviewed = "reviewed";
    private const int MaxPathChars = 1024, MaxEncodedMessageBytes = Limits.FrameBytes / 2;
    private static readonly TimeSpan PromptTime = TimeSpan.FromSeconds(3);
    private int pending;

    // Call with strictly parsed initialize capabilities before the SDK can normalize a blank
    // elicitation object as legacy form support. Do not forward other modes or extensions.
    internal static JsonObject ProjectCapabilities(JsonElement offered) =>
        offered.ValueKind == JsonValueKind.Object
        && offered.TryGetProperty("elicitation", out var elicitation) && elicitation.ValueKind == JsonValueKind.Object
        && elicitation.TryGetProperty("form", out var form) && form.ValueKind == JsonValueKind.Object
        && !form.EnumerateObject().Any()
            ? new() { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } }
            : new();

    // lifetime belongs to the calling request and must also end on session/context loss.
    internal async ValueTask<ClientReportedReviewInput> ReviewAsync(McpServer server, ClientReviewSnapshot snapshot,
        OpaqueId sessionId, CleanupSubmission? request, CancellationToken lifetime)
    {
        if (lifetime.IsCancellationRequested)
            return new(ClientReviewStatus.Interrupted);
        if (server.ClientCapabilities?.Elicitation?.Form is null)
            return new(ClientReviewStatus.Unavailable);
        if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
            return new(ClientReviewStatus.Busy);

        try
        {
            if (BuildMessage(snapshot, sessionId, request) is not { } message)
                return new(ClientReviewStatus.ContextMismatch);

            var start = Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            deadline.CancelAfter(PromptTime);
            deadline.Token.ThrowIfCancellationRequested();
            var reply = await server.ElicitAsync(new ElicitRequestParams
            {
                Mode = "form",
                Message = message,
                RequestedSchema = new()
                {
                    Required = [Reviewed],
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        [Reviewed] = new ElicitRequestParams.BooleanSchema { Title = "Revisé las rutas marcadas" }
                    }
                }
            }, deadline.Token).ConfigureAwait(false);

            if (deadline.IsCancellationRequested || Stopwatch.GetElapsedTime(start) >= PromptTime)
                return new(ClientReviewStatus.Interrupted);
            return new(reply.Action switch
            {
                "decline" => ClientReviewStatus.Declined,
                "cancel" => ClientReviewStatus.Cancelled,
                "accept" when reply.Content is { Count: 1 } content && content.TryGetValue(Reviewed, out var value)
                    && value.ValueKind == JsonValueKind.True => ClientReviewStatus.ReportedAffirmative,
                _ => ClientReviewStatus.InvalidReply
            });
        }
        catch (OperationCanceledException) { return new(ClientReviewStatus.Interrupted); }
        catch (JsonException) { return new(ClientReviewStatus.InvalidReply); }
        catch (McpException) { return new(ClientReviewStatus.Unavailable); }
        catch (InvalidOperationException) { return new(ClientReviewStatus.Unavailable); }
        finally { Volatile.Write(ref pending, 0); }
    }

    private static string? BuildMessage(ClientReviewSnapshot snapshot, OpaqueId sessionId, CleanupSubmission? request)
    {
        var marked = snapshot.Marked;
        if (!ContractValidation.IsId(sessionId.Value) || snapshot.SessionId != sessionId
            || request is null || !CleanupRequestContract.IsValid(request) || !CleanupRequestContract.IsValid(marked)
            || marked.ScanId != request.ScanId || marked.Action != request.Action
            || snapshot.ReviewedPaths.IsDefaultOrEmpty || snapshot.ReviewedPaths.Length > Limits.Candidates)
            return null;

        var remaining = marked.CandidateIds.ToHashSet();
        if (!remaining.SetEquals(request.CandidateIds))
            return null;

        var action = marked.Action == CleanupAction.Recycle ? "Mover a la Papelera" : "Eliminar permanentemente";
        var header = $"Solo revisión; no autoriza ni ejecuta la acción.\nAcción solicitada: {action}\nRutas marcadas:";
        var message = new StringBuilder(header);
        var bytes = EncodedSize(header);
        var ids = new HashSet<OpaqueId>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in snapshot.ReviewedPaths)
        {
            if (row is null || !ContractValidation.IsId(row.Id.Value) || !ids.Add(row.Id))
                return null;
            if (!remaining.Remove(row.Id))
                continue;
            if (!IsDisplayable(row.Path) || !paths.Add(row.Path))
                return null;
            bytes += 2 + EncodedSize(row.Path); // JSON escapes the newline separating marked paths
            if (bytes > MaxEncodedMessageBytes)
                return null;
            message.Append('\n').Append(row.Path);
        }
        return remaining.Count == 0 ? message.ToString() : null;
    }

    private static int EncodedSize(string value) =>
        JsonEncodedText.Encode(value, McpJsonUtilities.ProtocolOptions.Encoder).EncodedUtf8Bytes.Length;

    private static bool IsDisplayable(string? path)
    {
        if (path is not { Length: > 0 and <= MaxPathChars } || string.IsNullOrWhiteSpace(path))
            return false;
        // This is a display check, not filesystem validation. Do not silently rewrite paths.
        foreach (var rune in path.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
                or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        return true;
    }
}
