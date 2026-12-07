using System.Globalization;
using System.Windows;
using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32;

namespace DevAICleaner.Desktop.Workflow;

public partial class HarnessTemporaryFoldersWindow : Window
{
    private readonly Func<string, DateTimeOffset, ScanSettings, CancellationToken, Task<HarnessTemporaryFolderResult>> inspect;
    private readonly Func<ScanSettings?> protections;
    private CancellationTokenSource? active;
    private bool closed;

    internal HarnessTemporaryFoldersWindow(
        Func<string, DateTimeOffset, ScanSettings, CancellationToken, Task<HarnessTemporaryFolderResult>> inspect,
        Func<ScanSettings?> protections, DateTimeOffset now)
    {
        this.inspect = inspect;
        this.protections = protections;
        InitializeComponent();
        var cutoff = now.ToUniversalTime().AddHours(-24);
        CutoffDate.Text = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        CutoffTime.Text = cutoff.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        CutoffDate.TextChanged += (_, _) => InvalidateInputs();
        CutoffTime.TextChanged += (_, _) => InvalidateInputs();
        Closed += (_, _) => { closed = true; Retire(); };
    }

    private void ChooseRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Elija la carpeta principal de los temporales de IA", Multiselect = false };
        if (dialog.ShowDialog(this) == true)
            SelectRoot(dialog.FolderName);
    }

    internal void SelectRoot(string root)
    {
        RootPath.Text = root;
        SearchButton.IsEnabled = root.Length > 0;
        InvalidateInputs();
    }

    private void InvalidateInputs() => Retire("Inicie una búsqueda con la carpeta y el límite actuales.");

    internal void InvalidateProtections() => Retire("Las protecciones cambiaron. Inicie una nueva búsqueda.");

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    internal async Task SearchAsync()
    {
        if (closed)
            return;
        Retire();
        var root = RootPath.Text;
        if (root.Length == 0)
            return;
        if (!DateTimeOffset.TryParseExact($"{CutoffDate.Text} {CutoffTime.Text}", "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var cutoff))
        {
            SearchStatus.Text = "Ingrese una fecha y una hora válidas en UTC: AAAA-MM-DD y HH:MM:SS.";
            return;
        }

        using var search = new CancellationTokenSource();
        active = search;
        CancelButton.IsEnabled = true;
        SearchStatus.Text = "Revisando las subcarpetas…";
        try
        {
            if (protections() is not { } settings)
            {
                SearchStatus.Text = "No se pudieron verificar las protecciones. No se inició la búsqueda.";
                return;
            }
            var result = await inspect(root, cutoff, settings, search.Token);
            if (!ReferenceEquals(search, active))
                return;
            if (result.Status == ScanStatus.Complete)
                ResultGrid.ItemsSource = result.Folders;
            SearchStatus.Text = result.Status switch
            {
                ScanStatus.Complete => $"Subcarpetas que coinciden: {result.Folders.Length}. " +
                    $"Omitidas por protecciones o por no poder verificarlas: {result.UnverifiedFolders}.",
                ScanStatus.Partial => "Se alcanzó un límite de inspección. No se muestran resultados parciales. Elija una carpeta más específica.",
                _ => ExplainRefusal(result.Reason)
            };
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException
            or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(search, active))
                SearchStatus.Text = "No se pudo completar la inspección. No se muestran resultados.";
        }
        finally
        {
            if (ReferenceEquals(search, active))
            {
                active = null;
                CancelButton.IsEnabled = false;
            }
        }
    }

    private static string ExplainRefusal(SkipReason? reason) => reason switch
    {
        SkipReason.ProtectedPath or SkipReason.GitMetadata => "La ruta o uno de sus niveles está protegido. No se inspeccionan perfiles ni ubicaciones de AppData fuera del Temp admitido.",
        SkipReason.ReparsePoint => "La ruta contiene un enlace o punto de reanálisis. Elija la carpeta real.",
        SkipReason.UnsupportedVolume => "La búsqueda requiere una carpeta en una unidad NTFS fija local, no una unidad de red ni un alias.",
        SkipReason.InvalidRoot or SkipReason.AmbiguousPath => "Elija una carpeta principal con una ruta local inequívoca, no la raíz de la unidad.",
        SkipReason.AccessDenied or SkipReason.UnsafeFile => "La ruta no es accesible para esta inspección o contiene un nivel oculto o no compatible.",
        SkipReason.SettingsUnavailable or SkipReason.ProtectionUnavailable => "No se pudieron verificar las protecciones. No se muestran resultados.",
        _ => "No se pudo verificar la ruta elegida. No se muestran resultados."
    };

    private void Cancel_Click(object sender, RoutedEventArgs e) => Retire("Búsqueda cancelada.");

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Retire(string? status = null)
    {
        var former = active;
        active = null;
        former?.Cancel();
        ResultGrid.ItemsSource = null;
        CancelButton.IsEnabled = false;
        if (status is not null)
            SearchStatus.Text = status;
    }
}
