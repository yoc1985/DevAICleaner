using System.Collections.Immutable;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;

namespace DevAICleaner.Desktop.Workflow;

internal sealed record ManualFileRow(string FullPath, FileIdentity Identity)
{
    public string State => "Solo lectura";
}

internal sealed record ManualFileSelection(bool Available, ImmutableArray<ManualFileRow> Rows, string Status);

internal sealed partial class InspectionViewModel
{
    internal const int ManualFileLimit = 32;
    private static readonly ManualFileSelection NoManualFiles = new(false, [], "");
    private sealed record ManualFileObservation(SavedScope Source, ScanResult Result, ScanSettings Restrictions,
        long Generation, long ViewRevision, CancellationTokenSource Lifetime)
    {
        internal CancellationToken Token { get; } = Lifetime.Token;
    }

    private readonly Func<string, string?>? pickManualFile;
    private ManualFileObservation? manualFileObservation;
    private ManualFileSelection manualFiles = NoManualFiles;
    private long manualFileViewRevision;
    private bool manualFileViewAttached;
    private bool manualPickActive;

    public AsyncRelayCommand PickManualFileCommand { get; }
    public RelayCommand<ManualFileRow> RemoveManualFileCommand { get; }
    public RelayCommand ClearManualFilesCommand { get; }
    public ManualFileSelection ManualFiles => CurrentManualFiles is not null ? manualFiles : NoManualFiles;

    internal void SetManualFileViewAttached(bool attached)
    {
        if (disposed || manualFileViewAttached == attached)
            return;
        manualFileViewAttached = attached;
        ++manualFileViewRevision;
        InvalidateManualFiles();
    }

    private bool CanOwnManualFiles(ManualFileObservation offer) =>
        !disposed && manualFileViewAttached && pickManualFile is not null && PreferencesReady && !IsScanning &&
        !cancelRequested && !offer.Token.IsCancellationRequested && offer.Generation == generation &&
        offer.ViewRevision == manualFileViewRevision && ReferenceEquals(savedScope, offer.Source) &&
        !offer.Source.ManualSelectionRetired && ReferenceEquals(sessionSettings, offer.Restrictions);

    private ManualFileObservation? CurrentManualFiles =>
        manualFileObservation is { } offer && CanOwnManualFiles(offer) ? offer : null;

    private bool CanPickManualFile() => !manualPickActive && CurrentManualFiles is not null &&
        manualFiles.Rows.Length < ManualFileLimit;

    private async Task PickManualFileAsync()
    {
        if (!CanPickManualFile() || CurrentManualFiles is not { } offer || manualScanner is null || pickManualFile is null)
            return;
        bool OwnsPick() => ReferenceEquals(CurrentManualFiles, offer);

        manualPickActive = true;
        try
        {
            SetManualFiles(manualFiles with { Status = "Preparando el selector de archivos…" });
            if (!OwnsPick() || !await CheckPreferencesAsync(offer.Token) || !OwnsPick())
                return;

            var path = pickManualFile(offer.Source.Selection.Path);
            if (!OwnsPick() || !await CheckPreferencesAsync(offer.Token) || !OwnsPick())
                return;
            if (path is null)
            {
                SetManualFiles(manualFiles with { Status = "Selección cancelada. La lista no cambió." });
                return;
            }

            SetManualFiles(manualFiles with { Status = "Verificando el archivo en solo lectura…" });
            if (!OwnsPick())
                return;
            // The dialog is not a guard. Do not repair, canonicalize or change its returned path.
            var check = await manualScanner.CheckManualFileAsync(offer.Result, path, offer.Restrictions, offer.Token);
            if (!OwnsPick() || !await CheckPreferencesAsync(offer.Token) || !OwnsPick())
                return;

            var rows = manualFiles.Rows;
            ManualFileSelection next;
            if (check.Evidence is { } evidence && ReferenceEquals(evidence.Observation, offer.Result) &&
                ReferenceEquals(evidence.Source, offer.Source.Selection) && evidence.FullPath == path)
            {
                next = rows.Any(row => row.Identity == evidence.Metadata.Identity)
                    ? manualFiles with { Status = "El archivo ya está en la selección manual." }
                    : manualFiles with
                    {
                        Rows = rows.Add(new(evidence.FullPath, evidence.Metadata.Identity)),
                        Status = rows.Length + 1 == ManualFileLimit
                            ? $"Límite de {ManualFileLimit} archivos en la lista. Quite uno para elegir otro."
                            : "Archivo comprobado en solo lectura. No se autorizó ninguna acción."
                    };
            }
            else
                next = manualFiles with { Status = $"No se agregó el archivo: {InspectionText.For(check.Failure ?? SkipReason.ObjectUnavailable)}." };
            // Commit the entire snapshot before notifying WPF. A reentrant observer can
            // retire it, but nothing after the notification can restore these rows.
            SetManualFiles(next);
        }
        catch (Exception)
        {
            if (OwnsPick())
                SetManualFiles(manualFiles with { Status = "No se pudo completar la selección. La lista no cambió." });
        }
        finally
        {
            manualPickActive = false;
            NotifyManualFileCommands();
        }
    }

    private bool CanRemoveManualFile(ManualFileRow? row) => !manualPickActive && row is not null &&
        ManualFiles.Rows.Any(current => ReferenceEquals(current, row));

    private void RemoveManualFile(ManualFileRow? row)
    {
        if (CanRemoveManualFile(row))
            SetManualFiles(manualFiles with { Rows = manualFiles.Rows.Remove(row!), Status = "Archivo retirado de la lista." });
    }

    private void ClearManualFiles()
    {
        if (!manualPickActive && !ManualFiles.Rows.IsEmpty)
            SetManualFiles(manualFiles with { Rows = [], Status = "Lista de selección manual vacía." });
    }

    private void InvalidateManualFiles()
    {
        if (manualFileObservation is not { } offer)
            return;
        manualFileObservation = null;
        manualFiles = NoManualFiles;
        RetireManualFileGeneration(offer.Lifetime);
        OnPropertyChanged(nameof(ManualFiles));
        NotifyManualFileCommands();
    }

    private static void RetireManualFileGeneration(CancellationTokenSource? lifetime)
    {
        if (lifetime is null)
            return;
        using (lifetime)
            lifetime.Cancel();
    }

    private void SetManualFiles(ManualFileSelection next)
    {
        manualFiles = next;
        OnPropertyChanged(nameof(ManualFiles));
        NotifyManualFileCommands();
    }

    private void NotifyManualFileCommands()
    {
        PickManualFileCommand.NotifyCanExecuteChanged();
        RemoveManualFileCommand.NotifyCanExecuteChanged();
        ClearManualFilesCommand.NotifyCanExecuteChanged();
    }
}
