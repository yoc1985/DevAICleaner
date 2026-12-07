using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.ApprovedRoots;

[Collection("Closeout WPF")]
public sealed class ManualFilePickerTests
{
    [Fact]
    public Task CompleteSavedEmptyScanOffersASeparateAccessiblePicker() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Folder, new string('a', 168) + " fixture.txt");
        File.WriteAllText(path, "long path fixture");
        Window? pickerOwner = null;
        string? pickerRoot = null;
        using var view = new InspectionView(fixture.Scanner, null, null, null, (owner, root) =>
        {
            (pickerOwner, pickerRoot) = (owner, root);
            return path;
        });
        var host = Host(view);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var inspection = Assert.IsType<InspectionViewModel>(view.DataContext);
            await fixture.StageAsync(inspection);
            Assert.False(inspection.PickManualFileCommand.CanExecute(null));
            await ReviewAndAnalyze(inspection);
            Assert.Empty(inspection.VisibleRows);
            var button = Assert.IsType<Button>(view.FindName("PickManualFile"));
            Assert.True(button.IsEnabled);
            Assert.True(button.IsTabStop);
            Assert.Equal("InspectionPickManualFile", new ButtonAutomationPeer(button).GetAutomationId());
            AssertReachable(button, view);
            Assert.Null(pickerOwner); // Scan completion does not invoke the picker.
            await inspection.PickManualFileCommand.ExecuteAsync(null);
            Assert.Same(host, pickerOwner);
            Assert.Equal(fixture.Folder, pickerRoot);

            var list = Assert.IsType<ListBox>(view.FindName("ManualFilesList"));
            list.SelectedIndex = 0;
            inspection.Search = "non-matching recommendation filter";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AssertReachable(list, view);
            list.ScrollIntoView(list.SelectedItem);
            view.UpdateLayout();
            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            var peer = new ListBoxItemAutomationPeer(list.SelectedItem, new ListBoxAutomationPeer(list));
            Assert.Equal(path, peer.GetName());
            Assert.Equal("Solo lectura", peer.GetHelpText());
            Assert.True(row.Focusable);

            var pathField = Assert.IsType<TextBox>(view.FindName("ManualFilePath"));
            Assert.True(pathField.IsReadOnly);
            Assert.Equal(path, pathField.Text);
            AssertReachable(pathField, view);
            var status = Assert.IsType<TextBlock>(view.FindName("ManualFileStatus"));
            Assert.Equal(inspection.ManualFiles.Status, new TextBlockAutomationPeer(status).GetName());
            Assert.Empty(inspection.VisibleRows);
            Assert.Empty(inspection.ActionRows);
        }
        finally { host.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReentrantAnalyzeCancellationKeepsTheBoundPanelInSync(bool replaceOffer) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var pickerCalls = 0;
        using var view = new InspectionView(fixture.Scanner, null, null, null, (_, _) =>
        {
            ++pickerCalls;
            return fixture.File;
        });
        var host = Host(view);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var inspection = Assert.IsType<InspectionViewModel>(view.DataContext);
            var button = Assert.IsType<Button>(view.FindName("PickManualFile"));
            DependencyObject? ancestor = button;
            while (ancestor is not null and not GroupBox)
                ancestor = LogicalTreeHelper.GetParent(ancestor);
            var panel = Assert.IsType<GroupBox>(ancestor);

            var cancelled = false;
            inspection.PickManualFileCommand.CanExecuteChanged += (_, _) =>
            {
                if (cancelled || !inspection.ManualFiles.Available)
                    return;
                cancelled = true;
                Assert.Equal(Visibility.Visible, panel.Visibility);
                Assert.True(inspection.AnalyzeCommand.CanBeCanceled);
                var previous = inspection.ManualFiles;
                inspection.AnalyzeCommand.Cancel();
                Assert.True(inspection.AnalyzeCommand.IsCancellationRequested);
                Assert.False(inspection.ManualFiles.Available);

                if (replaceOffer)
                {
                    // Finish the new owner before the old publication callback unwinds.
                    var frame = new DispatcherFrame();
                    var replacement = FinishReplacement();
                    Dispatcher.PushFrame(frame);
                    replacement.GetAwaiter().GetResult();
                    Assert.True(inspection.ManualFiles.Available);
                    Assert.NotSame(previous, inspection.ManualFiles);

                    async Task FinishReplacement()
                    {
                        try { await inspection.AnalyzeCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5)); }
                        finally { frame.Continue = false; }
                    }
                }
            };

            await fixture.StageAsync(inspection);
            await ReviewAndAnalyze(inspection);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(cancelled);
            Assert.Equal(0, pickerCalls);
            Assert.Equal(replaceOffer, inspection.ManualFiles.Available);
            Assert.Empty(inspection.ManualFiles.Rows);
            Assert.False(inspection.ClearManualFilesCommand.CanExecute(null));
            Assert.Equal(replaceOffer, inspection.PickManualFileCommand.CanExecute(null));
            Assert.Equal(replaceOffer ? Visibility.Visible : Visibility.Collapsed, panel.Visibility);
            Assert.Equal(replaceOffer, button.IsEnabled);

            if (!replaceOffer)
            {
                Assert.Empty(inspection.ManualFiles.Status);
                await inspection.PickManualFileCommand.ExecuteAsync(null);
                Assert.Equal(0, pickerCalls);
                await inspection.AnalyzeCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Visible, panel.Visibility);
                Assert.True(button.IsEnabled);
            }
            await inspection.PickManualFileCommand.ExecuteAsync(null);
            Assert.Equal(1, pickerCalls);
            Assert.Equal(fixture.File, Assert.Single(inspection.ManualFiles.Rows).FullPath);
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task CancelAndInvalidExactPathsDoNotAddOrReplaceRows() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        string? choice = fixture.File;
        using var inspection = fixture.CreateInspection(_ => choice);
        await fixture.StageAsync(inspection);
        await ReviewAndAnalyze(inspection);
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        var row = Assert.Single(inspection.ManualFiles.Rows);

        var nestedFolder = Directory.CreateDirectory(Path.Combine(fixture.Folder, "Child")).FullName;
        var nestedFile = Path.Combine(nestedFolder, "nested.txt");
        File.WriteAllText(nestedFile, "fixture");
        var sibling = Path.Combine(Path.GetDirectoryName(fixture.Folder)!, "outside.txt");
        File.WriteAllText(sibling, "fixture");
        foreach (var invalid in new[] { null, nestedFile, sibling, fixture.File.Replace('\\', '/'),
                     Path.Combine(fixture.Folder, "ARTIFACT.txt"), fixture.Folder })
        {
            choice = invalid;
            await inspection.PickManualFileCommand.ExecuteAsync(null);
            Assert.Same(row, Assert.Single(inspection.ManualFiles.Rows));
            Assert.Contains(invalid is null ? "cancelada" : "No se agregó", inspection.ManualFiles.Status);
        }

        choice = fixture.File;
        File.WriteAllText(Path.Combine(fixture.Folder, ".git"), "gitdir: never-follow");
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        Assert.Same(row, Assert.Single(inspection.ManualFiles.Rows));
        Assert.Contains("Git", inspection.ManualFiles.Status);
        Assert.Equal("fixture", File.ReadAllText(fixture.File));
    });

    [Fact]
    public Task ManualRowsAreBoundedDeduplicatedAndIndependentOfCleanup() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var choice = fixture.File;
        using var inspection = fixture.CreateInspection(_ => choice);
        await fixture.StageAsync(inspection);
        await ReviewAndAnalyze(inspection);
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        var first = Assert.Single(inspection.ManualFiles.Rows);
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        Assert.Same(first, Assert.Single(inspection.ManualFiles.Rows));
        Assert.Contains("ya está", inspection.ManualFiles.Status);

        for (var index = 1; index < InspectionViewModel.ManualFileLimit; index++)
        {
            choice = Path.Combine(fixture.Folder, $"new-{index}.txt");
            File.WriteAllText(choice, "fixture");
            Assert.True(inspection.PickManualFileCommand.CanExecute(null));
            await inspection.PickManualFileCommand.ExecuteAsync(null);
        }
        Assert.Equal(InspectionViewModel.ManualFileLimit, inspection.ManualFiles.Rows.Length);
        Assert.False(inspection.PickManualFileCommand.CanExecute(null));
        Assert.Empty(inspection.VisibleRows);
        Assert.Empty(inspection.ActionRows);
        Assert.False(inspection.SelectVisibleCommand.CanExecute(null));
        Assert.False(inspection.SimulateCommand.CanExecute(null));
        Assert.False(inspection.RecycleCommand!.CanExecute(null));
        Assert.False(inspection.PermanentDeleteCommand!.CanExecute(null));
        await inspection.RecycleCommand.ExecuteAsync(null);
        await inspection.PermanentDeleteCommand.ExecuteAsync(null);
        Assert.Null(inspection.LastCleanup);
        Assert.NotEmpty(Directory.GetFiles(fixture.Folder));

        Assert.True(inspection.RemoveManualFileCommand.CanExecute(first));
        inspection.RemoveManualFileCommand.Execute(first);
        Assert.DoesNotContain(first, inspection.ManualFiles.Rows);
        Assert.True(inspection.PickManualFileCommand.CanExecute(null));
        inspection.ClearManualFilesCommand.Execute(null);
        Assert.Empty(inspection.ManualFiles.Rows);
        Assert.False(inspection.ClearManualFilesCommand.CanExecute(null));
        Assert.Equal("fixture", File.ReadAllText(fixture.File));
    });

    [Theory]
    [InlineData("ordinary")]
    [InlineData("broad")]
    [InlineData("partial")]
    [InlineData("cancelled")]
    public Task OnlyCompleteReviewedSavedFolderScansOfferSelection(string kind) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        using var inspection = fixture.CreateInspection(_ => throw new InvalidOperationException("Unexpected picker"));
        if (kind == "ordinary")
            Assert.True(inspection.AddRoots([fixture.Folder]));
        else if (kind == "broad")
        {
            inspection.Mode = CleanMode.General;
            inspection.ScopeKind = ManualScopeKind.Volumes;
            inspection.VolumeInput = Path.GetPathRoot(fixture.Folder)!;
        }
        else
            await fixture.StageAsync(inspection);

        await inspection.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(inspection.AnalyzeCommand.CanExecute(null));
        if (kind == "partial")
            File.WriteAllText(Path.Combine(fixture.Folder, ".git"), "gitdir: never-follow");
        if (kind == "cancelled")
            inspection.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(inspection.StatusText) && inspection.CancelScanCommand.CanExecute(null))
                    inspection.CancelScanCommand.Execute(null);
            };
        await inspection.AnalyzeCommand.ExecuteAsync(null);
        if (kind is "partial" or "cancelled")
            Assert.Contains(inspection.Omissions, omission => omission.Reason ==
                (kind == "partial" ? SkipReason.GitUnverified : SkipReason.Cancelled));
        else if (kind == "broad")
            Assert.NotNull(inspection.Diagnostics);
        Assert.False(inspection.PickManualFileCommand.CanExecute(null));
        Assert.False(inspection.ManualFiles.Available);
        Assert.Empty(inspection.ManualFiles.Rows);
    });

    [Theory]
    [InlineData("hidden")]
    [InlineData("detached")]
    [InlineData("disposed")]
    public Task ViewLossDuringPickerDiscardsItsReturnAndDoesNotReviveTheScan(string loss) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        Action? lose = null;
        using var view = new InspectionView(fixture.Scanner, null, null, null, (_, _) =>
        {
            lose!();
            return fixture.File;
        });
        var host = Host(view);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var inspection = Assert.IsType<InspectionViewModel>(view.DataContext);
            lose = loss switch
            {
                "hidden" => () => view.Visibility = Visibility.Collapsed,
                "detached" => () => view.DataContext = null,
                _ => view.Dispose
            };
            await fixture.StageAsync(inspection);
            await ReviewAndAnalyze(inspection);
            Assert.True(inspection.PickManualFileCommand.CanExecute(null));
            await inspection.PickManualFileCommand.ExecuteAsync(null);
            if (loss == "hidden")
                view.Visibility = Visibility.Visible;
            else if (loss == "detached")
                view.DataContext = inspection;
            Assert.False(inspection.ManualFiles.Available);
            Assert.Empty(inspection.ManualFiles.Rows);
            Assert.False(inspection.PickManualFileCommand.CanExecute(null));
        }
        finally { host.Close(); }
    });

    [Fact]
    public Task FailedRevocationRetiresSelectorBeforeNotificationsAndRequiresRestaging() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        Task? revoke = null;
        Action? beginRevoke = null;
        using var inspection = fixture.CreateInspection(_ =>
        {
            beginRevoke!();
            return fixture.File;
        });
        using var saved = fixture.CreateSaved(inspection);
        await Fixture.StageAsync(saved);
        await ReviewAndAnalyze(inspection);

        // Make the row revision stale without changing the saved entry's identity.
        fixture.SaveFolder(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.Folder)!, "Other")).FullName);
        ManualFileSelection? beforeEdit = null;
        saved.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(saved.StatusText) && saved.StatusText == "Quitando la aprobación…")
                beforeEdit = inspection.ManualFiles;
        };
        beginRevoke = () => revoke = saved.RevokeCommand.ExecuteAsync(null);
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        Assert.NotNull(revoke);
        await revoke;
        Assert.NotNull(beforeEdit);
        Assert.False(beforeEdit.Available);
        Assert.Empty(beforeEdit.Rows);
        Assert.Equal(fixture.Folder, Assert.Single(inspection.Roots));
        Assert.False(inspection.PickManualFileCommand.CanExecute(null));
        Assert.Empty(inspection.ManualFiles.Rows);
        await inspection.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains("Análisis completo", inspection.StatusText);
        Assert.False(inspection.PickManualFileCommand.CanExecute(null));
        saved.SelectedRow = Assert.Single(saved.Rows, row => row.Path == fixture.Folder);
        await saved.UseCommand.ExecuteAsync(null);
        await ReviewAndAnalyze(inspection);
        Assert.True(inspection.PickManualFileCommand.CanExecute(null));
    });

    [Fact]
    public Task RevocationDuringNativeVerificationDoesNotPublishAfterReapproval() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        // Use the scanner's existing native-check barrier without adding a Desktop
        // verification substitute or widening the Windows assembly's test visibility.
        const BindingFlags internalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(WindowsScanner).GetProperty("BeforeManualFileFinalChecks", internalInstance)!
            .SetValue(fixture.Scanner, (Action)(() =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release the native verification.");
            }));

        using var inspection = fixture.CreateInspection(_ => fixture.File);
        using var saved = fixture.CreateSaved(inspection);
        await Fixture.StageAsync(saved);
        await ReviewAndAnalyze(inspection);
        var pick = inspection.PickManualFileCommand.ExecuteAsync(null);
        Task? worker = null;
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            worker = Assert.IsAssignableFrom<Task>(
                typeof(WindowsScanner).GetProperty("ActiveRead", internalInstance)!.GetValue(fixture.Scanner));
            await saved.RevokeCommand.ExecuteAsync(null);
            Assert.Empty(inspection.Roots);
            fixture.SaveFolder();
            await Fixture.StageAsync(saved);
            Assert.False(inspection.ManualFiles.Available);
        }
        finally
        {
            release.Set();
            if (worker is not null)
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
            await pick;
        }
        Assert.Empty(inspection.ManualFiles.Rows);
        await ReviewAndAnalyze(inspection);
        Assert.Empty(inspection.ManualFiles.Rows);
        Assert.True(inspection.PickManualFileCommand.CanExecute(null));
    });

    [Theory]
    [InlineData("scope")]
    [InlineData("session")]
    [InlineData("preferences")]
    [InlineData("rescan")]
    public Task ReentrantPublicationCannotLeaveStateFromAnotherOwner(string change) => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var opens = 0;
        using var inspection = fixture.CreateInspection(_ => { ++opens; return fixture.File; });
        await fixture.StageAsync(inspection);
        await ReviewAndAnalyze(inspection);
        Task? reentrantPick = null, rescan = null;
        inspection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(inspection.ManualFiles) || inspection.ManualFiles.Rows.IsEmpty)
                return;
            reentrantPick = inspection.PickManualFileCommand.ExecuteAsync(null);
            if (change == "scope")
                inspection.Mode = CleanMode.General;
            else if (change == "session")
                inspection.ProtectPath(fixture.File);
            else if (change == "preferences")
                fixture.ChangePreferences();
            else
                rescan = inspection.AnalyzeCommand.ExecuteAsync(null);
        };
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        Assert.NotNull(reentrantPick);
        await reentrantPick;
        if (rescan is not null)
            await rescan;
        Assert.Equal(1, opens);
        Assert.Empty(inspection.ManualFiles.Rows);
        Assert.Equal(change == "rescan", inspection.ManualFiles.Available);
        Assert.Equal(change == "rescan", inspection.PickManualFileCommand.CanExecute(null));
        Assert.False(inspection.ClearManualFilesCommand.CanExecute(null));
    });

    [Fact]
    public Task ScopeLossInPreparingNotificationPreventsEnteringThePicker() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var opens = 0;
        using var inspection = fixture.CreateInspection(_ => { ++opens; return fixture.File; });
        await fixture.StageAsync(inspection);
        await ReviewAndAnalyze(inspection);
        inspection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(inspection.ManualFiles) && inspection.ManualFiles.Available)
                inspection.Mode = CleanMode.General;
        };
        await inspection.PickManualFileCommand.ExecuteAsync(null);
        Assert.Equal(0, opens);
        Assert.Equal(CleanMode.General, inspection.Mode);
        Assert.Empty(inspection.ManualFiles.Rows);
    });

    [Fact]
    public Task GeneralTempRemainsInTheExistingMarkedAndSimulatedWorkflow() => OnSta(async () =>
    {
        using var fixture = new Fixture();
        var tempFile = Path.Combine(fixture.Temp, "old.tmp");
        File.WriteAllText(tempFile, "fixture");
        File.SetLastWriteTimeUtc(tempFile, DateTime.UtcNow.AddDays(-3));
        using var inspection = fixture.CreateInspection(_ => throw new InvalidOperationException("Unexpected picker"));
        inspection.Mode = CleanMode.General;
        Assert.True(inspection.AddRoots([fixture.Temp]));
        await ReviewAndAnalyze(inspection);
        Assert.False(inspection.ManualFiles.Available);
        Assert.False(inspection.PickManualFileCommand.CanExecute(null));
        Assert.Equal(tempFile, Assert.Single(inspection.VisibleRows).FullPath);
        Assert.True(inspection.SelectVisibleCommand.CanExecute(null));
        inspection.SelectVisibleCommand.Execute(null);
        Assert.Equal(tempFile, Assert.Single(inspection.ActionRows).FullPath);
        await inspection.SimulateCommand.ExecuteAsync(null);
        Assert.NotNull(inspection.Preview);
        Assert.Equal("fixture", File.ReadAllText(tempFile));
    });

    private static Window Host(InspectionView view)
    {
        var window = new Window { Content = view, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        return window;
    }

    private static void AssertReachable(FrameworkElement element, InspectionView view)
    {
        element.BringIntoView();
        view.UpdateLayout();
        ScrollViewer? outer = null;
        for (DependencyObject? ancestor = element; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
            if (ancestor is ScrollViewer scroll)
            {
                outer = scroll;
                break;
            }
        Assert.NotNull(outer);
        var viewport = Assert.IsType<ScrollContentPresenter>(
            outer.Template.FindName("PART_ScrollContentPresenter", outer));
        var bounds = element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Height > 0 && bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1,
            $"Expected the control at {bounds} within the {viewport.ActualHeight} DIP viewport.");
    }

    private static async Task ReviewAndAnalyze(InspectionViewModel inspection)
    {
        Assert.True(inspection.PrepareScopeCommand.CanExecute(null));
        await inspection.PrepareScopeCommand.ExecuteAsync(null);
        Assert.True(inspection.AnalyzeCommand.CanExecute(null));
        await inspection.AnalyzeCommand.ExecuteAsync(null);
    }

    private static async Task OnSta(Func<Task> test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await test(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")
            ?? throw new InvalidOperationException("Set the isolated Desktop fixture parent."),
            $"manual-picker-{Guid.NewGuid():N}");
        private string Settings => Path.Combine(root, "DevAICleaner");
        internal string Temp => Path.Combine(root, "Temp");
        internal string Folder => Path.Combine(root, "Workspace");
        internal string File => Path.Combine(Folder, "artifact.txt");
        private readonly ScanProtectionContext protection;
        private readonly DetectionCatalogStore store;
        private InspectionPreferences? preferences;
        internal WindowsScanner Scanner { get; }
        internal ApprovedRootRegistry Registry() => new(Settings, protection);

        internal Fixture()
        {
            Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(root), StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Temp);
            Directory.CreateDirectory(Folder);
            System.IO.File.WriteAllText(File, "fixture");
            protection = new(Temp, [Settings], Path.Combine(Settings, "settings.json"));
            Scanner = new(protection);
            store = new(Settings);
            SaveFolder();
        }

        internal void SaveFolder(string? path = null)
        {
            var registry = Registry();
            var current = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
            Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(current, path ?? Folder, ScanSettings.Default).Status);
        }

        internal InspectionViewModel CreateInspection(Func<string, string?> picker)
        {
            var cleanup = new ForbiddenCleanup();
            var inspection = new InspectionViewModel(new InspectionScanner(Scanner), new NoPathActions(),
                manualScanner: Scanner, recycle: cleanup, permanentDelete: cleanup,
                presentCleanup: _ => throw new InvalidOperationException("Unexpected cleanup review"), pickManualFile: picker);
            preferences = new(() => store);
            var current = store.Open();
            preferences.Update(new(RuleEditorChange.Refreshed, current.Status, null, current.Snapshot));
            inspection.BindPreferences(preferences);
            preferences.Changed += inspection.OnPreferencesChanged;
            inspection.SetManualFileViewAttached(true);
            return inspection;
        }

        internal void ChangePreferences()
        {
            var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
            var saved = store.Save(current, current.Catalog.WithAdditionalProtectedPaths([Folder]));
            Assert.NotNull(saved.Snapshot);
            preferences!.Update(new(RuleEditorChange.Saved, saved.Status, current, saved.Snapshot));
        }

        internal ApprovedRootsViewModel CreateSaved(InspectionViewModel inspection) =>
            new(Registry, inspection, () => null, () => true, () => { });

        internal async Task StageAsync(InspectionViewModel inspection)
        {
            using var saved = CreateSaved(inspection);
            await StageAsync(saved);
        }

        internal static async Task StageAsync(ApprovedRootsViewModel saved)
        {
            await saved.RefreshCommand.ExecuteAsync(null);
            saved.SelectedRow = Assert.Single(saved.Rows);
            Assert.True(saved.UseCommand.CanExecute(null));
            await saved.UseCommand.ExecuteAsync(null);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    private sealed class NoPathActions : IInspectionPathActions
    {
        public void Copy(string path) => throw new InvalidOperationException();
        public void OpenFolder(string folder) => throw new InvalidOperationException();
    }

    private sealed class ForbiddenCleanup : IManualCleanupOperation
    {
        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) =>
            throw new InvalidOperationException("Manual rows must never reach cleanup review.");
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission) =>
            throw new InvalidOperationException("Manual rows must never reach cleanup execution.");
    }
}
