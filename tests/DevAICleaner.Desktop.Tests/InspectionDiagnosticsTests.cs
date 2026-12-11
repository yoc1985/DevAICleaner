using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Tests.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

public sealed class InspectionDiagnosticsTests
{
    [Theory]
    [InlineData(858, 623)]
    [InlineData(1158, 723)]
    public Task PopulatedBroadDiagnosisIsReachableWithoutDisplacingActions(int width, int height) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var view = new InspectionView(fixture.Scanner);
        using var source = new HwndSource(new HwndSourceParameters("Inspection diagnosis layout")
        {
            WindowStyle = 0, Width = width, Height = height
        });
        source.RootVisual = view;
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await PrepareVolumes(model, fixture, $"{fixture.Drive};{fixture.Drive}");
        await model.AnalyzeCommand.ExecuteAsync(null);

        model.FocusedRow = Assert.Single(model.VisibleRows);
        Assert.Equal(fixture.File, model.FocusedRow.FullPath);
        Assert.False(model.ToggleFocusedCommand.CanExecute(null));
        Assert.False(model.SelectVisibleCommand.CanExecute(null));
        model.ToggleFocusedCommand.Execute(null);
        model.SelectVisibleCommand.Execute(null);
        Assert.Empty(model.ActionRows);
        Assert.False(model.SimulateCommand.CanExecute(null));
        var snapshot = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        Assert.Equal(ScanStatus.Complete, snapshot.Status);
        Assert.Equal(new ScanOmission(SkipReason.DuplicateRoot, 1), Assert.Single(snapshot.Omissions));
        Assert.Equal(4, snapshot.ObservedBytes);
        model.Search = "will not match";
        Assert.Empty(model.VisibleRows);
        Assert.Same(snapshot, model.Diagnostics);
        model.Search = "";

        var viewport = new Rect(0, 0, width, height);
        view.Measure(viewport.Size);
        view.Arrange(viewport);
        var pane = Find<ScrollViewer>(view, "InspectionControls");
        var clip = Assert.IsType<ScrollContentPresenter>(pane.Template.FindName("PART_ScrollContentPresenter", pane));
        var diagnosis = Find<Expander>(view, "InspectionDiagnostics");
        Assert.False(diagnosis.IsExpanded);
        diagnosis.BringIntoView();
        view.UpdateLayout();
        AssertFits(diagnosis, clip, new Rect(clip.RenderSize));
        var headerPeer = UIElementAutomationPeer.CreatePeerForElement(diagnosis);
        Assert.Equal("Diagnóstico del análisis", headerPeer!.GetName());
        diagnosis.IsExpanded = true;
        view.UpdateLayout();
        var details = Find<ListBox>(view, "InspectionDiagnosticsDetails");
        diagnosis.BringIntoView();
        view.UpdateLayout();
        AssertFits(details, clip, new Rect(clip.RenderSize));
        Assert.True(details.Focusable && details.IsTabStop);
        Assert.Equal("Detalles del diagnóstico en solo lectura", AutomationProperties.GetName(details));
        Assert.Contains(details.Items.OfType<string>(), line => line.Contains(fixture.Temp, StringComparison.Ordinal));
        Assert.Contains(details.Items.OfType<string>(), line => line.Contains("sin filtros", StringComparison.Ordinal));
        Assert.Contains(details.Items.OfType<string>(), line => line.Contains("nueva revisión de la carpeta", StringComparison.Ordinal));
        Assert.Contains(details.Items.OfType<string>(), line => line == Assert.Single(snapshot.Omissions).Text);

        pane.ScrollToTop();
        view.UpdateLayout();
        AssertFits(Find<ComboBox>(view, "InspectionMode"), clip, new Rect(clip.RenderSize));
        foreach (var id in new[] { "InspectionPreviewScope", "InspectionAnalyze",
                     "InspectionSearch", "InspectionSelectVisible" })
        {
            var control = Find<Control>(view, id);
            control.BringIntoView();
            view.UpdateLayout();
            AssertFits(control, clip, new Rect(clip.RenderSize));
        }
        foreach (var id in new[] { "InspectionResults", "InspectionSimulate", "InspectionRecycleUnavailable",
                     "InspectionPermanentDeleteUnavailable", "InspectionPreviewSummary" })
            AssertFits(Find<FrameworkElement>(view, id), view, viewport);
    });

    [Fact]
    public Task OversizedDiagnosisRowCanScrollFromStartToEndAtMinimumViewport() => OnSta(async () =>
    {
        const int width = 858, height = 623;
        using var fixture = new Fixture(longPath: true);
        using var view = new InspectionView(fixture.Scanner);
        using var source = new HwndSource(new HwndSourceParameters("Long inspection diagnosis layout")
        {
            WindowStyle = 0, Width = width, Height = height
        });
        source.RootVisual = view;
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await PrepareVolumes(model, fixture);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(fixture.File, Assert.Single(model.VisibleRows).FullPath);
        var result = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        Assert.Equal(ScanStatus.Complete, result.Status);
        var group = Assert.Single(result.Groups);
        Assert.Equal(Path.GetDirectoryName(fixture.File), group.Folder);

        var viewport = new Rect(0, 0, width, height);
        view.Measure(viewport.Size);
        view.Arrange(viewport);
        var diagnosis = Find<Expander>(view, "InspectionDiagnostics");
        diagnosis.IsExpanded = true;
        view.UpdateLayout();
        diagnosis.BringIntoView();
        view.UpdateLayout();
        var details = Find<ListBox>(view, "InspectionDiagnosticsDetails");
        var outer = Find<ScrollViewer>(view, "InspectionControls");
        var outerClip = Assert.IsType<ScrollContentPresenter>(
            outer.Template.FindName("PART_ScrollContentPresenter", outer));
        AssertFits(details, outerClip, new Rect(outerClip.RenderSize));

        var inner = Assert.Single(VisualDescendants(details).OfType<ScrollViewer>());
        var clip = Assert.IsType<ScrollContentPresenter>(inner.Template.FindName("PART_ScrollContentPresenter", inner));
        var text = group.Describe(result.Status);
        Assert.Equal(text, details.Items[^1]);
        details.ScrollIntoView(text);
        view.UpdateLayout();
        var row = Assert.IsType<ListBoxItem>(details.ItemContainerGenerator.ContainerFromItem(text));
        var body = Assert.Single(VisualDescendants(row).OfType<TextBlock>(), block => block.Text == text);
        Assert.True(body.ActualHeight > clip.ActualHeight, "Fixture must wrap beyond the inner viewport.");
        inner.ScrollToBottom();
        view.UpdateLayout();
        var end = body.TransformToAncestor(clip).TransformBounds(new Rect(body.RenderSize));
        Assert.True(end.Top < 0 && end.Bottom > 0 && end.Bottom <= clip.ActualHeight,
            $"The end of the oversized row ({end}) must be readable in {clip.ActualHeight} DIPs.");
        var previousTop = end.Top;
        for (var line = 0; line < 100 && previousTop < 0; line++)
        {
            inner.LineUp();
            view.UpdateLayout();
            var top = body.TransformToAncestor(clip).TransformBounds(new Rect(body.RenderSize)).Top;
            Assert.InRange(top - previousTop, double.Epsilon, clip.ActualHeight);
            previousTop = top;
        }
        Assert.InRange(previousTop, 0, clip.ActualHeight);

        outer.ScrollToTop();
        view.UpdateLayout();
        AssertFits(Find<ComboBox>(view, "InspectionMode"), outerClip, new Rect(outerClip.RenderSize));
        foreach (var id in new[] { "InspectionPreviewScope", "InspectionAnalyze",
                     "InspectionSearch", "InspectionSelectVisible" })
        {
            var control = Find<Control>(view, id);
            control.BringIntoView();
            view.UpdateLayout();
            AssertFits(control, outerClip, new Rect(outerClip.RenderSize));
        }
        foreach (var id in new[] { "InspectionResults", "InspectionSimulate", "InspectionRecycleUnavailable",
                     "InspectionPermanentDeleteUnavailable", "InspectionPreviewSummary" })
            AssertFits(Find<FrameworkElement>(view, id), view, viewport);
    });

    [Fact]
    public async Task MixedProjectionUsesMetadataAndFullIdentityBeforeLexicalGrouping()
    {
        using var fixture = new Fixture();
        var temp = InspectionScanner.Project(Assert.Single((await fixture.Scanner.ScanAsync(
            new(CleanMode.General, [fixture.Temp]))).Items));
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Temp, "observed")).FullName;
        var catalog = DetectionCatalog.Factory.WithRules([
            DetectionRule.Create(new(CleanMode.General, RuleMatchKind.DirectoryName, "personalizada", "observed", 0, 1))
        ]);
        var prepared = await fixture.Scanner.PrepareCatalogManualAsync(
            new(CleanMode.General, ManualScopeKind.Folders, [fixture.Temp]), catalog);
        var observedDirectory = InspectionScanner.Project(Assert.Single((await fixture.Scanner.ScanManualAsync(prepared.Plan!)).Items));
        Assert.Equal(directory, observedDirectory.FullPath);
        Assert.True(observedDirectory.IsDirectory);

        var sharedFileId = Guid.NewGuid();
        var volume = Guid.NewGuid();
        var first = new FileIdentity(volume, 1, sharedFileId);
        var second = first with { VolumeSerial = 2 };
        var third = first with { VolumeId = Guid.NewGuid() };
        var dotnet = new InspectionObservation(@"Q:\project\obj\output.dat", "dotnet_obj", "editable", RiskLevel.High,
            CandidateKind.InspectionOnly, first, 20, default, SkipReason.ArtifactProvenanceUnverified, false);
        var observations = ImmutableArray.Create(
            temp,
            temp with { FullPath = @"Z:\alias\stale.tmp", Original = null, EstimatedBytes = long.MaxValue },
            temp with { FullPath = @"Q:\lookalike\old.tmp", Original = null, Identity = third, EstimatedBytes = -1 },
            dotnet,
            dotnet with { FullPath = @"Q:\alpha\obj\output.dat", Identity = second, InspectionReason = SkipReason.GitUnverified },
            dotnet with { FullPath = @"Q:\lookalike\obj", Identity = new(Guid.NewGuid(), 1, Guid.NewGuid()),
                Kind = CandidateKind.RecognizedDotnetIntermediate, EstimatedBytes = 1 },
            dotnet with { FullPath = @"Q:\custom\another.tmp", Identity = new(Guid.NewGuid(), 1, Guid.NewGuid()),
                RuleId = Guid.NewGuid().ToString("D"), InspectionReason = SkipReason.CustomRuleInspection, EstimatedBytes = long.MaxValue },
            observedDirectory with { EstimatedBytes = long.MaxValue });

        var result = Project(observations);
        Assert.Equal(result.Groups.ToArray(), Project([.. observations.Reverse()]).Groups.ToArray());
        Assert.Equal(6, result.FileCount);
        Assert.Equal(long.MaxValue, result.ObservedBytes);
        Assert.Equal(new(InspectionFamily.Custom, @"Q:\custom", 1, 0, long.MaxValue), result.Groups[0]);
        Assert.Equal(new(InspectionFamily.Dotnet, @"Q:\alpha\obj", 1, 0, 20), result.Groups[1]);
        Assert.Equal(new(InspectionFamily.Dotnet, @"Q:\project\obj", 1, 0, 20), result.Groups[2]);
        Assert.Equal(new(InspectionFamily.FactoryTemporary, fixture.Temp, 1, 0, 4), result.Groups[3]);
        Assert.Equal(new(InspectionFamily.Other, @"Q:\lookalike", 2, 0, 1), result.Groups[4]);
        Assert.Equal(new(InspectionFamily.Custom, fixture.Temp, 0, 1, 0), result.Groups[5]);
        Assert.Contains("Toda la PC", result.Lines[0]);
        Assert.Contains("no incluye un análisis adicional del modo General", result.Lines[0]);
        Assert.All(result.Groups.Where(group => group.Family != InspectionFamily.FactoryTemporary),
            group => Assert.Contains("sin acción de limpieza", group.Describe(result.Status)));

        static InspectionDiagnosis Project(ImmutableArray<InspectionObservation> items) =>
            InspectionDiagnosis.FromObservations(CleanMode.AiDev, ManualScopeKind.WholeComputer, ScanStatus.Complete, [], [], items);
    }

    [Theory]
    [InlineData("user_temp_files", SkipReason.CustomRuleInspection, true)]
    [InlineData("dotnet_obj", SkipReason.CustomRuleInspection, false)]
    [InlineData("dotnet_obj", SkipReason.ArtifactProvenanceUnverified, true)]
    [InlineData("custom_rule", SkipReason.CustomRuleInspection, false)]
    public async Task ContradictoryOrUnknownMetadataStaysGeneric(string ruleId, SkipReason reason, bool retainOriginal)
    {
        using var fixture = new Fixture();
        var customRule = DetectionRule.Create(new(CleanMode.General, RuleMatchKind.FileNamePattern, "dotnet", "*.tmp", 0, 1));
        var prepared = await fixture.Scanner.PrepareCatalogManualAsync(
            new(CleanMode.General, ManualScopeKind.Folders, [fixture.Temp]),
            DetectionCatalog.Factory.WithRules([customRule]));
        var custom = InspectionScanner.Project(Assert.Single((await fixture.Scanner.ScanManualAsync(prepared.Plan!)).Items));
        Assert.Equal(customRule.Id, custom.RuleId);
        Assert.Equal(InspectionFamily.Custom, Family(custom));
        var temp = InspectionScanner.Project(Assert.Single((await fixture.Scanner.ScanAsync(
            new(CleanMode.General, [fixture.Temp]))).Items));
        Assert.Equal(InspectionFamily.FactoryTemporary, Family(temp));
        Assert.Equal(InspectionFamily.Other, Family(temp with { Original = null }));
        Assert.Equal(InspectionFamily.Other, Family(temp with { Original = custom.Original }));
        Assert.Equal(InspectionFamily.Other, Family(custom with
        {
            RuleId = ruleId, InspectionReason = reason, Original = retainOriginal ? custom.Original : null
        }));

        static InspectionFamily Family(InspectionObservation item) => Assert.Single(InspectionDiagnosis.FromObservations(
            CleanMode.General, ManualScopeKind.Volumes, ScanStatus.Complete, [], [], [item]).Groups).Family;
    }

    [Fact]
    public void BuildOutputDiagnosisShowsOnlyTheExactFolderAndDoesNotInventFilesOrActions()
    {
        const string root = @"Q:\project";
        const string output = root + @"\bin\Debug\net10.0";
        ImmutableArray<InspectionProjectFolder> folders = [new(output, IsBuildOutput: true),
            new(root + @"\obj", IsBuildOutput: false)];
        var diagnosis = Project(CleanMode.AiDev, ManualScopeKind.Folders);

        Assert.Contains($"Carpeta .NET bin con estructura de compilación reconocida · {output}", diagnosis.Lines);
        Assert.Contains($"Carpeta .NET obj con estructura de restauración verificada · {root}\\obj", diagnosis.Lines);
        Assert.Contains(diagnosis.Lines, line => line.Contains("no para toda la carpeta bin", StringComparison.Ordinal));
        Assert.Contains(diagnosis.Lines, line => line.Contains("no se habilitan acciones", StringComparison.Ordinal));
        Assert.Empty(diagnosis.Groups);
        Assert.Equal(0, diagnosis.FileCount);
        Assert.Equal(0, diagnosis.ObservedBytes);
        Assert.Empty(Project(CleanMode.General, ManualScopeKind.Folders).ProjectFolders);
        Assert.Empty(Project(CleanMode.AiDev, ManualScopeKind.Volumes).ProjectFolders);
        Assert.Empty(Project(CleanMode.AiDev, ManualScopeKind.WholeComputer).ProjectFolders);

        InspectionDiagnosis Project(CleanMode mode, ManualScopeKind scope) =>
            InspectionDiagnosis.FromObservations(mode, scope, ScanStatus.Complete, [], [], [], folders);
    }

    [Fact]
    public void BuildOmissionsAreSeparateFromThePrimaryFileStatusAndOmissions()
    {
        var diagnosis = Project(ManualScopeKind.Folders);
        Assert.Equal(ScanStatus.Complete, diagnosis.Status);
        Assert.Empty(diagnosis.Omissions);
        Assert.Equal(SkipReason.ElapsedLimit, Assert.Single(diagnosis.BuildOmissions).Reason);
        Assert.Contains("Omisiones de la inspección de carpetas .NET bin (solo lectura):", diagnosis.Lines);
        Assert.Empty(Project(ManualScopeKind.Volumes).BuildOmissions);

        static InspectionDiagnosis Project(ManualScopeKind scope) => InspectionDiagnosis.FromObservations(
            CleanMode.AiDev, scope, ScanStatus.Complete, [], [], [], buildOmissions: [new(SkipReason.ElapsedLimit, 1)]);
    }

    [Fact]
    public async Task RealFactoryDotnetObservationRemainsSpecificAndInspectionOnly()
    {
        using var fixture = new Fixture();
        using var project = new ProjectFixture(fixture.Temp);
        var scan = await fixture.Scanner.ScanAsync(new(CleanMode.AiDev, [fixture.Temp]));
        Assert.Equal(ScanStatus.Complete, scan.Status);
        var item = Assert.Single(scan.Items);
        Assert.Equal(project.Assets, item.FullPath);
        Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
        Assert.Equal(SkipReason.ArtifactProvenanceUnverified, item.InspectionReason);
        var report = InspectionDiagnosis.FromObservations(CleanMode.AiDev, ManualScopeKind.WholeComputer,
            scan.Status, [], [], [InspectionScanner.Project(item)]);
        var group = Assert.Single(report.Groups);
        Assert.Equal(InspectionFamily.Dotnet, group.Family);
        Assert.Contains("sin acción de limpieza", group.Describe(report.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProjectFolderResultsBindExactVerifiedPathsWithoutSelectionOrReview(bool partial) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var project = new ProjectFixture(fixture.Temp);
        using var store = new RuleEditorTests.Fixture();
        var customRule = DetectionRule.Create(new(CleanMode.AiDev, RuleMatchKind.FileNamePattern, "dotnet", "*.assets.json", 0, 4));
        var initial = store.Read();
        var catalog = initial.Catalog.WithRules(initial.Catalog.Rules.Add(customRule));
        var snapshot = Assert.IsType<CatalogSnapshot>(store.Store.Save(initial, catalog).Snapshot);
        var observed = Directory.CreateDirectory(Path.Combine(fixture.Temp, "observed")).FullName;
        var nearMiss = Path.Combine(observed, "project.assets.json");
        File.WriteAllText(nearMiss, "not a restore artifact");
        try
        {
            using var view = new InspectionView(fixture.Scanner);
            using var source = new HwndSource(new HwndSourceParameters("Project folder groups")
            {
                WindowStyle = 0, Width = 858, Height = 623
            });
            source.RootVisual = view;
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            var preferences = new InspectionPreferences(() => store.Store);
            preferences.Changed += model.OnPreferencesChanged;
            model.BindPreferences(preferences);
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, snapshot));
            await PrepareProjectFolder(model, fixture, partial);
            await model.AnalyzeCommand.ExecuteAsync(null);

            var factoryRow = Assert.Single(model.VisibleRows, row => row.FullPath == project.Assets);
            Assert.Equal(SkipReason.ArtifactProvenanceUnverified, factoryRow.Observation.InspectionReason);
            var customRow = Assert.Single(model.VisibleRows, row => row.FullPath == nearMiss);
            Assert.Equal(customRule.Id, customRow.RuleId);
            Assert.Equal(SkipReason.CustomRuleInspection, customRow.Observation.InspectionReason);

            var result = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
            Assert.Equal(partial ? ScanStatus.Partial : ScanStatus.Complete, result.Status);
            Assert.Equal(CleanMode.AiDev, result.Mode);
            Assert.Equal(ManualScopeKind.Folders, result.Scope);
            Assert.Equal(new[]
            {
                new InspectionDiagnosticGroup(InspectionFamily.Dotnet, Path.GetDirectoryName(project.Assets), 1, 0, new FileInfo(project.Assets).Length),
                new InspectionDiagnosticGroup(InspectionFamily.Custom, observed, 1, 0, new FileInfo(nearMiss).Length)
            }, result.Groups.ToArray());
            if (partial)
            {
                Assert.Contains(result.Omissions, omission => omission.Reason == SkipReason.ObjectUnavailable);
                Assert.Contains(result.Lines, line => line.Contains("Cobertura no confirmada", StringComparison.Ordinal));
            }

            foreach (var row in model.VisibleRows)
            {
                model.FocusedRow = row;
                Assert.False(model.ToggleFocusedCommand.CanExecute(null));
            }
            Assert.False(model.SelectVisibleCommand.CanExecute(null));
            Assert.False(model.SimulateCommand.CanExecute(null));
            Assert.Empty(model.ActionRows);
            Assert.False(model.ManualFiles.Available);
            Assert.Empty(model.ManualFiles.Rows);
            Assert.Empty(model.DiagnosticFolders);
            model.SelectedDiagnosticGroup = result.Groups[0];
            Assert.Null(model.SelectedDiagnosticGroup);
            Assert.False(model.ReviewFolderCommand.CanExecute(null));
            await model.ReviewFolderCommand.ExecuteAsync(null);
            Assert.Same(result, model.Diagnostics);

            model.Search = "will not match";
            Assert.Empty(model.VisibleRows);
            Assert.Same(result, model.Diagnostics);
            var summary = Find<Expander>(view, "InspectionDiagnostics");
            summary.IsExpanded = true;
            view.UpdateLayout();
            summary.BringIntoView();
            view.UpdateLayout();
            Assert.True(summary.IsVisible);
            Assert.Equal("Hallazgos por _carpeta", summary.Header);
            Assert.Equal("Hallazgos por carpeta", AutomationProperties.GetName(summary));
            Assert.Contains("no quién la generó ni si se puede borrar", AutomationProperties.GetHelpText(summary));
            var details = Find<ListBox>(view, "InspectionDiagnosticsDetails");
            Assert.True(details.IsVisible && details.Focusable && details.IsTabStop);
            Assert.Contains("Carpetas", Assert.IsType<string>(details.Items[0]));
            Assert.Contains(details.Items.OfType<string>(), line =>
                line.Contains("(estimación). No indican espacio recuperable.", StringComparison.Ordinal));
            Assert.Contains(details.Items.OfType<string>(), line => line.Contains("ni acreditan la procedencia", StringComparison.Ordinal));
            var obj = Path.GetDirectoryName(project.Assets);
            Assert.Contains($"Carpeta .NET obj con estructura de restauración verificada · {obj}", details.Items.OfType<string>());
            Assert.DoesNotContain($"Carpeta .NET obj con estructura de restauración verificada · {observed}", details.Items.OfType<string>());
            Assert.All(result.Groups, group => Assert.Contains(group.Describe(result.Status), details.Items.OfType<string>()));
            Assert.False(Find<Button>(summary, "InspectionReviewFolder").IsVisible);

            preferences.Update(new(RuleEditorChange.Checking, null, snapshot, null));
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Null(model.Diagnostics);
            Assert.Equal(Visibility.Collapsed, summary.Visibility);
            Assert.Empty(details.Items);
        }
        finally { File.Delete(nearMiss); }
    });

    [Fact]
    public Task CancellingDuringProjectGroupPublicationCollapsesTheBoundSummary() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var project = new ProjectFixture(fixture.Temp);
        using var view = new InspectionView(fixture.Scanner);
        using var source = new HwndSource(new HwndSourceParameters("Cancelled project folder groups")
        {
            WindowStyle = 0, Width = 858, Height = 623
        });
        source.RootVisual = view;
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        var summary = Find<Expander>(view, "InspectionDiagnostics");
        var cancelled = false;
        var clearedOnCancel = false;
        summary.IsVisibleChanged += (_, _) =>
        {
            if (summary.IsVisible && model.HasDiagnostics && !cancelled)
            {
                cancelled = true;
                model.AnalyzeCommand.Cancel();
                clearedOnCancel = !model.HasDiagnostics;
            }
        };
        await PrepareProjectFolder(model, fixture);
        await model.AnalyzeCommand.ExecuteAsync(null);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        Assert.True(cancelled);
        Assert.True(clearedOnCancel);
        Assert.Null(model.Diagnostics);
        Assert.Equal(Visibility.Collapsed, summary.Visibility);
        Assert.Empty(Find<ListBox>(view, "InspectionDiagnosticsDetails").Items);
        Assert.Empty(model.ActionRows);
    });

    [Theory]
    [InlineData("matched")]
    [InlineData("pruned")]
    [InlineData("locked")]
    [InlineData("edited")]
    [InlineData("partial")]
    [InlineData("cancel")]
    [InlineData("detach")]
    public Task NpmProjectChecklistIsBoundToTheCurrentInspection(string scenario) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var npm = new NpmFixture(fixture.Temp, scenario == "edited");
        var pruned = scenario == "pruned" ? Directory.CreateDirectory(Path.Combine(fixture.Temp, "nested-repo")).FullName : null;
        var nested = pruned is null ? null : new NpmFixture(pruned, edited: false);
        if (pruned is not null)
            Directory.CreateDirectory(Path.Combine(pruned, ".git"));
        var before = npm.ReadFiles();
        var nestedBefore = nested?.ReadFiles();
        using var locked = scenario == "locked"
            ? File.Open(Path.Combine(npm.Modules, "dg5-owned", "payload.txt"), FileMode.Open, FileAccess.Read, FileShare.None)
            : null;
        using var view = new InspectionView(fixture.Scanner);
        var window = new Window
        {
            Content = view, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            window.Show();
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            var panel = Find<GroupBox>(view, "InspectionProjectFolders");
            var checklist = Find<ItemsControl>(panel, "InspectionProjectFolderChecklist");
            var permanent = Find<Button>(panel, "InspectionReviewProjectFolderPermanent");
            Assert.Empty(checklist.Items);
            bool retiredDuringPublication = false;
            model.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName != "NpmProjectPath" || retiredDuringPublication ||
                    scenario is not ("cancel" or "detach"))
                    return;
                retiredDuringPublication = true;
                if (scenario == "cancel")
                    model.AnalyzeCommand.Cancel();
                else
                    window.Content = null;
            };

            await PrepareProjectFolder(model, fixture, scenario == "partial");
            await model.AnalyzeCommand.ExecuteAsync(null);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            view.UpdateLayout();

            if (scenario is "matched" or "pruned")
            {
                Assert.True(panel.IsVisible);
                var labels = VisualDescendants(checklist).OfType<TextBlock>().ToArray();
                Assert.Equal(fixture.Temp, Assert.Single(labels,
                    item => AutomationProperties.GetAutomationId(item) == "InspectionProjectFolderParent").Text);
                var box = Assert.Single(VisualDescendants(checklist).OfType<CheckBox>());
                Assert.Equal(npm.Modules, AutomationProperties.GetName(box));
                Assert.Equal(npm.Modules, Assert.IsType<TextBlock>(box.Content).Text);
                Assert.True(box.IsChecked);
                var notice = Assert.Single(labels,
                    item => AutomationProperties.GetAutomationId(item) == "InspectionNpmFolderNotice");
                Assert.True(notice.IsVisible);
                Assert.Contains("Solo inspección", notice.Text);
            }
            else
            {
                Assert.Empty(checklist.Items);
                Assert.Empty(model.ProjectFolderGroups);
            }
            Assert.False(permanent.IsEnabled);
            Assert.False(model.SimulateCommand.CanExecute(null));
            Assert.Empty(model.ActionRows);
            Assert.Equal(scenario is "cancel" or "detach", retiredDuringPublication);
            if (scenario is "pruned" or "locked" or "partial")
            {
                var diagnosis = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
                Assert.NotEmpty(diagnosis.NpmOmissions);
                Assert.Contains(diagnosis.Lines, line => line.StartsWith("Cobertura npm incompleta:", StringComparison.Ordinal));
                if (scenario == "pruned")
                {
                    Assert.Equal(npm.Modules, Assert.Single(diagnosis.NpmPaths));
                    Assert.Equal(nestedBefore, nested!.ReadFiles());
                }
                else
                    Assert.Empty(diagnosis.NpmPaths);
            }
            locked?.Dispose();
            Assert.Equal(before, npm.ReadFiles());

            if (scenario == "matched")
            {
                model.OnPreferencesChanged();
                Assert.Equal(Visibility.Collapsed, panel.Visibility);
                Assert.Empty(checklist.Items);
                Assert.Null(model.NpmProjectPath);
            }
        }
        finally
        {
            window.Close();
            nested?.Dispose();
            if (pruned is not null)
            {
                Directory.Delete(Path.Combine(pruned, ".git"));
                Directory.Delete(pruned);
            }
        }
    });

    [Fact]
    public Task CancellingOptionalNpmLeavesTheCompletedDiagnosisAndStatusIntact() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var npm = new NpmFixture(fixture.Temp, edited: false);
        using var project = new ProjectFixture(fixture.Temp);
        using var view = new InspectionView(fixture.Scanner);
        var host = new Window { Content = view, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            host.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            await PrepareProjectFolder(model, fixture);
            string? complete = null;
            InspectionDiagnosis? diagnosis = null;
            var checkpoints = new List<Task>();
            var cancelled = false;
            var before = npm.ReadFiles();
            model.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(model.StatusText) && complete is null &&
                    model.StatusText.StartsWith("Análisis completo.", StringComparison.Ordinal))
                {
                    complete = model.StatusText;
                    QueueCancel();
                }
                else if (change.PropertyName == nameof(model.IsScanning) && complete is not null && model.IsScanning)
                    QueueCancel();
            };
            await model.AnalyzeCommand.ExecuteAsync(null);
            await Task.WhenAll(checkpoints);
            Assert.True(cancelled);
            Assert.False(model.IsScanning);
            Assert.False(model.CancelScanCommand.CanExecute(null));
            Assert.Equal(complete, model.StatusText);
            Assert.Same(diagnosis, model.Diagnostics);
            Assert.Null(model.NpmProjectPath);
            Assert.Equal(before, npm.ReadFiles());

            void QueueCancel()
            {
                checkpoints.Add(Dispatcher.CurrentDispatcher.InvokeAsync(() =>
                {
                    if (cancelled || !model.CancelScanCommand.CanExecute(null))
                        return;
                    diagnosis = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
                    Assert.Null(model.NpmProjectPath);
                    cancelled = true;
                    model.CancelScanCommand.Execute(null);
                }, DispatcherPriority.Send).Task);
            }
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task ReattachingDuringNpmRetirementPreservesTheExistingSavedRootPicker() => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        using var npm = new NpmFixture(project, edited: false);
        var settingsDirectory = Directory.CreateDirectory(Path.Combine(root, "prefs")).FullName;
        var settings = Path.Combine(settingsDirectory, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var context = new ScanProtectionContext(temp, [], settings);
        var scanner = new WindowsScanner(context);
        var savedFolder = Directory.CreateDirectory(Path.Combine(root, "saved")).FullName;
        using var savedNpm = new NpmFixture(savedFolder, edited: false);
        var chosen = Path.Combine(savedFolder, "draft.txt");
        File.WriteAllText(chosen, "Synthetic draft to inspect");
        var before = File.ReadAllBytes(chosen);
        (Window Owner, string Root)? picked = null;
        using var view = new InspectionView(scanner, null, null, null, (owner, initial) =>
        {
            Assert.Null(picked);
            picked = (owner, initial);
            return chosen;
        }, projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync, new InspectionProjectFolderCleanup(scanner),
            (_, _, _, _, _) => throw new InvalidOperationException("No deletion handoff is allowed.")),
            testProjectFolderPresenter: _ => throw new InvalidOperationException("No review should open."));
        var host = new Window { Content = view, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            host.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var model = Assert.IsType<InspectionViewModel>(view.DataContext);
            var store = new DetectionCatalogStore(settingsDirectory);
            var preferences = new InspectionPreferences(() => store);
            preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, store.Open().Snapshot!));
            model.BindPreferences(preferences);
            preferences.Changed += model.OnPreferencesChanged;
            Assert.True(model.AddRoots([project]));
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            Assert.Equal(npm.Modules, model.NpmProjectPath);
            var reattached = false;
            model.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(model.NpmProjectPath) && model.NpmProjectPath is null &&
                    view.DataContext is null && !reattached)
                {
                    reattached = true;
                    view.DataContext = model;
                }
            };
            view.DataContext = null;
            Assert.True(reattached);
            Assert.Same(model, view.DataContext);
            Assert.Null(model.NpmProjectPath);
        Assert.True(Assert.Single(Assert.Single(model.ProjectFolderGroups).Folders).IsChecked);
        Assert.True(model.ReviewMarkedProjectFoldersCommand.CanExecute(null));
        model.ReviewMarkedProjectFoldersCommand.Execute(null);
        Assert.Equal(Path.Combine(project, "obj"), Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).PathsText);
            Assert.True(model.ReviewProjectFolderPermanentCommand.CanExecute(null));
            var registry = new ApprovedRootRegistry(settingsDirectory, context);
            var current = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
            Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(current, savedFolder, ScanSettings.Default).Status);
            using var saved = new ApprovedRootsViewModel(() => registry, model, () => null, () => true, () => { });
            await saved.RefreshCommand.ExecuteAsync(null);
            saved.SelectedRow = Assert.Single(saved.Rows);
            Assert.True(saved.UseCommand.CanExecute(null));
            await saved.UseCommand.ExecuteAsync(null);
            await model.PrepareScopeCommand.ExecuteAsync(null);
            await model.AnalyzeCommand.ExecuteAsync(null);
            var button = Find<Button>(view, "InspectionPickManualFile");
            Assert.True(button.IsVisible && button.IsEnabled);
            await model.PickManualFileCommand.ExecuteAsync(null);
            Assert.Equal((host, savedFolder), picked!.Value);
            var row = Assert.Single(model.ManualFiles.Rows);
            Assert.Equal(chosen, row.FullPath);
            Assert.Equal("Solo lectura", row.State);
            Assert.Equal("Archivo comprobado en solo lectura. No se autorizó ninguna acción.", model.ManualFiles.Status);
            Assert.Null(model.NpmProjectPath);
        Assert.Empty(model.ProjectFolderGroups);
            Assert.Empty(model.ActionRows);
            Assert.Equal(before, File.ReadAllBytes(chosen));
        }
        finally { host.Close(); }
    });

    internal sealed class NpmFixture : IDisposable
    {
        // Same immutable npm tarball and lock shape exercised by the Scan fixture.
        private const string Packed = "H4sIAAAAAAAC/+3TSwrCMBCA4VkL3iHMWuNEkwi9hicIbahVm4Q2Pop4d0GlG12WgiXfZmB2A/MHkx9NaVfhPfmh9Q4GRkRaSvZr/6KIwUZpEkJrkgxICCUFA4IRnNtoGiAa4EgiYv38E3d0praYYVGqpb86W+ACL7ZpK+8wQ8GJEz7mM0gmKfT9dydvCh5vEcbuf7396l+q1P8odp2LexurnLlQs88XpNyTJEkm7wlLSravAAwAAA==";
        private const string Integrity = "sha512-y6G8sWp9mIdkEDyR+z7rpo3ldna6DVWHWXXeXLmwYBXmbrEMj5Dr5FkUxiTpJFQK1+qYRw5pvSJnvQA6D/vTzw==";
        private const string RootManifest = """{"name":"dg5-root","version":"1.0.0","private":true,"dependencies":{"dg5-owned":"file:dg5-owned-1.0.0.tgz"}}""";
        private const string RootEntry = """{"name":"dg5-root","version":"1.0.0","dependencies":{"dg5-owned":"file:dg5-owned-1.0.0.tgz"}}""";
        private readonly string package;
        private readonly string[] files;

        internal NpmFixture(string project, bool edited)
        {
            Modules = Path.Combine(project, "node_modules");
            package = Directory.CreateDirectory(Path.Combine(Modules, "dg5-owned")).FullName;
            var entry = $$"""{"version":"1.0.0","resolved":"file:dg5-owned-1.0.0.tgz","integrity":"{{Integrity}}"}""";
            File.WriteAllText(Path.Combine(project, "package.json"), RootManifest);
            File.WriteAllBytes(Path.Combine(project, "dg5-owned-1.0.0.tgz"), Convert.FromBase64String(Packed));
            const string header = """{"name":"dg5-root","version":"1.0.0","lockfileVersion":3,"requires":true,"packages":{""";
            File.WriteAllText(Path.Combine(project, "package-lock.json"), header + "\"\":" + RootEntry
                + ",\"node_modules/dg5-owned\":" + entry + "}}");
            File.WriteAllText(Path.Combine(Modules, ".package-lock.json"), header
                + "\"node_modules/dg5-owned\":" + entry + "}}");
            File.WriteAllText(Path.Combine(package, "package.json"), """{"name":"dg5-owned","version":"1.0.0"}""" + "\r\n");
            File.WriteAllText(Path.Combine(package, "payload.txt"), edited ? "Synthetic npm Payload\r\n" : "Synthetic npm payload\r\n");
            files = [Path.Combine(project, "package.json"), Path.Combine(project, "dg5-owned-1.0.0.tgz"),
                Path.Combine(project, "package-lock.json"), Path.Combine(Modules, ".package-lock.json"),
                Path.Combine(package, "package.json"), Path.Combine(package, "payload.txt")];
        }

        internal string Modules { get; }
        internal string[] ReadFiles() => files.Select(file => Convert.ToBase64String(File.ReadAllBytes(file))).ToArray();

        public void Dispose()
        {
            foreach (var file in files)
                File.Delete(file);
            Directory.Delete(package);
            Directory.Delete(Modules);
        }
    }

    private static async Task PrepareProjectFolder(InspectionViewModel model, Fixture fixture, bool partial = false)
    {
        model.Mode = CleanMode.AiDev;
        model.ScopeKind = ManualScopeKind.Folders;
        Assert.True(model.AddRoots(partial ? [fixture.Temp, fixture.Temp + "-missing"] : [fixture.Temp]));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
    }

    private sealed class ProjectFixture : IDisposable
    {
        private readonly string project;
        private readonly string obj;

        internal ProjectFixture(string root)
        {
            project = Path.Combine(root, "Sample.csproj");
            obj = Directory.CreateDirectory(Path.Combine(root, "obj")).FullName;
            Assets = Path.Combine(obj, "project.assets.json");
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            File.WriteAllText(Assets, $$$$"""
                {
                  "version":3, "targets":{"net10.0":{}}, "libraries":{},
                  "projectFileDependencyGroups":{"net10.0":[]},
                  "packageFolders":{"D:\\synthetic\\packages\\":{}},
                  "project":{
                    "version":"1.0.0",
                    "restore":{
                      "projectUniqueName":{{{{JsonSerializer.Serialize(project)}}}},
                      "projectPath":{{{{JsonSerializer.Serialize(project)}}}},
                      "projectName":"Sample", "projectStyle":"PackageReference",
                      "outputPath":{{{{JsonSerializer.Serialize(obj + "\\")}}}},
                      "packagesPath":"D:\\synthetic\\packages\\",
                      "configFilePaths":["D:\\synthetic\\NuGet.Config"],
                      "originalTargetFrameworks":["net10.0"],
                      "frameworks":{"net10.0":{"targetAlias":"net10.0","projectReferences":{}}}
                    },
                    "frameworks":{"net10.0":{
                      "targetAlias":"net10.0",
                      "frameworkReferences":{"Microsoft.NETCore.App":{"privateAssets":"all"}},
                      "runtimeIdentifierGraphPath":"D:\\synthetic\\sdk\\PortableRuntimeIdentifierGraph.json"
                    }}
                  }
                }
                """);
        }

        internal string Assets { get; }

        public void Dispose()
        {
            File.Delete(Assets);
            File.Delete(project);
            Directory.Delete(obj);
        }
    }

    [Fact]
    public Task LostPreparedRootRemainsAPlanNotCoverage() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = NewModel(fixture);
        await PrepareVolumes(model, fixture);
        var moved = fixture.Temp + "-moved";
        Directory.Move(fixture.Temp, moved);
        try { await model.AnalyzeCommand.ExecuteAsync(null); }
        finally { Directory.Move(moved, fixture.Temp); }

        var result = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(CleanMode.General, result.Mode);
        Assert.Equal(new ManualRootSelection(fixture.Drive, fixture.Temp, null), Assert.Single(result.Roots));
        Assert.Equal(new ScanOmission(SkipReason.ObjectChanged, 1), Assert.Single(result.Omissions));
        Assert.Equal(0, model.Progress.EntriesVisited);
        Assert.Empty(model.VisibleRows);
        Assert.Empty(result.Groups);
        Assert.Equal(0, result.FileCount);
        Assert.Contains("No se registraron hallazgos en este análisis.", result.Lines);
        Assert.Contains("Omisiones globales del análisis (no por grupo):", result.Lines);
        Assert.Contains(Assert.Single(result.Omissions).Text, result.Lines);
        Assert.Contains(result.Lines, line => line.Contains("raíz prevista", StringComparison.Ordinal) &&
            line.Contains(fixture.Temp, StringComparison.Ordinal));
        Assert.Contains(result.Lines, line => line.Contains("cobertura no confirmada", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Lines, line => line.Contains("nueva revisión", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PartialRunKeepsRootsAndOmissionsEvenWithoutFindings(bool empty) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        if (empty)
            File.Delete(fixture.File);
        using var view = new InspectionView(fixture.Scanner);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await PrepareVolumes(model, fixture, $"{fixture.Drive};no-es-unidad");
        await model.AnalyzeCommand.ExecuteAsync(null);

        var result = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        Assert.Equal(ScanStatus.Partial, result.Status);
        Assert.Equal(CleanMode.General, result.Mode);
        Assert.Equal(ManualScopeKind.Volumes, result.Scope);
        Assert.Equal(new ManualRootSelection(fixture.Drive, fixture.Temp, null), result.Roots[0]);
        Assert.Equal(new ManualRootSelection("no-es-unidad", null, SkipReason.InvalidRoot), result.Roots[1]);
        Assert.Equal(new ScanOmission(SkipReason.InvalidRoot, 1), Assert.Single(result.Omissions));
        Assert.Equal(empty ? 0 : 1, result.FileCount);
        Assert.Equal(empty ? 0 : 4, result.ObservedBytes);
        Assert.Contains("Análisis parcial", result.Lines[0]);
        Assert.Contains("temporal verificado", result.Lines[0]);
        if (empty)
        {
            Assert.Empty(result.Groups);
            Assert.Contains("No se registraron hallazgos en este análisis.", result.Lines);
        }
        else
        {
            Assert.Equal(InspectionFamily.FactoryTemporary, Assert.Single(result.Groups).Family);
            Assert.Contains(result.Lines, line => line.Contains("resultado parcial no habilita acciones", StringComparison.Ordinal));
        }
        Assert.DoesNotContain(result.Lines, line => line.Contains("nueva revisión", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("mode")]
    [InlineData("scope")]
    public Task BeforeDiagnosisAssignmentCancellationOrSupersessionCannotPublish(string change) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = NewModel(fixture);
        await PrepareVolumes(model, fixture);
        var before = 0;
        var published = false;
        model.PropertyChanging += (_, args) =>
        {
            if (args.PropertyName != nameof(InspectionViewModel.Diagnostics) || model.Diagnostics is not null)
                return;
            before++;
            Assert.StartsWith("Análisis completo.", model.StatusText);
            Assert.Single(model.VisibleRows);
            switch (change)
            {
                case "cancel": model.AnalyzeCommand.Cancel(); break;
                case "mode": model.Mode = CleanMode.AiDev; break;
                case "scope": model.ScopeKind = ManualScopeKind.Folders; break;
            }
        };
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InspectionViewModel.Diagnostics) && model.Diagnostics is not null)
                published = true;
        };
        await model.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal(1, before);
        Assert.False(published);
        Assert.Null(model.Diagnostics);
        Assert.False(model.HasDiagnostics);
        Assert.Empty(model.ActionRows);
        if (change != "cancel")
        {
            Assert.Empty(model.VisibleRows);
            Assert.Empty(model.Omissions);
        }
    });

    [Fact]
    public Task SupersededPublicationDoesNotSendItsRemainingNotification() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var model = NewModel(fixture);
        await PrepareVolumes(model, fixture);
        var changes = new List<bool>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InspectionViewModel.Diagnostics) && model.Diagnostics is not null)
                model.Mode = CleanMode.AiDev;
            if (args.PropertyName == nameof(InspectionViewModel.HasDiagnostics))
                changes.Add(model.HasDiagnostics);
        };
        await model.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal(CleanMode.AiDev, model.Mode);
        Assert.Null(model.Diagnostics);
        Assert.Equal([false], changes);
    });

    private static InspectionViewModel NewModel(Fixture fixture) =>
        new(new InspectionScanner(fixture.Scanner), new NoPathActions(), manualScanner: fixture.Scanner);

    private sealed class NoPathActions : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException();
        public void OpenFolder(string path) => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("scope")]
    [InlineData("prepare")]
    [InlineData("rescan")]
    [InlineData("refused")]
    public Task BroadResultDoesNotSurviveInvalidation(string change) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var view = new InspectionView(fixture.Scanner);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        await PrepareVolumes(model, fixture);
        await model.AnalyzeCommand.ExecuteAsync(null);
        var old = Assert.IsType<InspectionDiagnosis>(model.Diagnostics);
        var cleared = false;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InspectionViewModel.Diagnostics) && model.Diagnostics is null)
                cleared = true;
        };
        switch (change)
        {
            case "mode": model.Mode = CleanMode.AiDev; break;
            case "scope":
                model.ScopeKind = ManualScopeKind.Folders;
                Assert.True(model.AddRoots([fixture.Temp]));
                await model.PrepareScopeCommand.ExecuteAsync(null);
                await model.AnalyzeCommand.ExecuteAsync(null);
                model.SelectVisibleCommand.Execute(null);
                Assert.True(Assert.Single(model.ActionRows).IsMarked);
                Assert.True(model.SimulateCommand.CanExecute(null));
                break;
            case "prepare": await model.PrepareScopeCommand.ExecuteAsync(null); break;
            case "refused":
                File.WriteAllText(fixture.Settings, "malformed fixture");
                await model.AnalyzeCommand.ExecuteAsync(null);
                Assert.Contains(model.Omissions, omission => omission.Reason == SkipReason.SettingsUnavailable);
                break;
            case "rescan":
                await model.AnalyzeCommand.ExecuteAsync(null);
                Assert.NotSame(old, Assert.IsType<InspectionDiagnosis>(model.Diagnostics));
                break;
        }
        Assert.True(cleared);
        if (change != "rescan")
            Assert.Null(model.Diagnostics);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompletedNativeResultCannotPublishAfterCancellationOrPreferenceInvalidation(bool invalidate) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var store = new RuleEditorTests.Fixture();
        using var view = new InspectionView(fixture.Scanner);
        var model = Assert.IsType<InspectionViewModel>(view.DataContext);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var stopAt = int.MaxValue;
        var gate = new InspectionPreferences(() =>
        {
            if (Interlocked.Increment(ref reads) == Volatile.Read(ref stopAt))
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(4)))
                    throw new TimeoutException();
            }
            return store.Store;
        });
        gate.Changed += model.OnPreferencesChanged;
        model.BindPreferences(gate);
        var admitted = new RuleEditorPreferencesEventArgs(RuleEditorChange.Refreshed, CatalogStatus.Ready, null, store.Read());
        gate.Update(admitted);
        await PrepareVolumes(model, fixture);
        await model.AnalyzeCommand.ExecuteAsync(null);
        Assert.NotNull(model.Diagnostics);

        // The second preference read in Analyze occurs after the native result returns.
        Volatile.Write(ref stopAt, Volatile.Read(ref reads) + 2);
        var pending = model.AnalyzeCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(model.Diagnostics);
            if (invalidate)
            {
                gate.Update(new(RuleEditorChange.Checking, null, gate.Snapshot, null));
                gate.Update(admitted);
                await PrepareVolumes(model, fixture);
                await model.AnalyzeCommand.ExecuteAsync(null);
                Assert.NotNull(model.Diagnostics);
            }
            else
            {
                Assert.True(model.CancelScanCommand.CanExecute(null));
                model.CancelScanCommand.Execute(null);
            }
        }
        finally { release.Set(); }

        var current = model.Diagnostics;
        await pending;
        Assert.Same(current, model.Diagnostics);
        if (invalidate)
            Assert.IsType<InspectionDiagnosis>(current);
        else
        {
            Assert.Null(current);
            Assert.Contains(model.Omissions, omission => omission.Reason == SkipReason.Cancelled);
            Assert.Single(model.VisibleRows);
            Assert.Empty(model.ActionRows);
        }
    });

    private static async Task PrepareVolumes(InspectionViewModel model, Fixture fixture, string? volumeInput = null)
    {
        model.Mode = CleanMode.General;
        model.ScopeKind = ManualScopeKind.Volumes;
        model.VolumeInput = volumeInput ?? fixture.Drive;
        Assert.True(model.PrepareScopeCommand.CanExecute(null));
        await model.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(model.AnalyzeCommand.CanExecute(null), model.StatusText);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent."),
            $"inspection-diagnosis-{Guid.NewGuid():N}");

        internal Fixture(bool longPath = false)
        {
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Drive, StringComparer.OrdinalIgnoreCase);
            var folder = Temp;
            if (longPath)
            {
                var segment = new string('W', (985 - Temp.Length - @"\stale.tmp".Length) / 10 - 1);
                for (var i = 0; i < 10; i++)
                    folder = Path.Combine(folder, segment);
            }
            Directory.CreateDirectory(folder);
            File = Path.Combine(folder, "stale.tmp");
            System.IO.File.WriteAllText(Settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            System.IO.File.WriteAllText(File, "1234");
            System.IO.File.SetLastWriteTimeUtc(File, DateTime.UtcNow.AddDays(-3));
            Scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], Settings));
        }

        internal string Temp => Path.Combine(root, "temp");
        internal string File { get; }
        internal string Drive => Path.GetPathRoot(root)!;
        internal string Settings => Path.Combine(root, "settings.json");
        internal WindowsScanner Scanner { get; }

        public void Dispose()
        {
            System.IO.File.Delete(File);
            System.IO.File.Delete(Settings);
            var observed = Path.Combine(Temp, "observed");
            if (Directory.Exists(observed))
                Directory.Delete(observed);
            for (var folder = Path.GetDirectoryName(File)!; folder != Temp; folder = Path.GetDirectoryName(folder)!)
                Directory.Delete(folder);
            Directory.Delete(Temp);
            Directory.Delete(root);
        }
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => VisualTreeHelper.GetChild(root, index))
            .SelectMany(child => VisualDescendants(child).Prepend(child));

    private static void AssertFits(FrameworkElement element, Visual ancestor, Rect viewport)
    {
        var bounds = element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
        Assert.True(element.IsVisible && bounds.Width > 0 && bounds.Height > 0 && viewport.Contains(bounds),
            $"{AutomationProperties.GetAutomationId(element)} ({bounds}) must fit in {viewport}.");
    }

    private static async Task OnSta(Func<Task> check)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await check(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
