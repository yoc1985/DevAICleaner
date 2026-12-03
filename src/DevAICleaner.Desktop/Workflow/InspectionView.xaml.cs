using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32;

namespace DevAICleaner.Desktop.Workflow;

public partial class InspectionView : UserControl, IDisposable
{
    private readonly InspectionViewModel model;
    private bool? bytesAscending;

    public InspectionView(IReadOnlyScanner scanner)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        model = new(new InspectionScanner(scanner), new WindowsPathActions(), manualScanner: scanner as WindowsScanner);
        InitializeComponent();
        DataContext = model;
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
