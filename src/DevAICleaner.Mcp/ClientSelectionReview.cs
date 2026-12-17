using System.Collections.Immutable;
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
    ImmutableArray<ClientReviewPath> ReviewedPaths, ClientReviewDeadline Deadline)
{
    public ClientReviewDeadline Deadline { get; } = Deadline;
}

// The isolated host owns this slot. A replacement always mints a generation, even for the same snapshot.
internal sealed class ClientReviewContext(ClientReviewSnapshot snapshot)
{
    internal sealed class Generation(ClientReviewSnapshot snapshot)
    {
        internal ClientReviewSnapshot Snapshot { get; } = snapshot;
    }

    private Generation? current = new(snapshot);

    internal Generation? Current => Volatile.Read(ref current);
    internal void Replace(ClientReviewSnapshot replacement) => Volatile.Write(ref current, new Generation(replacement));
    internal void Retire() => Volatile.Write(ref current, null);
}

// Start stamps come from the same host clock, at the creation of the respective inputs.
internal readonly record struct ClientReviewWindow(long Started, TimeSpan Lifetime);

// Create once when freezing the reviewed context, not when a call opens its form.
internal sealed class ClientReviewDeadline(TimeProvider clock, ClientReviewWindow? snapshotWindow = null,
    ClientReviewWindow? sessionWindow = null, ClientReviewWindow? grantWindow = null)
{
    private static readonly TimeSpan FixtureReviewLimit = TimeSpan.FromMinutes(2);
    private readonly long started = clock.GetTimestamp();

    internal TimeProvider Clock => clock;

    internal TimeSpan Remaining
    {
        get
        {
            var now = clock.GetTimestamp();
            var remaining = RemainingIn(new(started, FixtureReviewLimit), now);
            remaining = Cap(remaining, snapshotWindow, now);
            remaining = Cap(remaining, sessionWindow, now);
            return Cap(remaining, grantWindow, now);
        }
    }

    private TimeSpan Cap(TimeSpan limit, ClientReviewWindow? window, long now)
    {
        if (window is not { } bound)
            return limit;
        var remaining = RemainingIn(bound, now);
        return remaining < limit ? remaining : limit;
    }

    private TimeSpan RemainingIn(ClientReviewWindow window, long now)
    {
        if (window.Started > started)
            return TimeSpan.Zero;
        var elapsed = clock.GetElapsedTime(window.Started, now);
        return elapsed < TimeSpan.Zero || elapsed >= window.Lifetime ? TimeSpan.Zero : window.Lifetime - elapsed;
    }
}

internal enum ClientReviewStatus
{
    ReportedAffirmative, Declined, Cancelled, InvalidReply, Unavailable, ContextMismatch, Busy, Interrupted
}

// Opaque until checked by the round that produced it. Not approval, a grant or proof of a human gesture.
internal abstract class ClientReportedReviewInput
{
    internal const string Source = "client-reported-review-input";
}

// One instance per isolated review session. Unregistered; this does not change the V1 ingress.
internal sealed class ClientSelectionReview
{
    private const string Reviewed = "reviewed";
    private const int MaxPathChars = 1024, MaxEncodedMessageBytes = Limits.FrameBytes / 2;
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

    internal ReviewRound BeginRound(ClientReviewContext context, OpaqueId sessionId, CleanupSubmission? request,
        CancellationToken lifetime) => new(this, context, sessionId, request, lifetime);

    // The host retains this round separately from the returned input until projection.
    internal sealed class ReviewRound(ClientSelectionReview owner, ClientReviewContext context,
        OpaqueId sessionId, CleanupSubmission? request, CancellationToken lifetime)
    {
        // The generation supplies the original deadline, marked method and host-ordered rows.
        private readonly ClientReviewContext.Generation? generation = context.Current;
        private readonly object identity = new();
        private int started;

        private sealed class Completed(object? roundIdentity, ClientReviewStatus status) : ClientReportedReviewInput
        {
            internal object? RoundIdentity { get; } = roundIdentity;
            internal ClientReviewStatus Status { get; } = status;
        }

        internal async ValueTask<ClientReportedReviewInput> ReviewAsync(McpServer server)
        {
            if (Interlocked.Exchange(ref started, 1) != 0)
                return new Completed(null, ClientReviewStatus.Interrupted);

            var status = await owner.ClassifyAsync(server, context, generation, sessionId, request, lifetime)
                .ConfigureAwait(false);
            return new Completed(identity, status);
        }

        // Check at use, not at later wire delivery. The elicitation timer is already disposed.
        internal ClientReviewStatus StatusAtProjection(ClientReportedReviewInput? input)
        {
            if (input is not Completed result || !ReferenceEquals(result.RoundIdentity, identity)
                || generation is null || generation.Snapshot.Deadline.Remaining <= TimeSpan.Zero
                || lifetime.IsCancellationRequested || !ReferenceEquals(context.Current, generation))
                return ClientReviewStatus.Interrupted;

            return result.Status;
        }
    }

    // The host can cancel the wait on session/context loss; freshness does not depend on that signal arriving.
    private async ValueTask<ClientReviewStatus> ClassifyAsync(McpServer server, ClientReviewContext context,
        ClientReviewContext.Generation? generation, OpaqueId sessionId, CleanupSubmission? request,
        CancellationToken lifetime)
    {
        if (generation is null)
            return ClientReviewStatus.Interrupted;
        var snapshot = generation.Snapshot;
        var reviewDeadline = snapshot.Deadline;
        if (reviewDeadline.Remaining <= TimeSpan.Zero || lifetime.IsCancellationRequested)
            return ClientReviewStatus.Interrupted;
        if (server.ClientCapabilities?.Elicitation?.Form is null)
            return StatusIfCurrent(ClientReviewStatus.Unavailable);
        if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
            return StatusIfCurrent(ClientReviewStatus.Busy);

        try
        {
            if (BuildMessage(snapshot, sessionId, request) is not { } message)
                return StatusIfCurrent(ClientReviewStatus.ContextMismatch);

            var remaining = reviewDeadline.Remaining;
            if (remaining <= TimeSpan.Zero)
                return ClientReviewStatus.Interrupted;
            // This timer cancels the human wait, not the transport's independent per-write limit.
            using var timer = new CancellationTokenSource(remaining, reviewDeadline.Clock);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime, timer.Token);
            var form = new ElicitRequestParams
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
            };
            if (reviewDeadline.Remaining <= TimeSpan.Zero || deadline.IsCancellationRequested || !IsCurrent())
                return ClientReviewStatus.Interrupted;
            var reply = await server.ElicitAsync(form, deadline.Token).ConfigureAwait(false);
            var status = ClassifyReply(reply);
            // Timer delivery can lag behind expiry; the monotonic deadline governs the result.
            return StatusIfCurrent(reviewDeadline.Remaining <= TimeSpan.Zero || deadline.IsCancellationRequested
                ? ClientReviewStatus.Interrupted : status);
        }
        catch (OperationCanceledException) { return ClientReviewStatus.Interrupted; }
        catch (JsonException) { return StatusIfCurrent(ClientReviewStatus.InvalidReply); }
        catch (McpException) { return StatusIfCurrent(ClientReviewStatus.Unavailable); }
        catch (InvalidOperationException) { return StatusIfCurrent(ClientReviewStatus.Unavailable); }
        finally { Volatile.Write(ref pending, 0); }

        bool IsCurrent() => ReferenceEquals(context.Current, generation);
        ClientReviewStatus StatusIfCurrent(ClientReviewStatus status) =>
            IsCurrent() ? status : ClientReviewStatus.Interrupted;
    }

    private static ClientReviewStatus ClassifyReply(ElicitResult reply) => reply.Action switch
    {
        "decline" => ClientReviewStatus.Declined,
        "cancel" => ClientReviewStatus.Cancelled,
        "accept" when reply.Content is { Count: 1 } content && content.TryGetValue(Reviewed, out var value)
            && value.ValueKind == JsonValueKind.True => ClientReviewStatus.ReportedAffirmative,
        _ => ClientReviewStatus.InvalidReply
    };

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
