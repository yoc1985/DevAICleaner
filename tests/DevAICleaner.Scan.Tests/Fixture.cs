using DevAICleaner.Core;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Scan.Tests;

public abstract class Fixture
{
    protected static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    protected string Root { get; }
    protected string Temp { get; }

    protected Fixture()
    {
        var work = Environment.GetEnvironmentVariable("DEVAICLEANER_TEST_SCRATCH")
            ?? Environment.GetEnvironmentVariable("TMPDIR");
        Assert.True(work is not null && Path.IsPathFullyQualified(work)
            && !string.Equals(Path.GetPathRoot(work), Path.GetPathRoot(Environment.SystemDirectory),
                StringComparison.OrdinalIgnoreCase), "Provide an off-system disposable fixture parent.");
        Root = Path.Combine(work!, $"scan-{Guid.NewGuid():N}");
        Assert.False(Directory.Exists(Root));
        Temp = Directory.CreateDirectory(Path.Combine(Root, "Temp")).FullName;
    }

    protected WindowsScanner Scanner(params string[] protectedPaths) =>
        Scanner(new TestClock(Now), protectedPaths);

    protected WindowsScanner Scanner(TimeProvider clock, params string[] protectedPaths) =>
        new(new ScanProtectionContext(Temp, protectedPaths), clock);

    protected static ScanRequest General(params string[] roots) => new(CleanMode.General, roots);
    protected static ScanRequest Development(params string[] roots) => new(CleanMode.AiDev, roots);

    protected string TempFile(string relative, DateTimeOffset? date = null)
    {
        var path = Path.Combine(Temp, relative);
        Write(path, "fixture");
        File.SetLastWriteTimeUtc(path, (date ?? Now.AddDays(-2)).UtcDateTime);
        return path;
    }

    protected static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    protected sealed class TestClock(DateTimeOffset now, int stepSeconds = 0) : TimeProvider
    {
        private long stamp;
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Add(ref stamp, stepSeconds);
    }
}
