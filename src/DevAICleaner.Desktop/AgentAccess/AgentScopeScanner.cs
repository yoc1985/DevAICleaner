using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal sealed record AgentRootSelection(string Path, string Alias, ImmutableArray<CleanMode> Modes);
internal sealed record AgentItem(string PrivatePath, CandidateRisk Risk, CandidateRule Rule, CandidateReason Reason,
    long EstimatedBytes);
internal sealed record AgentBinding(ScanScopeStatus Status, IDisposable? Scope);
internal sealed record AgentCandidateProvenance(AgentItem Row, object RootKey, CleanItem Original);
internal sealed record AgentScanProvenance(IDisposable Binding, ImmutableArray<AgentCandidateProvenance> Rows);
internal sealed record AgentScan(ScanScopeStatus Status, ScanState State, int Visited, int Omitted,
    ImmutableArray<AgentItem> Items)
{
    internal AgentScanProvenance? Provenance { get; init; }
}

internal interface IAgentScopeScanner
{
    Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings, CancellationToken token);
    object? ReadBoundRootKey(IDisposable? binding, int rootIndex) => null;
    Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token);
    Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices, ScanSettings settings,
        ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token);
}

internal sealed class AgentScopeScanner(WindowsScanner scanner) : IAgentScopeScanner
{
    public async Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings,
        CancellationToken token)
    {
        var result = await scanner.BindScopeAsync(roots, settings, cancellationToken: token).ConfigureAwait(false);
        return new(result.Status, result.Scope);
    }

    object? IAgentScopeScanner.ReadBoundRootKey(IDisposable? binding, int rootIndex) =>
        binding is WindowsScanScope scope ? scanner.ReadBoundRootKey(scope, rootIndex) : null;

    // Leave room inside the gateway's five-second exchange deadline for dispatcher and transport work.
    public Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token) =>
        scanner.ValidateScopeAsync((WindowsScanScope)binding, settings, TimeSpan.FromSeconds(3), token);

    public async Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices,
        ScanSettings settings, ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token)
    {
        var scope = (WindowsScanScope)binding;
        var scanWithEvidence = await scanner.ScanScopedWithEvidenceAsync(scope, mode, indices, settings, limits, token, progress)
            .ConfigureAwait(false);
        var result = scanWithEvidence.Result;
        if (result is not { Status: ScanScopeStatus.Success, Scan: { } scan })
            return new(result.Status, ScanState.Failed, 0, 0, []);

        var state = scan.Status switch
        {
            ScanStatus.Complete => ScanState.Complete,
            ScanStatus.Partial => ScanState.Partial,
            ScanStatus.Cancelled => ScanState.Cancelled,
            _ => ScanState.Failed
        };
        if (state is ScanState.Cancelled or ScanState.Failed)
            return new(ScanScopeStatus.Success, state, 0, 0, []);

        var items = ImmutableArray.CreateBuilder<AgentItem>();
        var native = IndexNativeEvidence(scope, scan, scanWithEvidence.Evidence);
        var evidence = native is null ? null : ImmutableArray.CreateBuilder<AgentCandidateProvenance>(scan.Items.Length);
        foreach (var item in scan.Items)
        {
            var rule = item.Rule.Id switch
            {
                "dotnet_obj" => CandidateRule.DotnetObj,
                "user_temp_files" => CandidateRule.UserTempFiles,
                _ => (CandidateRule?)null
            };
            if (rule is not { } allowed)
            {
                state = ScanState.Partial;
                continue;
            }
            var reason = item.Kind switch
            {
                CandidateKind.RecognizedDotnetIntermediate => CandidateReason.RecognizedArtifact,
                CandidateKind.StaleUserTemporaryFile => CandidateReason.StaleTemporaryFile,
                _ => CandidateReason.InspectionOnly
            };
            var risk = reason == CandidateReason.InspectionOnly ? CandidateRisk.Unverified : item.Rule.Risk switch
            {
                RiskLevel.Low => CandidateRisk.Low,
                RiskLevel.Medium => CandidateRisk.Medium,
                RiskLevel.High => CandidateRisk.High,
                _ => CandidateRisk.Unverified
            };
            var row = new AgentItem(item.FullPath, risk, allowed, reason, item.EstimatedBytes);
            items.Add(row);
            if (evidence is not null && native is not null && native.Remove(item, out var observed))
                evidence.Add(new(row, observed.Root, item));
        }
        var omitted = scan.Omissions.Values.Sum(n => (long)n);
        var projected = new AgentScan(ScanScopeStatus.Success, state, scan.EntriesVisited,
            (int)Math.Clamp(omitted, 0, Math.Max(0, scan.EntriesVisited - items.Count)), items.ToImmutable());
        return state == ScanState.Complete && native is { Count: 0 } && evidence is not null && evidence.Count == items.Count
            ? projected with { Provenance = new(binding, evidence.MoveToImmutable()) }
            : projected;
    }

    private Dictionary<CleanItem, ScopedCandidateEvidence>? IndexNativeEvidence(WindowsScanScope scope, ScanResult scan,
        ImmutableArray<ScopedCandidateEvidence> facts)
    {
        if (scan.Status != ScanStatus.Complete || facts.IsDefaultOrEmpty || facts.Length != scan.Items.Length)
            return null;
        var original = new Dictionary<CleanItem, ScopedCandidateEvidence>(ReferenceEqualityComparer.Instance);
        foreach (var fact in facts)
            if (!scanner.ScopeIssuedEvidenceRoot(scope, fact.Root) || !original.TryAdd(fact.Item, fact))
                return null;
        return original;
    }
}
