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
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Tests.RuleEditor;
using DevAICleaner.Desktop.Workflow;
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
    public async Task RealFactoryDotnetObservationRemainsSpecificAndInspectionOnly()
    {
        using var fixture = new Fixture();
        var project = Path.Combine(fixture.Temp, "Sample.csproj");
        var obj = Directory.CreateDirectory(Path.Combine(fixture.Temp, "obj")).FullName;
        var assets = Path.Combine(obj, "project.assets.json");
        try
        {
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            File.WriteAllText(assets, $$$$"""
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
            var scan = await fixture.Scanner.ScanAsync(new(CleanMode.AiDev, [fixture.Temp]));
            Assert.Equal(ScanStatus.Complete, scan.Status);
            var item = Assert.Single(scan.Items);
            Assert.Equal(assets, item.FullPath);
            Assert.Equal(CandidateKind.InspectionOnly, item.Kind);
            Assert.Equal(SkipReason.ArtifactProvenanceUnverified, item.InspectionReason);
            var report = InspectionDiagnosis.FromObservations(CleanMode.AiDev, ManualScopeKind.WholeComputer,
                scan.Status, [], [], [InspectionScanner.Project(item)]);
            var group = Assert.Single(report.Groups);
            Assert.Equal(InspectionFamily.Dotnet, group.Family);
            Assert.Contains("sin acción de limpieza", group.Describe(report.Status));
        }
        finally
        {
            File.Delete(assets);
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
