using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Automaton.Runner.Console.Services;

public sealed record GatewayTunnelSettings(string Server, Guid RunnerId, string Key);

public sealed class GatewayTunnelFile(string folder)
{
    private readonly string path = Path.Combine(folder, "tunnel.json");

    public GatewayTunnelSettings? Read()
    {
        try { return JsonSerializer.Deserialize<GatewayTunnelSettings>(File.ReadAllText(path)) is { Server.Length: > 0, Key.Length: > 0 } settings ? settings : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public string? KeyHash(string server, Guid runnerId)
        => Read() is { } settings && settings.Server == server && settings.RunnerId == runnerId
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(settings.Key))) : null;

    public void Write(GatewayTunnelSettings settings)
    {
        Directory.CreateDirectory(folder);
        var temporary = path + ".tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options)) JsonSerializer.Serialize(stream, settings);
        File.Move(temporary, path, overwrite: true);
    }
}
