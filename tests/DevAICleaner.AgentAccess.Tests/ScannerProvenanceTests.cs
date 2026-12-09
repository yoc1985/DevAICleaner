using System.Text.Json;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public async Task PrivateScannerProvenanceUsesTheProjectedRowOnlyOnCompleteScans()
    {
        var (adapter, scope, paths) = await BindProvenanceFixtureAsync();
        using (scope)
        {
            var scan = await ReadProvenanceFixtureAsync(adapter, scope);
            Assert.Equal(ScanState.Complete, scan.State);
            var proof = Assert.IsType<AgentScanProvenance>(scan.Provenance);
            Assert.Same(scope, proof.Binding);
            Assert.Equal(paths, scan.Items.Select(item => item.PrivatePath).Order().ToArray());
            Assert.Equal(scan.Items.Length, proof.Rows.Length);
            foreach (var row in proof.Rows)
            {
                Assert.Contains(scan.Items, item => ReferenceEquals(row.Row, item));
                Assert.Equal(row.Row.PrivatePath, row.Original.FullPath);
                Assert.False(row.Original.RecyclingAvailable);
            }
            Assert.NotSame(proof.Rows[0].RootKey, proof.Rows[1].RootKey);
            var limited = await ReadProvenanceFixtureAsync(adapter, scope, new(1, 10, TimeSpan.FromSeconds(10)));
            Assert.Equal(ScanState.Partial, limited.State);
            Assert.Single(limited.Items);
            Assert.Null(limited.Provenance);
        }
    }

    [Fact]
    public Task DesktopRetainsOnlyHistoricalEvidenceForTheCurrentOpaqueResult() => OnSta(async dispatcher =>
    {
        var (adapter, scope, _) = await BindProvenanceFixtureAsync();
        using var nativeScope = scope;
        var scanned = await ReadProvenanceFixtureAsync(adapter, scope);
        var proof = Assert.IsType<AgentScanProvenance>(scanned.Provenance);
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        rig.Scanner.Scan = _ => Task.FromResult(scanned with { Provenance = proof with { Binding = rig.Scanner.LastBinding! } });

        var first = await ScanToCompletionAsync(rig, root);
        var page = await PageAsync(rig, first);
        Assert.Equal(2, page.Candidates.Length);
        Assert.DoesNotContain("provenance", JsonSerializer.Serialize(page), StringComparison.OrdinalIgnoreCase);
        Assert.All(page.Candidates, item => Assert.False(item.RecyclingAvailable));
        for (var index = 0; index < page.Candidates.Length; index++)
        {
            var item = rig.Access.ReadHistoricalCandidate(first, page.Candidates[index].Id);
            Assert.Same(proof.Rows[index], item);
        }
        Assert.Null(rig.Access.ReadHistoricalCandidate(first, UnexpectedId));
        var next = await ScanToCompletionAsync(rig, root);
        Assert.Null(rig.Access.ReadHistoricalCandidate(first, page.Candidates[0].Id));
        var current = (await PageAsync(rig, next)).Candidates[0].Id;
        rig.Clock.Advance(Limits.ResultLifetime - TimeSpan.FromTicks(1));
        Assert.NotNull(rig.Access.ReadHistoricalCandidate(next, current));
        rig.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(rig.Access.ReadHistoricalCandidate(next, current));
        var beforeRevoke = await ScanToCompletionAsync(rig, root);
        var beforeRevokeId = (await PageAsync(rig, beforeRevoke)).Candidates[0].Id;
        Assert.NotNull(rig.Access.ReadHistoricalCandidate(beforeRevoke, beforeRevokeId));
        rig.Access.Revoke();
        Assert.Null(rig.Access.ReadHistoricalCandidate(beforeRevoke, beforeRevokeId));
    });

    [Theory]
    [InlineData("foreign")]
    [InlineData("equal-row")]
    [InlineData("duplicate")]
    [InlineData("duplicate-original")]
    [InlineData("absent")]
    [InlineData("partial")]
    [InlineData("clamped")]
    public Task InvalidOrIncompletePrivateEvidenceLeavesLegacyRowsIntact(string kind) => OnSta(async dispatcher =>
    {
        var (adapter, scope, _) = await BindProvenanceFixtureAsync();
        using var nativeScope = scope;
        var scanned = await ReadProvenanceFixtureAsync(adapter, scope);
        var proof = Assert.IsType<AgentScanProvenance>(scanned.Provenance);
        using var rig = new Rig(dispatcher);
        await rig.OpenAsync();
        await rig.PairAsync();
        var root = await RootAsync(rig);
        proof = proof with { Binding = rig.Scanner.LastBinding! };
        var changed = kind switch
        {
            "foreign" => scanned with { Provenance = proof with { Binding = scope } },
            "equal-row" => scanned with { Provenance = proof with { Rows = [proof.Rows[0] with { Row = scanned.Items[0] with { } }, proof.Rows[1]] } },
            "duplicate" => scanned with { Provenance = proof with { Rows = [proof.Rows[0], proof.Rows[0]] } },
            "duplicate-original" => scanned with
                { Provenance = proof with { Rows = [proof.Rows[0], proof.Rows[1] with { Original = proof.Rows[0].Original }] } },
            "absent" => scanned with { Provenance = null },
            "partial" => scanned with { State = ScanState.Partial, Provenance = proof },
            _ => scanned with { Visited = 1, Provenance = proof }
        };
        rig.Scanner.Scan = _ => Task.FromResult(changed);
        var id = await StartAsync(rig, root);
        var incomplete = kind is "partial" or "clamped";
        await rig.WaitAsync(() => rig.Access.LastEvent == (incomplete ? AccessEvent.ScanPartial : AccessEvent.ScanComplete));
        var page = await PageAsync(rig, id);
        Assert.Equal(kind == "clamped" ? 1 : 2, page.Candidates.Length);
        Assert.All(page.Candidates, item =>
        {
            Assert.False(item.RecyclingAvailable);
            Assert.Null(rig.Access.ReadHistoricalCandidate(id, item.Id));
        });
    });

    private static async Task<(AgentScopeScanner Adapter, IDisposable Scope, string[] Paths)> BindProvenanceFixtureAsync()
    {
        var scratch = Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")
            ?? Environment.GetEnvironmentVariable("TMPDIR");
        Assert.True(scratch is not null && Path.IsPathFullyQualified(scratch)
            && !string.Equals(Path.GetPathRoot(scratch), Path.GetPathRoot(Environment.SystemDirectory),
                StringComparison.OrdinalIgnoreCase));
        var root = Path.Combine(scratch!, $"private-provenance-{Guid.NewGuid():N}");
        Assert.False(Directory.Exists(root));
        var left = Directory.CreateDirectory(Path.Combine(root, "left")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(root, "right")).FullName;
        string[] paths = [Path.Combine(left, "synthetic-a.tmp"), Path.Combine(right, "synthetic-b.tmp")];
        foreach (var path in paths)
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.WriteByte(42);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        }
        var adapter = new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(root, [])));
        var binding = await adapter.BindAsync([new(left, [CleanMode.General]), new(right, [CleanMode.General])],
            ScanSettings.Default, default);
        Assert.Equal(ScanScopeStatus.Success, binding.Status);
        return (adapter, Assert.IsAssignableFrom<IDisposable>(binding.Scope), paths);
    }

    private static Task<AgentScan> ReadProvenanceFixtureAsync(AgentScopeScanner adapter, IDisposable scope, ScanLimits? limits = null) =>
        adapter.ScanAsync(scope, CleanMode.General, [0, 1], ScanSettings.Default, limits ?? ScanLimits.Default,
            new Progress<ScanProgress>(), default);
}
