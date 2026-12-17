using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Mcp.ReviewV2;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DevAICleaner.Mcp.Tests;

public sealed class ClientSelectionReviewTests
{
    internal const string FirstPath = @"X:\fixture\app ñ\bin", LastPath = @"X:\fixture\test tools\最後\obj",
        UncheckedPath = @"X:\fixture\untouched\obj";
    private static readonly OpaqueId Session = new(new string('a', 32)), Scan = new(new string('b', 32)),
        First = new(new string('c', 32)), Unchecked = new(new string('d', 32)), Last = new(new string('e', 32)),
        Other = new(new string('f', 32));
    private const string Accept = """{"action":"accept","content":{"reviewed":true}}""";
    private const string Cancel = """{"action":"cancel"}""";
    private const string Decline = """{"action":"decline"}""";

    [Theory]
    [InlineData(false, "Mover a la Papelera")]
    [InlineData(true, "Eliminar permanentemente")]
    public async Task Presents_exact_host_marked_set_and_reports_only_client_input(bool permanent, string action)
    {
        var snapshot = Snapshot(permanent);
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20, snapshot.Marked with { CandidateIds = [Last, First] });
        var callback = await fixture.ReadAsync();
        var form = AssertForm(callback);
        Assert.Equal($"Solo revisión; no autoriza ni ejecuta la acción.\nAcción solicitada: {action}\nRutas marcadas:\n{FirstPath}\n{LastPath}",
            form.GetProperty("message").GetString());
        Assert.DoesNotContain("untouched", form.GetRawText());
        Assert.Equal(new[] { "reviewed" }, form.GetProperty("requestedSchema").GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()));
        var checkbox = Assert.Single(form.GetProperty("requestedSchema").GetProperty("properties").EnumerateObject());
        Assert.Equal("reviewed", checkbox.Name);
        Assert.Equal("boolean", checkbox.Value.GetProperty("type").GetString());
        Assert.Equal("Revisé las rutas marcadas", checkbox.Value.GetProperty("title").GetString());
        Assert.False(checkbox.Value.TryGetProperty("default", out _));

        // A second call cannot acquire the form slot or finish the first call.
        await fixture.CallAsync(21);
        AssertOutcome(await fixture.ReadAsync(), 21, "Busy");
        await fixture.ReplyAsync(callback, Accept);
        AssertOutcome(await fixture.ReadAsync(), 20, "ReportedAffirmative", affirmative: true);

        // The parent and callback have both completed. A subsequent call takes a separate slot.
        await fixture.CallAsync(22);
        var next = await fixture.ReadAsync();
        AssertForm(next);
        Assert.NotEqual(callback.GetProperty("id").GetRawText(), next.GetProperty("id").GetRawText());
        await fixture.ReplyAsync(next, Decline);
        AssertOutcome(await fixture.ReadAsync(), 22, "Declined");
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"elicitation":{"url":{}}}""")]
    [InlineData("""{"elicitation":{}}""")]
    [InlineData("""{"elicitation":{"form":true}}""")]
    public async Task Requires_explicit_form_capability(string capabilities)
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync(capabilities);
        await fixture.CallAsync(20);
        // A callback in place of the parent result fails this assertion.
        AssertOutcome(await fixture.ReadAsync(), 20, "Unavailable");
    }

    [Fact]
    public async Task Form_capability_does_not_change_the_V1_catalog_or_proposal()
    {
        var app = new TestGateway();
        await using var v1 = new StdioFixture(app);
        var init = await v1.ExchangeAsync("""
            {"jsonrpc":"2.0","id":10,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{"form":{}}},"clientInfo":{"name":"Fixture","version":"1"}}}
            """);
        Assert.Equal("1", init.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString());
        await v1.NotifyInitializedAsync();
        var list = await v1.ExchangeAsync("""{"jsonrpc":"2.0","id":11,"method":"tools/list"}""");
        Assert.Equal(new[]
        {
            "cleaner_cancel_scan", "cleaner_list_candidates", "cleaner_list_roots",
            "cleaner_prepare_cleanup", "cleaner_scan_status", "cleaner_start_scan"
        }, list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal));

        var denied = await v1.CallAsync(12, "cleaner_request_cleanup",
            new { action = "recycle", scanId = TestGateway.ScanId, candidateIds = new[] { TestGateway.CandidateId } });
        StdioTests.AssertToolError(denied, "INVALID_ARGUMENT");
        Assert.Empty(app.Requests);

        var proposal = await v1.CallAsync(13, "cleaner_prepare_cleanup",
            new { scanId = TestGateway.ScanId, candidateIds = new[] { TestGateway.CandidateId } });
        Assert.False(proposal.GetProperty("isError").GetBoolean());
        var content = proposal.GetProperty("structuredContent");
        Assert.Equal(1, content.GetProperty("version").GetInt32());
        Assert.False(content.GetProperty("recyclingAvailable").GetBoolean());
        Assert.Equal(TestGateway.ProposalId, content.GetProperty("data").GetProperty("proposalId").GetString());
        Assert.IsType<PrepareCleanupArgs>(Assert.Single(app.Requests));
    }

    [Theory]
    [InlineData("""{"action":"decline","content":{"reviewed":true}}""", "Declined")]
    [InlineData("""{"action":"cancel","content":{"reviewed":true}}""", "Cancelled")]
    [InlineData("""{"action":"accept","content":{"reviewed":false}}""", "InvalidReply")]
    [InlineData("""{"action":"accept","content":{"reviewed":"true"}}""", "InvalidReply")]
    [InlineData("""{"action":"accept","content":{}}""", "InvalidReply")]
    [InlineData("""{"action":"accept","content":{"reviewed":true,"extra":true}}""", "InvalidReply")]
    public async Task Only_explicit_affirmative_checkbox_on_accept_is_reported(string reply, string status)
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);
        await fixture.ReplyAsync(callback, reply);
        AssertOutcome(await fixture.ReadAsync(), 20, status);
    }

    [Fact]
    public async Task Callback_error_is_nonaffirmative_and_its_text_is_not_echoed()
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);
        await fixture.ErrorAsync(callback);
        var result = await fixture.ReadAsync();
        AssertOutcome(result, 20, "Unavailable");
        Assert.DoesNotContain("synthetic-client-detail", result.GetRawText());
    }

    [Theory]
    [InlineData("session")]
    [InlineData("action")]
    [InlineData("scan")]
    [InlineData("unchecked")]
    [InlineData("subset")]
    [InlineData("repeated")]
    [InlineData("missing-mapping")]
    [InlineData("duplicate-mapping")]
    [InlineData("unsafe-display")]
    [InlineData("path-too-long")]
    [InlineData("message-too-large")]
    public async Task Rejects_mismatched_or_unrepresentable_context_without_a_form(string difference)
    {
        var snapshot = Snapshot();
        var request = snapshot.Marked;
        switch (difference)
        {
            case "action": request = request with { Action = CleanupAction.PermanentDelete }; break;
            case "scan": request = request with { ScanId = Other }; break;
            case "unchecked": request = request with { CandidateIds = [First, Unchecked] }; break;
            case "subset": request = request with { CandidateIds = [First] }; break;
            case "repeated": snapshot = snapshot with { Marked = request with { CandidateIds = [First, First] } }; break;
            case "missing-mapping": snapshot = snapshot with { ReviewedPaths = [new(First, FirstPath)] }; break;
            case "duplicate-mapping":
                snapshot = snapshot with { ReviewedPaths = [.. snapshot.ReviewedPaths, new(First, LastPath)] };
                break;
            case "unsafe-display": snapshot = snapshot with { ReviewedPaths = [new(First, $"{FirstPath}\n{UncheckedPath}"), new(Last, LastPath)] }; break;
            case "path-too-long": snapshot = snapshot with { ReviewedPaths = [new(First, new string('x', 2048)), new(Last, LastPath)] }; break;
            case "message-too-large":
                var rows = Enumerable.Range(1, Limits.ProposalIds)
                    .Select(n => new ClientReviewPath(new(n.ToString("x32")), $@"X:\fixture\{n}\{new string('界', 96)}"))
                    .ToImmutableArray();
                request = request with { CandidateIds = [.. rows.Select(row => row.Id)] };
                snapshot = snapshot with { Marked = request, ReviewedPaths = rows };
                break;
        }
        await using var fixture = new Fixture(snapshot, difference == "session" ? Other : Session);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20, request);
        AssertOutcome(await fixture.ReadAsync(), 20, "ContextMismatch");
    }

    [Fact]
    public async Task Scripted_read_longer_than_three_seconds_can_report_affirmative_input()
    {
        var clock = new ReviewClock();
        await using var fixture = new Fixture(Snapshot(clock: clock));
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);

        clock.Advance(TimeSpan.FromSeconds(4));
        await fixture.ReplyAsync(callback, Accept);
        AssertOutcome(await fixture.ReadAsync(), 20, "ReportedAffirmative", affirmative: true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Earliest_host_window_ends_the_outstanding_form(int earliest)
    {
        var clock = new ReviewClock();
        var started = clock.GetTimestamp();
        clock.Advance(TimeSpan.FromSeconds(8));
        var later = new ClientReviewWindow(clock.GetTimestamp(), TimeSpan.FromSeconds(10));
        var windows = Enumerable.Range(0, 3)
            .Select(i => i == earliest ? new ClientReviewWindow(started, TimeSpan.FromSeconds(15)) : later).ToArray();
        var snapshot = Snapshot(clock: clock, snapshotWindow: windows[0], sessionWindow: windows[1],
            grantWindow: windows[2]);
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);

        clock.Advance(TimeSpan.FromSeconds(6));
        await fixture.CallAsync(21);
        AssertOutcome(await fixture.ReadAsync(), 21, "Busy");
        clock.Advance(TimeSpan.FromSeconds(1));
        AssertCallbackCancellation(await fixture.ReadAsync(), callback);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_retrying_and_reopening_do_not_renew_the_fixture_deadline(bool supplyLongerHostWindows)
    {
        var clock = new ReviewClock();
        ClientReviewWindow? later = supplyLongerHostWindows
            ? new(clock.GetTimestamp(), TimeSpan.FromMinutes(3)) : null;
        var snapshot = Snapshot(clock: clock, snapshotWindow: later, sessionWindow: later, grantWindow: later);
        clock.Advance(TimeSpan.FromSeconds(110));
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();

        await fixture.CallAsync(20);
        var first = await fixture.ReadAsync();
        AssertForm(first);
        clock.Advance(TimeSpan.FromSeconds(3));
        await fixture.ReplyAsync(first, Decline);
        AssertOutcome(await fixture.ReadAsync(), 20, "Declined");

        clock.Advance(TimeSpan.FromSeconds(5));
        await fixture.CallAsync(21);
        var reopened = await fixture.ReadAsync();
        AssertForm(reopened);
        Assert.NotEqual(first.GetProperty("id").GetRawText(), reopened.GetProperty("id").GetRawText());
        clock.Advance(TimeSpan.FromSeconds(2));
        AssertCallbackCancellation(await fixture.ReadAsync(), reopened);
        AssertOutcome(await fixture.ReadAsync(), 21, "Interrupted");

        await fixture.CallAsync(22);
        AssertOutcome(await fixture.ReadAsync(), 22, "Interrupted");
    }

    [Fact]
    public async Task Accept_at_expiry_is_interrupted_even_if_timer_delivery_has_not_run()
    {
        var clock = new ReviewClock();
        var snapshot = Snapshot(clock: clock, snapshotWindow: new(clock.GetTimestamp(), TimeSpan.FromSeconds(4)));
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);

        clock.Advance(TimeSpan.FromSeconds(4), fireTimers: false);
        await fixture.ReplyAsync(callback, Accept);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Reopening_keeps_the_earliest_host_deadline_despite_a_wall_clock_jump(int earliest)
    {
        var clock = new ReviewClock();
        var started = clock.GetTimestamp();
        clock.Advance(TimeSpan.FromSeconds(16));
        // The older window has a longer total lifetime but less time remaining.
        var older = new ClientReviewWindow(started, TimeSpan.FromSeconds(24));
        var later = new ClientReviewWindow(clock.GetTimestamp(), TimeSpan.FromSeconds(10));
        await using var fixture = new Fixture(Snapshot(clock: clock,
            snapshotWindow: earliest == 0 ? older : later,
            sessionWindow: earliest == 1 ? older : later,
            grantWindow: earliest == 2 ? older : later));
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var first = await fixture.ReadAsync();
        AssertForm(first);
        Assert.Equal(TimeSpan.FromSeconds(8), clock.TimerRemaining);

        clock.Advance(TimeSpan.FromMilliseconds(5250));
        clock.ShiftUtcNow(TimeSpan.FromDays(7));
        await fixture.ReplyAsync(first, Decline);
        AssertOutcome(await fixture.ReadAsync(), 20, "Declined");

        clock.Advance(TimeSpan.FromMilliseconds(2500));
        await fixture.CallAsync(21);
        var reopened = await fixture.ReadAsync();
        AssertForm(reopened);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.TimerRemaining);
        clock.Advance(TimeSpan.FromMilliseconds(249));
        await fixture.ReplyAsync(reopened, Accept);
        AssertOutcome(await fixture.ReadAsync(), 21, "ReportedAffirmative", affirmative: true);

        await fixture.CallAsync(22);
        var last = await fixture.ReadAsync();
        AssertForm(last);
        Assert.Equal(TimeSpan.FromMilliseconds(1), clock.TimerRemaining);
        clock.Advance(TimeSpan.FromMilliseconds(1), fireTimers: false);
        await fixture.ReplyAsync(last, Accept);
        AssertOutcome(await fixture.ReadAsync(), 22, "Interrupted");

        await fixture.CallAsync(23);
        AssertOutcome(await fixture.ReadAsync(), 23, "Interrupted");
    }

    [Fact]
    public async Task Already_expired_host_input_does_not_open_a_form()
    {
        var clock = new ReviewClock();
        var session = new ClientReviewWindow(clock.GetTimestamp(), TimeSpan.FromSeconds(4));
        clock.Advance(TimeSpan.FromSeconds(5));
        await using var fixture = new Fixture(Snapshot(clock: clock, sessionWindow: session));
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");
    }

    [Fact]
    public async Task Already_canceled_request_does_not_open_a_form()
    {
        await using var fixture = new Fixture(Snapshot());
        await fixture.InitializeAsync();
        await fixture.CancelHostContextAsync();
        await fixture.CallAsync(20);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Canceled_or_expired_review_cannot_accept_a_late_reply(bool cancel, bool currentAccepts)
    {
        var clock = new ReviewClock();
        await using var fixture = new Fixture(Snapshot(clock: clock));
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var expired = await fixture.ReadAsync();
        AssertForm(expired);
        if (cancel)
            await fixture.CancelHostContextAsync();
        else
            clock.Advance(TimeSpan.FromMinutes(2));
        AssertCallbackCancellation(await fixture.ReadAsync(), expired);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");

        if (!cancel)
        {
            // A retry of the expired snapshot is refused. A distinct snapshot can open a fresh
            // review in the same fixture session; the previous callback still cannot affect it.
            await fixture.CallAsync(22);
            AssertOutcome(await fixture.ReadAsync(), 22, "Interrupted");
            fixture.ReplaceHostSnapshot(Snapshot(clock: clock, scan: Other));
        }
        await fixture.CallAsync(21);
        var current = await fixture.ReadAsync();
        AssertForm(current);
        Assert.NotEqual(expired.GetProperty("id").GetRawText(), current.GetProperty("id").GetRawText());
        if (currentAccepts)
            clock.Advance(TimeSpan.FromMilliseconds(5500));
        await fixture.ReplyAsync(expired, currentAccepts ? Decline : Accept);
        await fixture.ReplyAsync(current, currentAccepts ? Accept : Decline);
        AssertOutcome(await fixture.ReadAsync(), 21, currentAccepts ? "ReportedAffirmative" : "Declined",
            affirmative: currentAccepts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Superseded_snapshot_cannot_report_affirmative(bool reuseSnapshot)
    {
        var clock = new ReviewClock();
        var snapshot = Snapshot(clock: clock);
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var superseded = await fixture.ReadAsync();
        var oldForm = AssertForm(superseded);

        var replacement = reuseSnapshot ? snapshot : snapshot with { };
        Assert.Equal(snapshot, replacement);
        fixture.ReplaceHostSnapshot(replacement);
        await fixture.CallAsync(21);
        AssertOutcome(await fixture.ReadAsync(), 21, "Busy");
        await fixture.ReplyAsync(superseded, Accept);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");

        await fixture.CallAsync(22);
        var current = await fixture.ReadAsync();
        Assert.Equal(oldForm.GetRawText(), AssertForm(current).GetRawText());
        Assert.NotEqual(superseded.GetProperty("id").GetRawText(), current.GetProperty("id").GetRawText());
        await fixture.ReplyAsync(current, Accept);
        AssertOutcome(await fixture.ReadAsync(), 22, "ReportedAffirmative", affirmative: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retired_context_interrupts_the_outstanding_reply(bool callbackError)
    {
        var clock = new ReviewClock();
        var snapshot = Snapshot(clock: clock);
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        AssertForm(callback);

        fixture.RetireHostSnapshot();
        if (callbackError)
            await fixture.ErrorAsync(callback);
        else
            await fixture.ReplyAsync(callback, Accept);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");

        await fixture.CallAsync(21, snapshot.Marked);
        AssertOutcome(await fixture.ReadAsync(), 21, "Interrupted");
    }

    [Fact]
    public async Task Context_retired_during_setup_does_not_open_a_form()
    {
        var clock = new ReviewClock();
        await using var fixture = new Fixture(Snapshot(clock: clock));
        await fixture.InitializeAsync();

        // The timer is built after the review captures its generation but before it opens a form.
        clock.OnTimerCreated = fixture.RetireHostSnapshot;
        await fixture.CallAsync(20);
        AssertOutcome(await fixture.ReadAsync(), 20, "Interrupted");
    }

    [Theory]
    [InlineData("replace-identical")]
    [InlineData("retire")]
    [InlineData("deadline")]
    [InlineData("cancel-lifetime")]
    public async Task MR48Projection_Rejects_affirmative_when_host_state_changes_after_review_returns(string change)
    {
        var clock = new ReviewClock();
        var snapshot = Snapshot(clock: clock, grantWindow: new(clock.GetTimestamp(), TimeSpan.FromSeconds(4)));
        clock.Advance(TimeSpan.FromSeconds(3));
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        var pause = fixture.PauseNextProjection();
        await fixture.CallAsync(20);
        var callback = await fixture.ReadAsync();
        var form = AssertForm(callback);
        Assert.Equal(TimeSpan.FromSeconds(1), clock.TimerRemaining);

        await fixture.ReplyAsync(callback, Accept);
        var response = fixture.ReadAsync();
        var input = await pause.AwaitReturnAsync(response);
        switch (change)
        {
            case "replace-identical": fixture.ReplaceHostSnapshot(snapshot); break;
            case "retire": fixture.RetireHostSnapshot(); break;
            case "deadline":
                clock.Advance(TimeSpan.FromSeconds(1), fireTimers: false);
                Assert.Equal(TimeSpan.Zero, snapshot.Deadline.Remaining);
                break;
            case "cancel-lifetime": await fixture.CancelHostContextAsync(); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        pause.ResumeWith(input);
        AssertOutcome(await response, 20, "Interrupted");

        // A fresh host snapshot and call can report their own reply, without inheriting the old one.
        fixture.ReplaceHostSnapshot(Snapshot(clock: clock));
        await fixture.CallAsync(21);
        var fresh = await fixture.ReadAsync();
        Assert.Equal(form.GetRawText(), AssertForm(fresh).GetRawText());
        Assert.NotEqual(callback.GetProperty("id").GetRawText(), fresh.GetProperty("id").GetRawText());
        await fixture.ReplyAsync(fresh, Accept);
        AssertOutcome(await fixture.ReadAsync(), 21, "ReportedAffirmative", affirmative: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MR48Projection_Rejects_another_rounds_input_even_for_identical_forms(bool earlierAccepted)
    {
        await using var fixture = new Fixture(Snapshot(clock: new ReviewClock()));
        await fixture.InitializeAsync();
        var firstPause = fixture.PauseNextProjection();
        await fixture.CallAsync(20);
        var first = await fixture.ReadAsync();
        var firstForm = AssertForm(first);
        await fixture.ReplyAsync(first, earlierAccepted ? Accept : Cancel);
        var firstResponse = fixture.ReadAsync();
        var earlier = await firstPause.AwaitReturnAsync(firstResponse);
        firstPause.ResumeWith(earlier);
        AssertOutcome(await firstResponse, 20, earlierAccepted ? "ReportedAffirmative" : "Cancelled",
            affirmative: earlierAccepted);

        var secondPause = fixture.PauseNextProjection();
        await fixture.CallAsync(21);
        var second = await fixture.ReadAsync();
        Assert.Equal(firstForm.GetRawText(), AssertForm(second).GetRawText());
        Assert.NotEqual(first.GetProperty("id").GetRawText(), second.GetProperty("id").GetRawText());
        await fixture.ReplyAsync(second, earlierAccepted ? Cancel : Accept);
        var secondResponse = fixture.ReadAsync();
        var current = await secondPause.AwaitReturnAsync(secondResponse);
        Assert.NotSame(earlier, current);
        secondPause.ResumeWith(earlier);
        AssertOutcome(await secondResponse, 21, "Interrupted");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MR48Projection_Preserves_the_current_rounds_reply_before_the_original_deadline(bool accept)
    {
        var clock = new ReviewClock();
        var snapshot = Snapshot(permanent: true, clock: clock,
            snapshotWindow: new(clock.GetTimestamp(), TimeSpan.FromSeconds(4)));
        await using var fixture = new Fixture(snapshot);
        await fixture.InitializeAsync();
        var pause = fixture.PauseNextProjection();
        await fixture.CallAsync(20, snapshot.Marked with { CandidateIds = [Last, First] });
        var callback = await fixture.ReadAsync();
        var message = AssertForm(callback).GetProperty("message").GetString();
        Assert.Equal($"Solo revisión; no autoriza ni ejecuta la acción.\nAcción solicitada: Eliminar permanentemente\nRutas marcadas:\n{FirstPath}\n{LastPath}",
            message);

        await fixture.ReplyAsync(callback, accept ? Accept : Cancel);
        var response = fixture.ReadAsync();
        var input = await pause.AwaitReturnAsync(response);
        clock.Advance(TimeSpan.FromMilliseconds(3999), fireTimers: false);
        Assert.Equal(TimeSpan.FromMilliseconds(1), snapshot.Deadline.Remaining);
        pause.ResumeWith(input);
        AssertOutcome(await response, 20, accept ? "ReportedAffirmative" : "Cancelled", affirmative: accept);
    }

    internal static ClientReviewSnapshot Snapshot(bool permanent = false, TimeProvider? clock = null,
        ClientReviewWindow? snapshotWindow = null, ClientReviewWindow? sessionWindow = null,
        ClientReviewWindow? grantWindow = null, OpaqueId? scan = null) => new(Session,
        new(permanent ? CleanupAction.PermanentDelete : CleanupAction.Recycle, scan ?? Scan, [First, Last]),
        [new(First, FirstPath), new(Unchecked, UncheckedPath), new(Last, LastPath)],
        new(clock ?? TimeProvider.System, snapshotWindow, sessionWindow, grantWindow));

    private static void AssertCallbackCancellation(JsonElement notification, JsonElement callback)
    {
        Assert.Equal("notifications/cancelled", notification.GetProperty("method").GetString());
        Assert.Equal(callback.GetProperty("id").GetRawText(),
            notification.GetProperty("params").GetProperty("requestId").GetRawText());
    }

    internal static JsonElement AssertForm(JsonElement frame)
    {
        Assert.Equal("2.0", frame.GetProperty("jsonrpc").GetString());
        Assert.False(frame.TryGetProperty("result", out _));
        Assert.Equal("elicitation/create", frame.GetProperty("method").GetString());
        var form = frame.GetProperty("params");
        Assert.Equal("form", form.GetProperty("mode").GetString());
        Assert.False(form.TryGetProperty("url", out _));
        return form;
    }

    private static void AssertOutcome(JsonElement frame, int id, string status, bool affirmative = false)
    {
        Assert.Equal("2.0", frame.GetProperty("jsonrpc").GetString());
        Assert.Equal(id, frame.GetProperty("id").GetInt32());
        Assert.False(frame.TryGetProperty("method", out _));
        var result = frame.GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(new[] { "affirmative", "source", "status" }, result.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("client-reported-review-input", result.GetProperty("source").GetString());
        Assert.Equal(status, result.GetProperty("status").GetString());
        Assert.Equal(affirmative, result.GetProperty("affirmative").GetBoolean());
    }

    internal sealed class ProjectionPause
    {
        private readonly TaskCompletionSource<ClientReportedReviewInput> returned =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ClientReportedReviewInput> resumed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<ClientReportedReviewInput> HoldAsync(ClientReportedReviewInput input, CancellationToken token)
        {
            returned.SetResult(input);
            return resumed.Task.WaitAsync(token);
        }

        internal async Task<ClientReportedReviewInput> AwaitReturnAsync(Task<JsonElement> response)
        {
            if (await Task.WhenAny(returned.Task, response) == response)
                Assert.Fail($"Wire response preceded the post-review checkpoint: {await response}");
            return await returned.Task;
        }

        internal void ResumeWith(ClientReportedReviewInput input) => resumed.SetResult(input);
    }

    // Test-only local framed mailbox: no process, listener, external client or V1 transport changes.
    // The SDK handles JSON-RPC dispatch, callback correlation and parent request completion.
    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        private readonly CancellationTokenSource firstContext = new();
        private readonly ClientReviewContext context;
        private readonly LocalWire wire;
        private readonly McpServer server;
        private readonly Task run;
        private readonly ClientSelectionReview review = new();
        private ProjectionPause? projectionPause;

        internal Fixture(ClientReviewSnapshot snapshot, OpaqueId? session = null, bool sdkPeer = false)
        {
            context = new(snapshot);
            wire = new(deadline.Token, sdkPeer);
            server = McpServer.Create(wire, new McpServerOptions
            {
                ProtocolVersion = McpGateway.ProtocolVersion,
                ScopeRequests = false,
                ServerInfo = new() { Name = "Synthetic review fixture", Version = "2" },
                Handlers = new()
                {
                    CallToolHandler = async (call, token) =>
                    {
                        Assert.Equal("fixture_review", call.Params!.Name);
                        var payload = JsonSerializer.SerializeToElement(call.Params.Arguments);
                        var request = Assert.IsType<CleanupSubmission>(
                            CleanupRequestContract.ReadArguments("cleaner_request_cleanup", payload));
                        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token,
                            call.JsonRpcRequest.Id == new RequestId(20L) ? firstContext.Token : CancellationToken.None);
                        var round = review.BeginRound(context, session ?? Session, request, lifetime.Token);
                        var result = await round.ReviewAsync(call.Server);
                        if (Interlocked.Exchange(ref projectionPause, null) is { } pause)
                            result = await pause.HoldAsync(result, deadline.Token);
                        var status = round.StatusAtProjection(result);
                        return new CallToolResult
                        {
                            StructuredContent = StrictJson.Element(new
                            {
                                source = ClientReportedReviewInput.Source,
                                status = status.ToString(),
                                affirmative = status == ClientReviewStatus.ReportedAffirmative
                            })
                        };
                    }
                }
            });
            run = server.RunAsync(deadline.Token);
        }

        internal IClientTransport ClientTransport => wire.Peer;
        internal JsonElement[] ClientFrames => wire.Peer.ClientFrames;
        internal JsonElement[] ServerFrames => wire.Peer.ServerFrames;

        internal async Task InitializeAsync(string capabilities = """{"elicitation":{"form":{}}}""")
        {
            using var offered = StrictJson.Parse(Encoding.UTF8.GetBytes(capabilities));
            await WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 10, method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = ClientSelectionReview.ProjectCapabilities(offered.RootElement),
                    clientInfo = new { name = "Fixture", version = "1" }
                }
            }));
            var init = await ReadAsync();
            Assert.Equal(10, init.GetProperty("id").GetInt32());
            Assert.Equal("2025-11-25", init.GetProperty("result").GetProperty("protocolVersion").GetString());
            await WriteAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        internal Task CallAsync(int id, CleanupSubmission? request = null)
        {
            request ??= context.Current?.Snapshot.Marked
                ?? throw new InvalidOperationException("Supply explicit request arguments when the fixture context is retired.");
            return WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id, method = "tools/call",
                @params = new
                {
                    name = "fixture_review",
                    arguments = new
                    {
                        action = request.Action == CleanupAction.Recycle ? "recycle" : "permanentDelete",
                        scanId = request.ScanId.Value,
                        candidateIds = request.CandidateIds.Select(id => id.Value)
                    }
                }
            }));
        }

        internal Task ReplyAsync(JsonElement callback, string reply) => WriteAsync($$"""
            {"jsonrpc":"2.0","id":{{callback.GetProperty("id").GetRawText()}},"result":{{reply}}}
            """);

        internal Task ErrorAsync(JsonElement callback) => WriteAsync($$$"""
            {"jsonrpc":"2.0","id":{{{callback.GetProperty("id").GetRawText()}}},"error":{"code":-32603,"message":"synthetic-client-detail"}}
            """);

        internal Task CancelHostContextAsync() => firstContext.CancelAsync();

        internal ProjectionPause PauseNextProjection()
        {
            var pause = new ProjectionPause();
            Assert.Null(Interlocked.CompareExchange(ref projectionPause, pause, null));
            return pause;
        }

        internal void ReplaceHostSnapshot(ClientReviewSnapshot replacement) => context.Replace(replacement);
        internal void RetireHostSnapshot() => context.Retire();

        internal Task<JsonElement> ReadAsync() => wire.ReadAsync();
        private Task WriteAsync(string json) => wire.WriteAsync(json);

        public async ValueTask DisposeAsync()
        {
            await deadline.CancelAsync();
            try { await run.WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            finally
            {
                await server.DisposeAsync();
                deadline.Dispose();
                firstContext.Dispose();
            }
        }
    }

    // One-shot timers, matching the review CTS. Delivery can lag behind the monotonic clock.
    private sealed class ReviewClock : TimeProvider
    {
        private readonly object sync = new();
        private readonly HashSet<Timer> timers = [];
        private long ticks = TimeSpan.FromSeconds(37).Ticks;
        private long utcOffsetTicks;

        public Action? OnTimerCreated { get; set; }

        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => Interlocked.Read(ref ticks) / TimeSpan.TicksPerMillisecond;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref utcOffsetTicks));
        public void ShiftUtcNow(TimeSpan by) => Interlocked.Add(ref utcOffsetTicks, by.Ticks);

        public TimeSpan TimerRemaining
        {
            get
            {
                lock (sync)
                    return TimeSpan.FromTicks(Assert.Single(timers).Due - ticks);
            }
        }

        public void Advance(TimeSpan by, bool fireTimers = true)
        {
            Timer[] due;
            lock (sync)
            {
                var now = Interlocked.Add(ref ticks, by.Ticks);
                if (!fireTimers)
                    return;
                due = timers.Where(timer => timer.Due <= now).ToArray();
                timers.ExceptWith(due);
            }
            foreach (var timer in due)
                timer.Invoke();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            OnTimerCreated?.Invoke();
            return timer;
        }

        private sealed class Timer(ReviewClock clock, TimerCallback callback, object? state) : ITimer
        {
            internal long Due { get; private set; }
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (clock.sync)
                {
                    if (disposed)
                        return false;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                        clock.timers.Remove(this);
                    else
                    {
                        Due = clock.ticks + dueTime.Ticks;
                        clock.timers.Add(this);
                    }
                    return true;
                }
            }

            internal void Invoke() => callback(state);

            public void Dispose()
            {
                lock (clock.sync)
                {
                    disposed = true;
                    clock.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class LocalWire : ITransport
    {
        private readonly Channel<JsonRpcMessage> inbound = Channel.CreateBounded<JsonRpcMessage>(1);
        private readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(1);
        private readonly RollingAdmission admission = new(TimeProvider.System);
        private readonly CancellationToken lifetime;
        private readonly SdkEndpoint? peer;

        internal LocalWire(CancellationToken lifetime, bool sdkPeer)
        {
            this.lifetime = lifetime;
            peer = sdkPeer ? new(this) : null;
        }

        internal SdkEndpoint Peer => peer ?? throw new InvalidOperationException("No SDK endpoint was requested.");

        internal async Task<JsonElement> ReadAsync()
        {
            if (peer is not null)
                throw new InvalidOperationException("The scripted reader is not part of the SDK session.");
            using var frame = StrictJson.Parse(await outbound.Reader.ReadAsync(lifetime));
            return frame.RootElement.Clone();
        }

        internal async Task WriteAsync(string json)
        {
            if (peer is not null)
                throw new InvalidOperationException("The scripted writer is not part of the SDK session.");
            Assert.True(admission.TryAdmit());
            using var frame = StrictJson.Parse(Encoding.UTF8.GetBytes(json));
            var message = frame.RootElement.Deserialize<JsonRpcMessage>(McpJsonUtilities.ProtocolOptions);
            await inbound.Writer.WriteAsync(Assert.IsAssignableFrom<JsonRpcMessage>(message), lifetime);
        }

        public string? SessionId => null;
        public ChannelReader<JsonRpcMessage> MessageReader => inbound.Reader;

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken token)
        {
            var bytes = Encode(message);
            using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            writeDeadline.CancelAfter(Limits.ExchangeTime);
            if (peer is null)
                await outbound.Writer.WriteAsync(bytes, writeDeadline.Token);
            else
                await peer.ReceiveAsync(bytes, writeDeadline.Token);
        }

        private static byte[] Encode(JsonRpcMessage message)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.ProtocolOptions);
            Assert.InRange(bytes.Length, 1, Limits.FrameBytes);
            return bytes;
        }

        public ValueTask DisposeAsync()
        {
            inbound.Writer.TryComplete();
            outbound.Writer.TryComplete();
            return peer?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        // Capture the serialized frame before deserializing and delivering it to the other SDK endpoint.
        internal sealed class SdkEndpoint(LocalWire wire) : IClientTransport, ITransport
        {
            private readonly Channel<JsonRpcMessage> toClient = Channel.CreateBounded<JsonRpcMessage>(1);
            private readonly ConcurrentQueue<JsonElement> fromClient = new();
            private readonly ConcurrentQueue<JsonElement> fromServer = new();
            private int observedFrames;

            internal JsonElement[] ClientFrames => fromClient.ToArray();
            internal JsonElement[] ServerFrames => fromServer.ToArray();

            public string Name => "Synthetic in-memory review peer";
            public string? SessionId => null;
            public ChannelReader<JsonRpcMessage> MessageReader => toClient.Reader;

            public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult<ITransport>(this);
            }

            public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken token)
            {
                Assert.True(wire.admission.TryAdmit());
                var bytes = Encode(message);
                using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token, wire.lifetime);
                writeDeadline.CancelAfter(Limits.ExchangeTime);
                await wire.inbound.Writer.WriteAsync(Observe(bytes, fromClient), writeDeadline.Token);
            }

            internal ValueTask ReceiveAsync(byte[] bytes, CancellationToken token) =>
                toClient.Writer.WriteAsync(Observe(bytes, fromServer), token);

            private JsonRpcMessage Observe(byte[] bytes, ConcurrentQueue<JsonElement> frames)
            {
                Assert.InRange(Interlocked.Increment(ref observedFrames), 1, 2 * Limits.RequestsPerWindow);
                using var frame = StrictJson.Parse(bytes);
                frames.Enqueue(frame.RootElement.Clone());
                return Assert.IsAssignableFrom<JsonRpcMessage>(
                    frame.RootElement.Deserialize<JsonRpcMessage>(McpJsonUtilities.ProtocolOptions));
            }

            public ValueTask DisposeAsync()
            {
                toClient.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }
        }
    }
}
