using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32;

namespace DevAICleaner.Desktop.Workflow;

public partial class InspectionView : UserControl, IDisposable
{
    private readonly InspectionViewModel model;
    private bool? bytesAscending;
    private Window? cleanupOwner;
    private long attachmentRevision;
    private DispatcherOperation? pendingResultsStatus;
    private string settledResultsStatus = "";

    public InspectionView(IReadOnlyScanner scanner) : this(scanner, null, null) { }

    internal InspectionView(IReadOnlyScanner scanner, IManualCleanupOperation? recycle,
        IManualCleanupOperation? permanentDelete)
        : this(scanner, recycle, permanentDelete, null) { }

    // Alternate presenters are for isolated in-process tests only; regular composition
    // uses owned WPF dialogs.
    internal InspectionView(IReadOnlyScanner scanner, IManualCleanupOperation? recycle,
        IManualCleanupOperation? permanentDelete, Func<CleanupReviewBinding, bool>? testPresenter,
        Func<Window, string, string?>? testFilePicker = null, InspectionProjectFolderServices? projectFolders = null,
        Func<ProjectFolderConfirmation, bool>? testProjectFolderPresenter = null)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        model = new(new InspectionScanner(scanner), new WindowsPathActions(), manualScanner: scanner as WindowsScanner,
            recycle: recycle, permanentDelete: permanentDelete,
            presentCleanup: binding => PresentCleanup(binding, testPresenter),
            pickManualFile: root => PresentManualFilePicker(root, testFilePicker), projectFolderServices: projectFolders,
            presentProjectFolder: testProjectFolderPresenter ?? PresentProjectFolder);
        InitializeComponent();
        DataContext = model;
        Loaded += (_, _) => UpdateManualFileView();
        Unloaded += (_, _) => SetInspectionViewAttached(false);
        IsVisibleChanged += (_, _) => UpdateManualFileView();
        DataContextChanged += (_, _) => UpdateManualFileView();
        PresentationSource.AddSourceChangedHandler(this, ResultsStatusSourceChanged);
        model.PropertyChanged += ReportResultsStatus;
        if (model.CanReviewRecycle || model.CanReviewPermanentDelete)
        {
            Unloaded += (_, _) => model.InvalidateCleanup();
            DataContextChanged += (_, args) =>
            {
                if (!ReferenceEquals(args.NewValue, model))
                    model.InvalidateCleanup();
            };
            model.PropertyChanged += Model_PropertyChanged;
        }
        if (model.CanReviewRecycle)
            RecycleAvailabilityColumn.Visibility = MarkedRecycleColumn.Visibility = SimulatedRecycleColumn.Visibility = Visibility.Collapsed;
        if (model.CanReviewPermanentDelete)
            DeleteAvailabilityColumn.Visibility = MarkedDeleteColumn.Visibility = SimulatedDeleteColumn.Visibility = Visibility.Collapsed;
    }

    private void UpdateManualFileView() => SetInspectionViewAttached(
        IsLoaded && IsVisible && ReferenceEquals(DataContext, model) && Window.GetWindow(this) is not null);

    private void SetInspectionViewAttached(bool attached)
    {
        ResetResultsStatus();
        var revision = ++attachmentRevision;
        model.SetProjectFolderViewAttached(attached);
        if (revision != attachmentRevision)
            return;
        model.SetManualFileViewAttached(attached);
        if (revision == attachmentRevision)
            model.SetNpmProjectViewAttached(attached);
    }

    private void ResultsStatusSourceChanged(object? sender, SourceChangedEventArgs args) => ResetResultsStatus();

    private void ResetResultsStatus()
    {
        pendingResultsStatus?.Abort();
        pendingResultsStatus = null;
        // A newly attached view exposes its current text without replaying it.
        settledResultsStatus = model.ResultsStatusText;
    }

    private bool OwnsResultsStatus() => IsLoaded && IsVisible && ReferenceEquals(DataContext, model) &&
        PresentationSource.FromVisual(this) is not null;

    private void ReportResultsStatus(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(InspectionViewModel.ResultsStatusText) && pendingResultsStatus is null &&
            OwnsResultsStatus() && model.ResultsStatusText != settledResultsStatus)
        {
            // Read only the final projection once binding has caught up.
            pendingResultsStatus = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => PublishResultsStatus());
        }
    }

    private void PublishResultsStatus()
    {
        pendingResultsStatus = null;
        var status = model.ResultsStatusText;
        if (!OwnsResultsStatus() || status == settledResultsStatus || ResultsStatusLine.Text != status)
            return;

        settledResultsStatus = status;
        if (status.Length > 0 && ResultsStatusLine.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(ResultsStatusLine)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private bool PresentProjectFolder(ProjectFolderConfirmation confirmation)
    {
        if (!IsLoaded || !IsVisible || !ReferenceEquals(DataContext, model) ||
            Window.GetWindow(this) is not { IsVisible: true } owner)
            return false;
        AttachCleanupOwner(owner);
        var dialog = new ProjectFolderConfirmationDialog(confirmation) { Owner = owner };
        return dialog.ShowDialog() == true && IsLoaded && IsVisible && owner.IsVisible &&
            ReferenceEquals(DataContext, model) && ReferenceEquals(Window.GetWindow(this), owner);
    }

    private string? PresentManualFilePicker(string root, Func<Window, string, string?>? testPicker)
    {
        if (!IsLoaded || !IsVisible || !ReferenceEquals(DataContext, model) ||
            Window.GetWindow(this) is not { IsVisible: true } owner)
            return null;
        var path = testPicker is null ? ShowPicker() : testPicker(owner, root);
        if (IsLoaded && IsVisible && owner.IsVisible && ReferenceEquals(DataContext, model) &&
            ReferenceEquals(Window.GetWindow(this), owner))
            return path;
        model.SetManualFileViewAttached(false);
        return null;

        string? ShowPicker()
        {
            var dialog = new OpenFileDialog
            {
                Title = "Elegir archivo para inspección",
                RootDirectory = root,
                InitialDirectory = root,
                Multiselect = false,
                CheckFileExists = true,
                CheckPathExists = true,
                DereferenceLinks = false,
                AddExtension = false,
                AddToRecent = false
            };
            return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
        }
    }

    private bool PresentCleanup(CleanupReviewBinding binding, Func<CleanupReviewBinding, bool>? testPresenter)
    {
        if (!ReferenceEquals(DataContext, model))
            return false;
        var owner = Window.GetWindow(this);
        AttachCleanupOwner(owner);
        return testPresenter is not null ? testPresenter(binding)
            : IsVisible && owner is not null && CleanupConfirmation.ShowOwned(owner, binding);
    }

    private void AttachCleanupOwner(Window? owner)
    {
        if (ReferenceEquals(owner, cleanupOwner))
            return;
        DetachCleanupOwner();
        cleanupOwner = owner;
        if (owner is not null)
        {
            owner.Closing += CleanupOwner_Closing;
            owner.Closed += CleanupOwner_Closed;
        }
    }

    private void CleanupOwner_Closing(object? sender, CancelEventArgs args)
    {
        if (model.IsProjectFolderActionRunning)
        {
            args.Cancel = true;
            model.RevokeProjectFolderAction();
        }
        else if (model.IsExecutingCleanup)
        {
            // Do not tear down the UI while the result of a handoff is outstanding.
            // After the batch settles, the user can read the report and close again.
            args.Cancel = true;
            model.StopCleanupCommand.Execute(null);
        }
        else
            model.InvalidateCleanup();
    }

    private void CleanupOwner_Closed(object? sender, EventArgs args) => DetachCleanupOwner();

    private void DetachCleanupOwner()
    {
        if (cleanupOwner is not { } owner)
            return;
        owner.Closing -= CleanupOwner_Closing;
        owner.Closed -= CleanupOwner_Closed;
        cleanupOwner = null;
    }

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(InspectionViewModel.LastCleanup) && ReferenceEquals(DataContext, model))
            DetailsTabs.SelectedItem = CleanupResultsTab;
    }

    private void AddRoots_Click(object sender, RoutedEventArgs e) =>
        PickFolders("Seleccione las carpetas que desea analizar", multiple: true, folders => model.AddRoots(folders));

    private void ProtectFolder_Click(object sender, RoutedEventArgs e) =>
        PickFolders("Seleccione una carpeta que desea proteger para esta sesión", multiple: false,
            folders => model.ProtectPath(folders[0]));

    private void PickFolders(string title, bool multiple, Action<string[]> apply)
    {
        try
        {
            if (Window.GetWindow(this) is not { } owner)
                return;
            var dialog = new OpenFolderDialog { Title = title, Multiselect = multiple };
            if (dialog.ShowDialog(owner) == true && dialog.FolderNames is { Length: > 0 } folders)
                apply(folders);
        }
        catch (Exception)
        {
            model.ReportPickerFailure();
        }
    }

    private void RemoveRoot_Click(object sender, RoutedEventArgs e)
    {
        if (RootList.SelectedItem is string root)
            model.RemoveRoot(root);
    }

    private void PathStart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: TextBox { Text.Length: > 0 } path })
            ScrollPath(path, toEnd: false);
    }

    private void PathEnd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: TextBox { Text.Length: > 0 } path })
            ScrollPath(path, toEnd: true);
    }

    private void Path_TextChanged(object sender, TextChangedEventArgs e) => ResetPathViewport((TextBox)sender);

    private void DetailsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Grid selection events bubble through the tab control. Only a tab switch
        // needs a separate reset when both grids select the same path.
        if (ReferenceEquals(sender, e.Source) && SelectedRowPath is { } path)
            ResetPathViewport(path);
    }

    private static void ResetPathViewport(TextBox path)
    {
        // Enqueue on the text viewport now, without forcing layout. WPF's Scroll
        // provider uses this same queue, so newer requests can follow this reset.
        // A text box whose template has not been applied has no viewport to reset.
        if (path.Template?.FindName("PART_ContentHost", path) is not ScrollViewer viewport)
            return;
        if (path.TextWrapping == TextWrapping.NoWrap)
            viewport.ScrollToHorizontalOffset(0);
        else
            viewport.ScrollToHome();
    }

    private static void ScrollPath(TextBox path, bool toEnd)
    {
        // Move only the viewport, not the caret, selection or focus.
        if (path.TextWrapping == TextWrapping.NoWrap)
            path.ScrollToHorizontalOffset(toEnd ? path.ExtentWidth : 0);
        else if (toEnd)
            path.ScrollToEnd();
        else
            path.ScrollToHome();
    }

    private void SortBytes_Click(object sender, RoutedEventArgs e) => ToggleBytesSort();

    private void ResultsGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (e.Column == ByteColumn)
            ToggleBytesSort();
    }

    private void ResultsGrid_TargetUpdated(object sender, DataTransferEventArgs e)
    {
        // WPF clears the column indicator on an ItemsSource replacement, even when rows are still sorted.
        if (e.TargetObject == ResultsGrid && e.Property == ItemsControl.ItemsSourceProperty && bytesAscending is { } ascending)
            UpdateBytesSortIndicator(ascending);
    }

    private void ToggleBytesSort()
    {
        var ascending = bytesAscending != true;
        bytesAscending = ascending;
        model.SortBytes(ascending);
        UpdateBytesSortIndicator(ascending);
        SortSize.Content = ascending ? "_Bytes: menor a mayor" : "_Bytes: mayor a menor";
    }

    private void UpdateBytesSortIndicator(bool ascending) =>
        ByteColumn.SortDirection = ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;

    public void Dispose()
    {
        Dispatcher.VerifyAccess();
        model.PropertyChanged -= ReportResultsStatus;
        PresentationSource.RemoveSourceChangedHandler(this, ResultsStatusSourceChanged);
        SetInspectionViewAttached(false);
        DetachCleanupOwner();
        model.PropertyChanged -= Model_PropertyChanged;
        model.Dispose();
    }

    private sealed class WindowsPathActions : IInspectionPathActions
    {
        public void Copy(string path) => Clipboard.SetText(path, TextDataFormat.UnicodeText);

        public void OpenFolder(string folder)
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(windowsDir) || !Path.IsPathFullyQualified(windowsDir))
                throw new InvalidOperationException("Windows directory is not available.");
            // Only the system Explorer is launched. The revalidated containing folder is
            // a single argument; neither a shell command nor the candidate itself is run.
            var start = new ProcessStartInfo(Path.Combine(windowsDir, "explorer.exe")) { UseShellExecute = false };
            start.ArgumentList.Add(folder);
            using var process = Process.Start(start);
            if (process is null)
                throw new InvalidOperationException("Explorer did not start.");
        }
    }
}

internal sealed class ManualFileMarkCheckBox : CheckBox
{
    protected override AutomationPeer OnCreateAutomationPeer() => new LiteralNamePeer(this);

    private sealed class LiteralNamePeer(ManualFileMarkCheckBox owner) : CheckBoxAutomationPeer(owner)
    {
        protected override string GetNameCore()
        {
            // WPF's button peer interprets '_' as an access-key marker even in an explicit name.
            var name = AutomationProperties.GetName(owner);
            return string.IsNullOrEmpty(name) ? base.GetNameCore() : name;
        }
    }
}
