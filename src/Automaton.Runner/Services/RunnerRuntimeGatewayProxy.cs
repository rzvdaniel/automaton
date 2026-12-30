using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using System.Net.WebSockets;

namespace Automaton.Runner.Console.Services;

/// <summary>Re-reads the published host port of an app's container after a connection to the registered port was refused.</summary>
public interface IRuntimePortRefresher
{
    /// <summary>The port now in use when it differs from <paramref name="failedPort"/>; otherwise null.</summary>
    Task<int?> RefreshPortAsync(Guid appId, Guid deploymentTargetId, int failedPort, CancellationToken cancellationToken);
}

internal sealed class RunnerRuntimeGatewayProxy(
    RunnerRuntimeRegistry runtimeRegistry, HttpClient runtimeClient, IRuntimePortRefresher? portRefresher = null, Func<GatewayFallback?>? fallback = null,
    Func<Guid, CancellationToken, Task<MachineStaticServerEndpoint?>>? findSite = null, Action? forgetSiteServer = null)
{
    internal const string ForwardedHeader = "X-Automaton-Gateway-Forwarded";
    private const string RuntimeCookiePrefix = "automaton_runtime_";

    public async Task ProxyAsync(HttpContext context, Guid appId, Guid deploymentTargetId, string? path)
    {
        if (!runtimeRegistry.TryGet(appId, deploymentTargetId, out var runtime))
        {
            // After a restart of the machine the Runner's address can belong to a gateway, this one included.
            if (fallback?.Invoke() is { } runner && !context.Request.Headers.ContainsKey(ForwardedHeader))
            {
                await ForwardToRunnerAsync(context, runner, $"/apps/{appId:D}/targets/{deploymentTargetId:D}", path);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(
                new { error = "Application runtime is unavailable." },
                context.RequestAborted);
            return;
        }

        if (context.WebSockets.IsWebSocketRequest)
        {
            await ProxyWebSocketAsync(context, runtime.Host ?? RunnerRuntimeEndpointConfiguration.HostAddress, runtime.Port, path);
            return;
        }

        var port = runtime.Port;
        for (var attempt = 0; ; attempt++)
        {
            using var request = CreateRequest(context, runtime.Host ?? RunnerRuntimeEndpointConfiguration.HostAddress, port, path);
            try
            {
                using var response = await runtimeClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
                await CopyResponseAsync(context, response);
                return;
            }
            catch (HttpRequestException exception)
            {
                // A restarted container has a new host port. Nothing was sent when the connection is refused, so the
                // request can be tried once more on the port Docker reports now.
                if (attempt == 0 && IsRefused(exception) && portRefresher is not null
                    && await portRefresher.RefreshPortAsync(appId, deploymentTargetId, port, context.RequestAborted) is { } fresh)
                {
                    port = fresh;
                    if (runtimeRegistry.TryGet(appId, deploymentTargetId, out var moved)) runtime = moved;
                    continue;
                }
                await WriteUnavailableResponseAsync(context);
                return;
            }
        }
    }

    public async Task ProxySiteAsync(HttpContext context, Guid appId, string path)
    {
        if (LeavesTheApp(path) || context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var answered = await AnswerFromSiteServerAsync(context, appId, path);
        if (answered is true) return;
        if (fallback?.Invoke() is { } runner && !context.Request.Headers.ContainsKey(ForwardedHeader))
        {
            await ForwardToRunnerAsync(context, runner, $"/sites/{appId:D}", path);
            return;
        }
        if (answered is false && forgetSiteServer is not null)
        {
            forgetSiteServer();
            if (await AnswerFromSiteServerAsync(context, appId, path) is true) return;
        }
        await WriteUnavailableResponseAsync(context);
    }

    /// <summary>Null when no site of this app is published here, false when its server does not answer.</summary>
    private async Task<bool?> AnswerFromSiteServerAsync(HttpContext context, Guid appId, string path)
    {
        if (findSite is null || await findSite(appId, context.RequestAborted) is not { } server) return null;
        using var request = CreateRequest(context, server.Address, server.Port, server.PathPrefix + path);
        HttpResponseMessage response;
        try { response = await runtimeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted); }
        catch (HttpRequestException) { return false; }
        using (response) await CopyResponseAsync(context, response);
        return true;
    }

    private async Task ForwardToRunnerAsync(HttpContext context, GatewayFallback runner, string prefix, string? appPath)
    {
        if (LeavesTheApp(appPath))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var path = prefix + NormalizePath(appPath);
        var secret = context.Request.Headers[RunnerGatewayAccess.SecretHeader].ToString();
        if (context.WebSockets.IsWebSocketRequest)
        {
            await ProxyWebSocketAsync(context, runner.Host, runner.Port, path, secret);
            return;
        }
        using var request = CreateRequest(context, runner.Host, runner.Port, path);
        request.Headers.TryAddWithoutValidation(RunnerGatewayAccess.SecretHeader, secret);
        request.Headers.TryAddWithoutValidation(ForwardedHeader, "1");
        try
        {
            using var response = await runtimeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            await CopyResponseAsync(context, response);
        }
        catch (HttpRequestException)
        {
            await WriteUnavailableResponseAsync(context);
        }
    }

    // Sign-in was checked for this app only, and the Runner decodes the path once more.
    internal static bool LeavesTheApp(string? path)
    {
        var decoded = path ?? string.Empty;
        for (var round = 0; round < 5; round++)
        {
            var next = Uri.UnescapeDataString(decoded);
            if (next == decoded) return decoded.Split('/', '\\').Any(segment => segment is "." or "..");
            decoded = next;
        }
        return true;
    }

    private static bool IsRefused(HttpRequestException exception)
        => exception.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused };

    // Connects to the app first so a refused upgrade is reported with a real status; only then is the visitor's
    // socket accepted and both directions are relayed. The same header and cookie rules as plain requests apply.
    private static async Task ProxyWebSocketAsync(HttpContext context, string host, int port, string? path, string? secret = null)
    {
        using var upstream = new ClientWebSocket();
        upstream.Options.CollectHttpResponseDetails = true;
        var connectionTokens = GetConnectionTokens(context.Request.Headers["Connection"]);
        foreach (var header in context.Request.Headers)
        {
            if (IsHopByHopHeader(header.Key, connectionTokens)
                || header.Key.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || IsGatewayHeader(header.Key)
                || header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                ? FilterRuntimeCookies(header.Value!)
                : string.Join(", ", header.Value.ToArray());
            if (value is null) continue;
            try { upstream.Options.SetRequestHeader(header.Key, value); }
            catch (ArgumentException) { }
        }
        if (secret is not null)
        {
            upstream.Options.SetRequestHeader(RunnerGatewayAccess.SecretHeader, secret);
            upstream.Options.SetRequestHeader(ForwardedHeader, "1");
        }
        foreach (var subProtocol in context.WebSockets.WebSocketRequestedProtocols)
            upstream.Options.AddSubProtocol(subProtocol);

        var target = new UriBuilder("ws", host, port)
        {
            Path = NormalizePath(path),
            Query = context.Request.QueryString.Value?.TrimStart('?') ?? string.Empty
        }.Uri;
        try
        {
            await upstream.ConnectAsync(target, context.RequestAborted);
        }
        catch (WebSocketException)
        {
            context.Response.StatusCode = (int?)upstream.HttpStatusCode is >= 400 and var status
                ? status
                : StatusCodes.Status502BadGateway;
            return;
        }

        using var downstream = await context.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol);
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var toApp = RelayAsync(downstream, upstream, relay.Token);
        var toVisitor = RelayAsync(upstream, downstream, relay.Token);
        await Task.WhenAny(toApp, toVisitor);
        relay.CancelAfter(TimeSpan.FromSeconds(5));
        await Task.WhenAll(toApp, toVisitor);
    }

    private static async Task RelayAsync(WebSocket from, WebSocket to, CancellationToken cancellationToken)
    {
        try
        {
            await TunnelWebSocketPump.ReadAsync(from, string.Empty,
                frame => TunnelWebSocketPump.WriteAsync(to, frame, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            if (to.State is WebSocketState.Open or WebSocketState.CloseReceived)
                to.Abort();
        }
    }

    private static HttpRequestMessage CreateRequest(HttpContext context, string host, int port, string? path)
    {
        var target = new UriBuilder("http", host, port)
        {
            Path = NormalizePath(path),
            Query = context.Request.QueryString.Value?.TrimStart('?') ?? string.Empty
        }.Uri;
        var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            request.Content = new StreamContent(context.Request.Body);

        var connectionTokens = GetConnectionTokens(context.Request.Headers["Connection"]);
        foreach (var header in context.Request.Headers)
            CopyRequestHeader(request, header.Key, header.Value, connectionTokens);
        ApplyPublicHost(request, context.Request.Headers["X-Forwarded-Host"].FirstOrDefault());
        return request;
    }

    // Apps that pick a site or tenant by Host (GoatCounter) or check Origin against it (Django) need the address the
    // visitor used, not the loopback address of this gateway. The API sets X-Forwarded-Host to that public host.
    internal static void ApplyPublicHost(HttpRequestMessage request, string? forwardedHost)
    {
        if (!string.IsNullOrWhiteSpace(forwardedHost) && !forwardedHost.Contains(',') && !forwardedHost.Contains(' '))
            request.Headers.Host = forwardedHost;
    }

    private static void CopyRequestHeader(
        HttpRequestMessage request,
        string name,
        IEnumerable<string> values,
        ISet<string> connectionTokens)
    {
        // The gateway secret is for the gateway only: an app that received it could call other apps' gateway paths.
        if (IsHopByHopHeader(name, connectionTokens)
            || string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase)
            || IsGatewayHeader(name))
            return;

        if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
        {
            var cookies = FilterRuntimeCookies(values);
            if (cookies is not null) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            return;
        }

        var headerValues = values.ToArray();
        if (!request.Headers.TryAddWithoutValidation(name, headerValues))
            request.Content?.Headers.TryAddWithoutValidation(name, headerValues);
    }

    private static async Task CopyResponseAsync(HttpContext context, HttpResponseMessage response)
    {
        context.Response.StatusCode = (int)response.StatusCode;
        var connectionTokens = GetConnectionTokens(response.Headers.Connection);
        CopyResponseHeaders(response.Headers, context.Response.Headers, connectionTokens);
        CopyResponseHeaders(response.Content.Headers, context.Response.Headers, connectionTokens);
        await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static void CopyResponseHeaders(
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers,
        IHeaderDictionary destination,
        ISet<string> connectionTokens)
    {
        foreach (var header in headers.Where(header => !IsHopByHopHeader(header.Key, connectionTokens)
            && !header.Key.Equals(AppPageHeaders.AuthFailureHeader, StringComparison.OrdinalIgnoreCase)))
            destination[header.Key] = header.Value.ToArray();
    }

    private static async Task WriteUnavailableResponseAsync(HttpContext context)
    {
        if (context.Response.HasStarted) return;
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        await context.Response.WriteAsJsonAsync(
            new { error = "Application runtime could not be reached." },
            context.RequestAborted);
    }

    private static HashSet<string> GetConnectionTokens(IEnumerable<string> values)
        => values.SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static string? FilterRuntimeCookies(IEnumerable<string> cookieHeaders)
    {
        var applicationCookies = cookieHeaders
            .SelectMany(value => value.Split(';'))
            .Select(cookie => cookie.Trim())
            .Where(cookie => cookie.Length > 0)
            .Where(cookie => !IsRuntimeCookie(cookie))
            .ToArray();
        return applicationCookies.Length == 0 ? null : string.Join("; ", applicationCookies);
    }

    private static bool IsGatewayHeader(string name)
        => name.Equals(RunnerGatewayAccess.SecretHeader, StringComparison.OrdinalIgnoreCase) || name.Equals(ForwardedHeader, StringComparison.OrdinalIgnoreCase)
            || name.Equals(AppPageHeaders.FrameAncestorsHeader, StringComparison.OrdinalIgnoreCase)
            || IsOtherSpellingOfAnAutomatonHeader(name);

    // Many app frameworks read `_` and `-` in a header name as the same, and the proxy removes only the names with `-`.
    private static bool IsOtherSpellingOfAnAutomatonHeader(string name)
        => name.Contains('_') && name.Replace('_', '-').StartsWith("X-Automaton-", StringComparison.OrdinalIgnoreCase);

    private static bool IsRuntimeCookie(string cookie)
    {
        var separator = cookie.IndexOf('=');
        var name = separator >= 0 ? cookie[..separator].Trim() : cookie;
        return name.StartsWith(RuntimeCookiePrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHopByHopHeader(string name, ISet<string> connectionTokens) =>
        connectionTokens.Contains(name) || name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Trailer", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);
}
