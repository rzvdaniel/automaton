using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

/// <summary>Proxies deployed application traffic to the healthy runtime process.</summary>
public sealed class RunnerRuntimeGatewayService : IHostedService
{
    private readonly RunnerRuntimeGatewayProxy proxy;
    private readonly ILogger<RunnerRuntimeGatewayService> logger;
    private readonly GatewayRouteLoader? routes;
    private WebApplication? application;

    public RunnerRuntimeGatewayService(
        RunnerRuntimeRegistry runtimeRegistry,
        HttpClient runtimeClient,
        ILogger<RunnerRuntimeGatewayService> logger,
        IRuntimePortRefresher? portRefresher = null,
        GatewayRouteLoader? routes = null)
    {
        proxy = new RunnerRuntimeGatewayProxy(runtimeRegistry, runtimeClient, portRefresher, routes is null ? null : () => routes.Fallback);
        this.logger = logger;
        this.routes = routes;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(GetListenUrl());
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
        app.MapGet("/ready", () => routes is { Version: 0 }
            ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(new { status = "ready" }));
        if (routes is not null)
            app.MapGet("/gateway-routes", (HttpContext context) =>
                RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret) ? Results.Ok(new { version = routes.Version }) : Results.Unauthorized());
        // The server probes this to learn the secret works; it never answers without it.
        app.MapGet("/gateway-check", (HttpContext context) =>
            RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret) ? Results.NoContent() : Results.Unauthorized());
        app.Map("/logs", branch => branch.Run(async context =>
        {
            var status = RunnerLogRoute.Check(context, RunnerGatewayAccess.Secret, out var appId, out var targetId);
            if (status != 0)
            {
                context.Response.StatusCode = status;
                return;
            }

            await proxy.ProxyAsync(context, appId, targetId, RunnerLogRoute.RuntimePath);
        }));
        app.Map("/apps", branch => branch.Run(async context =>
        {
            if (!IsAllowed(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await ProxyRuntimePathAsync(context);
        }));

        application = app;
        await app.StartAsync(cancellationToken);
        logger.LogInformation("Runner runtime gateway listening on {RuntimeUrl}", GetListenUrl());
    }

    // The Runner lets its own tunnel in over loopback; a gateway of its own has no tunnel, so everyone needs the secret.
    private bool IsAllowed(HttpContext context)
        => routes is null ? RunnerGatewayAccess.IsAllowed(context) : RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret);

    private async Task ProxyRuntimePathAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 ||
            !Guid.TryParse(segments[0], out var appId) ||
            !string.Equals(segments[1], "targets", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(segments[2], out var deploymentTargetId))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var targetMarker = $"/{appId:D}/targets/{deploymentTargetId:D}";
        var markerIndex = path.IndexOf(targetMarker, StringComparison.OrdinalIgnoreCase);
        var runtimePath = markerIndex >= 0
            ? path[(markerIndex + targetMarker.Length)..]
            : string.Empty;
        await proxy.ProxyAsync(context, appId, deploymentTargetId, runtimePath);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (application is not null)
        {
            await application.StopAsync(cancellationToken);
            await application.DisposeAsync();
            application = null;
        }
    }

    private static string GetListenUrl()
    {
        return $"http://0.0.0.0:{RunnerPlatformPorts.GetRuntimeGatewayPort()}";
    }
}
