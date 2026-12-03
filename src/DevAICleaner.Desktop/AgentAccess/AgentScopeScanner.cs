using System.Collections.Immutable;
using DevAICleaner.Core;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.AgentAccess;

internal sealed record AgentRootSelection(string Path, string Alias, ImmutableArray<CleanMode> Modes);
internal sealed record AgentItem(string PrivatePath, CandidateRisk Risk, CandidateRule Rule, CandidateReason Reason,
    long EstimatedBytes);
internal sealed record AgentBinding(ScanScopeStatus Status, IDisposable? Scope);
internal sealed record AgentScan(ScanScopeStatus Status, ScanState State, int Visited, int Omitted,
    ImmutableArray<AgentItem> Items);

internal interface IAgentScopeScanner
{
    Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings, CancellationToken token);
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

    // Leave room inside the gateway's five-second exchange deadline for dispatcher and transport work.
    public Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token) =>
        scanner.ValidateScopeAsync((WindowsScanScope)binding, settings, TimeSpan.FromSeconds(3), token);

    public async Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices,
        ScanSettings settings, ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token)
    {
        var result = await scanner.ScanScopedAsync((WindowsScanScope)binding, mode, indices, settings, limits, token, progress)
            .ConfigureAwait(false);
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
            items.Add(new(item.FullPath, risk, allowed, reason, item.EstimatedBytes));
        }
        var omitted = scan.Omissions.Values.Sum(n => (long)n);
        return new(ScanScopeStatus.Success, state, scan.EntriesVisited,
            (int)Math.Clamp(omitted, 0, Math.Max(0, scan.EntriesVisited - items.Count)), items.ToImmutable());
    }
}
