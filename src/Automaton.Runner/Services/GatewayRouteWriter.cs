using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

/// <summary>Registered after the container manager, so it stops before the manager forgets its apps.</summary>
internal sealed class GatewayRouteWriter : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private readonly object gate = new();
    private readonly string path;
    private readonly RunnerRuntimeRegistry registry;
    private readonly Func<Guid, Guid, bool> isRecoveryPending;
    private readonly ILogger logger;
    private readonly Dictionary<DeploymentRuntimeKey, GatewayRoute> fromBefore = [];
    private GatewayRoutes? written;
    private string? lastProblem;

    public GatewayRouteWriter(string path, RunnerRuntimeRegistry registry, Func<Guid, Guid, bool> isRecoveryPending, ILogger logger)
    {
        (this.path, this.registry, this.isRecoveryPending, this.logger) = (path, registry, isRecoveryPending, logger);
        try
        {
            if (!File.Exists(path)) return;
            written = GatewayRouteFile.Parse(File.ReadAllText(path));
            foreach (var route in written.Routes) fromBefore[new(route.AppId, route.TargetId)] = route;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogWarning(exception, "The gateway's route file cannot be read and is written again.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do Sync();
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public long? Sync()
    {
        lock (gate)
        {
            try
            {
                var routes = Current();
                if (written is not null && written.SameRoutes(routes) && File.Exists(path)) return written.Version;
                routes = routes with { Version = Math.Max((written?.Version ?? 0) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) };
                GatewayRouteFile.Write(path, routes);
                written = routes;
                lastProblem = null;
                return routes.Version;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (lastProblem != exception.Message) logger.LogWarning(exception, "Could not write the gateway's route file; it is tried again.");
                lastProblem = exception.Message;
                return null;
            }
        }
    }

    private GatewayRoutes Current()
    {
        // An app whose container this Runner has not found again yet keeps its route; the container may well be serving.
        foreach (var key in fromBefore.Keys.Where(key => !isRecoveryPending(key.AppId, key.DeploymentTargetId)).ToArray()) fromBefore.Remove(key);
        var routes = registry.Snapshot().ToDictionary(
            runtime => new DeploymentRuntimeKey(runtime.AppId, runtime.DeploymentTargetId),
            runtime => new GatewayRoute(runtime.AppId, runtime.DeploymentTargetId, runtime.Host ?? RunnerRuntimeEndpointConfiguration.HostAddress, runtime.Port));
        foreach (var (key, route) in fromBefore.ToArray())
        {
            if (!routes.TryAdd(key, route)) fromBefore.Remove(key);
        }
        var logs = RunnerLogRoute.Decided ? RunnerLogRoute.Current
            : written?.Logs is { } before && routes.ContainsKey(new(before.AppId, before.TargetId)) ? before : null;
        return new GatewayRoutes(0, routes.Values.OrderBy(route => route.AppId).ThenBy(route => route.TargetId).ToArray(), logs);
    }
}
