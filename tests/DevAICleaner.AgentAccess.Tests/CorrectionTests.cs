using System.Globalization;
using System.Text;
using System.Windows.Threading;
using DevAICleaner.Desktop.AgentAccess;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Theory]
    [InlineData("scan")]
    [InlineData("review")]
    public Task TerminalAttemptDropsQueuedPublicationBeforeOwnerTeardown(string publication) => OnSta(async dispatcher =>
    {
        var ended = new AgentAttemptLifetime();
        var replacement = new AgentAttemptLifetime();
        var events = new List<string>();
        var teardown = false;
        bool? teardownAtPublication = null;
        var queued = dispatcher.InvokeAsync(() =>
        {
            teardownAtPublication = teardown;
            return ended.Commit(false, () =>
            {
                events.Add(publication);
                return true;
            });
        }, DispatcherPriority.Normal);

        Task teardownWork;
        using (dispatcher.DisableProcessing())
        {
            // Pure managed lifetime state: no channel, user prompt, process or target.
            teardownWork = Task.Run<Task>(() =>
            {
                Assert.True(ended.TryTerminate(AccessEvent.Disconnected));
                return (Task)dispatcher.InvokeAsync(() => teardown = true, DispatcherPriority.Background).Task;
            }).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Assert.False(teardown);
            Assert.Equal(AccessEvent.Disconnected, ended.Terminal);
        }

        Assert.False(await queued.Task);
        Assert.False(teardownAtPublication);
        await teardownWork;
        Assert.Empty(events);
        Assert.True(teardown);
        Assert.True(replacement.Commit(false, () => true));
    });

    [Fact]
    public void TerminalStateIsOneWayAndKeepsFirstReason()
    {
        var attempt = new AgentAttemptLifetime();
        Assert.True(attempt.Commit(false, () => true));
        Assert.True(attempt.TryTerminate(AccessEvent.Revoked));
        Assert.False(attempt.TryTerminate(AccessEvent.Disconnected));
        Assert.Equal(AccessEvent.Revoked, attempt.Terminal);
        Assert.False(attempt.Commit(false, () => throw new InvalidOperationException("Already terminal.")));
    }

    [Theory]
    [InlineData(@"C:\Program Files\App\client.exe", @"C:\Program Files\App\client.exe")]
    [InlineData("C:\\team\u202E\\client.exe", @"C:\team~u202E\client.exe")]
    [InlineData(@"C:\team~u202E\client.exe", @"C:\team~~u202E\client.exe")]
    [InlineData("C:\\a  b\\x\u0301\n.exe ", @"C:\a~u0020~u0020b\x~u0301~u000A.exe~u0020")]
    [InlineData("C:\\\U0001F600\\\uE123.exe", @"C:\~uD83D~uDE00\~uE123.exe")]
    public void ConsentExecutableUsesReadableLosslessInertText(string raw, string displayed) =>
        Assert.Equal(displayed, AgentAccessView.FormatExecutable(raw));

    [Fact]
    public void LiteralBackslashesAndUnpairedCodeUnitsDoNotCollapse()
    {
        Assert.NotEqual(AgentAccessView.FormatExecutable("C:\\team\u202E.exe"),
            AgentAccessView.FormatExecutable(@"C:\team\u{202E}.exe"));
        Assert.Equal(@"C:\~uD800.exe", AgentAccessView.FormatExecutable("C:\\\uD800.exe"));
        Assert.Equal(@"C:\~uFFFD.exe", AgentAccessView.FormatExecutable("C:\\\uFFFD.exe"));
    }

    [Fact]
    public void ExecutableTextRoundTripsEveryUtf16CodeUnitAsPrintableAscii()
    {
        var original = new string([.. Enumerable.Range(0, char.MaxValue + 1).Select(value => (char)value)]);
        var display = AgentAccessView.FormatExecutable(original);
        Assert.DoesNotContain(display, unit => unit is < ' ' or > '~');
        var decoded = new StringBuilder(original.Length);
        for (var i = 0; i < display.Length; i++)
        {
            if (display[i] != '~')
                decoded.Append(display[i]);
            else if (display[++i] == '~')
                decoded.Append('~');
            else
            {
                Assert.Equal('u', display[i]);
                decoded.Append((char)ushort.Parse(display.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture));
                i += 4;
            }
        }
        Assert.True(original.AsSpan().SequenceEqual(decoded.ToString().AsSpan()));
    }
}
