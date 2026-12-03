using DevAICleaner.Mcp;
using DevAICleaner.Mcp.Contracts.V1;

namespace DevAICleaner.AgentAccess.Tests;

internal static class Program
{
    internal static string Name(Guid id) => $"DevAICleaner.U6.Tests.AppHost.{id:N}";

    // Test-only apphost deliberately cannot address the production endpoint.
    public static Task<int> Main(string[] args) =>
        args.Length == 1 && Guid.TryParseExact(args[0], "N", out var id)
            ? McpProcess.RunAsync(new NamedPipeGateway(Name(id), Limits.PairingTime, Limits.ChallengeTime))
            : Task.FromResult(2);
}
