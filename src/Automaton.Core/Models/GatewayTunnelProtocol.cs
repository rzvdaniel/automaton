namespace Automaton.Core.Models;

public static class GatewayTunnelProtocol
{
    public const string Route = "/api/gateway-tunnel/connect";
    public const string ReportMethod = "ReportAppGateway";
    public const string RunnerIdHeader = "RunnerId";
    public const string GatewayIdHeader = "X-Automaton-Gateway-Id";
    public const string KeyHeader = "X-Automaton-Gateway-Key";
    public const string LeavingApiHeader = "X-Automaton-Leaving-Api";
}
