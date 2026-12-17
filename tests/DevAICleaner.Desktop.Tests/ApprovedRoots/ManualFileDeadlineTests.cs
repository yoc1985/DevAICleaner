using System.IO;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Desktop.Tests.ApprovedRoots;

public sealed partial class ManualFileSimulationTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task PublicationWhenFinalPreferenceCheckIsPending(bool writeExternalPreferenceChange, bool expire) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var clock = new BatchClock();
        var paths = new[] { fixture.File("already-read.txt"), fixture.File("pending-preferences.txt"), fixture.File("untouched-tail.txt") };
        using var vm = fixture.Model(clock, paths);
        var bound = TimeSpan.FromSeconds(4);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trackReads = false;
        var preferenceReads = 0;
        var preferences = fixture.BindPreferences(vm, () =>
        {
            // The initial check and the first file's post-read check finish.
            if (Volatile.Read(ref trackReads) && Interlocked.Increment(ref preferenceReads) == 3)
            {
                reached.SetResult();
                if (!release.Task.WaitAsync(TimeSpan.FromSeconds(12)).GetAwaiter().GetResult())
                    throw new OperationCanceledException(); // Do not open the fixture after the timed-out command settles.
            }
            return fixture.PreferenceStore();
        });
        var admitted = Assert.IsType<CatalogSnapshot>(preferences.Snapshot);
        using var saved = await fixture.OpenOffer(vm);
        await PickAndMark(vm, paths.Length);
        var before = paths.Select(File.ReadAllBytes).ToArray();
        var fileReads = 0;
        fixture.Checkpoint = () => Interlocked.Increment(ref fileReads);
        var publishedMatch = false;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.ManualFiles) &&
                vm.ManualFiles.Preview?.Entries.Any(entry => entry.Exclusion is null) == true)
                publishedMatch = true;
        };
        Volatile.Write(ref trackReads, true);

        var run = Simulate(vm);
        try
        {
            var first = await Task.WhenAny(reached.Task, run).WaitAsync(bound);
            if (first == run)
                await run;
            Assert.Same(reached.Task, first);
            if (writeExternalPreferenceChange)
                fixture.ProtectFolderOnDisk(admitted);
            if (expire)
                clock.Expire();
            else
                release.SetResult(true);
            // In the deadline cases the store factory remains blocked until after public completion.
            await run.WaitAsync(bound);
        }
        finally
        {
            release.TrySetResult(false);
            await run.WaitAsync(bound);
        }

        Assert.False(vm.CancelManualSimulationCommand.CanExecute(null));
        Assert.Empty(vm.ActionRows);
        Assert.Null(vm.Preview);
        Assert.False(vm.SimulateCommand.CanExecute(null));
        Assert.False(vm.RecycleCommand!.CanExecute(null));
        Assert.False(vm.PermanentDeleteCommand!.CanExecute(null));
        Assert.Equal(0, fixture.Actions.Calls);
        for (var index = 0; index < paths.Length; index++)
            Assert.Equal(before[index], File.ReadAllBytes(paths[index]));
        var completes = !expire && !writeExternalPreferenceChange;
        Assert.Equal(completes ? 3 : 2, Volatile.Read(ref fileReads));
        Assert.Equal(completes ? 4 : 3, Volatile.Read(ref preferenceReads));
        Assert.True(publishedMatch == completes, $"Unexpected match publication: {vm.ManualFiles.Preview?.Summary}");

        if (expire)
        {
            var report = Report(vm);
            Assert.False(report.FullyChecked);
            Assert.Contains("No se reintentó automáticamente.", report.Summary);
            Assert.Equal(paths.Length, report.Entries.Length);
            for (var index = 0; index < paths.Length; index++)
            {
                var entry = report.Entries[index];
                Check(entry, paths[index], SkipReason.ElapsedLimit, false);
                Assert.Equal("—", entry.CheckedLogicalBytes);
            }
        }
        else if (writeExternalPreferenceChange)
        {
            Assert.Null(vm.ManualFiles.Preview);
            Assert.False(vm.ManualFiles.Available);
        }
        else
        {
            var report = Report(vm);
            Assert.True(report.FullyChecked);
            Assert.Equal(paths.Length, report.Entries.Length);
            for (var index = 0; index < paths.Length; index++)
                Check(report.Entries[index], paths[index], null, true);
        }
    });
}
