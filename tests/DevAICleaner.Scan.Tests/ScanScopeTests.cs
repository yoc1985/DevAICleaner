using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class EffectiveRuleTests
{
    [Theory]
    [InlineData("user_temp_files", "temp", true)]
    [InlineData("different", "temp", false)]
    [InlineData("user_temp_files", "different", false)]
    public void EffectiveRuleEqualityUsesValuesOfIndependentRules(string id, string category, bool expected)
    {
        var left = new ScanRule("user_temp_files", "temp");
        var right = new ScanRule(id, category);
        Assert.NotSame(left, right);
        Assert.Equal(expected, EffectiveScanPolicy.SameRule(left, right));
        Assert.Equal(expected, EffectiveScanPolicy.SameRule(right, left));
    }
}

public sealed class ScanScopeTests : Fixture
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task BindingAndValidationDoNotEnumerateAndScanOnlySelectedRootsAndModes()
    {
        var first = TempFile(@"first\first.tmp");
        var second = TempFile(@"second\second.tmp");
        var entries = 0;
        var scanner = ScopedScanner(probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeTraversal)
                Interlocked.Increment(ref entries);
        }));
        using var scope = Bound(await scanner.BindScopeAsync(
            [Selection(Path.GetDirectoryName(first)!), Selection(Path.GetDirectoryName(second)!)]));
        Assert.Equal(ScanScopeStatus.Success, await scanner.ValidateScopeAsync(scope));
        Assert.Equal(0, entries);

        var invalidMode = await scanner.ScanScopedAsync(scope, CleanMode.AiDev, [1]);
        Assert.Equal(ScanScopeStatus.Refused, invalidMode.Status);
        Assert.Null(invalidMode.Scan);
        Assert.Equal(0, entries);

        var valid = await scanner.ScanScopedAsync(scope, CleanMode.General, [1]);
        Assert.Equal(ScanScopeStatus.Success, valid.Status);
        var scan = Assert.IsType<ScanResult>(valid.Scan);
        Assert.Equal(ScanStatus.Complete, scan.Status);
        Assert.Equal(second, Assert.Single(scan.Items).FullPath);
        Assert.False(scan.Items[0].RecyclingAvailable);
        Assert.Equal(1, entries);
    }

    [Fact]
    public async Task ARejectedMultiRootBindDoesNotEnterAnyRootOrLeaveAHandlePinned()
    {
        var allowed = Path.GetDirectoryName(TempFile(@"allowed\first.tmp"))!;
        var denied = Path.GetDirectoryName(TempFile(@"denied\second.tmp"))!;
        var entries = 0;
        var scanner = ScopedScanner(protections: [denied], probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeTraversal)
                Interlocked.Increment(ref entries);
        }));

        var bind = await scanner.BindScopeAsync([Selection(allowed), Selection(denied)]);
        Assert.Equal(ScanScopeStatus.Refused, bind.Status);
        Assert.Null(bind.Scope);
        Assert.Equal(0, entries);
        Directory.Move(allowed, Path.Combine(Temp, "after-refusal"));
    }

    [Fact]
    public async Task ExactTraversalOpenMustMatchTheBoundObjectEvenAfterSuccessfulPreflight()
    {
        var root = Path.GetDirectoryName(TempFile(@"allowed\first.tmp"))!;
        var other = Path.GetDirectoryName(TempFile(@"other\second.tmp"))!;
        var boundIdentity = ReadDirectoryIdentity(root);
        var otherIdentity = ReadDirectoryIdentity(other);
        Assert.NotEqual(boundIdentity, otherIdentity);
        var entries = 0;
        var compares = 0;
        var scanner = ScopedScanner(probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeTraversal)
                Interlocked.Increment(ref entries);
        }, opened =>
        {
            Assert.Equal(boundIdentity, opened);
            Interlocked.Increment(ref compares);
            return otherIdentity;
        }));
        using var scope = Bound(await scanner.BindScopeAsync([Selection(root)]));
        Assert.Equal(ScanScopeStatus.Success, await scanner.ValidateScopeAsync(scope));

        var scan = await scanner.ScanScopedAsync(scope, CleanMode.General, [0]);
        Assert.Equal(ScanScopeStatus.Stale, scan.Status);
        Assert.Null(scan.Scan);
        Assert.Equal(1, compares);
        Assert.Equal(0, entries);
    }

    [Fact]
    public async Task EffectivePolicyComparesResolvedComponentsAndSetsNotJsonOrObjectIdentity()
    {
        TempFile(@"one\first.tmp");
        TempFile(@"two\second.tmp");
        var one = Path.Combine(Temp, "one");
        var two = Path.Combine(Temp, "two");
        var settings = Path.Combine(Root, "policy.json");
        Write(settings, Policy([one, two]));
        var scanner = ScopedScanner(settings);
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)], ScanSettings.Parse(Policy([two]))));

        Write(settings, Policy([two.ToUpperInvariant(), one + @"\"], pretty: true));
        Assert.Equal(ScanScopeStatus.Success,
            await scanner.ValidateScopeAsync(scope, ScanSettings.Parse(Policy([one]))));
        Write(settings, Policy([two]));
        Assert.Equal(ScanScopeStatus.Stale, await scanner.ValidateScopeAsync(scope));
        Assert.Equal(ScanScopeStatus.Stale, (await scanner.ScanScopedAsync(scope, CleanMode.General, [0])).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionProtectionsOrDisabledRulesThatChangeThePolicyInvalidateTheGrant(bool disable)
    {
        var scanner = ScopedScanner();
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        var changed = ScanSettings.Parse(disable ? Policy([], disabled: ["user_temp_files"])
            : Policy([Path.Combine(Temp, "protected-child")]));
        Assert.Equal(ScanScopeStatus.Stale, await scanner.ValidateScopeAsync(scope, changed));
        Assert.Equal(ScanScopeStatus.Stale, await scanner.ValidateScopeAsync(scope)); // A stale grant cannot be revived.
        if (disable)
            Assert.Equal(ScanScopeStatus.Refused, (await scanner.BindScopeAsync([Selection(Temp)], changed)).Status);
    }

    [Fact]
    public async Task InvalidSettingsAtTheEndOfBindingDoNotIssueAnAuthority()
    {
        var path = Path.Combine(Root, "policy.json");
        var root = Path.GetDirectoryName(TempFile(@"selected\old.tmp"))!;
        var scanner = ScopedScanner(path, probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeBindingReturn)
                Write(path, "invalid during bind");
        }));

        var bind = await scanner.BindScopeAsync([Selection(root)]);
        using var unexpected = bind.Scope;
        Assert.Equal(ScanScopeStatus.Refused, bind.Status);
        Assert.Null(bind.Scope);
        Directory.Move(root, Path.Combine(Temp, "after-invalid-policy"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableOrInvalidSettingsRefuseBothNewBindsAndPreviouslyValidGrants(bool unreadable)
    {
        var path = Path.Combine(Root, "policy.json");
        TempFile("old.tmp");
        var scanner = ScopedScanner(path);
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        using var secondScope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        Assert.Equal(ScanScopeStatus.Success, (await scanner.ScanScopedAsync(scope, CleanMode.General, [0])).Status);
        if (unreadable)
            Directory.CreateDirectory(path); // A directory cannot be read as a settings document; no contention/ACLs.
        else
            Write(path, "not valid JSON");

        Assert.Equal(ScanScopeStatus.Refused, (await scanner.BindScopeAsync([Selection(Temp)])).Status);
        Assert.Equal(ScanScopeStatus.Stale, await scanner.ValidateScopeAsync(scope));
        var scan = await scanner.ScanScopedAsync(secondScope, CleanMode.General, [0]);
        Assert.Equal(ScanScopeStatus.Stale, scan.Status);
        Assert.Null(scan.Scan);
    }

    [Fact]
    public async Task PolicyChangeAfterObservationsSuppressesTheWholeResult()
    {
        var path = Path.Combine(Root, "policy.json");
        var candidate = TempFile("old.tmp");
        var progress = new List<ScanProgress>();
        var reachedEnd = false;
        var scanner = ScopedScanner(path, probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforePublicationCheck)
            {
                reachedEnd = true;
                Write(path, Policy([candidate]));
            }
        }));
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        var scan = await scanner.ScanScopedAsync(scope, CleanMode.General, [0],
            progress: new InlineProgress(progress.Add));
        Assert.True(reachedEnd);
        Assert.Contains(progress, update => update.EntriesVisited > 0);
        Assert.All(progress, update => Assert.Equal(0, update.CandidatesFound));
        Assert.Equal(ScanScopeStatus.Stale, scan.Status);
        Assert.Null(scan.Scan);
    }

    [Fact]
    public async Task BindingIsInstanceOwnedExpiringAndDisposable()
    {
        var root = Path.GetDirectoryName(TempFile(@"owned\old.tmp"))!;
        var clock = new ScopeClock(Now);
        var scanner = ScopedScanner(clock: clock);
        using var scope = Bound(await scanner.BindScopeAsync([Selection(root)]));
        var different = ScopedScanner();
        Assert.Equal(ScanScopeStatus.Stale, await different.ValidateScopeAsync(scope));
        Assert.Equal(ScanScopeStatus.Stale, (await different.ScanScopedAsync(scope, CleanMode.General, [0])).Status);
        clock.Advance(TimeSpan.FromMinutes(45));
        Assert.Equal(ScanScopeStatus.Stale, await scanner.ValidateScopeAsync(scope));
        scope.Dispose();
        Directory.Move(root, Path.Combine(Temp, "moved"));
        using var fresh = Bound(await scanner.BindScopeAsync([Selection(Path.Combine(Temp, "moved"))]));
        fresh.Dispose();
        Assert.Equal(ScanScopeStatus.Stale, await scanner.ValidateScopeAsync(fresh));
    }

    [Fact]
    public async Task AnAbandonedBindDrainsAndReleasesUnhandedDirectoryPins()
    {
        var root = Path.GetDirectoryName(TempFile(@"selected\old.tmp"))!;
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = ScopedScanner(probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeBindingReturn)
            {
                entered.SetResult();
                Assert.True(release.Wait(Watchdog), "Managed binding pause was not released.");
            }
        }));
        var bind = scanner.BindScopeAsync([Selection(root)], cancellationToken: cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            cancellation.Cancel();
            var stopped = await bind.WaitAsync(Watchdog);
            Assert.Equal(ScanScopeStatus.Cancelled, stopped.Status);
            Assert.Null(stopped.Scope);
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            Assert.Equal(SkipReason.ScanBusy, Assert.Single((await scanner.ScanAsync(General(root))).Omissions).Key);
            release.Set();
            await draining.WaitAsync(Watchdog);
            Directory.Move(root, Path.Combine(Temp, "after-abandoned-bind"));
        }
        finally
        {
            release.Set();
            var result = await bind.WaitAsync(Watchdog);
            result.Scope?.Dispose();
        }
    }

    [Fact]
    public async Task RevocationAfterTraversalWithholdsObservations()
    {
        TempFile("old.tmp");
        WindowsScanScope? scope = null;
        var scanner = ScopedScanner(probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforePublicationCheck)
                scope!.Dispose();
        }));
        using var binding = scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        var scan = await scanner.ScanScopedAsync(binding, CleanMode.General, [0]);
        Assert.Equal(ScanScopeStatus.Stale, scan.Status);
        Assert.Null(scan.Scan);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AStoppedScopeWalkDoesNotAdmitTheNextEntryOpen(bool expire, bool abandonCaller)
    {
        for (var index = 0; index < 70; index++)
            TempFile($"item-{index:D2}.tmp");

        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ScopeClock(Now);
        var opens = 0;
        var completions = 0;
        var progress = new List<ScanProgress>();
        var scanner = ScopedScanner(clock: clock, probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeEntryOpen)
                Interlocked.Increment(ref opens);
            if (stage == ScopeReadStage.BeforePublicationCheck)
                Interlocked.Increment(ref completions);
        }));
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        if (expire)
            clock.Advance(WindowsScanner.ScopeLifetime - TimeSpan.FromTicks(1));
        var scan = scanner.ScanScopedAsync(scope, CleanMode.General, [0],
            cancellationToken: cancellation.Token, progress: new InlineProgress(update =>
            {
                progress.Add(update);
                if (update.EntriesVisited == 64 && entered.TrySetResult())
                    Assert.True(release.Wait(Watchdog), "Managed walk pause was not released.");
            }));

        try
        {
            await entered.Task.WaitAsync(Watchdog);
            Assert.Equal(63, Volatile.Read(ref opens));
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            if (expire)
                clock.Advance(TimeSpan.FromTicks(1));
            else
                scope.Dispose();
            if (abandonCaller)
            {
                cancellation.Cancel();
                var stopped = await scan.WaitAsync(Watchdog);
                Assert.Equal(ScanScopeStatus.Cancelled, stopped.Status);
                Assert.Null(stopped.Scan);
            }
            Assert.False(draining.IsCompleted);
            Assert.Equal(SkipReason.ScanBusy, Assert.Single((await scanner.ScanAsync(General(Temp))).Omissions).Key);
            release.Set();
            var result = await scan.WaitAsync(Watchdog);
            await draining.WaitAsync(Watchdog);

            Assert.Equal(63, Volatile.Read(ref opens)); // Includes the awaited callback's very next potential open.
            Assert.Equal(0, Volatile.Read(ref completions));
            Assert.Equal(abandonCaller ? ScanScopeStatus.Cancelled : ScanScopeStatus.Stale, result.Status);
            Assert.Null(result.Scan);
            Assert.Equal(0, Assert.Single(progress).CandidatesFound);
            Assert.Equal(ScanStatus.Complete, (await scanner.ScanAsync(General(Temp))).Status);
        }
        finally
        {
            release.Set();
            await scan.WaitAsync(Watchdog);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbandonedScopeValidationKeepsTheManualReadSlotUntilItDrains(bool cancel)
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = ScopedScanner(probe: new(stage =>
        {
            if (stage == ScopeReadStage.BeforeValidation && entered.TrySetResult())
                Assert.True(release.Wait(Watchdog), "Managed validation pause was not released.");
        }));
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        var validation = scanner.ValidateScopeAsync(scope,
            timeBudget: cancel ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(500),
            cancellationToken: cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            if (cancel)
                cancellation.Cancel();
            Assert.Equal(cancel ? ScanScopeStatus.Cancelled : ScanScopeStatus.TimeBudgetExceeded,
                await validation.WaitAsync(Watchdog));
            var draining = Assert.IsAssignableFrom<Task>(scanner.ActiveRead);
            Assert.False(draining.IsCompleted);
            Assert.Equal(SkipReason.ScanBusy, Assert.Single((await scanner.ScanAsync(General(Temp))).Omissions).Key);
            Assert.Equal(ScanScopeStatus.Busy, (await scanner.BindScopeAsync([Selection(Temp)])).Status);
            Assert.Equal(ScanScopeStatus.Busy, (await scanner.ScanScopedAsync(scope, CleanMode.General, [0])).Status);
            release.Set();
            await draining.WaitAsync(Watchdog);
            Assert.Equal(ScanStatus.Complete, (await scanner.ScanAsync(General(Temp))).Status);
            Assert.Equal(ScanScopeStatus.Success, await scanner.ValidateScopeAsync(scope));
        }
        finally
        {
            release.Set();
            await validation.WaitAsync(Watchdog);
        }
    }

    [Fact]
    public async Task TheSharedSlotAlsoRefusesScopeCallsWhileTheManualOwnerWaits()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = ScopedScanner();
        TempFile("old.tmp");
        using var scope = Bound(await scanner.BindScopeAsync([Selection(Temp)]));
        var read = scanner.ScanAsync(General(Temp), progress: new InlineProgress(_ =>
        {
            if (entered.TrySetResult())
                Assert.True(release.Wait(Watchdog), "Managed progress pause was not released.");
        }));
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            Assert.Equal(ScanScopeStatus.Busy, await scanner.ValidateScopeAsync(scope));
            Assert.Equal(ScanScopeStatus.Busy, (await scanner.ScanScopedAsync(scope, CleanMode.General, [0])).Status);
            Assert.Equal(ScanScopeStatus.Busy, (await scanner.BindScopeAsync([Selection(Temp)])).Status);
        }
        finally
        {
            release.Set();
            Assert.Single((await read.WaitAsync(Watchdog)).Items);
        }
    }

    private WindowsScanner ScopedScanner(string? settings = null, string[]? protections = null,
        ScopeReadProbe? probe = null, TimeProvider? clock = null) =>
        new(new ScanProtectionContext(Temp, protections ?? [], settings), clock ?? new TestClock(Now), probe);

    private static ScanScopeSelection Selection(string path) => new(path, [CleanMode.General]);

    private static WindowsScanScope Bound(ScanScopeBindResult result)
    {
        Assert.Equal(ScanScopeStatus.Success, result.Status);
        return Assert.IsAssignableFrom<WindowsScanScope>(result.Scope);
    }

    private static FileIdentity ReadDirectoryIdentity(string root)
    {
        Assert.True(ScanPath.TryParse(root, allowVolume: false, out var path));
        using var chain = NodeChain.Open(path, Native.ResolveVolume(path.Drive), static () => { });
        return chain.Leaf.Identity;
    }

    private static string Policy(string[] paths, bool pretty = false, string[]? disabled = null) =>
        JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = disabled ?? [], protectedPaths = paths },
            new JsonSerializerOptions { WriteIndented = pretty });

    private sealed class InlineProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }

    private sealed class ScopeClock(DateTimeOffset now) : TimeProvider
    {
        private long stamp;
        public override DateTimeOffset GetUtcNow() => now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref stamp);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref stamp, elapsed.Ticks);
    }
}
