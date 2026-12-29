using Automaton.Core.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using ILogger = Serilog.ILogger;

namespace Automaton.Runner.Console.Services;

internal sealed class AppGatewayReport(GatewayTunnelFile file, Func<string?> currentGatewayId, ILogger logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<bool> SendAsync(HubConnection hub, string server, Guid runnerId, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            string? key;
            try { key = await hub.InvokeAsync<string?>(GatewayTunnelProtocol.ReportMethod, currentGatewayId(), file.KeyHash(server, runnerId), token); }
            catch (HubException exception) when (exception.Message.Contains("Method does not exist", StringComparison.OrdinalIgnoreCase)) { return true; }
            if (key is null) return true;
            try { file.Write(new GatewayTunnelSettings(server, runnerId, key)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.Warning(exception, "Could not save the app gateway's key; app traffic keeps using the Runner's tunnel");
            }
            return true;
        }
        finally { gate.Release(); }
    }
}
