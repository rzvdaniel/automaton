using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Forwarder;

namespace Automaton.Api.Services;

/// <summary>Carries an app's request to another app over an approved connection (ADR 0005). It writes neither path nor query to a log.</summary>
public sealed class AppConnectionGateway(
    ApplicationDbContext db,
    AppConnectionLimits limits,
    RuntimeTunnelService targets,
    RunnerTunnelRegistry tunnels,
    IHttpForwarder forwarder,
    IServiceScopeFactory scopes,
    IOptions<PublishedAppsConfig> publishedApps,
    ILogger<AppConnectionGateway> logger)
{
    public const string PathPrefix = "/app-connections/";
    private const string NotApproved = "This connection is not approved.";

    private sealed record Asked(Guid ConnectionId, string Path, string Query);

    public static bool Serves(PathString path) => path.StartsWithSegments(PathPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public async Task HandleAsync(HttpContext context)
    {
        AppConnectionTransformer.Protect(context.Response.Headers);
        try { await AnswerAsync(context); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception error) when (!context.Response.HasStarted)
        {
            logger.LogError("A request between apps failed: {Error}", error.GetType().Name);
            await RefuseAsync(context, StatusCodes.Status500InternalServerError, "The request could not be handled.");
        }
    }

    private async Task AnswerAsync(HttpContext context)
    {
        if (!IsForThisAddress(context.Request.Host.Host))
        {
            await RefuseAsync(context, StatusCodes.Status404NotFound, "Not found.");
            return;
        }
        var asked = Read(context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? string.Empty);
        if (asked is null || ReadToken(context.Request) is not { } token)
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, NotApproved);
            return;
        }

        var (address, tokenHash) = (context.Connection.RemoteIpAddress?.ToString() ?? "unknown", AppConnectionToken.Hash(token));
        if (limits.IsBlocked(address, tokenHash))
        {
            await RefuseBusyAsync(context, StatusCodes.Status429TooManyRequests, "Too many requests with a wrong token.", 60);
            return;
        }
        var evaluator = new AppConnectionEvaluator(db);
        var grant = await limits.CheckAsync(address,
            () => evaluator.FindAsync(asked.ConnectionId, tokenHash, context.RequestAborted), context.RequestAborted);
        if (grant is null && limits.RecordWrong(address, tokenHash))
            logger.LogWarning("Many requests between apps with a wrong token from {ClientIP}", address);
        if (grant is not { Allowed.Count: > 0, Provider: { } provider })
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, NotApproved);
            return;
        }
        using var place = limits.TryEnterServer();
        if (place is null)
        {
            await RefuseBusyAsync(context, StatusCodes.Status503ServiceUnavailable, "The server handles too many requests between apps. Try again shortly.");
            return;
        }
        await CarryAsync(context, asked, grant, provider, tokenHash, evaluator);
    }

    private async Task CarryAsync(
        HttpContext context, Asked asked, AppConnectionGrant grant, WebApp provider, string tokenHash, AppConnectionEvaluator evaluator)
    {
        if (context.Request.Headers.ContainsKey("Upgrade") || context.WebSockets.IsWebSocketRequest)
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Connections between apps do not carry WebSockets.");
            return;
        }
        if (TargetOf(asked) is not { } target || !ApplicationConnections.Allows(grant.Allowed, context.Request.Method, asked.Path))
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "This connection does not allow this method and path.");
            return;
        }
        using var place = limits.TryEnterCaller(grant.Row.AppId);
        if (place is null)
        {
            await RefuseBusyAsync(context, StatusCodes.Status429TooManyRequests, $"An app can have {AppConnectionLimits.RequestsPerCaller} requests to other apps at once.");
            return;
        }
        await evaluator.MarkUsedAsync(grant.Row, context.RequestAborted);

        var host = PublishedAppHostNames.BuildPrivateAppHost(provider.Id, publishedApps.Value.PublicBaseUrlHost);
        var (runnerId, targetId, staticSite) = await FindTargetAsync(provider, host, context.RequestAborted);
        using var tunnel = runnerId is { } id ? tunnels.TryAcquireForApps(id) : null;
        if (tunnel is null)
        {
            await RefuseAwayAsync(context);
            return;
        }
        var route = new AppConnectionRoute(asked.ConnectionId, grant.Row.AppId, provider.Id, targetId, staticSite, host, target, grant.Allowed);
        await SendAsync(context, asked, route, tokenHash, tunnel);
    }

    private async Task<(Guid? RunnerId, Guid TargetId, bool StaticSite)> FindTargetAsync(WebApp provider, string host, CancellationToken token)
    {
        if (!AppConnectionEvaluator.IsActive(provider)) return default;
        var targetId = await db.AppDeploymentTargets.Where(target => target.WebAppId == provider.Id && target.IsDefault)
            .Select(target => target.Id).FirstOrDefaultAsync(token);
        var address = new DefaultHttpContext().Request;
        (address.Scheme, address.Host) = (Uri.UriSchemeHttps, new HostString(host));
        var found = await targets.ResolveAsync(provider.Id, targetId, address, "(app connection)", token);
        return found.Failure is null ? (found.Runner!.Id, targetId, found.StaticSite) : default;
    }

    private async Task SendAsync(HttpContext context, Asked asked, AppConnectionRoute route, string tokenHash, TunnelLease tunnel)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        ended.CancelAfter(limits.RequestTime);
        using var answered = CancellationTokenSource.CreateLinkedTokenSource(ended.Token);
        var transformer = new AppConnectionTransformer(route);
        var watching = EndWhenRemovedAsync(asked, context.Request.Method, tokenHash, ended, answered.Token);
        ForwarderError error;
        try
        {
            error = await forwarder.SendAsync(context, RuntimeTunnelRequestSender.TunnelBaseAddress, tunnel.Invoker,
                new ForwarderRequestConfig
                {
                    ActivityTimeout = limits.RequestTime,
                    Version = System.Net.HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                    AllowResponseBuffering = false
                }, transformer, ended.Token);
        }
        finally { await answered.CancelAsync(); }
        var removed = await watching;

        if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested) return;
        if (removed) await RefuseAsync(context, StatusCodes.Status403Forbidden, NotApproved);
        else if (transformer.LeftTheConnection)
            await RefuseAsync(context, StatusCodes.Status502BadGateway, "The other app answered with a redirect that leaves this connection.");
        else if (ended.IsCancellationRequested) await RefuseAsync(context, StatusCodes.Status504GatewayTimeout, "The other app took too long.");
        else if (error != ForwarderError.None && context.Response.StatusCode >= StatusCodes.Status500InternalServerError) await RefuseAwayAsync(context);
    }

    // Another API can have removed the connection, so this asks the database.
    private async Task<bool> EndWhenRemovedAsync(Asked asked, string method, string tokenHash, CancellationTokenSource request, CancellationToken answered)
    {
        try
        {
            while (true)
            {
                await Task.Delay(limits.CheckAgainEvery, answered);
                await using var scope = scopes.CreateAsyncScope();
                var now = await new AppConnectionEvaluator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>())
                    .FindAsync(asked.ConnectionId, tokenHash, answered);
                if (now is not null && ApplicationConnections.Allows(now.Allowed, method, asked.Path)) continue;
                await request.CancelAsync();
                return true;
            }
        }
        catch (Exception) when (answered.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            logger.LogWarning("A request between apps was ended because its approval could not be checked: {Error}", error.GetType().Name);
            await request.CancelAsync();
            return true;
        }
    }

    private bool IsForThisAddress(string host)
        => !Uri.TryCreate(publishedApps.Value.ApiBaseUrl, UriKind.Absolute, out var api) || api.Host.Equals(host, StringComparison.OrdinalIgnoreCase);

    private static Asked? Read(string rawTarget)
    {
        const int idLength = 36;
        if (!rawTarget.StartsWith(PathPrefix, StringComparison.Ordinal)) return null;
        var queryStart = rawTarget.IndexOf('?');
        var (path, query) = queryStart < 0 ? (rawTarget, string.Empty) : (rawTarget[..queryStart], rawTarget[queryStart..]);
        var rest = path[PathPrefix.Length..];
        return rest.Length >= idLength && Guid.TryParseExact(rest[..idLength], "D", out var id) && (rest.Length == idLength || rest[idLength] == '/')
            ? new(id, rest.Length == idLength ? "/" : rest[idLength..], query) : null;
    }

    private static Uri? TargetOf(Asked asked)
        => ApplicationConnections.IsPlainPath(asked.Path)
            && Uri.TryCreate(RuntimeTunnelRequestSender.TunnelBaseAddress.TrimEnd('/') + asked.Path + asked.Query, UriKind.Absolute, out var target)
            && target.AbsolutePath == asked.Path ? target : null;

    private static string? ReadToken(HttpRequest request)
    {
        const string scheme = "Bearer ";
        return request.Headers.Authorization is [{ } value] && value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
            && value.Length is > 7 and < 200 ? value[scheme.Length..].Trim() : null;
    }

    private static Task RefuseAwayAsync(HttpContext context)
        => RefuseBusyAsync(context, StatusCodes.Status503ServiceUnavailable, "The other app is paused or away.", 10);

    private static Task RefuseBusyAsync(HttpContext context, int status, string message, int retryAfterSeconds = 1)
        => RefuseAsync(context, status, message, retryAfterSeconds);

    private static Task RefuseAsync(HttpContext context, int status, string message, int? retryAfterSeconds = null)
    {
        context.Response.Clear();
        AppConnectionTransformer.Protect(context.Response.Headers);
        if (retryAfterSeconds is { } seconds) context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { message }, context.RequestAborted);
    }
}
