using System.Collections.Concurrent;
using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

// No file system, subprocess, native contention, or fake clock in these wait tests.
public sealed class ScanWaitTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CallerCanLeaveButTheSingleReadStaysOwnedUntilItDrains(bool cancel, bool faultAfterRelease)
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var sawStop = false;
        var progress = new ConcurrentQueue<ScanProgress>();
        var scanner = new WindowsScanner((_, stop, sink) =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return Observation();
            sink?.Report(new(1, 0, TimeSpan.Zero));
            entered.SetResult();
            Assert.True(release.Wait(Watchdog), "Managed fixture was not released.");
            sawStop = stop();
            sink?.Report(new(2, 1, TimeSpan.Zero));
            if (faultAfterRelease)
                throw new InvalidOperationException("fixture late fault");
            return Observation();
        });
        var abandoned = scanner.ScanAsync(Request(cancel ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(350)),
            cancellation.Token, new InlineProgress(progress.Enqueue));
        Task<ScanResult>? busy = null;
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            if (cancel)
                cancellation.Cancel();
            var stopped = await abandoned.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(cancel ? ScanStatus.Cancelled : ScanStatus.Partial, stopped.Status);
            Assert.Equal(1, stopped.Omissions[cancel ? SkipReason.Cancelled : SkipReason.ElapsedLimit]);
            Assert.Empty(stopped.Items);
            Assert.Equal(0, stopped.EstimatedBytes);

            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            busy = scanner.ScanAsync(Request(Watchdog));
            var refused = await busy.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(ScanStatus.Refused, refused.Status);
            Assert.Equal(SkipReason.ScanBusy, Assert.Single(refused.Omissions).Key);
            Assert.Empty(refused.Items);
            var stale = await scanner.RevalidateAsync(Request(Watchdog), Assert.Single(Observation().Items)).WaitAsync(Watchdog);
            Assert.Equal(new ScanRevalidation(false, SkipReason.ScanBusy), stale);
            Assert.Equal(1, Volatile.Read(ref calls));

            release.Set();
            await draining.WaitAsync(Watchdog);
            Assert.True(sawStop);
            Assert.Equal(new ScanProgress(1, 0, TimeSpan.Zero), Assert.Single(progress));
            Assert.Empty(stopped.Items);

            var next = await scanner.ScanAsync(Request(Watchdog)).WaitAsync(Watchdog);
            Assert.Equal(ScanStatus.Complete, next.Status);
            Assert.Equal("synthetic.tmp", Assert.Single(next.Items).Name);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            release.Set();
            await abandoned.WaitAsync(Watchdog);
            if (busy is not null)
                await busy.WaitAsync(Watchdog);
        }
    }

    [Fact]
    public async Task AWorkerFaultBeforeTheDeadlineIsNotMistakenForAnElapsedLimit()
    {
        var fault = new TimeoutException("fixture read exception");
        var scanner = new WindowsScanner((_, _, _) => throw fault);
        Assert.Same(fault, await Assert.ThrowsAsync<TimeoutException>(() => scanner.ScanAsync(Request(Watchdog))));
    }

    [Fact]
    public async Task OlderRecognizedDevelopmentItemsCannotEnterRevalidation()
    {
        var scanner = new WindowsScanner((_, _, _) => throw new InvalidOperationException("Unexpected read"));
        var historical = new CleanItem(@"D:\synthetic\obj\project.assets.json", ScanCatalog.Factory.Development,
            CandidateKind.RecognizedDotnetIntermediate, default, 10, DateTimeOffset.UnixEpoch, "fixture", null);
        var result = await scanner.RevalidateAsync(new(CleanMode.AiDev, [@"D:\synthetic"]), historical);
        Assert.Equal(new ScanRevalidation(false, SkipReason.ArtifactProvenanceUnverified), result);
    }

    [Fact]
    public async Task BlockedProgressCannotExtendTheCallerWaitOrSendAnotherUpdate()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = 0;
        var scanner = new WindowsScanner((_, _, sink) =>
        {
            sink!.Report(new(1, 0, TimeSpan.Zero));
            sink.Report(new(2, 1, TimeSpan.Zero));
            return Observation();
        });
        var delivery = new InlineProgress(_ =>
        {
            if (Interlocked.Increment(ref updates) == 1)
            {
                entered.SetResult();
                Assert.True(release.Wait(Watchdog), "Managed callback was not released.");
            }
        });
        var scan = scanner.ScanAsync(Request(TimeSpan.FromMilliseconds(350)), progress: delivery);
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            var result = await scan.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(ScanStatus.Partial, result.Status);
            Assert.Equal(1, result.Omissions[SkipReason.ElapsedLimit]);
            Assert.Empty(result.Items);
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            release.Set();
            await draining.WaitAsync(Watchdog);
            Assert.Equal(1, Volatile.Read(ref updates));
        }
        finally
        {
            release.Set();
            await scan.WaitAsync(Watchdog);
        }
    }

    private static ScanRequest Request(TimeSpan elapsed) =>
        new(CleanMode.General, [@"D:\synthetic"], limits: new(10, 10, elapsed));

    private static ScanResult Observation() => new(ScanStatus.Complete,
        [new(@"D:\synthetic\synthetic.tmp", ScanCatalog.Factory.General, CandidateKind.StaleUserTemporaryFile,
            default, 10, DateTimeOffset.UnixEpoch, "fixture", null)],
        ImmutableDictionary<SkipReason, int>.Empty, new(2, 1, TimeSpan.Zero), 10);

    private sealed class InlineProgress(Action<ScanProgress> publish) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => publish(value);
    }
}
