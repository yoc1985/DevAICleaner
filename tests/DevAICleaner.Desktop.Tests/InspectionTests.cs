using System.Collections.Immutable;
using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionTests
{
    private const string Root = @"D:\test\temp";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task StartsEmptyAndOnlyScansExplicitRootsInEitherMode()
    {
        var scanner = new Scanner();
        using var vm = Create(scanner);
        Assert.Empty(vm.Roots);
        Assert.Empty(vm.VisibleRows);
        Assert.Equal(0, vm.SelectionCount);
        Assert.False(vm.AnalyzeCommand.CanExecute(null));
        Assert.False(vm.SimulateCommand.CanExecute(null));
        Assert.Empty(scanner.Requests);
        Assert.False(vm.AddRoots([@"D:\", @"\\test\share"]));
        Assert.Empty(vm.Roots);

        Assert.True(vm.AddRoots([Root]));
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(CleanMode.AiDev, Assert.Single(scanner.Requests).Mode);
        vm.Mode = CleanMode.General;
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(CleanMode.General, scanner.Requests[1].Mode);
        Assert.All(scanner.Requests, request => Assert.Equal(Root, Assert.Single(request.Roots)));
    }

    [Fact]
    public async Task BulkSelectsOnlyVisibleLowRiskAndPreviewIncludesHiddenSelection()
    {
        var scanner = new Scanner(Item("first"), Item("second"), Item("medium", RiskLevel.Medium));
        using var vm = await Scanned(scanner);
        vm.Search = "first";
        vm.SelectVisibleCommand.Execute(null);
        vm.Search = "second";
        vm.SelectVisibleCommand.Execute(null);
        Assert.Equal(2, vm.SelectionCount);
        Assert.Equal(1, vm.HiddenSelectionCount);

        await vm.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(vm.Preview);
        Assert.Equal(1, preview.HiddenAtStart);
        Assert.Equal(new[] { "first.tmp", "second.tmp" }, preview.Entries.Select(item => item.Name));
        Assert.All(preview.Entries, entry => Assert.False(entry.RecyclingAvailable));
        Assert.All(scanner.Revalidations, call => Assert.Same(Assert.Single(scanner.Requests), call.Request));
        Assert.Single(scanner.Requests);
    }

    [Fact]
    public async Task MediumIsIndividualAndUnknownHighAndDevelopmentAreNotSelectable()
    {
        using var vm = await Scanned(new Scanner(Item("low"), Item("medium", RiskLevel.Medium),
            Item("high", RiskLevel.High), Item("unknown", (RiskLevel)99),
            Item("inspection") with { Kind = CandidateKind.InspectionOnly },
            Item("oldcontract") with { Kind = CandidateKind.RecognizedDotnetIntermediate },
            Item("unknownkind") with { Kind = (CandidateKind)99 }));
        vm.SelectVisibleCommand.Execute(null);
        Assert.Equal(1, vm.SelectionCount);
        foreach (var row in vm.VisibleRows.Skip(1))
        {
            vm.FocusedRow = row;
            if (row.Name == "medium.tmp")
            {
                Assert.Contains("medio", row.EligibilityText, StringComparison.OrdinalIgnoreCase);
                Assert.True(vm.ToggleFocusedCommand.CanExecute(null));
                vm.ToggleFocusedCommand.Execute(null);
                Assert.True(row.IsMarked);
            }
            else
            {
                Assert.False(vm.ToggleFocusedCommand.CanExecute(null));
                vm.ToggleFocusedCommand.Execute(null);
                Assert.False(row.IsMarked);
            }
        }
        Assert.Equal(2, vm.SelectionCount);
    }

    [Theory]
    [InlineData(ScanStatus.Partial, SkipReason.EntryLimit)]
    [InlineData(ScanStatus.Cancelled, SkipReason.Cancelled)]
    [InlineData(ScanStatus.Refused, SkipReason.ScanBusy)]
    public async Task NonCompleteResultsDoNotFurnishPreview(ScanStatus status, SkipReason reason)
    {
        var scanner = new Scanner
        {
            Read = (_, _, _) => Task.FromResult(Result(status, Item("visible")) with
                { Omissions = new Dictionary<SkipReason, int> { [reason] = 4 }.ToImmutableDictionary() })
        };
        using var vm = await Scanned(scanner);
        vm.FocusedRow = Assert.Single(vm.VisibleRows);
        Assert.Equal(4, Assert.Single(vm.Omissions).Count);
        Assert.False(vm.SelectVisibleCommand.CanExecute(null));
        Assert.False(vm.ToggleFocusedCommand.CanExecute(null));
        Assert.False(vm.SimulateCommand.CanExecute(null));
        vm.SimulateCommand.Execute(null);
        Assert.Null(vm.Preview);
        Assert.Empty(scanner.Revalidations);
        if (reason == SkipReason.ScanBusy)
            Assert.Contains("lectura anterior", vm.StatusText);
        Assert.Single(scanner.Requests);
    }

    [Theory]
    [InlineData("roots")]
    [InlineData("mode")]
    [InlineData("protection")]
    [InlineData("new scan")]
    public async Task ScopeChangesAndRescanClearSelectionAndPreview(string change)
    {
        var scanner = new Scanner(Item("old"));
        using var vm = await Scanned(scanner);
        vm.SelectVisibleCommand.Execute(null);
        await vm.SimulateCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Preview);
        var old = Assert.Single(vm.VisibleRows);

        switch (change)
        {
            case "roots": Assert.True(vm.AddRoots([@"D:\test\elsewhere"])); break;
            case "mode": vm.Mode = CleanMode.AiDev; break;
            case "protection": Assert.True(vm.ProtectPath(old.FullPath)); break;
            case "new scan": await vm.AnalyzeCommand.ExecuteAsync(null); break;
        }
        Assert.Equal(0, vm.SelectionCount);
        Assert.Null(vm.Preview);
        Assert.False(old.IsMarked);
        Assert.DoesNotContain(old, vm.VisibleRows);
        if (change == "protection")
        {
            Assert.Empty(vm.VisibleRows);
            Assert.Contains("esta sesión", vm.StatusText);
            await vm.AnalyzeCommand.ExecuteAsync(null);
            Assert.Equal(old.FullPath, Assert.Single(scanner.Requests.Last().Settings!.ProtectedPaths));
        }
    }

    [Fact]
    public async Task NewScanCannotPublishLateRowsOrProgressFromSupersededScan()
    {
        var first = Pending<InspectionResult>();
        IProgress<ScanProgress>? oldProgress = null;
        var scanner = new Scanner();
        scanner.Read = (_, _, progress) =>
        {
            if (scanner.Requests.Count == 1)
            {
                oldProgress = progress;
                return first.Task;
            }
            return Task.FromResult(Result(ScanStatus.Complete, Item("new")));
        };
        using var vm = Create(scanner);
        vm.AddRoots([Root]);
        var stale = vm.AnalyzeCommand.ExecuteAsync(null);
        vm.Mode = CleanMode.General;
        await vm.AnalyzeCommand.ExecuteAsync(null);
        oldProgress!.Report(new(900, 800, TimeSpan.Zero));
        first.SetResult(Result(ScanStatus.Complete, Item("old")));
        await stale;
        Assert.Equal("new.tmp", Assert.Single(vm.VisibleRows).Name);
        Assert.Equal(1, vm.Progress.CandidatesFound);
    }

    [Fact]
    public async Task ProgressIsVisibleAndDoesNotNotifyOncePerScannerReport()
    {
        const int burst = 512;
        var result = Pending<InspectionResult>();
        var latestShown = Pending<bool>();
        var notifications = 0;
        var scanner = new Scanner
        {
            Read = (_, _, progress) =>
            {
                for (var index = 1; index <= burst; index++)
                    progress.Report(new(index, 0, TimeSpan.Zero));
                return result.Task;
            }
        };
        using var vm = Create(scanner);
        vm.AddRoots([Root]);
        vm.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(vm.Progress))
                return;
            notifications++;
            if (vm.Progress.EntriesVisited == burst)
                latestShown.TrySetResult(true);
        };
        var scan = vm.AnalyzeCommand.ExecuteAsync(null);
        try
        {
            await latestShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsScanning);
            Assert.InRange(notifications, 1, burst - 1);
        }
        finally
        {
            result.SetResult(Result(ScanStatus.Complete));
            await scan;
        }
    }

    [Fact]
    public async Task ACancelRequestNeverTurnsAnInTimeCompleteResponseIntoAnEligibleSnapshot()
    {
        var completion = Pending<InspectionResult>();
        var scanner = new Scanner { Read = (_, _, _) => completion.Task };
        using var vm = Create(scanner);
        vm.AddRoots([Root]);
        var task = vm.AnalyzeCommand.ExecuteAsync(null);
        vm.CancelScanCommand.Execute(null);
        completion.SetResult(Result(ScanStatus.Complete, Item("kept")));
        await task;
        Assert.Equal("kept.tmp", Assert.Single(vm.VisibleRows).Name);
        Assert.Contains("cancelado", vm.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.SelectVisibleCommand.CanExecute(null));
    }

    [Fact]
    public async Task SelectionEditDiscardsInFlightPreviewEvenWhenTheSameItemIsRemarked()
    {
        var pending = Pending<ScanRevalidation>();
        var scanner = new Scanner(Item("old")) { Check = (_, _, _) => pending.Task };
        using var vm = await Scanned(scanner);
        vm.FocusedRow = Assert.Single(vm.VisibleRows);
        vm.ToggleFocusedCommand.Execute(null);
        var simulation = vm.SimulateCommand.ExecuteAsync(null);
        vm.ClearSelectionCommand.Execute(null);
        vm.ToggleFocusedCommand.Execute(null);
        pending.SetResult(new(true, null));
        await simulation;
        Assert.Null(vm.Preview);
        Assert.Equal(1, vm.SelectionCount);
        Assert.True(vm.SimulateCommand.CanExecute(null));
    }

    [Fact]
    public async Task NewScanDiscardsRevalidationsEvenIfTheSameItemIsVisibleAgain()
    {
        var pending = Pending<ScanRevalidation>();
        var scanner = new Scanner(Item("same")) { Check = (_, _, _) => pending.Task };
        using var vm = await Scanned(scanner);
        vm.SelectVisibleCommand.Execute(null);
        var simulation = vm.SimulateCommand.ExecuteAsync(null);
        await vm.AnalyzeCommand.ExecuteAsync(null);
        vm.SelectVisibleCommand.Execute(null);
        pending.SetResult(new(true, null));
        await simulation;
        Assert.Null(vm.Preview);
        Assert.Equal(1, vm.SelectionCount);
        Assert.True(vm.SimulateCommand.CanExecute(null));
        await vm.SimulateCommand.ExecuteAsync(null);
        Assert.Equal(1, Assert.IsType<SimulationPreview>(vm.Preview).CurrentCount);
        Assert.Same(scanner.Requests[0], scanner.Revalidations[0].Request);
        Assert.Same(scanner.Requests[1], scanner.Revalidations[1].Request);
    }

    [Fact]
    public async Task IdentityChangeIsExcludedAndRevalidationNeverCallsPathEffects()
    {
        var old = Item("old");
        var replacement = old with { Identity = new(Guid.NewGuid(), 1, Guid.NewGuid()) };
        var unchanged = Item("unchanged");
        var scanner = new Scanner(old, unchanged)
        {
            Check = (_, observed, _) => Task.FromResult(observed.FullPath == old.FullPath
                && observed.Identity != replacement.Identity ? new(false, SkipReason.SnapshotChanged) : new ScanRevalidation(true, null))
        };
        var paths = new PathEffects();
        using var vm = await Scanned(scanner, paths);
        vm.SelectVisibleCommand.Execute(null);
        await vm.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(vm.Preview);
        Assert.Equal(1, preview.CurrentCount);
        Assert.Equal(1, preview.ExcludedCount);
        Assert.Equal(SkipReason.SnapshotChanged, preview.Entries[0].Exclusion);
        Assert.Equal(old.FullPath, preview.Entries[0].FullPath);
        Assert.Equal(unchanged.EstimatedBytes, preview.CurrentBytes);
        Assert.Empty(paths.Opened);
        Assert.Empty(paths.Copied);
        Assert.Equal(2, scanner.Revalidations.Count);
    }

    [Fact]
    public async Task AgeUsesUtcAndBytesSortAsLongsAcrossFilters()
    {
        using var vm = await Scanned(new Scanner(Item("two") with { EstimatedBytes = 2, LastWriteTimeUtc = Now.AddHours(-25).ToOffset(TimeSpan.FromHours(9)) },
            Item("ten") with { EstimatedBytes = 10, LastWriteTimeUtc = Now.AddHours(-23).ToOffset(TimeSpan.FromHours(-8)) },
            Item("huge") with { EstimatedBytes = 8_000_000_000, LastWriteTimeUtc = Now.AddDays(-31), Category = "dotnet", Risk = RiskLevel.Medium }));
        vm.SortBytes(ascending: true);
        Assert.Equal(new long[] { 2, 10, 8_000_000_000 }, vm.VisibleRows.Select(row => row.EstimatedBytes));
        vm.MinimumAgeDays = 1;
        Assert.Equal(new long[] { 2, 8_000_000_000 }, vm.VisibleRows.Select(row => row.EstimatedBytes));
        vm.Category = "dotnet";
        Assert.Equal("huge.tmp", Assert.Single(vm.VisibleRows).Name);
        vm.RiskFilter = RiskLevel.Low;
        Assert.Empty(vm.VisibleRows);
        vm.RiskFilter = null;
        vm.Category = null;
        vm.SortBytes(ascending: false);
        Assert.Equal(new long[] { 8_000_000_000, 2 }, vm.VisibleRows.Select(row => row.EstimatedBytes));
    }

    [Fact]
    public async Task CopiesOnlyOnRequestAndOpensOnlyFreshContainingFolder()
    {
        var observation = Item("looks-executable") with { FullPath = Root + @"\nested\candidate.exe" };
        var scanner = new Scanner(observation);
        var paths = new PathEffects();
        using var vm = await Scanned(scanner, paths);
        vm.FocusedRow = Assert.Single(vm.VisibleRows);
        Assert.Empty(paths.Copied);
        vm.CopyFocusedCommand.Execute(null);
        Assert.Equal(observation.FullPath, Assert.Single(paths.Copied));
        scanner.Check = (_, _, _) => Task.FromResult(new ScanRevalidation(false, SkipReason.SnapshotChanged));
        await vm.OpenFolderCommand.ExecuteAsync(null);
        Assert.Empty(paths.Opened);
        scanner.Check = (_, _, _) => Task.FromResult(new ScanRevalidation(true, null));
        await vm.OpenFolderCommand.ExecuteAsync(null);
        Assert.Equal(Root + @"\nested", Assert.Single(paths.Opened));

        var pending = Pending<ScanRevalidation>();
        scanner.Check = (_, _, _) => pending.Task;
        var opening = vm.OpenFolderCommand.ExecuteAsync(null);
        vm.ProtectPath(Root + @"\nested");
        pending.SetResult(new(true, null));
        await opening;
        Assert.Single(paths.Opened);
    }

    [Fact]
    public async Task SimulationStopsInsteadOfRetryingWhenScannerIsBusy()
    {
        var scanner = new Scanner(Item("one"), Item("two"))
        {
            Check = (_, _, _) => Task.FromResult(new ScanRevalidation(false, SkipReason.ScanBusy))
        };
        using var vm = await Scanned(scanner);
        vm.SelectVisibleCommand.Execute(null);
        await vm.SimulateCommand.ExecuteAsync(null);
        var preview = Assert.IsType<SimulationPreview>(vm.Preview);
        Assert.Equal(2, preview.ExcludedCount);
        Assert.Equal(SkipReason.ScanBusy, preview.Entries[0].Exclusion);
        Assert.False(preview.Entries[1].WasChecked);
        Assert.Single(scanner.Revalidations);
    }

    [Fact]
    public async Task RealScannerSimulationLeavesSyntheticBytesAndRestrictionsUnchanged()
    {
        var parent = Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT") ?? AppContext.BaseDirectory;
        var root = Path.Combine(parent, $"u3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, "safe-temp");
        var directory = Path.Combine(temp, "selected");
        var settings = Path.Combine(root, "restrictions.json");
        var file = Path.Combine(directory, "old.tmp");
        var blocked = Path.Combine(directory, "blocked.tmp");
        var timestamp = Now.UtcDateTime.AddDays(-3);
        byte[] content = [1, 2, 255, 0];
        var restrictions = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { blocked }
        });
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(file, content);
            File.WriteAllBytes(blocked, content);
            File.SetLastWriteTimeUtc(file, timestamp);
            File.SetLastWriteTimeUtc(blocked, timestamp);
            File.WriteAllText(settings, restrictions);
            var clock = new Clock();
            var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], settings), clock);
            var paths = new PathEffects();
            using var vm = new InspectionViewModel(new InspectionScanner(scanner), paths, clock);
            vm.Mode = CleanMode.General;
            vm.AddRoots([directory]);
            await vm.AnalyzeCommand.ExecuteAsync(null);
            Assert.Equal(file, Assert.Single(vm.VisibleRows).FullPath);
            Assert.Contains(vm.Omissions, omission => omission.Reason == SkipReason.ProtectedPath && omission.Count == 1);
            vm.SelectVisibleCommand.Execute(null);
            await vm.SimulateCommand.ExecuteAsync(null);
            var preview = Assert.IsType<SimulationPreview>(vm.Preview);
            var entry = Assert.Single(preview.Entries);
            Assert.Null(entry.Exclusion);
            Assert.False(entry.RecyclingAvailable);
            Assert.Equal(content.LongLength, preview.CurrentBytes);
            Assert.Equal(content, File.ReadAllBytes(file));
            Assert.Equal(content, File.ReadAllBytes(blocked));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(file));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(blocked));
            Assert.Equal(restrictions, File.ReadAllText(settings));
            Assert.Empty(paths.Opened);
            Assert.Empty(paths.Copied);

            Assert.True(vm.ProtectPath(file));
            await vm.AnalyzeCommand.ExecuteAsync(null);
            Assert.Empty(vm.VisibleRows);
            Assert.Contains(vm.Omissions, omission => omission.Reason == SkipReason.ProtectedPath && omission.Count == 2);
            Assert.Equal(restrictions, File.ReadAllText(settings));
            Assert.Equal(content, File.ReadAllBytes(file));
        }
        finally
        {
            File.Delete(file);
            File.Delete(blocked);
            File.Delete(settings);
            if (Directory.Exists(directory)) Directory.Delete(directory);
            if (Directory.Exists(temp)) Directory.Delete(temp);
            Directory.Delete(root);
        }
    }

    private static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static InspectionObservation Item(string stem, RiskLevel risk = RiskLevel.Low) =>
        new(Root + $"\\{stem}.tmp", "user_temp_files", "userTemp", risk, CandidateKind.StaleUserTemporaryFile,
            new(Guid.NewGuid(), 1, Guid.NewGuid()), 42, Now.AddDays(-3), null, false);

    private static InspectionResult Result(ScanStatus status, params InspectionObservation[] items) =>
        new(status, [.. items], ImmutableDictionary<SkipReason, int>.Empty,
            new(items.Length, items.Length, TimeSpan.Zero));

    private static InspectionViewModel Create(Scanner scanner, PathEffects? paths = null) =>
        new(scanner, paths ?? new(), new Clock());

    private static async Task<InspectionViewModel> Scanned(Scanner scanner, PathEffects? paths = null)
    {
        var vm = Create(scanner, paths);
        vm.Mode = CleanMode.General;
        vm.AddRoots([Root]);
        await vm.AnalyzeCommand.ExecuteAsync(null);
        return vm;
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Scanner(params InspectionObservation[] items) : IInspectionScanner
    {
        internal List<ScanRequest> Requests { get; } = [];
        internal List<(ScanRequest Request, InspectionObservation Observation)> Revalidations { get; } = [];
        internal Func<ScanRequest, CancellationToken, IProgress<ScanProgress>, Task<InspectionResult>>? Read { get; set; }
        internal Func<ScanRequest, InspectionObservation, CancellationToken, Task<ScanRevalidation>>? Check { get; set; }

        public Task<InspectionResult> ScanAsync(ScanRequest request, CancellationToken token, IProgress<ScanProgress> progress)
        {
            Requests.Add(request);
            return Read?.Invoke(request, token, progress) ?? Task.FromResult(Result(ScanStatus.Complete, items));
        }

        public Task<ScanRevalidation> RevalidateAsync(ScanRequest request, InspectionObservation observation, CancellationToken token)
        {
            Revalidations.Add((request, observation));
            return Check?.Invoke(request, observation, token) ?? Task.FromResult(new ScanRevalidation(true, null));
        }
    }

    private sealed class PathEffects : IInspectionPathActions
    {
        internal List<string> Copied { get; } = [];
        internal List<string> Opened { get; } = [];
        public void Copy(string path) => Copied.Add(path);
        public void OpenFolder(string folder) => Opened.Add(folder);
    }
}
