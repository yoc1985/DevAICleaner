using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LocalDenialOrExpiryCannotBeReused(bool expire) => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        var prompt = await rig.HelloAsync();
        if (expire)
        {
            rig.Clock.Advance(Limits.PairingTime);
            Assert.False(rig.Access.Decide(prompt, true));
            await rig.AssertEofAsync();
        }
        else
        {
            Assert.True(rig.Access.Decide(prompt, false));
            Assert.Equal(ErrorCode.ACCESS_DENIED, await PipeWire.ReadDecisionAsync(rig.Client, rig.Token));
        }
        await rig.WaitForRetirementAsync();
        Assert.False(rig.Access.Decide(prompt, true));
        Assert.Null(rig.Access.Prompt);
        Assert.Equal(0, rig.Scanner.Validations);
        Assert.Equal(0, rig.Scanner.Scans);
        Assert.True(rig.Scanner.LastBinding!.Disposed);
        Assert.True(rig.Endpoint.Disposed);
        Assert.Equal(1, rig.Opens);
        Assert.Equal(expire ? AccessEvent.Expired : AccessEvent.Denied, rig.Access.LastEvent);
    });

    [Fact]
    public Task MissingWindowsIdentityNeverPostsPrompt() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        rig.Endpoint.Refuse = true;
        await rig.OpenAsync();
        await PipeWire.WriteSignalAsync(rig.Client, FrameKind.Hello, rig.Token);
        Assert.Equal(ErrorCode.ACCESS_DENIED, await PipeWire.ReadDecisionAsync(rig.Client, rig.Token));
        await rig.WaitForRetirementAsync();
        Assert.Null(rig.Access.Prompt);
        Assert.Equal(AccessEvent.PeerRefused, rig.Access.LastEvent);
        Assert.Equal(0, rig.Scanner.Validations);
    });

    [Fact]
    public Task IdentityMustStillBeCurrentAfterLocalAcceptance() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        var prompt = await rig.HelloAsync();
        Volatile.Write(ref rig.Endpoint.Identity.Current, false);
        Assert.True(rig.Access.Decide(prompt, true));
        await rig.AssertEofAsync();
        await rig.WaitForRetirementAsync();
        Assert.Equal(0, rig.Scanner.Scans);
    });

    [Theory]
    [InlineData("early-request")]
    [InlineData("wrong-phase")]
    [InlineData("bad-proof")]
    [InlineData("expired-proof")]
    [InlineData("oversized")]
    public Task NoOperationBeforeReadyAndNoRetry(string input) => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        var start = new StartScanArgs([UnexpectedId], ScanMode.Development);
        if (input == "early-request")
            await PipeWire.WriteRequestAsync(rig.Client, 1, start, rig.Token);
        else if (input == "oversized")
        {
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, Limits.FrameBytes + 1);
            await rig.Client.WriteAsync(header, rig.Token);
        }
        else
        {
            var prompt = await rig.HelloAsync();
            Assert.Equal(0, rig.Scanner.Scans);
            Assert.True(rig.Access.Decide(prompt, true));
            Assert.Null(await PipeWire.ReadDecisionAsync(rig.Client, rig.Token));
            var nonce = await PipeWire.ReadProofAsync(rig.Client, FrameKind.Challenge, rig.Token);
            if (input == "wrong-phase")
                await PipeWire.WriteRequestAsync(rig.Client, 1, start, rig.Token);
            else if (input == "bad-proof")
                await PipeWire.WriteProofAsync(rig.Client, FrameKind.ChallengeResponse,
                    nonce[0] == '0' ? '1' + nonce[1..] : '0' + nonce[1..], rig.Token);
            else
                rig.Clock.Advance(Limits.ChallengeTime);
        }
        await rig.AssertEofAsync();
        await rig.WaitForRetirementAsync();
        Assert.Equal(1, rig.Opens);
        Assert.Equal(0, rig.Scanner.Scans);
        Assert.True(rig.Scanner.LastBinding!.Disposed);
    });

    [Fact]
    public Task SingleSessionAndNoAutomaticReopenAfterEof() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        Assert.False(await rig.Access.EnableAsync(Roots));
        using var second = new NamedPipeClientStream(".", rig.Endpoint.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await Assert.ThrowsAsync<TimeoutException>(() => second.ConnectAsync(100, rig.Token));
        rig.Client.Dispose();
        await rig.WaitForRetirementAsync();
        Assert.Equal(AccessEvent.Disconnected, rig.Access.LastEvent);
        Assert.Equal(1, rig.Opens);
        Assert.True(rig.Scanner.LastBinding!.Disposed);
    });

    [Fact]
    public Task ProofIsNotARequestAndCannotBeConsumedTwice() => OnSta(async dispatcher =>
    {
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        Assert.True(rig.Access.Decide(await rig.HelloAsync(), true));
        Assert.Null(await PipeWire.ReadDecisionAsync(rig.Client, rig.Token));
        var nonce = await PipeWire.ReadProofAsync(rig.Client, FrameKind.Challenge, rig.Token);
        Assert.True(ContractValidation.IsNonce(nonce));
        await PipeWire.WriteProofAsync(rig.Client, FrameKind.ChallengeResponse, nonce, rig.Token);
        await PipeWire.ReadSignalAsync(rig.Client, FrameKind.Ready, rig.Token);
        await rig.WaitAsync(() => rig.Access.Phase == AccessPhase.Connected);
        await PipeWire.WriteProofAsync(rig.Client, FrameKind.ChallengeResponse, nonce, rig.Token);
        await rig.AssertEofAsync();
        await rig.WaitForRetirementAsync();
        Assert.Equal(0, rig.Scanner.Scans);
        Assert.Equal(1, rig.Opens);
    });

    [Fact]
    public Task ApprovalFromARetiredPromptCannotAuthorizeANewChannel() => OnSta(async dispatcher =>
    {
        var scanner = new Scanner();
        using var first = new Endpoint();
        using var second = new Endpoint();
        var endpoints = new Queue<Endpoint>([first, second]);
        using var access = new AgentAccessService(dispatcher, scanner, () => ScanSettings.Default,
            () => endpoints.Dequeue(), TimeProvider.System);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        Assert.True(await access.EnableAsync(Roots));
        using var client1 = await first.ConnectClientAsync(token);
        await PipeWire.WriteSignalAsync(client1, FrameKind.Hello, token);
        await WaitOnOwnerAsync(access, () => access.Prompt is not null, token);
        var oldPrompt = access.Prompt!;
        access.Revoke();
        Assert.True(await access.EnableAsync(Roots));
        using var client2 = await second.ConnectClientAsync(token);
        await PipeWire.WriteSignalAsync(client2, FrameKind.Hello, token);
        await WaitOnOwnerAsync(access, () => access.Prompt is not null, token);
        Assert.False(access.Decide(oldPrompt, true));
        Assert.Equal(AccessPhase.Decision, access.Phase);
        Assert.Equal(0, scanner.Validations);
        Assert.True(access.Decide(access.Prompt!, false));
        Assert.Equal(ErrorCode.ACCESS_DENIED, await PipeWire.ReadDecisionAsync(client2, token));
    });

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void TrustedWindowsFactsFailClosed(bool differentSid, bool differentPipeSession, bool elevated, bool missing)
    {
        SecurityIdentifier sid = new("S-1-5-21-5-6-7-1000");
        SecurityIdentifier other = new("S-1-5-21-5-6-7-1001");
        var owner = new WindowsAgentEndpoint.TokenFacts(sid, 1, false);
        var peer = new WindowsAgentEndpoint.TokenFacts(differentSid ? other : sid, 1, elevated);
        Assert.False(WindowsAgentEndpoint.Matches(owner, differentPipeSession ? 2u : 1u, missing ? null : peer));
        Assert.True(WindowsAgentEndpoint.Matches(owner, 1, owner));
        Assert.False(WindowsAgentEndpoint.Matches(owner, 1, owner with { Session = 0 }));
    }

    [Fact]
    public Task WpfViewStartsOffWithoutReadingSettingsAndHasNoDefaultGrantOrActionButton() => OnSta(dispatcher =>
    {
        using var view = new AgentAccessView(new WindowsScanner(),
            () => throw new InvalidOperationException("Startup must not read restrictions."));
        Assert.Equal("Acceso deshabilitado.", Assert.IsType<TextBlock>(view.FindName("StatusText")).Text);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<GroupBox>(view.FindName("Consent")).Visibility);
        Assert.False(Assert.IsType<Button>(view.FindName("Accept")).IsDefault);
        Assert.False(Assert.IsType<Button>(view.FindName("Inspect")).IsEnabled);
        Assert.False(Assert.IsType<Button>(view.FindName("Discard")).IsEnabled);
        return Task.CompletedTask;
    });

    private static readonly OpaqueId UnexpectedId = new("17171717171717171717171717171717");

    private sealed class Rig : IDisposable
    {
        private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        private NamedPipeClientStream? client;
        private int sequence;
        public readonly Scanner Scanner = new();
        public readonly Endpoint Endpoint = new();
        public readonly Clock Clock = new();
        public readonly AgentAccessService Access;
        public int Opens;
        public Func<ScanSettings> Restrictions = () => ScanSettings.Default;
        public CancellationToken Token => deadline.Token;
        public NamedPipeClientStream Client => client ?? throw new InvalidOperationException();

        public Rig(Dispatcher dispatcher, IAgentScopeScanner? scanner = null,
            Func<CancellationToken, Task<bool>>? checkPreferences = null) =>
            Access = new(dispatcher, scanner ?? Scanner, () => Restrictions(), () => { Opens++; return Endpoint; },
                Clock, checkPreferences);

        public async Task OpenAsync(IReadOnlyList<AgentRootSelection>? roots = null)
        {
            Assert.True(await Access.EnableAsync(roots ?? Roots));
            client = await Endpoint.ConnectClientAsync(Token);
        }

        public async Task<AgentPrompt> HelloAsync()
        {
            await PipeWire.WriteSignalAsync(Client, FrameKind.Hello, Token);
            await WaitAsync(() => Access.Prompt is not null);
            return Assert.IsType<AgentPrompt>(Access.Prompt);
        }

        public async Task PairAsync()
        {
            Assert.True(Access.Decide(await HelloAsync(), true));
            Assert.Null(await PipeWire.ReadDecisionAsync(Client, Token));
            var nonce = await PipeWire.ReadProofAsync(Client, FrameKind.Challenge, Token);
            await PipeWire.WriteProofAsync(Client, FrameKind.ChallengeResponse, nonce, Token);
            await PipeWire.ReadSignalAsync(Client, FrameKind.Ready, Token);
            await WaitAsync(() => Access.Phase == AccessPhase.Connected);
        }

        public Task WaitAsync(Func<bool> done) => WaitOnOwnerAsync(Access, done, Token);

        // Transport terminal and owner disposal are deliberately distinct transitions.
        public Task WaitForRetirementAsync() => WaitAsync(() => !Access.IsEnabled && Endpoint.Disposed);

        public async Task<Outcome<T>> CallAsync<T>(IArguments args) where T : class, IResult
        {
            var seq = ++sequence;
            await PipeWire.WriteRequestAsync(Client, seq, args, Token);
            return await PipeWire.ReadReplyAsync<T>(Client, seq, args, Token);
        }

        public async Task AssertEofAsync() => Assert.Equal(0, await Client.ReadAsync(new byte[1], Token));

        public void Dispose()
        {
            Access.Dispose();
            client?.Dispose();
            Endpoint.Dispose();
            deadline.Dispose();
        }
    }

    private static async Task WaitOnOwnerAsync(AgentAccessService access, Func<bool> done, CancellationToken token)
    {
        if (done())
            return;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (done())
                completed.TrySetResult();
        }
        access.Changed += Check;
        try { await completed.Task.WaitAsync(token); }
        finally { access.Changed -= Check; }
    }
}
