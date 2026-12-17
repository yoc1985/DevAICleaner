using System.Collections.Immutable;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Workflow;

// The local owner retires this lifetime on any change of selection, scope, scan or preferences.
internal sealed record ProjectFolderReviewSelection(ManualScanPlan Plan, DotnetCleanupFolderEvidence Finding,
    CancellationToken Lifetime, CatalogSnapshot? Preferences = null, ProjectFolderSnapshot? Comparison = null);

internal sealed record ProjectFolderConfirmation(string FullPath, string ActionText, string WholeFolderText, string GitNotice,
    CleanupAction Action);

// Compared state only. It retains no handles and cannot replace a final checked native handoff.
internal sealed record ValidatedProjectFolderRequest(CleanupAction Action, ManualScanPlan Plan, ProjectFolderSnapshot Snapshot,
    long Started);

internal sealed class InspectionProjectFolderCleanup
{
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private readonly object gate = new();
    private readonly Func<ManualScanPlan, DotnetCleanupFolderEvidence, CancellationToken, Task<ProjectFolderSnapshot?>> observe;
    private readonly WindowsScanner? scanner;
    private readonly Func<ProjectFolderRecycleTarget, Func<bool>, CancellationToken, Task<RecycleResult>>? testRecycleTransport;
    private readonly TimeProvider clock;
    private Offer? pending;
    private bool busy;
    private long revision;

    private sealed record Offer(ProjectFolderReviewSelection Selection, CleanupAction Action,
        ProjectFolderConfirmation Presentation, ProjectFolderSnapshot Snapshot, CancellationToken RequestToken, long Started);

    internal InspectionProjectFolderCleanup(WindowsScanner scanner,
        Func<ProjectFolderRecycleTarget, Func<bool>, CancellationToken, Task<RecycleResult>>? testRecycleTransport = null)
        : this(scanner.ObserveProjectFolderAsync, TimeProvider.System) =>
        (this.scanner, this.testRecycleTransport) = (scanner, testRecycleTransport);

    internal InspectionProjectFolderCleanup(
        Func<ManualScanPlan, DotnetCleanupFolderEvidence, CancellationToken, Task<ProjectFolderSnapshot?>> observe,
        TimeProvider clock) => (this.observe, this.clock) = (observe, clock);

    // The existing Desktop folder composition supplies the scanner that owns
    // the plan. A read-only observation delegate cannot provide this authority.
    internal bool CanRecycle => scanner is not null;

    internal Task<ProjectFolderRecycleReview?> PrepareRecycleAsync(ManualScanPlan plan,
        ImmutableArray<DotnetCleanupFolderEvidence> marked, CancellationToken token) =>
        scanner?.PrepareProjectFolderRecycleAsync(plan, marked, token) ?? Task.FromResult<ProjectFolderRecycleReview?>(null);

    internal Task<ProjectFolderRecycleResult?[]> RecyclePairAsync(ManualScanPlan plan,
        ImmutableArray<DotnetCleanupFolderEvidence> marked, CancellationToken token,
        Func<ProjectFolderConfirmation, Task<bool>> present, Func<Task<bool>> stillCurrent) =>
        scanner!.RecycleProjectFolderPairAsync(plan, marked, token, (bin, obj) =>
            present(new(bin.FullPath + "\n" + obj.FullPath, "Mover ambas carpetas a la Papelera (sin eliminación definitiva).",
                bin.WholeFolderText + " Si un traslado falla, se detendrá la solicitud sin revertir los anteriores.",
                bin.GitNotice, CleanupAction.Recycle)), stillCurrent, testRecycleTransport);

    // The scanner retains and consumes its own action-specific offer. The live owner
    // presents exactly that offer; a Desktop permanent review cannot authorize it.
    internal Task<ProjectFolderRecycleResult> ConfirmRecycleAsync(ProjectFolderRecycleReview review, string path,
        Func<ProjectFolderConfirmation, bool> present)
    {
        if (scanner is null || review.FullPath != path)
            return Task.FromResult(new ProjectFolderRecycleResult(ProjectFolderRecycleStatus.NotHandedOff));
        return testRecycleTransport is null ? scanner.RecycleProjectFolderAsync(review, Confirm)
            : scanner.RecycleProjectFolderAsync(review, Confirm, testRecycleTransport);

        bool Confirm(ProjectFolderRecycleReview current) => ReferenceEquals(current, review) && current.FullPath == path &&
            present(new(current.FullPath, current.ActionText, current.WholeFolderText, current.GitNotice, CleanupAction.Recycle));
    }

    internal async Task<ProjectFolderConfirmation?> PrepareAsync(ProjectFolderReviewSelection selection, CleanupAction action,
        CancellationToken token = default) =>
        (await ReadOfferAsync(selection, action, keepOffer: true, token))?.Presentation;

    // Eligibility of the entire marked set is checked before any root can be confirmed.
    // This state is comparison evidence only; it cannot be confirmed or used for handoff.
    internal async Task<ProjectFolderSnapshot?> CompareAsync(ProjectFolderReviewSelection selection, CleanupAction action) =>
        (await ReadOfferAsync(selection, action, keepOffer: false, default))?.Snapshot;

    private async Task<Offer?> ReadOfferAsync(ProjectFolderReviewSelection selection, CleanupAction action, bool keepOffer,
        CancellationToken token)
    {
        long captured;
        lock (gate)
        {
            if (busy)
                return null;
            pending = null;
            if (action is not (CleanupAction.Recycle or CleanupAction.PermanentDelete) || !selection.Lifetime.CanBeCanceled)
                return null;
            busy = true;
            captured = revision;
        }

        try
        {
            var started = clock.GetTimestamp();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(selection.Lifetime, token);
            if (!IsCurrent(captured, started, linked.Token))
                return null;
            var snapshot = await observe(selection.Plan, selection.Finding, linked.Token);
            lock (gate)
            {
                if (snapshot is null || !selection.Finding.Matches(snapshot.Tree) ||
                    selection.Preferences is { } expected && !expected.IsSameRevision(snapshot.Catalog) ||
                    selection.Comparison is { } comparison && !comparison.Matches(snapshot) ||
                    !IsCurrent(captured, started, linked.Token))
                    return null;
                var presentation = new ProjectFolderConfirmation(snapshot.Tree.FullPath,
                    action == CleanupAction.Recycle ? "Mover a la Papelera" : "Eliminar permanentemente",
                    action == CleanupAction.Recycle ? "Se moverá la carpeta completa, incluidos todos sus archivos y subcarpetas."
                        : "Se eliminará la carpeta completa, incluidos todos sus archivos y subcarpetas. No se puede deshacer.",
                    "Se comprueban el índice y HEAD del repositorio local identificado. No se puede descartar que un " +
                    "repositorio externo sin indicios locales incluya archivos de esta carpeta.", action);
                var offer = new Offer(selection, action, presentation, snapshot, token, started);
                if (keepOffer)
                    pending = offer;
                return offer;
            }
        }
        finally { Release(); }
    }

    internal async Task<ValidatedProjectFolderRequest?> ConfirmAsync(ProjectFolderConfirmation? review,
        ProjectFolderReviewSelection selection, CleanupAction action, Func<ProjectFolderConfirmation, bool> present,
        CancellationToken token = default)
    {
        Offer offer;
        long captured;
        lock (gate)
        {
            if (busy || pending is not { } found)
                return null;
            pending = null;
            if (!ReferenceEquals(review, found.Presentation) || !ReferenceEquals(selection, found.Selection) || action != found.Action)
                return null;
            busy = true;
            (offer, captured) = (found, revision);
        }

        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(offer.RequestToken, token);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(selection.Lifetime, request.Token);
            if (!IsCurrent(captured, offer.Started, linked.Token))
                return null;
            bool confirmed;
            try { confirmed = present(offer.Presentation); }
            catch (Exception) { return null; } // Presentation failure is not consent.
            if (!confirmed || !IsCurrent(captured, offer.Started, linked.Token))
                return null;

            var fresh = await observe(offer.Selection.Plan, offer.Selection.Finding, linked.Token);
            lock (gate)
                return fresh is not null && offer.Snapshot.Matches(fresh) && IsCurrent(captured, offer.Started, linked.Token)
                    ? new(offer.Action, offer.Selection.Plan, fresh, offer.Started) : null;
        }
        finally { Release(); }
    }

    internal bool IsUnexpired(ValidatedProjectFolderRequest request) =>
        clock.GetElapsedTime(request.Started) < ReviewLifetime;

    internal void Revoke()
    {
        lock (gate)
        {
            ++revision;
            pending = null;
        }
    }

    private bool IsCurrent(long captured, long started, CancellationToken token)
    {
        lock (gate)
            return revision == captured && !token.IsCancellationRequested && clock.GetElapsedTime(started) < ReviewLifetime;
    }

    private void Release()
    {
        lock (gate)
            busy = false;
    }
}
