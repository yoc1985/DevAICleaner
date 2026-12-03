using System.Collections.ObjectModel;
using System.IO;
using System.Security;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Desktop.RuleEditor;

public enum RuleEditorChange { Checking, Refreshed, Saved, Failed }

/// <summary>Preferences lifecycle only; no draft or permission is published.</summary>
public sealed class RuleEditorPreferencesEventArgs(
    RuleEditorChange kind, CatalogStatus? status, CatalogSnapshot? previous, CatalogSnapshot? snapshot) : EventArgs
{
    public RuleEditorChange Kind { get; } = kind;
    public CatalogStatus? Status { get; } = status;
    public CatalogSnapshot? Previous { get; } = previous;
    public CatalogSnapshot? Snapshot { get; } = snapshot;
}

internal sealed class RuleEditorModel(Func<DetectionCatalogStore> createStore) : RuleEditorBinding
{
    private readonly ObservableCollection<RuleDraft> rows = [];
    private bool requiresReload;
    private string preferenceError = "";
    private string editError = "";

    public ReadOnlyObservableCollection<RuleDraft> Rows => field ??= new(rows);
    public CatalogSnapshot? LastValidSnapshot { get; private set; }
    public CatalogSnapshot? AvailableSnapshot { get; private set; }
    public event EventHandler<RuleEditorPreferencesEventArgs>? PreferencesChanged;

    public RuleDraft? Selected
    {
        get;
        set
        {
            if (value is not null && !rows.Contains(value))
                return;
            if (Set(ref field, value))
            {
                ClearFeedback();
                NotifyActions();
            }
        }
    }

    public bool IsBusy { get; private set; }
    public bool CanRefresh => !IsBusy;
    public bool CanEdit => !IsBusy && LastValidSnapshot is not null;
    public bool CanEditSelected => CanEdit && Selected is not null;
    public bool CanAdd => CanEdit && rows.Count < DetectionCatalog.MaxRules;
    public bool CanDuplicate => CanAdd && Selected is not null;
    public bool CanSave => CanEdit && !requiresReload;
    public string Error => string.IsNullOrEmpty(editError) ? preferenceError : editError;
    public string StatusText { get; private set => Set(ref field, value); } = "Cargue las preferencias para editar las reglas.";
    public string PreviewText { get; private set => Set(ref field, value); } = "";

    public Choice<CleanMode>[] Modes { get; } = [new(CleanMode.AiDev, "IA y desarrollo"), new(CleanMode.General, "General")];
    public Choice<RuleMatchKind>[] MatchKinds { get; } = [.. Enum.GetValues<RuleMatchKind>()
        .Select(kind => new Choice<RuleMatchKind>(kind, RuleDraft.KindName(kind)))];

    public Task RefreshAsync() => CanRefresh ? RunAsync(save: null) : Task.CompletedTask;

    public Task SaveAsync()
    {
        if (!CanSave || LastValidSnapshot is not { } opened)
            return Task.CompletedTask;
        ClearFeedback();
        var rules = new DetectionRule[rows.Count];
        for (var index = 0; index < rules.Length; index++)
        {
            var row = rows[index];
            if (BuildRule(opened.Catalog, row) is not { } rule)
                return Task.CompletedTask;
            rules[index] = rule;
        }

        var oldRules = opened.Catalog.Rules;
        if (rules.Length == oldRules.Length && rules.Zip(oldRules).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.Definition == pair.Second.Definition
            && pair.First.Enabled == pair.Second.Enabled && pair.First.Scope == pair.Second.Scope
            && pair.First.IsFactory == pair.Second.IsFactory))
        {
            if (AvailableSnapshot is not null)
                StatusText = "No se guardó porque no había cambios.";
            return Task.CompletedTask;
        }
        return RunAsync(opened.Catalog.WithRules(rules));
    }

    public void Add()
    {
        if (CanAdd)
            AddRow(new());
    }

    public void Duplicate()
    {
        if (CanDuplicate && Selected is { } selected)
            AddRow(selected.Duplicate());
    }

    public void Remove()
    {
        if (!CanEditSelected || Selected is not { } selected)
            return;
        var index = rows.IndexOf(selected);
        selected.Changed -= ClearFeedback;
        rows.RemoveAt(index);
        Selected = rows.ElementAtOrDefault(Math.Min(index, rows.Count - 1));
        NotifyActions();
    }

    public void RestoreFactory()
    {
        if (CanEdit && LastValidSnapshot is { } opened)
            ReplaceRows(opened.Catalog.RestoreFactory(), 0);
    }

    public RulePreview? Preview(RuleSample sample)
    {
        ClearFeedback();
        if (!CanEditSelected || Selected is not { } row || LastValidSnapshot is not { } opened
            || BuildRule(opened.Catalog, row) is not { } rule)
            return null;
        var result = opened.Catalog.WithRules([rule]).Preview(rule.Id, sample);
        PreviewText = result switch
        {
            RulePreview.Match => "La muestra coincide. Esto no autoriza el borrado.",
            RulePreview.NoMatch => "La muestra no coincide con la regla habilitada y sus condiciones.",
            RulePreview.Protected => "La muestra está dentro de una ruta protegida por las preferencias.",
            _ => "Muestra no válida: revise la raíz y la ruta local de la muestra."
        };
        return result;
    }

    public void ClearPreview() => PreviewText = "";

    public void ShowEditError(string message)
    {
        ClearPreview();
        editError = message;
        Notify(nameof(Error));
    }

    private DetectionRule? BuildRule(DetectionCatalog catalog, RuleDraft row)
    {
        DetectionRule rule;
        try { rule = row.Build(); }
        catch (ArgumentException ex)
        {
            RowError(row, row.FieldError(ex.ParamName));
            return null;
        }

        // C6 also checks that enabled directory roots do not target the personal protection floor.
        try { catalog.WithRules([rule]); }
        catch (ArgumentException)
        {
            RowError(row, "La ruta está protegida. Cambie la ruta o deshabilite la regla.");
            return null;
        }
        return rule;
    }

    private void RowError(RuleDraft row, string message)
    {
        Selected = row;
        ShowEditError($"Regla {rows.IndexOf(row) + 1}: {message}");
    }

    private async Task RunAsync(DetectionCatalog? save)
    {
        var previous = LastValidSnapshot;
        var index = save is null ? 0 : rows.IndexOf(Selected!);
        IsBusy = true;
        AvailableSnapshot = null;
        preferenceError = "";
        ClearFeedback();
        StatusText = save is null ? "Cargando preferencias…" : "Guardando preferencias…";
        NotifyActions();
        try
        {
            Publish(RuleEditorChange.Checking, null, previous, null);
            // Both bootstrap and the native store run away from the dispatcher. Continuations
            // return to the view's caller context; no WPF state is used by the worker.
            var result = await Task.Run(() => AccessStore(previous, save));
            if (result.Status != CatalogStatus.Ready || result.Snapshot is not { } snapshot)
            {
                requiresReload |= result.Status == CatalogStatus.Conflict;
                preferenceError = PreferenceError(result.Status, saving: save is not null);
                StatusText = previous is null ? "Preferencias no cargadas."
                    : "Se conserva la última configuración válida y el borrador; las preferencias no están disponibles.";
                Notify(nameof(Error));
                Publish(RuleEditorChange.Failed, result.Status, previous, null);
                return;
            }

            LastValidSnapshot = snapshot;
            requiresReload = false;
            ReplaceRows(snapshot.Catalog, Math.Max(0, index));
            StatusText = save is null ? "Preferencias cargadas." : "Preferencias guardadas. No se inició ninguna búsqueda.";
            Publish(save is null ? RuleEditorChange.Refreshed : RuleEditorChange.Saved, CatalogStatus.Ready, previous, snapshot);
            AvailableSnapshot = snapshot;
        }
        finally
        {
            IsBusy = false;
            NotifyActions();
        }
    }

    private (CatalogStatus Status, CatalogSnapshot? Snapshot) AccessStore(CatalogSnapshot? previous, DetectionCatalog? save)
    {
        DetectionCatalogStore store;
        try { store = createStore(); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or SecurityException or NotSupportedException)
        {
            return (CatalogStatus.Unavailable, null);
        }
        var result = save is null ? store.Open(previous) : store.Save(previous!, save);
        return (result.Status, result.Snapshot);
    }

    private void Publish(RuleEditorChange kind, CatalogStatus? status, CatalogSnapshot? previous, CatalogSnapshot? snapshot) =>
        PreferencesChanged?.Invoke(this, new(kind, status, previous, snapshot));

    private static string PreferenceError(CatalogStatus status, bool saving)
    {
        var action = saving ? "No se guardaron las preferencias." : "No se cargaron las preferencias.";
        var reason = status switch
        {
            CatalogStatus.Conflict => "La configuración cambió o ya no conserva las protecciones anteriores. "
                + "Para continuar, cargue las preferencias y descarte el borrador.",
            CatalogStatus.InvalidData => "La configuración contiene datos no válidos.",
            CatalogStatus.UnsupportedVersion => "La versión de la configuración no es compatible.",
            CatalogStatus.InvalidEdit => "El borrador no cumple los límites de la configuración.",
            _ => "La ubicación de preferencias no está disponible o está en uso."
        };
        return $"{action} {reason}";
    }

    private void AddRow(RuleDraft row)
    {
        row.Changed += ClearFeedback;
        rows.Add(row);
        Selected = row;
        NotifyActions();
    }

    private void ReplaceRows(DetectionCatalog catalog, int index)
    {
        foreach (var row in rows)
            row.Changed -= ClearFeedback;
        Selected = null;
        rows.Clear();
        foreach (var rule in catalog.Rules)
        {
            var row = new RuleDraft(rule);
            row.Changed += ClearFeedback;
            rows.Add(row);
        }
        Selected = rows.ElementAtOrDefault(Math.Min(index, rows.Count - 1));
        ClearFeedback();
        NotifyActions();
    }

    private void ClearFeedback()
    {
        ClearPreview();
        editError = "";
        Notify(nameof(Error));
    }

    private void NotifyActions()
    {
        Notify(nameof(IsBusy));
        Notify(nameof(CanRefresh));
        Notify(nameof(CanEdit));
        Notify(nameof(CanEditSelected));
        Notify(nameof(CanAdd));
        Notify(nameof(CanDuplicate));
        Notify(nameof(CanSave));
    }

    internal sealed record Choice<T>(T Value, string Label);
}
