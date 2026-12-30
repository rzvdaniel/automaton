using System.Net.WebSockets;
using Automaton.Core.Models;

namespace Automaton.Api.Services;

public static class GatewayTunnelEndpoint
{
    internal const int MaxConnectionsPerRunner = 12;

    internal static TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    public static void MapGatewayTunnel(this IEndpointRouteBuilder routes)
        => routes.Map(GatewayTunnelProtocol.Route, HandleAsync).AllowAnonymous();

    private static async Task<IResult> HandleAsync(
        HttpContext context, RunnerTunnelRegistry registry, IServiceScopeFactory scopes, ILoggerFactory loggerFactory)
    {
        if (!context.WebSockets.IsWebSocketRequest) return Results.BadRequest("A WebSocket upgrade is required.");
        var headers = context.Request.Headers;
        var gatewayId = headers[GatewayTunnelProtocol.GatewayIdHeader].ToString();
        if (!Guid.TryParse(headers[GatewayTunnelProtocol.RunnerIdHeader].ToString(), out var runnerId) || !GatewayTunnelKeyService.IsGatewayId(gatewayId))
            return Results.BadRequest("The gateway's identity is missing.");
        var key = headers[GatewayTunnelProtocol.KeyHeader].ToString();
        var (valid, current) = await CheckAsync(scopes, runnerId, key, context.RequestAborted);
        if (!valid) return Results.Unauthorized();
        if (headers[GatewayTunnelProtocol.LeavingApiHeader] == registry.ApiId) return Results.Conflict("This is the API that is being replaced.");
        registry.StartWithGateway(runnerId, current);

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var stream = new TunnelConnectionStream(WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true));
        using var registration = registry.Add(runnerId, stream, out var closed, MaxConnectionsPerRunner, gatewayId);
        if (registration is null)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "too many tunnel connections", CancellationToken.None);
            return Results.Empty;
        }
        var logger = loggerFactory.CreateLogger("Automaton.Api.GatewayTunnel");
        logger.LogInformation("The app gateway {GatewayId} of runner {RunnerId} opened a tunnel connection", gatewayId, runnerId);
        while (await Task.WhenAny(closed, Task.Delay(CheckInterval, context.RequestAborted)) != closed && !context.RequestAborted.IsCancellationRequested)
        {
            try
            {
                if ((await CheckAsync(scopes, runnerId, key, context.RequestAborted)).Valid) continue;
                logger.LogWarning("The key of the app gateway of runner {RunnerId} is no longer valid; its tunnel connection is closed", runnerId);
                break;
            }
            catch (Exception exception) when (!context.RequestAborted.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not check the key of the app gateway of runner {RunnerId}; it is checked again", runnerId);
            }
            catch (OperationCanceledException) { break; }
        }
        return Results.Empty;
    }

    private static async Task<(bool Valid, string? CurrentGatewayId)> CheckAsync(IServiceScopeFactory scopes, Guid runnerId, string key, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GatewayTunnelKeyService>().CheckAsync(runnerId, key, token);
    }
}
