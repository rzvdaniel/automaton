using Automaton.Core.Models;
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
    private readonly bool servesSites;
    private WebApplication? application;

    public RunnerRuntimeGatewayService(
        RunnerRuntimeRegistry runtimeRegistry,
        HttpClient runtimeClient,
        ILogger<RunnerRuntimeGatewayService> logger,
        IRuntimePortRefresher? portRefresher = null,
        GatewayRouteLoader? routes = null,
        MachineStaticSitePublisher? sites = null)
    {
        servesSites = routes is not null || sites is not null;
        proxy = new RunnerRuntimeGatewayProxy(runtimeRegistry, runtimeClient, portRefresher, routes is null ? null : () => routes.Fallback,
            routes is not null ? (appId, _) => Task.FromResult(routes.FindSite(appId)) : sites is not null ? sites.GetEndpointAsync : null,
            sites is null ? null : sites.ForgetEndpoint);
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
        {
            if (!RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret)) return Results.Unauthorized();
            if (servesSites) context.Response.Headers[RunnerGatewayAccess.ServesSitesHeader] = "1";
            return Results.NoContent();
        });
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

            FillPageHeaders(context);
            await ProxyRuntimePathAsync(context);
        }));
        app.Map("/sites", branch => branch.Run(ProxySiteAsync));

        application = app;
        await app.StartAsync(cancellationToken);
        logger.LogInformation("Runner runtime gateway listening on {RuntimeUrl}", GetListenUrl());
    }

    // The Runner lets its own tunnel in over loopback; a gateway of its own has no tunnel, so everyone needs the secret.
    private bool IsAllowed(HttpContext context)
        => routes is null ? RunnerGatewayAccess.IsAllowed(context) : RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret);

    private static void FillPageHeaders(HttpContext context)
    {
        var ancestors = context.Request.Headers[AppPageHeaders.FrameAncestorsHeader].ToString();
        if (ancestors.Length == 0 || !RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret)) return;
        context.Response.OnStarting(() =>
        {
            if (context.Response.StatusCode == StatusCodes.Status304NotModified) return Task.CompletedTask;
            var headers = context.Response.Headers;
            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("Strict-Transport-Security", "max-age=2592000");
            if (!headers.ContainsKey("X-Frame-Options")) headers.TryAdd("Content-Security-Policy", "frame-ancestors " + ancestors);
            return Task.CompletedTask;
        });
    }

    private async Task ProxySiteAsync(HttpContext context)
    {
        var path = (context.Request.Path.Value ?? string.Empty).TrimStart('/');
        var end = path.IndexOf('/');
        FillPageHeaders(context);
        if (!RunnerGatewayAccess.HasSecret(context, RunnerGatewayAccess.Secret)) context.Response.StatusCode = StatusCodes.Status403Forbidden;
        else if (!Guid.TryParseExact(end < 0 ? path : path[..end], "D", out var appId)) context.Response.StatusCode = StatusCodes.Status404NotFound;
        else await proxy.ProxySiteAsync(context, appId, end < 0 ? string.Empty : path[end..].TrimStart('/'));
    }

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
