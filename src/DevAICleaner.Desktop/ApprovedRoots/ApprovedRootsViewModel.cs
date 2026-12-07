using System.Collections.Immutable;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.ApprovedRoots;

namespace DevAICleaner.Desktop.ApprovedRoots;

// Dispatcher owned. None of the IO delegates can publish a row or change the manual scope.
internal sealed class ApprovedRootsViewModel : ObservableObject, IDisposable
{
    private readonly Func<ApprovedRootRegistry> registry;
    private readonly InspectionViewModel inspection;
    private readonly Func<string?> pick;
    private readonly Func<bool> ownsView;
    private readonly Action showInspection;
    private ApprovedRootSnapshot? lastReadable;
    private ApprovedRootSnapshot? shown;
    private ApprovedRootRow? selected;
    private string? pendingPath;
    private string statusText = "Actualice para verificar las carpetas aprobadas.";
    private CancellationTokenSource? active;
    private bool closed;
    private bool picking;
    private long ownerRevision;
    private long selectionRevision;

    internal ApprovedRootsViewModel(Func<ApprovedRootRegistry> registry, InspectionViewModel inspection,
        Func<string?> pick, Func<bool> ownsView, Action showInspection)
    {
        (this.registry, this.inspection, this.pick, this.ownsView, this.showInspection) =
            (registry, inspection, pick, ownsView, showInspection);
        RefreshCommand = new(() => RunAsync(RefreshAsync), CanStart);
        PickCommand = new(Pick, CanPick);
        ApproveCommand = new(ApproveAsync, CanApprove);
        RevokeCommand = new(RevokeAsync, CanRevoke);
        UseCommand = new(UseAsync, CanUse);
        inspection.PropertyChanged += OnInspectionChanged;
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand PickCommand { get; }
    public AsyncRelayCommand ApproveCommand { get; }
    public AsyncRelayCommand RevokeCommand { get; }
    public AsyncRelayCommand UseCommand { get; }
    public ImmutableArray<ApprovedRootRow> Rows => shown?.Rows ?? [];
    public string? GeneralTemp => shown?.GeneralTemp;
    public string TempText => GeneralTemp is { } path ? $"Temporal verificado (solo General): {path}"
        : "Temporal de General: no se pudo verificar, o aún no se ha consultado.";
    public string? PendingPath
    {
        get => pendingPath;
        private set
        {
            if (SetProperty(ref pendingPath, value))
            {
                OnPropertyChanged(nameof(PendingText));
                ApproveCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string PendingText => PendingPath is { } path ? $"Sin aprobar: {path}" : "Ninguna carpeta pendiente de aprobación.";

    public string StatusText
    {
        get => statusText;
        private set => SetProperty(ref statusText, value);
    }

    public ApprovedRootRow? SelectedRow
    {
        get => selected;
        set
        {
            var next = !closed && ownsView() && value is not null && Rows.Contains(value) ? value : null;
            if (ReferenceEquals(selected, next))
                return;
            selected = next;
            ++selectionRevision;
            OnPropertyChanged();
            RevokeCommand.NotifyCanExecuteChanged();
            UseCommand.NotifyCanExecuteChanged();
        }
    }

    private bool Available() => !closed && ownsView();
    private bool CanStart() => Available() && active is null && !picking;
    private bool CanPick() => CanStart() && shown is not null;
    private bool CanApprove() => CanPick() && PendingPath is not null;
    private bool CanRevoke() => CanStart() && shown is not null && SelectedRow is not null;
    private bool CanUse() => CanRevoke() && SelectedRow?.IsVerified == true && inspection.CanStageSavedRoot;

    private void Pick()
    {
        if (!CanPick())
            return;
        var oldOwner = ownerRevision;
        picking = true;
        try
        {
            PendingPath = null;
            NotifyCommands();
            if (!Available() || oldOwner != ownerRevision)
                return;
            var path = pick();
            if (!Available() || oldOwner != ownerRevision)
                return;
            if (path is not null && GeneralTemp is { } temp &&
                (path.Equals(temp, StringComparison.OrdinalIgnoreCase) || path.StartsWith(temp + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                StatusText = "El temporal verificado se elige desde Limpieza general; no se puede aprobar aquí.";
                return;
            }
            PendingPath = path is { Length: > 0 and <= 1024 } ? path : null;
            StatusText = path is null ? "Selección cancelada. No se guardó ninguna aprobación."
                : PendingPath is null ? "La ruta supera el límite admitido."
                : "La carpeta aún no está aprobada. Pulse Aprobar carpeta para guardarla.";
        }
        catch (Exception)
        {
            if (Available() && oldOwner == ownerRevision)
                StatusText = "No se pudo seleccionar la carpeta. No se guardó ninguna aprobación.";
        }
        finally
        {
            picking = false;
            if (Available())
                NotifyCommands();
        }
    }

    private Task ApproveAsync() => CanApprove() && shown is { } expected && PendingPath is { } path
        ? RunAsync(async token =>
        {
            if (!OwnsRun(token) || !ReferenceEquals(expected, shown) || PendingPath != path)
                return;
            var session = inspection.SessionSettings;
            StatusText = "Verificando y guardando la carpeta…";
            var result = await Task.Run(() => registry().Approve(expected, path, session, token), token);
            if (!OwnsRun(token))
                return;
            if (result.Status == ApprovedRootStatus.Ready)
            {
                PendingPath = null;
                Present(result, "Carpeta aprobada. No se inició ningún análisis.");
            }
            else
                await ReportEditFailureAsync(result, token);
        }) : Task.CompletedTask;

    private Task RevokeAsync() => CanRevoke() && shown is { } expected && SelectedRow is { } row
        ? RunAsync(async token =>
        {
            var session = inspection.SessionSettings;
            StatusText = "Quitando la aprobación…";
            var result = await Task.Run(() => registry().Revoke(expected, row, session, token), token);
            if (result.Status == ApprovedRootStatus.Ready)
            {
                // Commit may already have won immediately before tab departure. Retire only
                // the affected inspection source even when the presentation no longer owns it.
                inspection.RevokeSavedRoot(row);
                if (OwnsRun(token))
                    Present(result, "Aprobación retirada. No se modificó la carpeta.");
            }
            else if (OwnsRun(token))
                await ReportEditFailureAsync(result, token);
        }, beforeNotify: () => inspection.RetireManualSelectionForRevocation(row)) : Task.CompletedTask;

    private Task UseAsync() => CanUse() && shown is { } expected && SelectedRow is { } row
        ? UseAsync(expected, row) : Task.CompletedTask;

    private Task UseAsync(ApprovedRootSnapshot expected, ApprovedRootRow row)
    {
        var revision = inspection.ScopeRevision;
        var selection = selectionRevision;
        return RunAsync(async token =>
        {
            bool OwnsRow() => OwnsRun(token) && selection == selectionRevision
                && ReferenceEquals(shown, expected) && ReferenceEquals(SelectedRow, row);
            if (!OwnsRow() || !await inspection.CheckSavedRootPreferencesAsync(token) ||
                !OwnsRow() || revision != inspection.ScopeRevision)
                return;
            var session = inspection.SessionSettings;
            var pair = await ReadAsync(() =>
            {
                var store = registry();
                return (Store: store, Selection: store.Use(expected, row, session, token));
            }, token);
            if (!OwnsRow() || revision != inspection.ScopeRevision)
                return;
            if (pair.Selection is null)
            {
                await RefreshAsync(token);
                if (OwnsRun(token))
                    StatusText = "No se preparó la carpeta. La ruta o la lista cambió; compruebe el estado actual.";
                return;
            }
            if (inspection.StageSavedRoot(pair.Store, pair.Selection, revision, OwnsRow))
                showInspection();
        });
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        var previous = lastReadable;
        var staged = inspection.SavedSelection;
        var session = inspection.SessionSettings;
        StatusText = "Verificando las carpetas guardadas…";
        ApprovedRootResult result;
        try { result = await ReadAsync(() => registry().Open(session, previous, token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception) { result = new(ApprovedRootStatus.Unavailable); }
        if (!OwnsRun(token))
            return;
        inspection.ApplySavedRootRefresh(staged, result.Snapshot);
        if (OwnsRun(token))
            Present(result, result.Snapshot?.Rows.IsEmpty == true ? "No hay carpetas aprobadas." : "Lista verificada.");
    }

    private async Task ReportEditFailureAsync(ApprovedRootResult result, CancellationToken token)
    {
        if (result.Status is ApprovedRootStatus.Conflict or ApprovedRootStatus.Unavailable
            or ApprovedRootStatus.InvalidData or ApprovedRootStatus.UnsupportedVersion)
            await RefreshAsync(token);
        if (OwnsRun(token))
            StatusText = FailureText(result.Status);
    }

    private void Present(ApprovedRootResult result, string success)
    {
        shown = result.Snapshot;
        if (shown is not null)
            lastReadable = shown;
        SelectedRow = null;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(TempText));
        StatusText = shown is null ? FailureText(result.Status) : success;
    }

    private static string FailureText(ApprovedRootStatus status) => status switch
    {
        ApprovedRootStatus.Conflict => "El registro cambió. Actualice la lista antes de continuar.",
        ApprovedRootStatus.InvalidData => "Registro no válido. No se usarán sus aprobaciones.",
        ApprovedRootStatus.UnsupportedVersion => "Versión de registro no compatible. No se usarán sus aprobaciones.",
        ApprovedRootStatus.Refused => "No se admitió la carpeta con las protecciones actuales, o ya está registrada.",
        ApprovedRootStatus.Limit => "Se alcanzó el límite de carpetas aprobadas.",
        _ => "No se pudo verificar el registro. No se usarán aprobaciones no verificadas."
    };

    private async Task RunAsync(Func<CancellationToken, Task> work, Action? beforeNotify = null)
    {
        if (!CanStart())
            return;
        using var lifetime = new CancellationTokenSource();
        active = lifetime;
        try
        {
            beforeNotify?.Invoke();
            NotifyCommands();
            if (OwnsRun(lifetime.Token))
                await work(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (OwnsRun(lifetime.Token))
            {
                await RefreshAsync(lifetime.Token);
                if (OwnsRun(lifetime.Token))
                    StatusText = "No se pudo completar el comando. Compruebe el estado actual de la lista.";
            }
        }
        finally
        {
            active = null;
            if (Available())
                NotifyCommands();
        }
    }

    private bool OwnsRun(CancellationToken token) => Available() && !token.IsCancellationRequested && active?.Token == token;
    private static Task<T> ReadAsync<T>(Func<T> read, CancellationToken token) =>
        Task.Run(read, token).WaitAsync(TimeSpan.FromSeconds(6), token);

    private void OnInspectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(InspectionViewModel.ProtectedPaths))
        {
            active?.Cancel();
            shown = null;
            SelectedRow = null;
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(TempText));
            StatusText = "Cambió la protección de esta sesión. Actualice para verificar las carpetas.";
        }
        else if (args.PropertyName is not (nameof(InspectionViewModel.EffectiveScope) or nameof(InspectionViewModel.IsScanning)))
            return;
        NotifyCommands();
    }

    internal void RetireView()
    {
        ++ownerRevision;
        active?.Cancel();
        PendingPath = null;
        SelectedRow = null;
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        PickCommand.NotifyCanExecuteChanged();
        ApproveCommand.NotifyCanExecuteChanged();
        RevokeCommand.NotifyCanExecuteChanged();
        UseCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (closed)
            return;
        closed = true;
        inspection.PropertyChanged -= OnInspectionChanged;
        RetireView();
    }
}
