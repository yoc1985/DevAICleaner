using System.Reflection;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public sealed class IndependentScopeProvenanceBoundary
{
    [Fact]
    public void TheHistoricalTransportExistsButHasNoPublicEntryPoint()
    {
        var scanner = typeof(WindowsScanner);
        var key = scanner.Assembly.GetType($"{scanner.Namespace}.ScopedRootKey");
        Assert.NotNull(key);
        Assert.False(key.IsVisible);
        Assert.Null(scanner.GetMethod("ScanScopedWithEvidenceAsync"));
        Assert.Null(scanner.GetMethod("ScopeIssuedEvidenceRoot"));
        Assert.True(scanner.GetMethod("ScanScopedWithEvidenceAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!.IsAssembly);
        Assert.True(scanner.GetMethod("ScopeIssuedEvidenceRoot",
            BindingFlags.NonPublic | BindingFlags.Instance)!.IsAssembly);
    }
}
