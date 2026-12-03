using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Windows.RuleEditing;

namespace DevAICleaner.Desktop.Workflow;

// Dispatcher-owned. A background read can confirm an admitted revision, never publish one.
internal sealed class InspectionPreferences(Func<DetectionCatalogStore> createStore)
{
    private long epoch;
    private bool closed;
    internal CatalogSnapshot? Snapshot { get; private set; }
    internal event Action? Changed;

    internal void Update(RuleEditorPreferencesEventArgs args)
    {
        if (closed)
            return;
        ++epoch;
        Snapshot = args.Kind is RuleEditorChange.Refreshed or RuleEditorChange.Saved &&
            args.Status == CatalogStatus.Ready ? args.Snapshot : null;
        Changed?.Invoke();
    }

    internal async Task<bool> CheckAsync(CancellationToken token)
    {
        if (closed || token.IsCancellationRequested || Snapshot is not { } expected)
            return false;
        var started = epoch;
        CatalogSnapshot? observed;
        try
        {
            observed = (await Task.Run(() => createStore().Open(expected), token)
                .WaitAsync(TimeSpan.FromSeconds(5), token)).Snapshot;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception) { observed = null; }
        if (closed || started != epoch || token.IsCancellationRequested)
            return false;
        if (expected.IsSameRevision(observed))
            return true;
        ++epoch;
        Snapshot = null;
        Changed?.Invoke();
        return false;
    }

    internal ScanSettings AgentSettings(ScanSettings session)
    {
        var legacy = Snapshot?.Catalog.LegacyRestrictions ?? throw new InvalidOperationException();
        return ScanSettings.Parse(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            disabledRuleIds = legacy.DisabledRuleIds,
            protectedPaths = legacy.ProtectedPaths.Union(session.ProtectedPaths, StringComparer.OrdinalIgnoreCase)
        }));
    }

    internal void Close()
    {
        closed = true;
        ++epoch;
        Snapshot = null;
    }
}
