using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public Task CheckingDuringManualScanAndPendingProposalRetiresBothBeforeSave() => OnSta(async dispatcher =>
    {
        var parent = Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")
            ?? throw new InvalidOperationException("Set the isolated agent fixture parent.");
        Assert.True(Path.IsPathFullyQualified(parent));
        Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(parent), StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(parent, "c8-" + Guid.NewGuid().ToString("N"));
        var store = new DetectionCatalogStore(path);
        var gate = new InspectionPreferences(() => store);
        var editor = new RuleEditorModel(() => store);
        editor.PreferencesChanged += (_, args) => gate.Update(args);
        using var rig = new Rig(dispatcher);
        var synthetic = new BlockingManualScanner();
        using var manual = new InspectionViewModel(synthetic, new UnusedPaths());
        manual.BindPreferences(gate);
        rig.Restrictions = () => gate.AgentSettings(manual.SessionSettings);
        gate.Changed += () =>
        {
            rig.Access.SetPreferencesAvailable(gate.Snapshot is not null);
            manual.OnPreferencesChanged();
        };
        await editor.RefreshAsync();
        await rig.OpenAsync();
        await rig.PairAsync();
        var scan = await ScanToCompletionAsync(rig, await RootAsync(rig));
        var candidate = Assert.Single((await PageAsync(rig, scan)).Candidates);
        Assert.NotNull((await rig.CallAsync<PrepareCleanupResult>(new PrepareCleanupArgs(scan, [candidate.Id]))).Value);
        Assert.NotNull(rig.Access.Pending);
        var labels = rig.Access.ScopeLabels;
        var binds = rig.Scanner.Binds;

        manual.AddRoots([Path.Combine(path, "explicit-synthetic-selection")]);
        var oldRead = manual.AnalyzeCommand.ExecuteAsync(null);
        await synthetic.Started.Task.WaitAsync(rig.Token);
        Assert.Equal<string>(labels, rig.Access.ScopeLabels);
        Assert.Equal(binds, rig.Scanner.Binds);
        Assert.Equal(Roots[0].Path, Assert.Single(rig.Scanner.LastSelections!).Path);
        await editor.SaveAsync();
        Assert.True(manual.IsScanning);
        Assert.NotNull(rig.Access.Pending);

        editor.Rows[0].Target = "edited-obj";
        var save = editor.SaveAsync();
        Assert.False(manual.IsScanning);
        Assert.True(synthetic.Token.IsCancellationRequested);
        Assert.Null(rig.Access.Pending);
        Assert.Null(rig.Access.Review);
        Assert.False(rig.Access.IsEnabled);
        Assert.False(await rig.Access.EnableAsync(Roots));
        Assert.Equal(binds, rig.Scanner.Binds);
        await save;
        synthetic.LateResult.SetResult(new(ScanStatus.Complete,
            [new(Path.Combine(path, "stale.tmp"), "user_temp_files", "userTemp", RiskLevel.Low,
                CandidateKind.StaleUserTemporaryFile, default, 3, DateTimeOffset.UtcNow, null, false)],
            ImmutableDictionary<SkipReason, int>.Empty, new(7, 1, TimeSpan.FromSeconds(1))));
        await oldRead;
        Assert.Empty(manual.VisibleRows);
        Assert.Equal(default, manual.Progress);
        Assert.Equal(0, manual.SelectionCount);
        Assert.Null(manual.Preview);
        Assert.Null(rig.Access.Pending);
        Assert.Empty(rig.Access.ScopeLabels);
        await rig.AssertEofAsync();
        Assert.Equal(1, rig.Opens);
        Assert.True(manual.AnalyzeCommand.CanExecute(null));
    });

    [Fact]
    public Task LateSuccessfulPreferenceCheckCannotBindRetiredAttempt() => OnSta(async dispatcher =>
    {
        var check = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new Scanner();
        using var access = new AgentAccessService(dispatcher, scanner, () => ScanSettings.Default,
            () => throw new InvalidOperationException("No endpoint should open."), new Clock(), _ => check.Task);
        Assert.False(await access.EnableAsync(Roots));
        access.SetPreferencesAvailable(true);
        var pending = access.EnableAsync(Roots);
        Assert.Equal(AccessPhase.Binding, access.Phase);
        access.SetPreferencesAvailable(false);
        access.SetPreferencesAvailable(true);
        check.SetResult(true);
        Assert.False(await pending);
        Assert.Equal(0, scanner.Binds);
        Assert.Equal(AccessPhase.Off, access.Phase);
    });

    private sealed class BlockingManualScanner : IInspectionScanner
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<InspectionResult> LateResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token;

        public Task<InspectionResult> ScanAsync(ScanRequest request, CancellationToken token, IProgress<ScanProgress> progress)
        {
            Token = token;
            Started.SetResult();
            return LateResult.Task;
        }

        public Task<ScanRevalidation> RevalidateAsync(ScanRequest request, InspectionObservation observation,
            CancellationToken token) => throw new InvalidOperationException();
    }

    private sealed class UnusedPaths : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException();
        public void OpenFolder(string folder) => throw new InvalidOperationException();
    }
}
