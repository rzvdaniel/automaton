using System.Net;
using Automaton.Core.Models;

namespace Automaton.Api.Services;

public sealed class TunnelHandOver(RunnerTunnelRegistry tunnels, ILogger<TunnelHandOver> logger)
{
    private volatile HashSet<Guid> moved = [];

    public TimeSpan OpenLimit { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan CloseLimit { get; set; } = TimeSpan.FromSeconds(30);

    public async Task<string> OpenAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(OpenLimit);
        var machines = tunnels.Machines;
        var opened = await Task.WhenAll(machines.Select(machine => AskAsync(machine, limit.Token)));
        moved = machines.Where((_, index) => opened[index]).ToHashSet();
        return $"{moved.Count} of {machines.Count} machines opened a tunnel to the new API";
    }

    public void Release()
    {
        foreach (var machine in tunnels.Machines.Where(machine => !moved.Contains(machine)))
            _ = tunnels.CloseWhenIdleAsync(machine, CloseLimit);
    }

    private async Task<bool> AskAsync(Guid runnerId, CancellationToken token)
    {
        using var lease = tunnels.TryAcquireGateway(runnerId);
        if (lease is null) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, RuntimeTunnelRequestSender.TunnelBaseAddress)
            {
                Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.Add(TunnelHeaders.Destination, TunnelDestinations.NextApi);
            request.Headers.Add(GatewayTunnelProtocol.LeavingApiHeader, tunnels.ApiId);
            using var response = await lease.Invoker.SendAsync(request, token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            logger.LogWarning(exception, "The gateway of runner {RunnerId} did not open a tunnel to the new API", runnerId);
            return false;
        }
    }
}

public static class TunnelHandOverEndpoint
{
    internal const string Route = "/internal/update/tunnels";

    public static void MapTunnelHandOver(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup(Route).AllowAnonymous().AddEndpointFilter(async (context, next) =>
            context.HttpContext.Connection.LocalIpAddress is { } address && IPAddress.IsLoopback(address) ? await next(context) : Results.NotFound());
        group.MapGet("", () => "ready");
        group.MapPost("/open", (TunnelHandOver handOver, CancellationToken token) => handOver.OpenAsync(token));
        group.MapPost("/release", (TunnelHandOver handOver) => handOver.Release());
    }
}
