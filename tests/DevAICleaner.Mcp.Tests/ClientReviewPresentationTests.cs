using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit.Sdk;
using static DevAICleaner.Mcp.Tests.ClientSelectionReviewTests;

namespace DevAICleaner.Mcp.Tests;

public sealed class ClientReviewPresentationTests
{
    private const string ProtocolVersion = "2025-11-25";

    [Theory]
    [InlineData(false, "Mover a la Papelera")]
    [InlineData(true, "Eliminar permanentemente")]
    public async Task Sdk_client_renders_exact_review_before_machine_cancel(bool permanent, string action)
    {
        using var output = new StringWriter();
        var observed = await ObserveReviewAsync(permanent, output);

        AssertWireReview(observed.Form, action);
        AssertExactPresentation(observed.RenderedBeforeCancel, action);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"X:\fixture\substituted\obj")]
    public async Task Valid_wire_review_does_not_pass_for_a_missing_or_substituted_rendered_path(string? replacement)
    {
        const string action = "Mover a la Papelera";
        using var output = new FaultedPathSink(replacement);
        var observed = await ObserveReviewAsync(permanent: false, output);

        AssertWireReview(observed.Form, action);
        Assert.DoesNotContain(LastPath, observed.RenderedBeforeCancel);
        if (replacement is not null)
            Assert.Contains($"\n{replacement}\n", observed.RenderedBeforeCancel);
        Assert.Throws<EqualException>(() => AssertExactPresentation(observed.RenderedBeforeCancel, action));
    }

    private static async Task<ReviewObservation> ObserveReviewAsync(bool permanent, StringWriter output)
    {
        var snapshot = Snapshot(permanent);
        await using var fixture = new Fixture(snapshot, sdkPeer: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancel = new MachineCancelControl();
        var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await McpClient.CreateAsync(fixture.ClientTransport, new()
        {
            ProtocolVersion = ProtocolVersion,
            ClientInfo = new() { Name = "Synthetic cancel-only reference client", Version = "1" },
            Capabilities = new() { Elicitation = new() { Form = new() } },
            Handlers = new()
            {
                ElicitationHandler = (form, token) =>
                {
                    Assert.NotNull(form);
                    Assert.Equal("form", form.Mode);
                    Present(form, output);
                    presented.SetResult(output.ToString());
                    return cancel.ReplyAsync(token);
                }
            }
        }, cancellationToken: deadline.Token);

        var initialize = Request(fixture.ClientFrames, "initialize");
        var offered = initialize.GetProperty("params");
        Assert.Equal(ProtocolVersion, offered.GetProperty("protocolVersion").GetString());
        var elicitation = offered.GetProperty("capabilities").GetProperty("elicitation");
        Assert.Equal("form", Assert.Single(elicitation.EnumerateObject()).Name);
        Assert.Empty(elicitation.GetProperty("form").EnumerateObject());
        Assert.Equal(ProtocolVersion, Reply(fixture.ServerFrames, initialize).GetProperty("protocolVersion").GetString());
        Request(fixture.ClientFrames, "notifications/initialized");

        var call = client.CallToolAsync("fixture_review", new Dictionary<string, object?>
        {
            ["action"] = permanent ? "permanentDelete" : "recycle",
            ["scanId"] = snapshot.Marked.ScanId.Value,
            ["candidateIds"] = snapshot.Marked.CandidateIds.Reverse().Select(id => id.Value).ToArray()
        }, cancellationToken: deadline.Token).AsTask();

        // Distinguish an early parent result from a hung callback.
        if (await Task.WhenAny(presented.Task, call).WaitAsync(deadline.Token) == call)
        {
            var early = await call;
            Assert.Fail($"The tool settled before presentation: {early.StructuredContent}");
        }
        var renderedBeforeCancel = await presented.Task;
        var callback = Request(fixture.ServerFrames, "elicitation/create");
        var wireForm = AssertForm(callback);
        Assert.False(call.IsCompleted);
        Assert.DoesNotContain(fixture.ClientFrames, frame => IsReplyTo(frame, callback));

        cancel.CancelFromFixture();
        var result = await call;
        Assert.Equal(InputOrigin.FixtureMachine, await cancel.Origin);
        var reply = Reply(fixture.ClientFrames, callback);
        Assert.Equal("action", Assert.Single(reply.EnumerateObject()).Name);
        Assert.Equal("cancel", reply.GetProperty("action").GetString());

        var parent = Request(fixture.ClientFrames, "tools/call");
        Assert.Equal("fixture_review", parent.GetProperty("params").GetProperty("name").GetString());
        var outcome = Reply(fixture.ServerFrames, parent).GetProperty("structuredContent");
        Assert.Equal(new[] { "affirmative", "source", "status" }, outcome.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("client-reported-review-input", outcome.GetProperty("source").GetString());
        Assert.Equal("Cancelled", outcome.GetProperty("status").GetString());
        Assert.False(outcome.GetProperty("affirmative").GetBoolean());
        Assert.NotEqual(true, result.IsError);
        Assert.True(JsonElement.DeepEquals(outcome, Assert.IsType<JsonElement>(result.StructuredContent)));
        return new ReviewObservation(wireForm, renderedBeforeCancel);
    }

    private static void Present(ElicitRequestParams form, TextWriter output) =>
        output.Write($"{form.Message}\n[Cancelar]");

    private static string ExpectedMessage(string action) =>
        $"Solo revisión; no autoriza ni ejecuta la acción.\nAcción solicitada: {action}\nRutas marcadas:\n{FirstPath}\n{LastPath}";

    private static void AssertWireReview(JsonElement form, string action)
    {
        var message = form.GetProperty("message").GetString();
        Assert.Equal(ExpectedMessage(action), message);
        Assert.DoesNotContain(UncheckedPath, message);
        var schema = form.GetProperty("requestedSchema");
        Assert.Equal("reviewed", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
        var checkbox = Assert.Single(schema.GetProperty("properties").EnumerateObject());
        Assert.Equal("reviewed", checkbox.Name);
        Assert.Equal("boolean", checkbox.Value.GetProperty("type").GetString());
        Assert.Equal("Revisé las rutas marcadas", checkbox.Value.GetProperty("title").GetString());
        Assert.False(checkbox.Value.TryGetProperty("default", out _));
    }

    private static void AssertExactPresentation(string rendered, string action)
    {
        Assert.Equal($"{ExpectedMessage(action)}\n[Cancelar]", rendered);
        Assert.DoesNotContain(UncheckedPath, rendered);
    }

    private static JsonElement Request(JsonElement[] frames, string name) =>
        Assert.Single(frames, frame => frame.TryGetProperty("method", out var method) && method.ValueEquals(name));

    private static JsonElement Reply(JsonElement[] frames, JsonElement request) =>
        Assert.Single(frames, frame => IsReplyTo(frame, request)).GetProperty("result");

    private static bool IsReplyTo(JsonElement frame, JsonElement request) =>
        !frame.TryGetProperty("method", out _) && frame.TryGetProperty("id", out var id)
        && JsonElement.DeepEquals(id, request.GetProperty("id"));

    private sealed record ReviewObservation(JsonElement Form, string RenderedBeforeCancel);
    private enum InputOrigin { FixtureMachine = 1 }

    // Break only the output sink; the SDK request and the cancel control are untouched.
    private sealed class FaultedPathSink(string? replacement) : StringWriter
    {
        public override void Write(string? value) =>
            base.Write(value?.Replace($"\n{LastPath}", replacement is null ? "" : $"\n{replacement}", StringComparison.Ordinal));
    }

    // Not exposed to the SDK as a flag or inferred from the reply.
    private sealed class MachineCancelControl
    {
        private readonly TaskCompletionSource<InputOrigin> input = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<InputOrigin> Origin => input.Task;
        internal void CancelFromFixture() => input.SetResult(InputOrigin.FixtureMachine);

        internal async ValueTask<ElicitResult> ReplyAsync(CancellationToken token)
        {
            await input.Task.WaitAsync(token);
            return new() { Action = "cancel" };
        }
    }
}
