using System.IO;

namespace DevAICleaner.Desktop.AgentAccess;

internal sealed record AgentPeer(uint Pid, string Executable);

internal interface IAgentPeer : IDisposable
{
    AgentPeer Display { get; }
    bool IsCurrent();
}

internal interface IAgentEndpoint : IDisposable
{
    Stream Channel { get; }
    Task ConnectAsync(CancellationToken token);
    IAgentPeer? Identify();
    bool IsQuiet();
}
