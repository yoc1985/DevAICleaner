using System.Security.Cryptography;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task IndependentDesktopProvenanceNativeAndV1Differential() => OnSta(async dispatcher =>
    {
        var fixture = Path.Combine(Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")!, Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(fixture));
        string[] roots = [Path.Combine(fixture, "a"), Path.Combine(fixture, "b")];
        string[] files = [.. roots.Select(p => Path.Combine(p, "same-name.tmp"))];
        var written = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < roots.Length; i++)
        {
            Directory.CreateDirectory(roots[i]);
            using (var file = new FileStream(files[i], FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(Enumerable.Repeat((byte)(i + 1), 11 + i * 18).ToArray());
            File.SetLastWriteTimeUtc(files[i], written);
        }
        string[] Hashes() => [.. files.Select(p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))))];
        var before = Hashes();
        var spy = new IndependentNativeScanner(new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(fixture, []))));
        using var rig = new Rig(dispatcher, spy);
        await rig.OpenAsync([.. roots.Select((p, i) => new AgentRootSelection(p, $"Sandbox {i}", [CleanMode.General]))]);
        await rig.PairAsync();
        var rootReply = Assert.IsType<ListRootsResult>((await rig.CallAsync<ListRootsResult>(new ListRootsArgs())).Value);
        Assert.Equal(2, rootReply.Roots.Length);
        var start = new StartScanArgs([.. rootReply.Roots.Select(r => r.Id)], ScanMode.General);
        var scan = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(start)).Value).ScanId;
        await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
        Assert.Equal(AccessEvent.ScanComplete, rig.Access.LastEvent);
        var complete = Assert.IsType<ScanStatusResult>((await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(scan))).Value);
        var page = await PageAsync(rig, scan);
        Assert.Equal(new long[] { 11, 29 }, page.Candidates.Select(c => c.EstimatedBytes).Order().ToArray());
        Assert.All(page.Candidates, c => Assert.False(c.RecyclingAvailable));
        var historicalReadObserved = false;
        CheckIndependentNativeHistory(rig, spy, scan, page, files, ref historicalReadObserved);
        Assert.True(historicalReadObserved, "The desktop retains the exact native row.");
        var invalid = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(scan, [UnexpectedId]));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, invalid.Error);
        Assert.Equal(before, Hashes());
        var lower = DateTimeOffset.UtcNow + Limits.ProposalLifetime;
        var proposal = Assert.IsType<PrepareCleanupResult>((await rig.CallAsync<PrepareCleanupResult>(
            new PrepareCleanupArgs(scan, [.. page.Candidates.OrderByDescending(c => c.EstimatedBytes).Select(c => c.Id)]))).Value);
        var upper = DateTimeOffset.UtcNow + Limits.ProposalLifetime;
        Assert.InRange(proposal.ExpiresAtUtc, lower, upper);
        Assert.Null(rig.Access.Review);
        var pending = Assert.IsType<AgentProposalNotice>(rig.Access.Pending);
        Assert.Equal(proposal.ProposalId, pending.Id);
        Assert.True(await rig.Access.OpenReviewAsync(proposal.ProposalId));
        var review = Assert.IsType<AgentReview>(rig.Access.Review);
        Assert.Equal(files.Reverse(), review.Items.Select(row => row.PrivatePath));
        var discarded = rig.Access.Discard(proposal.ProposalId);
        Assert.True(discarded);
        Assert.Null(rig.Access.Review);
        Assert.Null(rig.Access.Pending);
        var repeated = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(scan, [page.Candidates[0].Id]));
        Assert.Equal(ErrorCode.INVALID_ARGUMENT, repeated.Error);
        Assert.Equal(before, Hashes());

        spy.Limit = new(1, 10, TimeSpan.FromSeconds(10));
        var partialScan = Assert.IsType<StartScanResult>((await rig.CallAsync<StartScanResult>(start)).Value).ScanId;
        await rig.WaitAsync(() => rig.Access.LastEvent is not AccessEvent.ScanStarted);
        Assert.Equal(AccessEvent.ScanPartial, rig.Access.LastEvent);
        var partial = Assert.IsType<ScanStatusResult>((await rig.CallAsync<ScanStatusResult>(new ScanStatusArgs(partialScan))).Value);
        var partialPage = await PageAsync(rig, partialScan);
        CheckIndependentPartialHistory(rig, spy, partialScan, partialPage);
        var denied = await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(partialScan, [UnexpectedId]));
        Assert.Equal(ErrorCode.STALE_SCAN, denied.Error);
        Assert.Equal(before, Hashes());
        Assert.Equal(ScanState.Complete, complete.Scan.State);
        Assert.Equal(ScanState.Partial, partial.Scan.State);
    });

    partial void CheckIndependentNativeHistory(Rig rig, IndependentNativeScanner spy, OpaqueId scan,
        ListCandidatesResult page, string[] files, ref bool historicalReadObserved);
    partial void CheckIndependentPartialHistory(Rig rig, IndependentNativeScanner spy, OpaqueId scan,
        ListCandidatesResult page);

    private sealed class IndependentNativeScanner(AgentScopeScanner inner) : IAgentScopeScanner
    {
        public ScanLimits? Limit;
        public AgentScan? Last;
        public IDisposable? Bound;
        public int Validations;

        public async Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings, CancellationToken token)
        {
            var binding = await inner.BindAsync(roots, settings, token);
            Bound = binding.Scope;
            return binding;
        }

        public Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token)
        {
            Validations++;
            return inner.ValidateAsync(binding, settings, token);
        }

        public async Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices,
            ScanSettings settings, ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token) =>
            Last = await inner.ScanAsync(binding, mode, indices, settings, Limit ?? limits, progress, token);
    }
}
