using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.CleanupDraft;
using DevAICleaner.Mcp.Contracts.V1;

namespace DevAICleaner.AgentAccess.Tests;

public sealed partial class AccessTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(false, 9)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    [InlineData(true, 9)]
    public Task IsolatedCleanupCompositionV1ClosesOnIncompatibleVersion(bool paired, int version) =>
        OnSta(async dispatcher =>
        {
            using var rig = new Rig(dispatcher);
            await rig.OpenAsync();
            if (paired)
                await rig.PairAsync();

            var promptShown = false;
            rig.Access.Changed += () => promptShown |= rig.Access.Prompt is not null;
            var validations = rig.Scanner.Validations;
            var binds = rig.Scanner.Binds;
            using var frame = new MemoryStream();
            if (version == 0)
                await CleanupRequestWire.WriteRequestAsync(frame, 1, QueryFixture, rig.Token);
            else if (paired)
                await PipeWire.WriteRequestAsync(frame, 1, new ListRootsArgs(), rig.Token);
            else
                await PipeWire.WriteSignalAsync(frame, FrameKind.Hello, rig.Token);

            using var incompatible = Incoming(frame, '1', version);
            await incompatible.CopyToAsync(rig.Client, rig.Token);
            await rig.Client.FlushAsync(rig.Token);
            await rig.AssertEofAsync();
            await rig.WaitForRetirementAsync();

            Assert.Equal(AccessEvent.ProtocolStopped, rig.Access.LastEvent);
            Assert.False(promptShown);
            Assert.Equal(validations, rig.Scanner.Validations);
            Assert.Equal(binds, rig.Scanner.Binds);
            Assert.Equal(0, rig.Scanner.Scans);
        });

    private static readonly CleanupStatusQuery QueryFixture =
        new(new OpaqueId("0123456789abcdef0123456789abcdef"));

    private static MemoryStream Incoming(MemoryStream encoded, char existing, int replacement)
    {
        var bytes = encoded.ToArray();
        if (replacement == 0)
            return new MemoryStream(bytes);

        var prefix = "\"version\":"u8;
        var position = bytes.AsSpan().IndexOf(prefix) + prefix.Length;
        Assert.True(position >= sizeof(uint) + prefix.Length);
        Assert.Equal((byte)existing, bytes[position]);
        bytes[position] = (byte)('0' + replacement);
        return new MemoryStream(bytes);
    }
}
