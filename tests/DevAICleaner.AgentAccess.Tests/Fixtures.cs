using System.IO;
using System.IO.Pipes;
using DevAICleaner.Core;
using DevAICleaner.Desktop.AgentAccess;
using DevAICleaner.Mcp.Contracts.V1;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.AgentAccess.Tests;

internal sealed class Scanner : IAgentScopeScanner
{
    public sealed class Binding : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    public int Binds;
    public int Validations;
    public int Scans;
    public Binding? LastBinding;
    public ScanSettings? LastRestrictions;
    public ScanLimits? LastLimits;
    public IReadOnlyList<ScanScopeSelection>? LastSelections;
    public IReadOnlyList<int>? LastIndices;
    public IProgress<ScanProgress>? LastProgress;
    public Func<CancellationToken, Task<AgentBinding>>? Bind;
    public Func<CancellationToken, Task<ScanScopeStatus>>? Validate;
    public Func<CancellationToken, Task<AgentScan>>? Scan;

    public Task<AgentBinding> BindAsync(IReadOnlyList<ScanScopeSelection> roots, ScanSettings settings,
        CancellationToken token)
    {
        Binds++;
        LastSelections = roots;
        LastRestrictions = settings;
        return Bind?.Invoke(token) ?? Task.FromResult(new AgentBinding(ScanScopeStatus.Success, LastBinding = new()));
    }

    public Task<ScanScopeStatus> ValidateAsync(IDisposable binding, ScanSettings settings, CancellationToken token)
    {
        Validations++;
        LastRestrictions = settings;
        return Validate?.Invoke(token) ?? Task.FromResult(ScanScopeStatus.Success);
    }

    public Task<AgentScan> ScanAsync(IDisposable binding, CleanMode mode, IReadOnlyList<int> indices,
        ScanSettings settings, ScanLimits limits, IProgress<ScanProgress> progress, CancellationToken token)
    {
        Scans++;
        LastIndices = indices;
        LastLimits = limits;
        LastProgress = progress;
        LastRestrictions = settings;
        return Scan?.Invoke(token) ?? Task.FromResult(Observations());
    }

    public static AgentScan Observations(int count = 1, ScanState state = ScanState.Complete) =>
        new(ScanScopeStatus.Success, state, count + 1, 1, [.. Enumerable.Range(0, count).Select(i =>
            new AgentItem(@$"Q:\SyntheticShare\Private-item-{i}.tmp", CandidateRisk.Low, CandidateRule.UserTempFiles,
                CandidateReason.StaleTemporaryFile, i + 10))]);
}

internal sealed class Endpoint : IAgentEndpoint
{
    internal sealed class Peer : IAgentPeer
    {
        public AgentPeer Display { get; } = new(1234, @"Q:\Test\fixture.exe");
        public bool Current = true;
        public bool Disposed { get; private set; }
        public bool IsCurrent() => Volatile.Read(ref Current);
        public void Dispose() => Disposed = true;
    }

    public string Name { get; } = $"DevAICleaner.U6.Tests.{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream pipe;
    public Endpoint() => pipe = new(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    public Peer Identity { get; } = new();
    public bool Refuse;
    public bool Disposed { get; private set; }
    public Stream Channel => pipe;
    public Task ConnectAsync(CancellationToken token) => pipe.WaitForConnectionAsync(token);
    public IAgentPeer? Identify() => Refuse ? null : Identity;
    public bool IsQuiet() => pipe.IsConnected;
    public void Dispose()
    {
        pipe.Dispose();
        Disposed = true;
    }

    public async Task<NamedPipeClientStream> ConnectClientAsync(CancellationToken token)
    {
        var client = new NamedPipeClientStream(".", Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await client.ConnectAsync(token); return client; }
        catch { client.Dispose(); throw; }
    }
}

internal sealed class Clock : TimeProvider
{
    private readonly object sync = new();
    private readonly HashSet<Timer> timers = [];
    private long now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref now);

    public void Advance(TimeSpan by)
    {
        Timer[] due;
        lock (sync)
        {
            var next = Interlocked.Add(ref now, by.Ticks);
            due = timers.Where(t => t.Due is { } time && time <= next).ToArray();
            foreach (var t in due)
                t.Due = t.Period > TimeSpan.Zero ? next + t.Period.Ticks : null;
        }
        foreach (var timer in due)
            timer.Invoke();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class Timer(Clock clock, TimerCallback callback, object? state) : ITimer
    {
        public long? Due;
        public TimeSpan Period;
        private bool disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.sync)
            {
                if (disposed)
                    return false;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime.Ticks;
                Period = period;
                clock.timers.Add(this);
                return true;
            }
        }

        public void Invoke() => callback(state);

        public void Dispose()
        {
            lock (clock.sync)
            {
                disposed = true;
                clock.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
