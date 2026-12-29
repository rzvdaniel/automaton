using Automaton.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Automaton.Runner.Console.Services;

public sealed class GatewayTunnel(GatewayTunnelFile file, GatewayRouteLoader routes, ILogger<GatewayTunnel> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    internal static string GatewayId { get; set; } = Environment.MachineName.ToLowerInvariant();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var tunnel = new RunnerTunnel(null!, Options.Create(new TunnelForwarderConfig
        {
            RuntimeGatewayUrl = $"http://127.0.0.1:{RunnerPlatformPorts.GetRuntimeGatewayPort()}",
            Http2ConnectionWindowBytes = 32 * 1024 * 1024
        }), gatewaySecret: RunnerGatewayAccess.Secret);
        GatewayTunnelSettings? used = null;
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                if (routes.Version == 0 || file.Read() is not { } settings || settings == used) continue;
                try
                {
                    await tunnel.StartAsync(Dial(settings), stoppingToken);
                    used = settings;
                    logger.LogInformation("The gateway opens its tunnel to {Server}.", settings.Server);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "The gateway could not open its tunnel; it is tried again.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private static TunnelDial Dial(GatewayTunnelSettings settings) => new(RunnerTunnel.BuildAddress(settings.Server, GatewayTunnelProtocol.Route), new Dictionary<string, string>
    {
        [GatewayTunnelProtocol.RunnerIdHeader] = settings.RunnerId.ToString("D"),
        [GatewayTunnelProtocol.GatewayIdHeader] = GatewayId,
        [GatewayTunnelProtocol.KeyHeader] = settings.Key
    });
}
