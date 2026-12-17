using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Core;
using DevAICleaner.Windows.ManualSelection;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

internal sealed class ManualFileRow(ManualFileEvidence evidence, Action<ManualFileRow, bool> mark) : ObservableObject
{
    private bool isMarked;
    internal ManualFileEvidence Evidence { get; } = evidence;
    internal FileIdentity Identity => Evidence.Metadata.Identity;
    public string FullPath => Evidence.FullPath;
    public string State => "Solo lectura";
    public bool IsMarked
    {
        get => isMarked;
        set => mark(this, value);
    }

    internal void SetMark(bool marked) => isMarked = marked;
    internal void NotifyMark() => OnPropertyChanged(nameof(IsMarked));
}

internal sealed record ManualFileSelection(bool Available, ImmutableArray<ManualFileRow> Rows, string Status,
    ManualSimulationPreview? Preview = null)
{
    // Keep the same boxed array across status/preview changes so WPF doesn't regenerate the row controls.
    public IReadOnlyList<ManualFileRow> RowsForBinding { get; private init; } = Rows;

    public ImmutableArray<ManualFileRow> Rows
    {
        get => (ImmutableArray<ManualFileRow>)RowsForBinding;
        init => RowsForBinding = value;
    }

    public bool HasPreview => Preview is not null;
}

internal sealed class ManualProjectFileReviewResult(string fullPath, ManualFileGitObservation? evidence)
{
    public string FullPath { get; } = fullPath;
    internal ManualFileGitObservation? Evidence { get; } = evidence;
    public string Status => Evidence is not null
        ? "Observación Git puntual del repositorio local; solo lectura. No autoriza acciones."
        : "No se pudo verificar el archivo. No autoriza acciones.";
}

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
    private ManualProjectFileReviewResult? manualProjectFileReview;
    private long manualFileViewRevision;
    private long manualFileEditRevision;
    private bool manualFileViewAttached;
    private bool manualPickActive;

    public AsyncRelayCommand PickManualFileCommand { get; }
    public AsyncRelayCommand ReviewManualProjectFileCommand { get; }
    public RelayCommand<ManualFileRow> RemoveManualFileCommand { get; }
    public RelayCommand ClearManualFilesCommand { get; }
    public ManualFileSelection ManualFiles => CurrentManualFiles is not null ? manualFiles : NoManualFiles;
    public ManualProjectFileReviewResult? ManualProjectFileReview =>
        CurrentManualFiles is not null ? manualProjectFileReview : null;
    public bool CanEditManualFiles => !manualPickActive && CurrentManualFiles is not null;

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

    private bool CanPickManualFile() => !manualPickActive && ActiveManualSimulation is null && CurrentManualFiles is not null &&
        manualFiles.Rows.Length < ManualFileLimit;

    private bool CanReviewManualProjectFile() => !manualPickActive && ActiveManualSimulation is null &&
        manualScanner is not null && CurrentManualFiles is not null;

    private async Task ReviewManualProjectFileAsync(CancellationToken cancellationToken)
    {
        if (!CanReviewManualProjectFile() || CurrentManualFiles is not { } offer ||
            manualScanner is not { } verifier || pickManualFile is not { } picker)
            return;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(offer.Token, cancellationToken);
        var token = lifetime.Token;
        var catalog = preferences?.Snapshot;
        bool OwnsReview() => !token.IsCancellationRequested && ReferenceEquals(CurrentManualFiles, offer) &&
            ReferenceEquals(preferences?.Snapshot, catalog);
        async Task<bool> VerifyOwnerAsync() => OwnsReview() && await CheckPreferencesAsync(token) && OwnsReview();

        manualPickActive = true;
        try
        {
            if (manualProjectFileReview is not null)
                SetManualProjectFileReview(null);
            NotifyManualFileCommands();
            if (!await VerifyOwnerAsync())
                return;

            string? path;
            try { path = picker(offer.Source.Selection.Path); }
            catch (Exception) { return; }
            if (path is null || !await VerifyOwnerAsync())
                return;

            ManualFileGitObservation? evidence;
            try { evidence = await verifier.ObserveManualFileGitAsync(offer.Result, path, offer.Restrictions, token); }
            catch (Exception) { evidence = null; }
            if (!await VerifyOwnerAsync())
                return;

            if (evidence is { File: var file } && (!ReferenceEquals(file.Observation, offer.Result) ||
                !ReferenceEquals(file.Source, offer.Source.Selection) || file.FullPath != path))
                evidence = null;
            SetManualProjectFileReview(new(path, evidence));
        }
        finally
        {
            manualPickActive = false;
            NotifyManualFileCommands();
        }
    }

    private void SetManualProjectFileReview(ManualProjectFileReviewResult? next)
    {
        // Publish the requested path and outcome together. Invalidating the owner
        // during a notification clears this snapshot; nothing restores it afterward.
        manualProjectFileReview = next;
        OnPropertyChanged(nameof(ManualProjectFileReview));
    }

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
                        Rows = rows.Add(new(evidence, SetManualFileMark)),
                        Status = rows.Length + 1 == ManualFileLimit
                            ? $"Límite de {ManualFileLimit} archivos en la lista. Quite uno para elegir otro."
                            : "Archivo comprobado en solo lectura. No se autorizó ninguna acción."
                    };
            }
            else
                next = manualFiles with { Status = $"No se agregó el archivo: {InspectionText.For(check.Failure ?? SkipReason.ObjectUnavailable)}." };
            // Commit the entire snapshot before notifying WPF. A reentrant observer can
            // retire it, but nothing after the notification can restore these rows.
            if (next.Rows == rows)
                SetManualFiles(next);
            else
                ApplyManualFileEdit(next);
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

    private bool CanEditManualFile(ManualFileRow? row) =>
        CanEditManualFiles && row is not null && manualFiles.Rows.Contains(row);

    private void SetManualFileMark(ManualFileRow row, bool marked)
    {
        if (!CanEditManualFile(row) || row.IsMarked == marked)
            return;
        row.SetMark(marked);
        ApplyManualFileEdit(manualFiles with { Status = "Marcas actualizadas. Simule la selección manual para comprobarlas." });
        row.NotifyMark();
    }

    private void RemoveManualFile(ManualFileRow? row)
    {
        if (row is not null && CanEditManualFile(row))
            ApplyManualFileEdit(manualFiles with { Rows = manualFiles.Rows.Remove(row), Status = "Archivo retirado de la lista." });
    }

    private void ClearManualFiles()
    {
        if (!manualPickActive && !ManualFiles.Rows.IsEmpty)
            ApplyManualFileEdit(manualFiles with { Rows = [], Status = "Lista de selección manual vacía." });
    }

    private void ApplyManualFileEdit(ManualFileSelection next)
    {
        ++manualFileEditRevision;
        foreach (var row in manualFiles.Rows)
            if (!next.Rows.Contains(row))
                row.SetMark(false);
        manualFiles = next with { Preview = null };
        var stopped = DetachManualSimulation();
        NotifyManualFiles();
        if (stopped)
            NotifySimulationSlotChanged();
    }

    private void InvalidateManualFiles()
    {
        if (manualFileObservation is not { } offer)
            return;
        manualFileObservation = null;
        var hadProjectFileReview = manualProjectFileReview is not null;
        manualProjectFileReview = null;
        foreach (var row in manualFiles.Rows)
            row.SetMark(false);
        manualFiles = NoManualFiles;
        var stopped = DetachManualSimulation();
        RetireManualFileGeneration(offer.Lifetime);
        NotifyManualFiles();
        if (hadProjectFileReview)
            OnPropertyChanged(nameof(ManualProjectFileReview));
        if (stopped)
            NotifySimulationSlotChanged();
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
        NotifyManualFiles();
    }

    private void NotifyManualFiles()
    {
        OnPropertyChanged(nameof(ManualFiles));
        NotifyManualFileCommands();
    }

    private void NotifyManualFileCommands()
    {
        OnPropertyChanged(nameof(CanEditManualFiles));
        PickManualFileCommand.NotifyCanExecuteChanged();
        RemoveManualFileCommand.NotifyCanExecuteChanged();
        ClearManualFilesCommand.NotifyCanExecuteChanged();
        SimulateManualFilesCommand.NotifyCanExecuteChanged();
        CancelManualSimulationCommand.NotifyCanExecuteChanged();
        ReviewManualProjectFileCommand.NotifyCanExecuteChanged();
    }
}
