using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DevAICleaner.Core;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;
using Microsoft.Win32;

namespace DevAICleaner.Desktop.AgentAccess;

internal partial class AgentAccessView : UserControl, IDisposable
{
    private readonly AgentAccessService service;
    private readonly List<AgentRootSelection> draft = [];
    private string? chosen;
    private AgentPrompt? presented;
    private AgentProposalNotice? proposal;
    private AgentReview? presentedReview;
    private ImmutableArray<string> scopeLabels = [];
    private bool checkingReview;
    private bool disposed;

    internal AgentAccessView(WindowsScanner sharedScanner, Func<ScanSettings> currentSessionSettings,
        Func<CancellationToken, Task<bool>>? checkPreferences = null)
    {
        InitializeComponent();
        service = AgentAccessService.Create(Dispatcher, sharedScanner, currentSessionSettings, checkPreferences);
        service.Changed += Render;
        Unloaded += OnUnloaded;
        Render();
    }

    internal void InvalidateProtections() => service.InvalidateProtections();
    internal void SetPreferencesAvailable(bool available) => service.SetPreferencesAvailable(available);

    public void Dispose()
    {
        Dispatcher.VerifyAccess();
        if (disposed)
            return;
        disposed = true;
        Unloaded -= OnUnloaded;
        service.Changed -= Render;
        service.Dispose();
        ClearDraft();
        Render();
        IsEnabled = false;
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => service.Revoke();

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } owner)
            return;
        try
        {
            var picker = new OpenFolderDialog { Title = "Elija una carpeta para compartir con el agente" };
            if (picker.ShowDialog(owner) == true)
            {
                chosen = picker.FolderName;
                ChosenPath.Text = SafeDisplay(chosen);
                Alias.Text = "";
                SetupFeedback.Text = "";
                Alias.Focus();
            }
        }
        catch (Exception) { SetupFeedback.Text = "No se pudo abrir el selector de carpetas."; }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var modes = ImmutableArray.CreateBuilder<CleanMode>(2);
        if (Development.IsChecked == true)
            modes.Add(CleanMode.AiDev);
        if (General.IsChecked == true)
            modes.Add(CleanMode.General);
        if (chosen is not { } folder || modes.Count == 0 || !ContractValidation.IsLabel(Alias.Text))
        {
            SetupFeedback.Text = "Elija una carpeta, al menos un modo y un alias de hasta 48 letras, números, espacios o guiones.";
            return;
        }
        if (draft.Count >= Limits.SharedRoots || draft.Any(r =>
                string.Equals(r.Path, folder, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Alias, Alias.Text, StringComparison.OrdinalIgnoreCase)))
        {
            SetupFeedback.Text = "No se agregó la carpeta: hay un alias o carpeta repetidos, o se alcanzó el límite.";
            return;
        }

        draft.Add(new(folder, Alias.Text, modes.ToImmutable()));
        DraftRoots.Items.Add($"{Alias.Text}: {SafeDisplay(folder)}");
        ClearChoice();
        SetupFeedback.Text = "Carpeta agregada para el próximo emparejamiento.";
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (DraftRoots.SelectedIndex is var index && index >= 0)
        {
            draft.RemoveAt(index);
            DraftRoots.Items.RemoveAt(index);
        }
    }

    private async void Enable_Click(object sender, RoutedEventArgs e)
    {
        SetupFeedback.Text = "";
        if (await service.EnableAsync(draft))
        {
            ClearDraft();
            if (service.IsEnabled)
                Revoke.Focus();
        }
    }

    private void ClearDraft()
    {
        draft.Clear();
        DraftRoots.Items.Clear();
        ClearChoice();
    }

    private void ClearChoice()
    {
        chosen = null;
        ChosenPath.Text = "";
        Alias.Text = "";
        Development.IsChecked = false;
        General.IsChecked = false;
    }

    private void Revoke_Click(object sender, RoutedEventArgs e) => service.Revoke();
    private void Reject_Click(object sender, RoutedEventArgs e) => Decide(false);
    private void Accept_Click(object sender, RoutedEventArgs e) => Decide(true);
    private void Decide(bool accepted)
    {
        if (presented is { } current)
            service.Decide(current, accepted);
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e)
    {
        if (checkingReview || proposal is not { } current)
            return;
        checkingReview = true;
        Render();
        try
        {
            if (await service.OpenReviewAsync(current.Id))
                service.Present(() =>
                {
                    if (service.Review?.Id == current.Id)
                        ReviewItems.Focus();
                });
        }
        finally
        {
            checkingReview = false;
            Render();
        }
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (proposal is { } current)
            service.Discard(current.Id);
    }

    private void HideReview_Click(object sender, RoutedEventArgs e)
    {
        service.CloseReview();
        Inspect.Focus();
    }

    private void Render() => service.Present(RenderSnapshot);

    private void RenderSnapshot()
    {
        Dispatcher.VerifyAccess();
        var phase = service.Phase;
        Setup.IsEnabled = phase == AccessPhase.Off && !disposed && service.PreferencesAvailable;
        Setup.Visibility = Show(phase is AccessPhase.Off or AccessPhase.Binding);
        ActiveScope.Visibility = Show(service.IsEnabled || phase == AccessPhase.Binding);
        var remaining = (int)Math.Ceiling(service.Remaining.TotalSeconds);
        var time = $"{remaining / 60}:{remaining % 60:00}";
        StatusText.Text = phase switch
        {
            AccessPhase.Binding => "Verificando carpetas y protecciones…",
            AccessPhase.Waiting => $"Acceso habilitado: esperando conexión local ({time}).",
            AccessPhase.Decision => $"Acceso habilitado: decisión pendiente ({time}).",
            AccessPhase.Verifying => $"Comprobando la conexión local ({time}).",
            AccessPhase.Connected => $"Agente conectado. Permiso restante: {time}.",
            _ => "Acceso deshabilitado."
        };
        EventText.Text = !service.PreferencesAvailable && !disposed
            ? "Cargue las preferencias en Rutas y reglas de búsqueda antes de compartir."
            : service.LastEvent switch
        {
            AccessEvent.BindingRefused => "No se compartió ninguna carpeta. Verifique la selección, las protecciones y que no haya un análisis activo.",
            AccessEvent.EndpointUnavailable => "No se pudo abrir el acceso local. No se reemplazó ninguna conexión existente.",
            AccessEvent.Denied or AccessEvent.PeerRefused => "Conexión rechazada.",
            AccessEvent.Disconnected => "Agente desconectado. Se retiraron los permisos.",
            AccessEvent.Revoked => "Acceso revocado.",
            AccessEvent.Expired => "El permiso venció.",
            AccessEvent.ProtectionChanged => "Se retiró el acceso: cambió el alcance o no se pudo comprobar.",
            AccessEvent.ProtocolStopped or AccessEvent.RateLimited => "Se cerró la conexión. Abra otra ventana si desea volver a compartir.",
            AccessEvent.ScanStarted => "Análisis del agente en curso.",
            AccessEvent.ScanComplete => "Análisis del agente completado.",
            AccessEvent.ScanPartial => "Análisis parcial. No admite propuestas.",
            AccessEvent.ScanCancelled => "Análisis cancelado. No admite propuestas.",
            AccessEvent.ScanFailed => "No se pudieron obtener resultados del análisis.",
            _ => ""
        };
        var labels = service.ScopeLabels;
        if (!scopeLabels.SequenceEqual(labels))
        {
            scopeLabels = labels;
            SharedRoots.ItemsSource = labels;
        }
        presented = service.Prompt;
        Consent.Visibility = Show(presented is not null);
        PeerPid.Text = presented is { } prompt ? $"PID: {prompt.Peer.Pid}" : "";
        PeerExecutable.Text = presented is { } p ? FormatExecutable(p.Peer.Executable) : "";

        proposal = service.Pending;
        ProposalStatus.Text = proposal is { } pending
            ? $"Propuesta pendiente: {pending.Count} elementos. Puede inspeccionarla o descartarla."
            : service.LastProposalEvent switch
            {
                AccessEvent.ProposalDiscarded => "Propuesta descartada.",
                AccessEvent.ProposalExpired => "La propuesta venció.",
                AccessEvent.ProposalStale => "La propuesta ya no corresponde a un análisis vigente.",
                AccessEvent.ProposalRevoked => "Propuesta retirada al cerrarse el acceso.",
                _ => "No hay una propuesta pendiente."
            };
        Inspect.IsEnabled = proposal is not null && !checkingReview;
        Discard.IsEnabled = proposal is not null;
        var review = service.Review;
        if (!ReferenceEquals(presentedReview, review))
        {
            presentedReview = review;
            ReviewItems.ItemsSource = review?.Items.Select(i =>
                $"{SafeDisplay(i.PrivatePath)} — {i.EstimatedBytes:N0} bytes estimados").ToArray();
        }
        ReviewItems.Visibility = HideReview.Visibility = Show(review is not null);
    }

    private static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    // Unambiguous UTF-16 projection: only ASCII is emitted, with an escape alphabet distinct
    // from ordinary Windows path separators. No normalization or replacement of code units.
    internal static string FormatExecutable(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var unit = value[i];
            if (unit == '~')
                builder.Append("~~");
            else if (unit is < ' ' or > '~' || unit == ' ' &&
                     (i == 0 || i == value.Length - 1 || value[i - 1] == ' ' || value[i + 1] == ' '))
                builder.Append("~u").Append(((ushort)unit).ToString("X4", CultureInfo.InvariantCulture));
            else
                builder.Append(unit);
        }
        return builder.ToString();
    }

    // Display file and executable names strictly as inert text, with direction/control marks visible.
    private static string SafeDisplay(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                builder.Append($"\\u{{{rune.Value:X}}}");
            else
                builder.Append(rune);
        return builder.ToString();
    }
}
