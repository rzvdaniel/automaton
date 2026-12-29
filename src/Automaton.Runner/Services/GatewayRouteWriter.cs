using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

internal sealed class GatewayRouteWriter
{
    private readonly string path;
    private readonly RunnerRuntimeRegistry registry;
    private readonly Func<Guid, Guid, bool> isRecoveryPending;
    private readonly ILogger logger;
    private readonly Func<PublishedStaticSites?>? readSites;
    private GatewaySites? sites;
    private readonly Dictionary<DeploymentRuntimeKey, GatewayRoute> fromBefore = [];
    private GatewayRoutes? written;
    private string? lastProblem;

    public GatewayRouteWriter(string path, RunnerRuntimeRegistry registry, Func<Guid, Guid, bool> isRecoveryPending, ILogger logger, Func<PublishedStaticSites?>? readSites = null)
    {
        (this.path, this.registry, this.isRecoveryPending, this.logger, this.readSites) = (path, registry, isRecoveryPending, logger, readSites);
        try
        {
            if (!File.Exists(path)) return;
            written = GatewayRouteFile.Parse(File.ReadAllText(path));
            sites = written.Sites;
            foreach (var route in written.Routes) fromBefore[new(route.AppId, route.TargetId)] = route;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogWarning(exception, "The gateway's route file cannot be read and is written again.");
        }
    }

    public void CreateFolder() => Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

    public long? Sync(GatewayFallback? fallback = null) => Write(Current(fallback));

    /// <summary>The routes to write, without the version. Only apps with a network of their own: a host port can later belong to another app.</summary>
    public GatewayRoutes Current(GatewayFallback? fallback = null)
    {
        foreach (var key in fromBefore.Keys.Where(key => !isRecoveryPending(key.AppId, key.DeploymentTargetId)).ToArray()) fromBefore.Remove(key);
        var running = registry.Snapshot();
        foreach (var runtime in running) fromBefore.Remove(new(runtime.AppId, runtime.DeploymentTargetId));
        var routes = running.Where(runtime => runtime.Host is not null)
            .Select(runtime => new GatewayRoute(runtime.AppId, runtime.DeploymentTargetId, runtime.Host!, runtime.Port))
            .Concat(fromBefore.Values).OrderBy(route => route.AppId).ThenBy(route => route.TargetId).ToArray();
        var logs = RunnerLogRoute.Decided ? RunnerLogRoute.Current
            : written?.Logs is { } before && routes.Any(route => route.AppId == before.AppId && route.TargetId == before.TargetId) ? before : null;
        return new GatewayRoutes(0, routes, logs, fallback, CurrentSites());
    }

    private GatewaySites? CurrentSites()
    {
        if (readSites?.Invoke() is { } published)
        {
            var server = published.Server is { } known ? new GatewaySites(known.Address, known.Port, []) : sites;
            sites = server is null || System.Net.IPAddress.TryParse(server.Host, out _) ? null
                : server with { Published = published.Releases.OrderBy(site => site.Key).Select(site => new GatewaySite(site.Key, site.Value)).ToArray() };
        }
        return sites is { Published.Count: > 0 } ? sites : null;
    }

    public long? Write(GatewayRoutes routes)
    {
        try
        {
            if (written is not null && written.SameRoutes(routes) && File.Exists(path)) return written.Version;
            routes = routes with { Version = Math.Max((written?.Version ?? 0) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) };
            GatewayRouteFile.Write(path, routes);
            (written, lastProblem) = (routes, null);
            return routes.Version;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (lastProblem != exception.Message) logger.LogWarning(exception, "Could not write the gateway's route file; it is tried again.");
            lastProblem = exception.Message;
            return null;
        }
    }
}
