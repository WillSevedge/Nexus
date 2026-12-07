using Nexus.Contracts;
using Nexus.Hub.Core;
using Nexus.Mcp;

// stdout carries the protocol only; anything for people goes to stderr and the log.
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
// The add-ins record what this server asks them to do as done for an AI assistant.
AgentClient.ClientName = "mcp";
using var usage = new UsageJournal("mcp", "AI assistant", McpServer.ServerVersion);
var server = new McpServer(new RunningAgents(), Console.OpenStandardInput(), Console.OpenStandardOutput()) { Usage = usage };
await server.RunAsync(stop.Token);
usage.Record(UsageKinds.Session, "stop", UsageOrigins.Ai);
return 0;
