using System.Text.Json;

namespace Automaton.Runner.Console.Services;

public sealed record GatewayRoute(Guid AppId, Guid TargetId, string Host, int Port);

public sealed record GatewayLogRoute(Guid AppId, Guid TargetId);

public sealed record GatewayFallback(string Host, int Port);

public sealed record GatewayRoutes(long Version, IReadOnlyList<GatewayRoute> Routes, GatewayLogRoute? Logs = null, GatewayFallback? Fallback = null)
{
    public bool SameRoutes(GatewayRoutes other) => Logs == other.Logs && Fallback == other.Fallback && Routes.SequenceEqual(other.Routes);
}

internal static class GatewayRouteFile
{
    public const string PathEnvironmentVariable = "AUTOMATON_GATEWAY_ROUTE_FILE";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static string? ConfiguredPath
        => Environment.GetEnvironmentVariable(PathEnvironmentVariable) is { } path && !string.IsNullOrWhiteSpace(path) ? path.Trim() : null;

    public static GatewayRoutes Parse(string text)
    {
        var routes = JsonSerializer.Deserialize<GatewayRoutes>(text, JsonOptions) ?? throw new JsonException("The route file is empty.");
        if (routes.Version < 1) throw new JsonException("The route file has no version.");
        if (routes.Fallback is { } fallback && !(System.Net.IPAddress.TryParse(fallback.Host, out _) && IsUsable(fallback.Host, fallback.Port))) throw new JsonException("The route file has no usable fallback.");
        var seen = new HashSet<DeploymentRuntimeKey>();
        foreach (var route in routes.Routes)
        {
            if (route is null || !IsUsable(route.Host, route.Port))
                throw new JsonException("The route file has a route without a usable host and port.");
            if (!seen.Add(new DeploymentRuntimeKey(route.AppId, route.TargetId)))
                throw new JsonException("The route file names an app twice.");
        }
        return routes;
    }

    private static bool IsUsable(string host, int port) => port is >= 1 and <= 65535 && Uri.CheckHostName(host) != UriHostNameType.Unknown;

    public static void Write(string path, GatewayRoutes routes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, routes, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.Move(temporary, path, overwrite: true);
    }
}
