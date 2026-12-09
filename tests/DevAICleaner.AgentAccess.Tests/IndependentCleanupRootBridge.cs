using System.Security.Cryptography;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Fact]
    public async Task IndependentCleanupRootBridgeBindSlotsAreNotScanPositionsOrPaths()
    {
        var (adapter, _, roots, file) = BridgeFixture();
        using var bound = await BindBridgeAsync(adapter, roots);
        var sibling = BridgePositive(adapter, bound, 0);
        var inner = BridgePositive(adapter, bound, 1);
        var outer = BridgePositive(adapter, bound, 2);
        Assert.NotSame(sibling, inner);
        Assert.NotSame(sibling, outer);
        Assert.NotSame(inner, outer);

        var reverse = await ReadBridgeRowsAsync(adapter, bound, [2, 0]);
        Assert.Equal(new[] { file, Path.Combine(roots[0].Path, "leaf.tmp") },
            reverse.Rows.Select(row => row.Original.FullPath).ToArray());
        Assert.Same(outer, reverse.Rows[0].RootKey);
        Assert.Same(sibling, reverse.Rows[1].RootKey);
        var observed = Assert.Single((await ReadBridgeRowsAsync(adapter, bound, [1])).Rows);
        Assert.Equal(file, observed.Original.FullPath);
        Assert.Equal(reverse.Rows[0].Original.Identity, observed.Original.Identity);
        Assert.Same(inner, observed.RootKey);
        Assert.Same(outer, ReadBridgeKey(adapter, bound, 2));
    }

    [Fact]
    public async Task IndependentCleanupRootBridgeOnlyTheOwningScannerRecognizesEachExactBinding()
    {
        var (owner, clock, roots, _) = BridgeFixture();
        IAgentScopeScanner foreign = new AgentScopeScanner(
            new WindowsScanner(new ScanProtectionContext(Path.GetDirectoryName(roots[2].Path)!, []), clock));
        using var first = await BindBridgeAsync(owner, roots);
        using var second = await BindBridgeAsync(owner, roots);
        using var other = await BindBridgeAsync(foreign, roots);
        foreach (var slot in new[] { 0, 1, 2 })
        {
            var a = BridgePositive(owner, first, slot);
            var b = BridgePositive(owner, second, slot);
            var f = BridgePositive(foreign, other, slot);
            Assert.NotSame(a, b);
            Assert.NotSame(a, f);
            Assert.NotSame(b, f);
            Assert.Same(a, ReadBridgeKey(owner, first, slot));
            Assert.Null(ReadBridgeKey(owner, other, slot));
            Assert.Null(ReadBridgeKey(foreign, first, slot));
        }
        BridgePositive(owner, first, 1);
        var secondKey = BridgePositive(owner, second, 1);
        first.Dispose();
        Assert.Null(ReadBridgeKey(owner, first, 1));
        Assert.Same(secondKey, ReadBridgeKey(owner, second, 1));
    }

    [Fact]
    public async Task IndependentCleanupRootBridgeRejectsBadSlotsMissingAndUnknownBindings()
    {
        var (adapter, _, roots, _) = BridgeFixture();
        using var bound = await BindBridgeAsync(adapter, roots);
        var last = BridgePositive(adapter, bound, roots.Length - 1);
        foreach (var index in new[] { int.MinValue, -1, roots.Length, int.MaxValue })
            Assert.Null(ReadBridgeKey(adapter, bound, index));
        Assert.Null(ReadBridgeKey(adapter, null, 0));
        using var unknown = new Scanner.Binding();
        Assert.Null(ReadBridgeKey(adapter, unknown, 0));
        Assert.False(unknown.Disposed);
        Assert.Null(ReadBridgeKey(new Scanner(), bound, 0));
        Assert.Same(last, ReadBridgeKey(adapter, bound, roots.Length - 1));
    }

    [Fact]
    public async Task IndependentCleanupRootBridgeUsesUnrenewedMonotonicDeadlineOfEachBinding()
    {
        var (adapter, clock, roots, _) = BridgeFixture();
        clock.Ticks = TimeSpan.FromMinutes(3).Ticks;
        using var old = await BindBridgeAsync(adapter, roots);
        clock.Ticks++;
        using var next = await BindBridgeAsync(adapter, roots);
        var a = BridgePositive(adapter, old, 0);
        var b = BridgePositive(adapter, next, 0);
        clock.Utc += TimeSpan.FromDays(7);
        clock.Ticks += WindowsScanner.ScopeLifetime.Ticks - 2;
        Assert.Same(a, ReadBridgeKey(adapter, old, 0));
        Assert.Same(a, ReadBridgeKey(adapter, old, 0));
        clock.Utc -= TimeSpan.FromDays(14);
        clock.Ticks++;
        Assert.All(Enumerable.Range(0, roots.Length), slot => Assert.Null(ReadBridgeKey(adapter, old, slot)));
        Assert.Same(b, ReadBridgeKey(adapter, next, 0));
        clock.Ticks++;
        Assert.All(Enumerable.Range(0, roots.Length), slot => Assert.Null(ReadBridgeKey(adapter, next, slot)));
    }

    [Fact]
    public async Task IndependentCleanupRootBridgeDoesNotValidateCurrentPolicyOrActOnAnObject()
    {
        var (adapter, _, roots, file) = BridgeFixture();
        var before = BridgeHash(file);
        using var bound = await BindBridgeAsync(adapter, roots);
        var key = BridgePositive(adapter, bound, 1);
        Assert.Empty(key.GetType().GetProperties());
        Assert.Equal(ScanScopeStatus.Success, await adapter.ValidateAsync(bound, ScanSettings.Default, default));
        var disabled = ScanSettings.Parse("""{"schemaVersion":1,"disabledRuleIds":["user_temp_files"],"protectedPaths":[]}""");
        Assert.Same(key, ReadBridgeKey(adapter, bound, 1));
        Assert.Equal(ScanScopeStatus.Stale, await adapter.ValidateAsync(bound, disabled, default));
        Assert.Null(ReadBridgeKey(adapter, bound, 1));
        Assert.Equal(before, BridgeHash(file));
    }

    private static object? ReadBridgeKey(IAgentScopeScanner adapter, IDisposable? binding, int slot) =>
        adapter.ReadBoundRootKey(binding, slot);

    private static object BridgePositive(IAgentScopeScanner adapter, IDisposable binding, int slot) =>
        Assert.IsAssignableFrom<object>(ReadBridgeKey(adapter, binding, slot));

    private static async Task<IDisposable> BindBridgeAsync(IAgentScopeScanner adapter, ScanScopeSelection[] roots)
    {
        var result = await adapter.BindAsync(roots, ScanSettings.Default, default);
        Assert.Equal(ScanScopeStatus.Success, result.Status);
        return Assert.IsAssignableFrom<WindowsScanScope>(result.Scope);
    }

    private static async Task<AgentScanProvenance> ReadBridgeRowsAsync(IAgentScopeScanner adapter,
        IDisposable binding, int[] indices)
    {
        var scan = await adapter.ScanAsync(binding, CleanMode.General, indices, ScanSettings.Default, ScanLimits.Default,
            new Progress<ScanProgress>(), default);
        Assert.Equal(ScanScopeStatus.Success, scan.Status);
        Assert.Equal(ScanState.Complete, scan.State);
        var proof = Assert.IsType<AgentScanProvenance>(scan.Provenance);
        Assert.Same(binding, proof.Binding);
        Assert.Equal(scan.Items.Length, proof.Rows.Length);
        foreach (var row in proof.Rows)
            Assert.Contains(scan.Items, item => ReferenceEquals(item, row.Row));
        return proof;
    }

    private static (IAgentScopeScanner Adapter, BridgeTime Clock, ScanScopeSelection[] Roots, string File) BridgeFixture()
    {
        var scratch = NewBridgeScratch();
        var outer = Directory.CreateDirectory(Path.Combine(scratch, "outer")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(outer, "inner")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(scratch, "sibling")).FullName;
        var file = Path.Combine(inner, "leaf.tmp");
        WriteBridgeFile(file, 19);
        WriteBridgeFile(Path.Combine(sibling, "leaf.tmp"), 37);
        var clock = new BridgeTime();
        return (new AgentScopeScanner(new WindowsScanner(new ScanProtectionContext(scratch, []), clock)), clock,
            [new(sibling, [CleanMode.General]), new(inner, [CleanMode.General]), new(outer, [CleanMode.General])], file);
    }

    private static string NewBridgeScratch()
    {
        var parent = Environment.GetEnvironmentVariable("DEVAICLEANER_U6_TEST_SCRATCH");
        Assert.True(parent is not null && Path.IsPathFullyQualified(parent)
            && !string.Equals(Path.GetPathRoot(parent), Path.GetPathRoot(Environment.SystemDirectory),
                StringComparison.OrdinalIgnoreCase));
        var dir = Path.Combine(parent!, "bridge-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(dir));
        return Directory.CreateDirectory(dir).FullName;
    }

    private static void WriteBridgeFile(string path, int length)
    {
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(Enumerable.Repeat((byte)length, length).ToArray());
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc));
    }

    private static string BridgeHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class BridgeTime : TimeProvider
    {
        public long Ticks;
        public DateTimeOffset Utc = new(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref Ticks);
        public override DateTimeOffset GetUtcNow() => Utc;
    }
}
