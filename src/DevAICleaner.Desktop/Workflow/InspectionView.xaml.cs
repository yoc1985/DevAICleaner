using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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

    public InspectionView(IReadOnlyScanner scanner) : this(scanner, null, null) { }

    internal InspectionView(IReadOnlyScanner scanner, IManualCleanupOperation? recycle,
        IManualCleanupOperation? permanentDelete)
        : this(scanner, recycle, permanentDelete, null) { }

    // The alternate presenter is for isolated in-process tests only; regular composition
    // always uses the owned WPF modal.
    internal InspectionView(IReadOnlyScanner scanner, IManualCleanupOperation? recycle,
        IManualCleanupOperation? permanentDelete, Func<CleanupReviewBinding, bool>? testPresenter)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        model = new(new InspectionScanner(scanner), new WindowsPathActions(), manualScanner: scanner as WindowsScanner,
            recycle: recycle, permanentDelete: permanentDelete,
            presentCleanup: binding => PresentCleanup(binding, testPresenter));
        InitializeComponent();
        DataContext = model;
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

    private bool PresentCleanup(CleanupReviewBinding binding, Func<CleanupReviewBinding, bool>? testPresenter)
    {
        if (!ReferenceEquals(DataContext, model))
            return false;
        var owner = Window.GetWindow(this);
        if (!ReferenceEquals(owner, cleanupOwner))
        {
            DetachCleanupOwner();
            cleanupOwner = owner;
            if (owner is not null)
            {
                owner.Closing += CleanupOwner_Closing;
                owner.Closed += CleanupOwner_Closed;
            }
        }
        return testPresenter is not null ? testPresenter(binding)
            : IsVisible && owner is not null && CleanupConfirmation.ShowOwned(owner, binding);
    }

    private void CleanupOwner_Closing(object? sender, CancelEventArgs args)
    {
        if (model.IsExecutingCleanup)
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

    private void SortBytes_Click(object sender, RoutedEventArgs e) => ToggleBytesSort();

    private void ResultsGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (e.Column == ByteColumn)
            ToggleBytesSort();
    }

    private void ToggleBytesSort()
    {
        var ascending = bytesAscending != true;
        bytesAscending = ascending;
        model.SortBytes(ascending);
        ByteColumn.SortDirection = ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;
        SortSize.Content = ascending ? "_Bytes: menor a mayor" : "_Bytes: mayor a menor";
    }

    public void Dispose()
    {
        Dispatcher.VerifyAccess();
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
