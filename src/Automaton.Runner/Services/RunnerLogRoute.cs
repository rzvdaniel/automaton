using Microsoft.AspNetCore.Http;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// The one route through the Runner's gateway that carries logs to the logs app of an app network (#2697). It needs the
/// gateway secret, takes only a POST of log records, and only for the app the server chose.
/// </summary>
internal static class RunnerLogRoute
{
    public const string RuntimePath = "/insert/opentelemetry/v1/logs";

    private static GatewayLogRoute? chosen;

    private static volatile bool decided;

    public static bool Decided => decided;

    public static GatewayLogRoute? Current => Volatile.Read(ref chosen);

    public static void Choose(Guid appId, Guid targetId) => Decide(new GatewayLogRoute(appId, targetId));

    public static void Clear() => Decide(null);

    internal static void ForgetDecision() => (chosen, decided) = (null, false);

    private static void Decide(GatewayLogRoute? route)
    {
        Volatile.Write(ref chosen, route);
        decided = true;
    }

    public static string LocalAddress(Guid appId, Guid targetId)
        => $"http://127.0.0.1:{RunnerPlatformPorts.GetRuntimeGatewayPort()}/logs/{appId:D}/targets/{targetId:D}{RuntimePath}";

    /// <summary>Returns 0 when the request may be forwarded to <paramref name="appId"/>'s runtime; otherwise the status to answer with.</summary>
    public static int Check(HttpContext context, string? secret, out Guid appId, out Guid targetId)
    {
        appId = targetId = Guid.Empty;
        if (!RunnerGatewayAccess.HasSecret(context, secret)) return StatusCodes.Status403Forbidden;
        var segments = (context.Request.Path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 7 || !Guid.TryParse(segments[0], out appId) || !segments[1].Equals("targets", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(segments[2], out targetId) || !("/" + string.Join('/', segments[3..])).Equals(RuntimePath, StringComparison.Ordinal)
            || context.Request.QueryString.HasValue)
            return StatusCodes.Status404NotFound;
        if (!HttpMethods.IsPost(context.Request.Method)) return StatusCodes.Status405MethodNotAllowed;
        return Current is { } route && route.AppId == appId && route.TargetId == targetId ? 0 : StatusCodes.Status404NotFound;
    }
}
