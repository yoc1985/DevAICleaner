using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed class CleanupRequestRootBridgeTests
{
    [Fact]
    public async Task KeysIdentifyBindSlotsEvenWhenTheSameFileIsObservedInBothRoots()
    {
        var fixture = CreateFixture();
        using var binding = await BindAsync(fixture.Scanner, fixture.Roots);
        var outer = Assert.IsAssignableFrom<object>(fixture.Scanner.ReadBoundRootKey(binding, 0));
        var inner = Assert.IsAssignableFrom<object>(fixture.Scanner.ReadBoundRootKey(binding, 1));
        Assert.NotSame(outer, inner);

        foreach (var (slot, expected) in new[] { (1, inner), (0, outer) })
        {
            var scan = await fixture.Scanner.ScanAsync(binding, CleanMode.General, [slot], ScanSettings.Default,
                ScanLimits.Default, new Progress<ScanProgress>(), default);
            Assert.Equal(ScanScopeStatus.Success, scan.Status);
            Assert.Equal(ScanState.Complete, scan.State);
            var evidence = Assert.IsType<AgentScanProvenance>(scan.Provenance);
            Assert.Same(binding, evidence.Binding);
            var row = Assert.Single(evidence.Rows);
            Assert.Same(Assert.Single(scan.Items), row.Row);
            Assert.Equal(fixture.File, row.Original.FullPath);
            Assert.Same(expected, row.RootKey);
            Assert.Same(expected, fixture.Scanner.ReadBoundRootKey(binding, slot));
        }
    }

    [Fact]
    public async Task ReboundRootsDoNotShareKeysAndForeignOrUnknownBindingsHaveNone()
    {
        var fixture = CreateFixture();
        using var first = await BindAsync(fixture.Scanner, fixture.Roots);
        using var rebound = await BindAsync(fixture.Scanner, fixture.Roots);
        IAgentScopeScanner foreign = new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(fixture.Roots[0].Path, [])));
        Assert.Null(foreign.ReadBoundRootKey(first, 0));
        Assert.Null(fixture.Scanner.ReadBoundRootKey(null, 0));
        Assert.Null(fixture.Scanner.ReadBoundRootKey(first, -1));
        Assert.Null(fixture.Scanner.ReadBoundRootKey(first, fixture.Roots.Length));
        using var unknown = new CancellationTokenSource();
        Assert.Null(fixture.Scanner.ReadBoundRootKey(unknown, 0));
        for (var slot = 0; slot < fixture.Roots.Length; slot++)
        {
            var firstKey = Assert.IsAssignableFrom<object>(fixture.Scanner.ReadBoundRootKey(first, slot));
            var reboundKey = Assert.IsAssignableFrom<object>(fixture.Scanner.ReadBoundRootKey(rebound, slot));
            Assert.NotSame(firstKey, reboundKey);
        }
    }

    [Fact]
    public async Task DisposedAndExactlyExpiredBindingsReturnNoKeys()
    {
        var fixture = CreateFixture();
        using var disposed = await BindAsync(fixture.Scanner, fixture.Roots);
        using var expiring = await BindAsync(fixture.Scanner, fixture.Roots);
        Assert.NotNull(fixture.Scanner.ReadBoundRootKey(disposed, 0));
        disposed.Dispose();
        Assert.Null(fixture.Scanner.ReadBoundRootKey(disposed, 0));

        var key = Assert.IsAssignableFrom<object>(fixture.Scanner.ReadBoundRootKey(expiring, 0));
        fixture.Clock.Advance(WindowsScanner.ScopeLifetime - TimeSpan.FromTicks(1));
        Assert.Same(key, fixture.Scanner.ReadBoundRootKey(expiring, 0));
        fixture.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(fixture.Scanner.ReadBoundRootKey(expiring, 0));
        Assert.Null(fixture.Scanner.ReadBoundRootKey(expiring, 1));
    }

    private static async Task<IDisposable> BindAsync(IAgentScopeScanner scanner, ScanScopeSelection[] roots)
    {
        var binding = await scanner.BindAsync(roots, ScanSettings.Default, default);
        Assert.Equal(ScanScopeStatus.Success, binding.Status);
        return Assert.IsAssignableFrom<IDisposable>(binding.Scope);
    }

    private static (IAgentScopeScanner Scanner, ScanScopeSelection[] Roots, string File, Clock Clock) CreateFixture()
    {
        var scratch = Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH")
            ?? Environment.GetEnvironmentVariable("TMPDIR");
        Assert.True(scratch is not null && Path.IsPathFullyQualified(scratch)
            && !string.Equals(Path.GetPathRoot(scratch), Path.GetPathRoot(Environment.SystemDirectory),
                StringComparison.OrdinalIgnoreCase));
        var outer = Path.Combine(scratch!, $"bridge-{Guid.NewGuid():N}");
        Assert.False(Directory.Exists(outer));
        var inner = Directory.CreateDirectory(Path.Combine(outer, "inner")).FullName;
        var path = Path.Combine(inner, "synthetic.tmp");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            file.WriteByte(42);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var clock = new Clock();
        return (new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(outer, []), clock)),
            [new(outer, [CleanMode.General]), new(inner, [CleanMode.General])], path, clock);
    }
}
