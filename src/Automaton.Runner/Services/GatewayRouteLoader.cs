using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

public sealed class GatewayRouteLoader(string path, RunnerRuntimeRegistry registry, ILogger<GatewayRouteLoader> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private string? lastText;
    private string? lastProblem;
    private long version;
    private GatewayFallback? fallback;
    private GatewaySites? sites;

    public long Version => Interlocked.Read(ref version);

    public GatewayFallback? Fallback => Volatile.Read(ref fallback);

    public MachineStaticServerEndpoint? FindSite(Guid appId)
        => Volatile.Read(ref sites) is { } server && server.Published.FirstOrDefault(site => site.AppId == appId) is { } site
            ? MachineStaticSitePublisher.WithSitePath(new MachineStaticServerEndpoint(server.Host, server.Port), appId, site.ReleaseId) : null;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Load();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) Load();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal void Load()
    {
        try
        {
            var text = File.ReadAllText(path);
            if (text == lastText) return;
            var routes = GatewayRouteFile.Parse(text);
            lastText = text;
            if (routes.Version <= Version)
            {
                Report($"The route file has version {routes.Version}, which is not newer than {Version}.");
                return;
            }
            Volatile.Write(ref fallback, routes.Fallback);
            Volatile.Write(ref sites, routes.Sites);
            registry.ReplaceAll(routes.Routes.Select(route => new RunnerRuntimeRegistration(route.AppId, route.TargetId, route.Port, route.Host)));
            if (routes.Logs is { } logs) RunnerLogRoute.Choose(logs.AppId, logs.TargetId);
            else RunnerLogRoute.Clear();
            Interlocked.Exchange(ref version, routes.Version);
            lastProblem = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Report(exception.Message);
        }
    }

    private void Report(string problem)
    {
        if (problem == lastProblem) return;
        lastProblem = problem;
        logger.LogWarning("Keeping the gateway's routes of version {Version}: {Problem}", Version, problem);
    }
}
