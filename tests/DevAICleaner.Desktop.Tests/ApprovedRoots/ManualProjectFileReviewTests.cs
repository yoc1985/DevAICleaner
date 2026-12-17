using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Desktop.ApprovedRoots;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;
using static DevAICleaner.Desktop.Tests.InspectionProjectFolderChecklistTests;

namespace DevAICleaner.Desktop.Tests.ApprovedRoots;

[Collection("Closeout WPF")]
public sealed class ManualProjectFileReviewTests
{
    private const string Positive = "Observación Git puntual";
    private const string Inconclusive = "No se pudo verificar";
    private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task ScopeAndProjectFileReviewsAdvertiseDistinctAccessKeys() => WithProject(async f =>
    {
        await f.OpenOffer();
        f.View.UpdateLayout();
        var scope = FindControl<Button>(f.View, "InspectionPreviewScope");
        var review = ReviewButton(f.View);
        var enabled = Elements(f.View).OfType<Button>().Where(button => button.IsEnabled).ToArray();

        AssertUniqueAccessKey(scope, "R");
        AssertUniqueAccessKey(review, "H");

        void AssertUniqueAccessKey(Button target, string expected)
        {
            var key = new ButtonAutomationPeer(target).GetAccessKey();
            Assert.EndsWith(expected, key, StringComparison.OrdinalIgnoreCase);
            Assert.Same(target, Assert.Single(enabled, button =>
                string.Equals(new ButtonAutomationPeer(button).GetAccessKey(), key, StringComparison.OrdinalIgnoreCase)));
        }
    });

    [Fact]
    public Task ReviewedSavedScanOffersAnAccessibleExactReadOnlyObservation() => WithProject(async f =>
    {
        f.Choice = f.Write(new string('n', 100) + " Nota_unica__09.data");
        var review = ReviewButton(f.View);
        Assert.False(review.IsEnabled);
        await f.Stage();
        Assert.False(review.IsEnabled);
        await Run(FindControl<Button>(f.View, "InspectionPreviewScope"));
        Assert.False(review.IsEnabled);
        await f.Analyze();
        Assert.Equal(0, f.PickerCalls);

        var picker = new ButtonAutomationPeer(review);
        Assert.Equal("InspectionReviewManualProjectFile", picker.GetAutomationId());
        Assert.Contains("archivo del proyecto", picker.GetName(), StringComparison.OrdinalIgnoreCase);
        Assert.True(review.IsTabStop);
        AssertReachable(f.View, review);
        Assert.NotSame(Named<Button>(f.View, "PickManualFile").Command, review.Command);
        var before = SealFiles(f.Project);
        await Run(review);
        Assert.Same(f.Host, f.PickerOwner);
        Assert.Equal(f.Project, f.PickerRoot);
        Assert.Equal(1, f.PickerCalls);

        var path = ResultPath(f.View);
        Assert.True(path.IsReadOnly);
        Assert.True(path.IsTabStop);
        Assert.Contains("ruta exacta", new TextBoxAutomationPeer(path).GetName(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(f.Choice, path.Text);
        AssertReachable(f.View, path);
        var status = Status(f.View);
        Assert.Contains(Positive, status.Text);
        Assert.Contains("solo lectura", status.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no autoriza acciones", status.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no rastreado", status.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no versionado", status.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(status.Text, new TextBlockAutomationPeer(status).GetName());
        AssertReachable(f.View, status);
        AssertNoHandoff(f);
        Assert.Equal(before, SealFiles(f.Project));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OrdinaryOrPartialProjectScanDoesNotOfferReview(bool partial) => WithProject(async f =>
    {
        f.Choice = f.Write("ordinary.data");
        if (partial)
        {
            await f.Stage();
            await Run(FindControl<Button>(f.View, "InspectionPreviewScope"));
            var git = Path.Combine(f.Project, ".git");
            Directory.Move(git, Path.Combine(Path.GetDirectoryName(f.Project)!, "fixture-git"));
            File.WriteAllText(git, "gitdir: never-follow");
            await Run(FindControl<Button>(f.View, "InspectionAnalyze"));
            Assert.Contains(f.Model.Omissions, omission => omission.Reason == SkipReason.GitUnverified);
        }
        else
        {
            Assert.True(f.Model.AddRoots([f.Project]));
            await f.ReviewScopeAndAnalyze();
        }
        Assert.False(ReviewButton(f.View).IsEnabled);
        Assert.Equal(0, f.PickerCalls);
        AssertNoReviewResult(f.View);
    });

    [Theory]
    [InlineData("index")]
    [InlineData("conflicted-index")]
    [InlineData("locked-index")]
    [InlineData("unsupported-metadata")]
    [InlineData("nested-file")]
    [InlineData("case-alias")]
    public Task RefusalsShowOnlyANeutralExactPathResult(string reason) => WithProject(async f =>
    {
        var name = "target.data";
        var direct = f.Write(name);
        f.Choice = direct;
        var git = Path.Combine(f.Project, ".git");
        await f.OpenOffer();
        // Change the fixture after the saved scan: a complete scan is not a review result.
        switch (reason)
        {
            case "index": WriteSingleIndexEntry(git, name, 0); break;
            case "conflicted-index": WriteSingleIndexEntry(git, name, 2); break;
            case "locked-index": File.WriteAllText(Path.Combine(git, "index.lock"), "synthetic"); break;
            case "unsupported-metadata": File.WriteAllText(Path.Combine(git, "commondir"), "never-follow"); break;
            case "nested-file":
                Directory.CreateDirectory(Path.Combine(f.Project, "Child"));
                f.Choice = f.Write(@"Child\nested.data");
                break;
            case "case-alias": f.Choice = Path.Combine(f.Project, "TARGET.data"); break;
            default: throw new ArgumentOutOfRangeException(nameof(reason));
        }

        var before = SealFiles(f.Project);
        await Run(ReviewButton(f.View));
        Assert.Equal(1, f.PickerCalls);
        Assert.Equal(f.Choice, ResultPath(f.View).Text);
        Assert.Contains(Inconclusive, Status(f.View).Text);
        Assert.DoesNotContain(Positive, Status(f.View).Text);
        Assert.DoesNotContain("rastreado", Status(f.View).Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("versionado", Status(f.View).Text, StringComparison.OrdinalIgnoreCase);
        AssertNoHandoff(f);
        Assert.Equal(before, SealFiles(f.Project));
    });

    [Fact]
    public Task CancelledReviewDoesNotPresentAFile() => WithProject(async f =>
    {
        await f.OpenOffer();
        await Run(ReviewButton(f.View));
        Assert.Equal(1, f.PickerCalls);
        AssertNoReviewResult(f.View);
        AssertNoHandoff(f);
    });

    [Theory]
    [InlineData("revoke")]
    [InlineData("detach")]
    [InlineData("preferences")]
    [InlineData("restrictions")]
    public Task LosingOwnershipDuringEvidenceReadDiscardsTheResult(string loss) => WithProject(async f =>
    {
        var path = f.Write("pending.data");
        f.Choice = path;
        await f.OpenOffer();
        await WithPendingEvidenceRead(f, async () =>
        {
            if (loss == "revoke")
            {
                Assert.True(f.Saved.RevokeCommand.CanExecute(null));
                await f.Saved.RevokeCommand.ExecuteAsync(null);
                Assert.Empty(f.Model.Roots);
            }
            else if (loss == "detach")
                f.View.DataContext = null;
            else if (loss == "preferences")
                f.ChangePreferences();
            else
                f.Model.ProtectPath(path);
        });

        // Restoring the binding must not reveal stale state hidden by a detached view.
        if (loss == "detach")
            f.View.DataContext = f.Model;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(ReviewButton(f.View).IsEnabled);
        AssertNoReviewResult(f.View);
        AssertNoHandoff(f);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReentrantPublicationCannotRestoreRetiredEvidence(bool rescan) => WithProject(async f =>
    {
        f.Choice = f.Write("reentrant.data");
        await f.OpenOffer();
        var status = Status(f.View);
        var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        var retired = false;
        Task? replacement = null;
        void ChangeOwner(object? sender, EventArgs args)
        {
            if (retired || !status.Text.Contains(Positive, StringComparison.Ordinal))
                return;
            retired = true;
            if (rescan)
                replacement = f.Analyze();
            else
                f.Model.Mode = CleanMode.General;
        }

        text.AddValueChanged(status, ChangeOwner);
        try { await Run(ReviewButton(f.View)); }
        finally { text.RemoveValueChanged(status, ChangeOwner); }
        Assert.True(retired);
        if (rescan)
            await Assert.IsAssignableFrom<Task>(replacement);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(rescan, ReviewButton(f.View).IsEnabled);
        AssertNoReviewResult(f.View);
        Assert.Equal(1, f.PickerCalls);
        AssertNoHandoff(f);
    });

    [Fact]
    public Task TheGenericPickerStillRefusesGitWithoutOpeningReview() => WithProject(async f =>
    {
        f.Choice = f.Write("generic.data");
        await f.OpenOffer();
        await Run(Named<Button>(f.View, "PickManualFile"));
        Assert.Equal(1, f.PickerCalls);
        Assert.Contains("Git", Named<TextBlock>(f.View, "ManualFileStatus").Text);
        AssertNoHandoff(f);
    });

    [Fact]
    public Task GenericCancellationSelectionAndSimulationStillWorkOutsideGit() => WithProject(async f =>
    {
        DeleteOwnedTree(Path.Combine(f.Project, ".git"), f.Project);
        var path = f.Write("outside_git.data");
        await f.OpenOffer();
        var pick = Named<Button>(f.View, "PickManualFile");
        await Run(pick);
        Assert.Empty(Named<ListBox>(f.View, "ManualFilesList").Items);
        Assert.Contains("cancelada", Named<TextBlock>(f.View, "ManualFileStatus").Text);

        f.Choice = path;
        await Run(pick);
        var list = Named<ListBox>(f.View, "ManualFilesList");
        var item = Assert.Single(list.Items.Cast<object>());
        list.SelectedItem = item;
        list.ScrollIntoView(item);
        f.View.UpdateLayout();
        var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(item));
        var mark = Assert.Single(Elements(row).OfType<CheckBox>());
        var peer = Assert.IsAssignableFrom<CheckBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(mark));
        Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle)).Toggle();
        Assert.True(mark.IsChecked);
        await Run(Named<Button>(f.View, "SimulateManualFiles"));
        var result = Assert.Single(f.Model.ManualFiles.Preview!.Entries);
        Assert.Equal(path, result.FullPath);
        Assert.Equal("Coincide con la observación", result.Outcome);
        Assert.Empty(f.Model.ActionRows);
        Assert.Equal(0, f.ActionCalls);
        Assert.Equal("synthetic", File.ReadAllText(path));
    });

    private static async Task WithPendingEvidenceRead(Fixture f, Func<Task> invalidate)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var checkpoint = typeof(WindowsScanner).GetProperty("BeforeManualFileFinalChecks", Internal)!;
        checkpoint.SetValue(f.Scanner, (Action)(() =>
        {
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not release its evidence read.");
        }));
        var review = Run(ReviewButton(f.View));
        Task? worker = null;
        try
        {
            var first = await Task.WhenAny(reached.Task, review).WaitAsync(TimeSpan.FromSeconds(5));
            if (first == review)
                await review; // Keep a public command failure more informative than a checkpoint failure.
            Assert.True(first == reached.Task, $"Review finished before its evidence read: {Status(f.View).Text}");
            worker = Assert.IsAssignableFrom<Task>(
                typeof(WindowsScanner).GetProperty("ActiveRead", Internal)!.GetValue(f.Scanner));
            await invalidate();
        }
        finally
        {
            release.Set();
            try { await review.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally
            {
                worker ??= typeof(WindowsScanner).GetProperty("ActiveRead", Internal)!.GetValue(f.Scanner) as Task;
                if (worker is not null)
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                checkpoint.SetValue(f.Scanner, null);
            }
        }
    }

    // Same v2 fixture format as ProjectFolderGitEvidenceTests, with one exact
    // pathname and an empty blob ID. No Git process or worktree mutation beyond the fixture.
    private static void WriteSingleIndexEntry(string git, string name, ushort stage)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        byte[] header = [.. "DIRC"u8, 0, 0, 0, 2, 0, 0, 0, 1];
        var row = new byte[(62 + bytes.Length + 8) & ~7];
        BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(24), 0x81a4);
        SHA1.HashData("blob 0\0"u8).CopyTo(row, 40);
        BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(60), (ushort)(bytes.Length | stage << 12));
        bytes.CopyTo(row, 62);
        byte[] index = [.. header, .. row];
        File.WriteAllBytes(Path.Combine(git, "index"), [.. index, .. SHA1.HashData(index)]);
    }

    private static T Named<T>(InspectionView view, string name) where T : FrameworkElement =>
        Assert.IsType<T>(view.FindName(name));

    private static Button ReviewButton(InspectionView view) => Named<Button>(view, "ReviewManualProjectFile");
    private static TextBlock Status(InspectionView view) => Named<TextBlock>(view, "ManualProjectFileReviewStatus");
    private static TextBox ResultPath(InspectionView view) => Named<TextBox>(view, "ManualProjectFileReviewPath");

    private static async Task Run(Button button)
    {
        Assert.True(button.IsEnabled);
        var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);
        Assert.True(command.CanExecute(button.CommandParameter));
        await command.ExecuteAsync(button.CommandParameter);
    }

    private static void AssertNoReviewResult(InspectionView view)
    {
        Assert.Empty(ResultPath(view).Text);
        Assert.DoesNotContain(Positive, Status(view).Text);
        Assert.DoesNotContain(Inconclusive, Status(view).Text);
    }

    private static void AssertNoHandoff(Fixture f)
    {
        Assert.Empty(Named<ListBox>(f.View, "ManualFilesList").Items);
        Assert.Empty(Named<DataGrid>(f.View, "ManualSimulationResults").Items);
        Assert.False(Named<Button>(f.View, "SimulateManualFiles").IsEnabled);
        Assert.DoesNotContain(f.Model.VisibleRows, row => row.FullPath == f.Choice);
        Assert.Empty(f.Model.ActionRows);
        Assert.False(f.Model.RecycleCommand!.CanExecute(null));
        Assert.False(f.Model.PermanentDeleteCommand!.CanExecute(null));
        Assert.Null(f.Model.LastCleanup);
        Assert.Equal(0, f.ActionCalls);
    }

    private static void AssertReachable(InspectionView view, FrameworkElement control)
    {
        control.BringIntoView();
        view.UpdateLayout();
        var scroll = FindControl<ScrollViewer>(view, "InspectionControls");
        var viewport = Assert.IsType<ScrollContentPresenter>(
            scroll.Template.FindName("PART_ScrollContentPresenter", scroll));
        var bounds = control.TransformToAncestor(viewport).TransformBounds(new Rect(control.RenderSize));
        Assert.True(bounds.Height > 0 && bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1,
            $"Expected the control at {bounds} within the {viewport.ActualHeight} DIP viewport.");
    }

    private static Task WithProject(Func<Fixture, Task> test) => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        try
        {
            using var fixture = new Fixture(root, project, temp);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await test(fixture);
        }
        finally { DeleteOwnedTree(root, Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT")!); }
    });

    private static void DeleteOwnedTree(string path, string parent)
    {
        var root = Path.GetFullPath(path);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)), Path.GetDirectoryName(root));
        for (var entry = new DirectoryInfo(root); entry is not null; entry = entry.Parent)
            Assert.False(entry.Attributes.HasFlag(FileAttributes.ReparsePoint), entry.FullName);
        CheckContents(root);
        Directory.Delete(root, recursive: true);

        static void CheckContents(string directory)
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(child);
                Assert.False(attributes.HasFlag(FileAttributes.ReparsePoint), child);
                if (attributes.HasFlag(FileAttributes.Directory))
                    CheckContents(child);
            }
        }
    }

    private sealed class Fixture : IDisposable, IManualCleanupOperation
    {
        private readonly DetectionCatalogStore store;
        private readonly InspectionPreferences preferences;

        internal Fixture(string root, string project, string temp)
        {
            Project = project;
            var settings = Path.Combine(root, "DevAICleaner");
            var protection = new ScanProtectionContext(temp, [settings], Path.Combine(settings, "settings.json"));
            Scanner = new(protection);
            ApprovedRootRegistry Registry() => new(settings, protection);
            var registry = Registry();
            var snapshot = Assert.IsType<ApprovedRootSnapshot>(registry.Open(ScanSettings.Default).Snapshot);
            Assert.Equal(ApprovedRootStatus.Ready, registry.Approve(snapshot, project, ScanSettings.Default).Status);
            View = new(Scanner, this, this, _ => Unexpected<bool>(), (owner, folder) =>
            {
                ++PickerCalls;
                (PickerOwner, PickerRoot) = (owner, folder);
                return Choice;
            });
            Model = Assert.IsType<InspectionViewModel>(View.DataContext);
            store = new DetectionCatalogStore(settings);
            preferences = new InspectionPreferences(() => store);
            var initial = store.Open();
            preferences.Update(new(RuleEditorChange.Refreshed, initial.Status, null, initial.Snapshot));
            Model.BindPreferences(preferences);
            preferences.Changed += Model.OnPreferencesChanged;
            Saved = new(Registry, Model, () => null, () => true, () => { });
            Host = new Window { Content = View, Width = 880, Height = 690, ShowInTaskbar = false, ShowActivated = false };
            Host.Show();
        }

        internal string Project { get; }
        internal WindowsScanner Scanner { get; }
        internal InspectionView View { get; }
        internal InspectionViewModel Model { get; }
        internal ApprovedRootsViewModel Saved { get; }
        internal Window Host { get; }
        internal string? Choice { get; set; }
        internal int PickerCalls { get; private set; }
        internal Window? PickerOwner { get; private set; }
        internal string? PickerRoot { get; private set; }
        internal int ActionCalls { get; private set; }

        internal string Write(string name)
        {
            var path = Path.Combine(Project, name);
            File.WriteAllText(path, "synthetic");
            return path;
        }

        internal async Task Stage()
        {
            await Saved.RefreshCommand.ExecuteAsync(null);
            Saved.SelectedRow = Assert.Single(Saved.Rows);
            Assert.True(Saved.UseCommand.CanExecute(null));
            await Saved.UseCommand.ExecuteAsync(null);
        }

        internal async Task OpenOffer()
        {
            await Stage();
            await ReviewScopeAndAnalyze();
        }

        internal async Task ReviewScopeAndAnalyze()
        {
            await Run(FindControl<Button>(View, "InspectionPreviewScope"));
            await Analyze();
        }

        internal async Task Analyze()
        {
            await Run(FindControl<Button>(View, "InspectionAnalyze"));
            Assert.Contains("Análisis completo", Model.StatusText);
        }

        internal void ChangePreferences()
        {
            var current = Assert.IsType<CatalogSnapshot>(store.Open().Snapshot);
            var changed = store.Save(current, current.Catalog.WithAdditionalProtectedPaths([Project]));
            Assert.Equal(CatalogStatus.Ready, changed.Status);
            preferences.Update(new(RuleEditorChange.Saved, changed.Status, current, changed.Snapshot));
        }

        public string? ReviewRefusal(ManualScanPlan plan, CleanItem item) => Unexpected<string>();
        public Task<CleanupFileResult> ExecuteAsync(ManualScanPlan plan, CleanItem item, CleanupItemAdmission admission) =>
            Unexpected<Task<CleanupFileResult>>();

        private T Unexpected<T>()
        {
            ++ActionCalls;
            throw new InvalidOperationException("File review must not enter cleanup.");
        }

        public void Dispose()
        {
            preferences.Changed -= Model.OnPreferencesChanged;
            Host.Close();
            Saved.Dispose();
            View.Dispose();
        }
    }
}
