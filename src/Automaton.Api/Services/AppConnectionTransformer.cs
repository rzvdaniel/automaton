using Automaton.Core.Models;
using Yarp.ReverseProxy.Forwarder;

namespace Automaton.Api.Services;

internal sealed record AppConnectionRoute(
    Guid ConnectionId, Guid CallingAppId, Guid AppId, Guid TargetId, bool StaticSite, string Host, Uri Target, IReadOnlyList<string> Allowed);

internal sealed class AppConnectionTransformer(AppConnectionRoute route) : HttpTransformer
{
    private static readonly HashSet<string> RequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Encoding", "Accept-Language", "Cache-Control", "Content-Encoding", "Content-Language", "Content-Length", "Content-Type",
        "Idempotency-Key", "If-Match", "If-Modified-Since", "If-None-Match", "If-Range", "If-Unmodified-Since", "Range", "User-Agent"
    };

    private static readonly HashSet<string> RemovedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Alt-Svc", "Clear-Site-Data", "Content-Security-Policy-Report-Only", "NEL", "Refresh", "Report-To", "Reporting-Endpoints",
        "Service-Worker-Allowed", "Set-Cookie", "Strict-Transport-Security"
    };

    public bool LeftTheConnection { get; private set; }

    public override async ValueTask TransformRequestAsync(
        HttpContext context, HttpRequestMessage request, string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(context, request, destinationPrefix, cancellationToken);
        foreach (var name in Others(request.Headers)) request.Headers.Remove(name);
        if (request.Content is { } content)
            foreach (var name in Others(content.Headers)) content.Headers.Remove(name);
        request.RequestUri = route.Target;
        request.Headers.Host = null;
        RuntimeTunnelRequestSender.ApplyTunnelHeaders(request.Headers, route.AppId, route.TargetId, route.StaticSite, route.Host, Uri.UriSchemeHttps);
        request.Headers.TryAddWithoutValidation(AppPageHeaders.CallingAppHeader, route.CallingAppId.ToString("D"));
    }

    private static List<string> Others(System.Net.Http.Headers.HttpHeaders headers)
        => headers.NonValidated.Select(header => header.Key).Where(name => !RequestHeaders.Contains(name)).ToList();

    public override async ValueTask<bool> TransformResponseAsync(HttpContext context, HttpResponseMessage? response, CancellationToken cancellationToken)
    {
        if (response is null) return await base.TransformResponseAsync(context, response, cancellationToken);
        var location = response.Headers.NonValidated.TryGetValues("Location", out var values) ? values.ToArray() : [];
        var rewritten = location.Length == 1 ? InsideTheConnection(context.Request.Method, (int)response.StatusCode, location[0]) : null;
        var redirects = (int)response.StatusCode is >= 300 and < 400;
        if (redirects && location.Length > 0 && rewritten is null)
        {
            LeftTheConnection = true;
            return false;
        }

        await base.TransformResponseAsync(context, response, cancellationToken);
        var headers = context.Response.Headers;
        foreach (var name in headers.Keys.Where(IsRemoved).ToList()) headers.Remove(name);
        headers.Remove("Location");
        if (rewritten is not null) headers.Location = rewritten;
        Protect(headers);
        return true;
    }

    public override ValueTask TransformResponseTrailersAsync(HttpContext context, HttpResponseMessage response, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    public static void Protect(IHeaderDictionary headers)
    {
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";
    }

    private static bool IsRemoved(string name)
        => RemovedResponseHeaders.Contains(name) || name.StartsWith("X-Automaton-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase);

    private string? InsideTheConnection(string method, int status, string location)
    {
        if (!Uri.TryCreate(new Uri($"https://{route.Host}{route.Target.AbsolutePath}"), location, out var target)
            || target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp
            || !target.Host.Equals(route.Host, StringComparison.OrdinalIgnoreCase) || !target.IsDefaultPort) return null;
        var next = status == StatusCodes.Status303SeeOther && !HttpMethods.IsHead(method)
            || status is StatusCodes.Status301MovedPermanently or StatusCodes.Status302Found && HttpMethods.IsPost(method) ? HttpMethods.Get : method;
        return ApplicationConnections.IsPlainPath(target.AbsolutePath) && ApplicationConnections.Allows(route.Allowed, next, target.AbsolutePath)
            ? $"{AppConnectionGateway.PathPrefix}{route.ConnectionId:D}{target.PathAndQuery}" : null;
    }
}
