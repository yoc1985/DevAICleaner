namespace DevAICleaner.Desktop.AgentAccess;

internal sealed class AgentAttemptLifetime
{
    private readonly object gate = new();
    private AccessEvent? terminal;

    internal AccessEvent? Terminal
    {
        get { lock (gate) return terminal; }
    }

    // The terminal decision and the owner's synchronous commit share the same ordering point.
    // The transport never invokes the dispatcher or waits for I/O while holding this gate.
    internal bool TryTerminate(AccessEvent reason)
    {
        lock (gate)
        {
            if (terminal is not null)
                return false;
            terminal = reason;
            return true;
        }
    }

    internal T Commit<T>(T inactive, Func<T> transition)
    {
        lock (gate)
            return terminal is null ? transition() : inactive;
    }

    // Rendering a terminal snapshot must still be allowed so the view can clear its old content.
    internal void Present(Action render)
    {
        lock (gate)
            render();
    }
}
