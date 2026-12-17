using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;
using static DevAICleaner.Desktop.Tests.InspectionProjectFolderChecklistTests;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class InspectionProjectFolderSimulationTests
{
    [Fact]
    public Task ExactResultsFollowMarksAndDoNotCreateOrReplaceActionReview() => WithChecklist(async fixture =>
    {
        var (bin, obj) = (fixture.Bin, fixture.Obj);
        Assert.All(new[] { bin, obj, fixture.Unavailable }, path => Assert.True(fixture.Box(path).IsChecked));
        fixture.Toggle(fixture.Unavailable);
        var button = fixture.Simulate;
        Assert.True(button.Focusable);
        Assert.False(button.IsDefault);
        Assert.Equal("Simular carpetas marcadas", AutomationProperties.GetName(button));
        var review = fixture.Find<Button>("InspectionReviewMarkedProjectFolders");
        var permanent = fixture.Find<Button>("InspectionReviewProjectFolderPermanent");
        Assert.True(review.IsEnabled);
        Assert.False(permanent.IsEnabled);
        var before = SealFiles(fixture.Project);
        fixture.Read = (findings, _) => Task.FromResult(findings.Reverse().ToImmutableArray());

        await fixture.Run();
        Assert.True(fixture.Results.IsReadOnly);
        Assert.Equal(new[] { bin, "Coincide con el análisis", obj, "Coincide con el análisis" }, fixture.Lines);
        Assert.Null(fixture.Model.ProjectFolderPreview);
        Assert.False(permanent.IsEnabled);
        Assert.Equal(0, fixture.Observations);
        Assert.Null(fixture.Model.ProjectFolderActionReport);

        review.Command.Execute(null);
        await Assert.IsType<AsyncRelayCommand>(permanent.Command).ExecuteAsync(null);
        var report = Assert.IsType<string>(fixture.Model.ProjectFolderActionReport);
        var observations = fixture.Observations;
        fixture.Toggle(bin);
        Assert.Empty(fixture.Results.Text);
        review.Command.Execute(null);
        var preview = Assert.IsType<InspectionProjectFolderPreview>(fixture.Model.ProjectFolderPreview);
        Assert.Equal(new[] { obj }, preview.Paths);
        Assert.True(permanent.IsEnabled);
        await fixture.Run();
        Assert.Equal(new[] { obj, "Coincide con el análisis" }, fixture.Lines);
        Assert.Same(preview, fixture.Model.ProjectFolderPreview);
        Assert.True(permanent.IsEnabled);
        Assert.Equal(report, fixture.Model.ProjectFolderActionReport);
        Assert.Equal(observations, fixture.Observations);
        Assert.Equal(2, fixture.Reads);
        Assert.Equal(before, SealFiles(fixture.Project));
    });

    [Theory]
    [InlineData("mixed", "Desmarque")]
    [InlineData("inspection-only", "Desmarque")]
    [InlineData("zero", "Marque")]
    public Task UnsupportedMarksExplainWhyAndDoNotRead(string scenario, string reason) => WithChecklist(async fixture =>
    {
        if (scenario != "mixed")
        {
            fixture.Toggle(fixture.Bin);
            fixture.Toggle(fixture.Obj);
        }
        if (scenario == "zero")
            fixture.Toggle(fixture.Unavailable);

        Assert.False(fixture.Simulate.IsEnabled);
        Assert.Contains(reason, fixture.Find<TextBlock>("InspectionProjectFolderSimulationGuidance").Text);
        Assert.Contains(reason, AutomationProperties.GetHelpText(fixture.Simulate));
        await fixture.Run();
        Assert.Equal(0, fixture.Reads);
        Assert.Empty(fixture.Results.Text);
    });

    [Theory]
    [InlineData("drift", "Ya no coincide")]
    [InlineData("missing", "No se pudo verificar")]
    [InlineData("other-case", "No se pudo verificar")]
    [InlineData("ambiguous", "No se pudo verificar")]
    public Task VerifiedDriftIsDistinctFromMissingOrAmbiguousEvidence(string scenario, string outcome) =>
        WithChecklist(async fixture =>
        {
            fixture.Toggle(fixture.Unavailable);
            if (scenario == "drift")
            {
                var asset = Path.Combine(fixture.Obj, "project.assets.json");
                File.SetLastWriteTimeUtc(asset, File.GetLastWriteTimeUtc(asset).AddSeconds(-30));
            }
            fixture.Read = (findings, _) => Task.FromResult(scenario switch
            {
                "missing" => [.. findings.Where(finding => finding.FullPath != fixture.Obj)],
                "other-case" => [.. findings.Select(finding => finding.FullPath == fixture.Obj
                    ? finding with { FullPath = Path.Combine(fixture.Project, "OBJ") } : finding)],
                "ambiguous" => [.. findings, Assert.Single(findings, finding => finding.FullPath == fixture.Obj)],
                _ => findings
            });
            await fixture.Run();
            Assert.Equal(new[] { fixture.Bin, "Coincide con el análisis", fixture.Obj, outcome }, fixture.Lines);
            Assert.Equal(1, fixture.Reads);
        });

    [Theory]
    [InlineData("remarks")]
    [InlineData("reset")]
    [InlineData("detach")]
    [InlineData("preferences")]
    [InlineData("cancel")]
    public Task RevokedPendingReadCannotPublishOrTakeTheSlotBack(string scenario) => WithChecklist(async fixture =>
    {
        fixture.Toggle(fixture.Unavailable);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<ImmutableArray<DotnetCleanupFolderEvidence>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ImmutableArray<DotnetCleanupFolderEvidence> evidence = [];
        fixture.Read = (findings, token) =>
        {
            evidence = findings;
            started.SetResult(token);
            return late.Task;
        };
        var pending = fixture.Run();
        try
        {
            var token = await Reached(started.Task, pending);
            Assert.False(fixture.Simulate.IsEnabled);
            var review = fixture.Find<Button>("InspectionReviewMarkedProjectFolders");
            Assert.True(review.IsEnabled);
            await fixture.Run();
            Assert.Equal(1, fixture.Reads);
            switch (scenario)
            {
                case "remarks":
                    fixture.Toggle(fixture.Bin);
                    fixture.Toggle(fixture.Bin);
                    fixture.Read = null;
                    Assert.True(fixture.Simulate.IsEnabled);
                    await fixture.Run();
                    Assert.Equal(2, fixture.Reads);
                    break;
                case "reset": fixture.Model.RemoveRoot(fixture.Project); break;
                case "detach":
                    fixture.View.DataContext = null;
                    fixture.View.DataContext = fixture.Model;
                    fixture.Model.SetProjectFolderViewAttached(true);
                    break;
                case "preferences": fixture.RevokePreferences(); break;
                case "cancel":
                    review.Command.Execute(null);
                    var permanent = fixture.Find<Button>("InspectionReviewProjectFolderPermanent");
                    Assert.False(permanent.IsEnabled);
                    await Assert.IsType<AsyncRelayCommand>(permanent.Command).ExecuteAsync(null);
                    Assert.Equal(0, fixture.Observations);
                    var cancel = fixture.Find<Button>("InspectionCancelProjectFolderSimulation");
                    Assert.True(cancel.IsEnabled);
                    cancel.Command.Execute(null);
                    break;
            }
            Assert.True(token.IsCancellationRequested);
            if (scenario == "remarks")
                Assert.Equal(new[] { fixture.Bin, "Coincide con el análisis", fixture.Obj, "Coincide con el análisis" }, fixture.Lines);
            else
                Assert.Empty(fixture.Results.Text);
            var current = fixture.Results.Text;
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            late.SetResult(evidence);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(current, fixture.Results.Text);
        }
        finally
        {
            late.TrySetResult(evidence);
            await pending;
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChangedPreferencesMustBeDetectedBeforeAndAfterTheRead(bool duringRead) => WithChecklist(async fixture =>
    {
        fixture.Toggle(fixture.Unavailable);
        if (duringRead)
            fixture.Read = (findings, _) =>
            {
                fixture.ProtectObjInSettings();
                return Task.FromResult(findings);
            };
        else
            fixture.ProtectObjInSettings();

        await fixture.Run();
        Assert.Equal(duringRead ? 1 : 0, fixture.Reads);
        Assert.Empty(fixture.Results.Text);
        Assert.False(fixture.Simulate.IsEnabled);
    });

    [Theory]
    [InlineData("preferences")]
    [InlineData("reset")]
    [InlineData("detach")]
    public Task OwnershipChangesClearCompletedResults(string scenario) => WithChecklist(async fixture =>
    {
        fixture.Toggle(fixture.Unavailable);
        await fixture.Run();
        Assert.NotEmpty(fixture.Results.Text);
        switch (scenario)
        {
            case "preferences": fixture.RevokePreferences(); break;
            case "reset": fixture.Model.RemoveRoot(fixture.Project); break;
            case "detach":
                fixture.View.DataContext = null;
                fixture.View.DataContext = fixture.Model;
                break;
        }
        Assert.Empty(fixture.Results.Text);
    });

    [Fact]
    public Task FinalPreferenceTimeoutCannotPublishAMatch() => WithChecklist(async fixture =>
    {
        fixture.Toggle(fixture.Unavailable);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Read = (findings, _) =>
        {
            fixture.OnOpenPreferences = () =>
            {
                entered.SetResult(true);
                try { release.Task.GetAwaiter().GetResult(); }
                finally { settled.SetResult(); }
            };
            return Task.FromResult(findings);
        };
        var operation = fixture.Run();
        try
        {
            Assert.True(await Reached(entered.Task, operation));
            fixture.ProtectObjInSettings();
            await operation;
            Assert.Equal(new[] { fixture.Bin, "No se pudo verificar", fixture.Obj, "No se pudo verificar" }, fixture.Lines);
            Assert.Equal(1, fixture.Reads);
        }
        finally
        {
            release.TrySetResult();
            if (entered.Task.IsCompleted)
                await settled.Task;
        }
    });

    private static async Task<T> Reached<T>(Task<T> checkpoint, Task operation)
    {
        var first = await Task.WhenAny(checkpoint, operation).WaitAsync(TimeSpan.FromSeconds(5));
        if (first == operation && !checkpoint.IsCompleted)
        {
            await operation;
            Assert.Fail("The simulation completed before the expected checkpoint.");
        }
        return await checkpoint;
    }

    private static Task WithChecklist(Func<Checklist, Task> test) => OnSta(async () =>
    {
        var (root, project, temp, unavailable) = await InspectionProjectFolderCleanupTests.CreateMarkedProject();
        using var fixture = new Checklist(root, project, temp, unavailable);
        await fixture.Analyze();
        await test(fixture);
        Assert.Equal(0, fixture.Confirmations);
        Assert.Equal(0, fixture.Handoffs);
    });

    private sealed class Checklist : IDisposable
    {
        private readonly HwndSource source;
        private readonly InspectionPreferences preferences;
        private ManualScanPlan? analysisPlan;

        internal Checklist(string root, string project, string temp, string unavailable)
        {
            Project = project;
            Unavailable = unavailable;
            Settings = Path.Combine(root, "settings.json");
            File.WriteAllText(Settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            var store = new DetectionCatalogStore(root);
            preferences = new(() => { OnOpenPreferences?.Invoke(); return store; });
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
                Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
            var scanner = new WindowsScanner(new ScanProtectionContext(temp, [], Settings));
            View = new(scanner, null, null, null, projectFolders: new(FindAsync,
                new InspectionProjectFolderCleanup((_, _, _) =>
                {
                    Observations++;
                    return Task.FromResult<ProjectFolderSnapshot?>(null);
                }, TimeProvider.System),
                (_, _, _, _, _) => { Handoffs++; throw new InvalidOperationException("Unexpected handoff."); }),
                testProjectFolderPresenter: _ => { Confirmations++; return false; });
            source = new HwndSource(new HwndSourceParameters("Marked folder simulation test")
            {
                WindowStyle = 0, Width = 858, Height = 623
            });
            source.RootVisual = View;
            Model = Assert.IsType<InspectionViewModel>(View.DataContext);
            Model.BindPreferences(preferences);
            preferences.Changed += Model.OnPreferencesChanged;

            async Task<ImmutableArray<DotnetCleanupFolderEvidence>> FindAsync(ManualScanPlan plan, CancellationToken token)
            {
                if (analysisPlan is null)
                {
                    analysisPlan = plan;
                    return await scanner.InspectDotnetCleanupFoldersAsync(plan, token);
                }
                Reads++;
                if (!ReferenceEquals(analysisPlan, plan))
                {
                    WrongPlan = true;
                    return [];
                }
                var findings = await scanner.InspectDotnetCleanupFoldersAsync(plan, token);
                return Read is { } read ? await read(findings, token) : findings;
            }
        }

        internal Func<ImmutableArray<DotnetCleanupFolderEvidence>, CancellationToken,
            Task<ImmutableArray<DotnetCleanupFolderEvidence>>>? Read { get; set; }
        internal Action? OnOpenPreferences { get; set; }
        internal int Reads { get; private set; }
        internal bool WrongPlan { get; private set; }
        internal int Observations { get; private set; }
        internal int Confirmations { get; private set; }
        internal int Handoffs { get; private set; }
        internal InspectionView View { get; }
        internal string Project { get; }
        internal string Unavailable { get; }
        private string Settings { get; }
        internal string Bin => Path.Combine(Project, "bin");
        internal string Obj => Path.Combine(Project, "obj");
        internal InspectionViewModel Model { get; }
        internal Button Simulate => Find<Button>("InspectionSimulateMarkedProjectFolders");
        internal AsyncRelayCommand Command => Assert.IsType<AsyncRelayCommand>(Simulate.Command);
        internal TextBox Results => Find<TextBox>("InspectionProjectFolderSimulationResults");
        internal string[] Lines => Results.Text.ReplaceLineEndings("\n").Split('\n');

        internal async Task Analyze()
        {
            var viewport = new Rect(0, 0, 858, 623);
            View.Measure(viewport.Size);
            View.Arrange(viewport);
            View.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Model.SetProjectFolderViewAttached(true);
            Assert.True(Model.AddRoots([Project]));
            await Model.PrepareScopeCommand.ExecuteAsync(null);
            await Model.AnalyzeCommand.ExecuteAsync(null);
            View.UpdateLayout();
        }

        internal async Task Run()
        {
            await Command.ExecuteAsync(null);
            Assert.False(WrongPlan);
        }

        internal void RevokePreferences() =>
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Unavailable, null, null));
        internal void ProtectObjInSettings() => File.WriteAllText(Settings,
            JsonSerializer.Serialize(new { schemaVersion = 1, disabledRuleIds = Array.Empty<string>(), protectedPaths = new[] { Obj } }));
        internal CheckBox Box(string path) => Assert.Single(Elements(View).OfType<CheckBox>(),
            box => AutomationProperties.GetName(box) == path);
        internal void Toggle(string path) => InspectionProjectFolderChecklistTests.Toggle(Box(path));
        internal T Find<T>(string id) where T : FrameworkElement => FindControl<T>(View, id);

        public void Dispose()
        {
            preferences.Changed -= Model.OnPreferencesChanged;
            View.Dispose();
            source.Dispose();
        }
    }
}
