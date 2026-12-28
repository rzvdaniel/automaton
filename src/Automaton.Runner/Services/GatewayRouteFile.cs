using System.Text.Json;

namespace Automaton.Runner.Console.Services;

public sealed record GatewayRoute(Guid AppId, Guid TargetId, string Host, int Port);

public sealed record GatewayLogRoute(Guid AppId, Guid TargetId);

/// <summary>The routes the Runner writes for the gateway container (ADR 0003). Holds no secret.</summary>
public sealed record GatewayRoutes(long Version, IReadOnlyList<GatewayRoute> Routes, GatewayLogRoute? Logs = null)
{
    public bool SameRoutes(GatewayRoutes other) => Logs == other.Logs && Routes.SequenceEqual(other.Routes);
}

internal static class GatewayRouteFile
{
    /// <summary>Unset by default: the Runner then writes no file and carries the traffic itself.</summary>
    public const string PathEnvironmentVariable = "AUTOMATON_GATEWAY_ROUTE_FILE";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static string? ConfiguredPath
        => Environment.GetEnvironmentVariable(PathEnvironmentVariable) is { } path && !string.IsNullOrWhiteSpace(path) ? path.Trim() : null;

    /// <summary>Throws when any part is unusable, so a broken file is refused as a whole.</summary>
    public static GatewayRoutes Parse(string text)
    {
        var routes = JsonSerializer.Deserialize<GatewayRoutes>(text, JsonOptions) ?? throw new JsonException("The route file is empty.");
        if (routes.Version < 1) throw new JsonException("The route file has no version.");
        var seen = new HashSet<DeploymentRuntimeKey>();
        foreach (var route in routes.Routes)
        {
            if (route is null || route.Port is < 1 or > 65535 || Uri.CheckHostName(route.Host) == UriHostNameType.Unknown)
                throw new JsonException("The route file has a route without a usable host and port.");
            if (!seen.Add(new DeploymentRuntimeKey(route.AppId, route.TargetId)))
                throw new JsonException("The route file names an app twice.");
        }
        return routes;
    }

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
