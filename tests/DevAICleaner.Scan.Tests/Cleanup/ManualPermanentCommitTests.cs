using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests.Cleanup;

public sealed class ManualPermanentCommitTests
{
    [Fact]
    public void DispatcherMayWaitWithoutScannerLockButDispositionRunsInsideIt()
    {
        var observationGate = new object();
        var order = new List<string>();
        var result = PermanentCommit.Run(observationGate, () => Monitor.IsEntered(observationGate),
            CancellationToken.None, commit =>
            {
                Assert.False(Monitor.IsEntered(observationGate));
                Task.Run(commit).GetAwaiter().GetResult();
                Assert.False(Monitor.IsEntered(observationGate));
                lock (observationGate)
                    order.Add("new observation");
            }, () =>
            {
                Assert.True(Monitor.IsEntered(observationGate));
                order.Add("disposition");
            });

        Assert.Equal(ManualPermanentReason.None, result);
        Assert.Equal(new[] { "disposition", "new observation" }, order);
    }

    [Theory]
    [InlineData(false, ManualPermanentReason.InvalidObservation)]
    [InlineData(true, ManualPermanentReason.Cancelled)]
    public void SupersessionOrCancellationWhileWaitingForUiPreventsDisposition(bool cancel,
        ManualPermanentReason expected)
    {
        var observationGate = new object();
        using var cancellation = new CancellationTokenSource();
        var current = true;
        var result = PermanentCommit.Run(observationGate, () => current, cancellation.Token, commit =>
        {
            lock (observationGate)
            {
                if (cancel)
                    cancellation.Cancel();
                else
                    current = false;
            }
            commit();
        }, () => Assert.Fail("Disposition must not run."));

        Assert.Equal(expected, result);
    }

    [Fact]
    public void RefusalCannotLeaveAnActionForLater()
    {
        Action? later = null;
        var calls = 0;
        var result = PermanentCommit.Run(new object(), () => true, CancellationToken.None,
            commit => later = commit, () => calls++);

        Assert.Equal(ManualPermanentReason.CommitRefused, result);
        Assert.IsType<Action>(later)();
        Assert.Equal(0, calls);
    }

    [Fact]
    public void CallbackCanCommitOnlyOnceAndCancellationAfterwardsDoesNotUndoCommit()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var result = PermanentCommit.Run(new object(), () => true, cancellation.Token, commit =>
        {
            commit();
            commit();
            cancellation.Cancel();
            commit();
        }, () => calls++);

        Assert.Equal(ManualPermanentReason.None, result);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false, ManualPermanentReason.CommitRefused)]
    [InlineData(true, ManualPermanentReason.None)]
    public void DispatcherAbortCannotChangeAnAlreadyInvokedDisposition(bool admitted, ManualPermanentReason expected)
    {
        var calls = 0;
        var result = PermanentCommit.Run(new object(), () => true, CancellationToken.None, commit =>
        {
            if (admitted)
                commit();
            throw new OperationCanceledException();
        }, () => calls++);

        Assert.Equal(expected, result);
        Assert.Equal(admitted ? 1 : 0, calls);
    }
}
