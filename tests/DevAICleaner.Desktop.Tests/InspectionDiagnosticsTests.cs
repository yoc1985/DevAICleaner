using System.Collections.Immutable;
using System.IO;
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
            dotnet with { FullPath = @"Q:\custom\old.tmp", Identity = new(Guid.NewGuid(), 1, Guid.NewGuid()),
                RuleId = "user_temp_files", InspectionReason = SkipReason.CustomRuleInspection, EstimatedBytes = long.MaxValue },
            dotnet with { FullPath = @"Q:\custom\another.tmp", Identity = new(Guid.NewGuid(), 1, Guid.NewGuid()),
                RuleId = "custom_rule", InspectionReason = SkipReason.CustomRuleInspection, EstimatedBytes = 32 },
            observedDirectory with { EstimatedBytes = long.MaxValue });

        var result = Project(observations);
        Assert.Equal(result.Groups.ToArray(), Project([.. observations.Reverse()]).Groups.ToArray());
        Assert.Equal(7, result.FileCount);
        Assert.Equal(long.MaxValue, result.ObservedBytes);
        Assert.Equal(new(InspectionFamily.Custom, @"Q:\custom", 2, 0, long.MaxValue), result.Groups[0]);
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

        internal Fixture()
        {
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Drive, StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Temp);
            System.IO.File.WriteAllText(Settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
            System.IO.File.WriteAllText(File, "1234");
            System.IO.File.SetLastWriteTimeUtc(File, DateTime.UtcNow.AddDays(-3));
            Scanner = new WindowsScanner(new ScanProtectionContext(Temp, [], Settings));
        }

        internal string Temp => Path.Combine(root, "temp");
        internal string File => Path.Combine(Temp, "stale.tmp");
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
            Directory.Delete(Temp);
            Directory.Delete(root);
        }
    }

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));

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
