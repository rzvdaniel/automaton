using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Automaton.Api.Services;

/// <summary>A Runner gateway the proxy can reach directly (#1181), with the secret the proxy adds to each request.</summary>
public sealed record RunnerGateway(Uri Url, string Secret, bool ServesSites = false);

internal enum GatewayAnswer { None, Apps, AppsAndSites }

/// <summary>
/// The Runners whose runtime gateway answered the server's probe. Only these get direct proxy routes; every other
/// Runner (remote, older, unreachable) stays on the SignalR tunnel. Kept in memory: a Runner reports again whenever it
/// connects, and until then its apps are served through the tunnel.
/// </summary>
public sealed class RunnerGatewayRegistry
{
    public const string SecretHeader = "X-Automaton-Gateway-Secret";
    public const string ServesSitesHeader = "X-Automaton-Gateway-Sites";

    private readonly ConcurrentDictionary<Guid, Known> gateways = new();
    private readonly Func<RunnerGateway, CancellationToken, Task<GatewayAnswer>> probe;

    public RunnerGatewayRegistry() : this(ProbeAsync) { }

    internal RunnerGatewayRegistry(Func<RunnerGateway, CancellationToken, Task<GatewayAnswer>> probe) => this.probe = probe;

    private sealed record Known(RunnerGateway? Gateway, DateTime ReportedAt);

    public IReadOnlyDictionary<Guid, RunnerGateway> Snapshot() => gateways.Where(pair => pair.Value.Gateway is not null).ToDictionary(pair => pair.Key, pair => pair.Value.Gateway!);

    /// <summary>Takes over saved gateways that are newer than the known ones: from before a restart (#2755), or from the other API during an update.</summary>
    public async Task RestoreAsync(string statePath, ISet<Guid> existingRunnerIds, CancellationToken cancellationToken)
    {
        Dictionary<Guid, StoredGateway>? stored;
        try { stored = File.Exists(statePath) ? JsonSerializer.Deserialize<Dictionary<Guid, StoredGateway>>(await File.ReadAllTextAsync(statePath, cancellationToken)) : null; }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { return; }

        await Task.WhenAll((stored ?? []).Where(pair => existingRunnerIds.Contains(pair.Key) && IsNewer(pair.Key, pair.Value.ReportedAt)).Select(async pair =>
        {
            var gateway = TryParse(pair.Value.Url, pair.Value.Secret, out var saved) ? await CheckAsync(saved!, cancellationToken) : null;
            Remember(pair.Key, new Known(gateway, pair.Value.ReportedAt));
        }));
    }

    private bool IsNewer(Guid runnerId, DateTime reportedAt) => !gateways.TryGetValue(runnerId, out var known) || known.ReportedAt < reportedAt;

    private void Remember(Guid runnerId, Known latest)
        => gateways.AddOrUpdate(runnerId, latest, (_, known) => known.ReportedAt <= latest.ReportedAt ? latest : known);

    public async Task SaveAsync(string statePath, CancellationToken cancellationToken)
    {
        var content = JsonSerializer.Serialize(gateways.ToDictionary(pair => pair.Key,
            pair => new StoredGateway(pair.Value.Gateway?.Url.ToString(), pair.Value.Gateway?.Secret, pair.Value.ReportedAt)));
        var tempPath = statePath + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var stream = new FileStream(tempPath, options))
        await using (var writer = new StreamWriter(stream))
            await writer.WriteAsync(content.AsMemory(), cancellationToken);
        File.Move(tempPath, statePath, overwrite: true);
    }

    private sealed record StoredGateway(string? Url, string? Secret, DateTime ReportedAt = default);

    public RunnerGateway? Find(Guid runnerId) => gateways.TryGetValue(runnerId, out var known) ? known.Gateway : null;

    /// <summary>Probes the reported gateway and remembers it. Returns true when the set of direct routes changed.</summary>
    public async Task<bool> ReportAsync(Guid runnerId, string? url, string? secret, CancellationToken cancellationToken)
    {
        var reportedAt = gateways.TryGetValue(runnerId, out var known) && known.ReportedAt > DateTime.UtcNow
            ? known.ReportedAt.AddTicks(1) : DateTime.UtcNow;
        var gateway = TryParse(url, secret, out var parsed) ? await CheckAsync(parsed!, cancellationToken) : null;
        var previous = Find(runnerId);
        Remember(runnerId, new Known(gateway, reportedAt));
        return previous != Find(runnerId);
    }

    private async Task<RunnerGateway?> CheckAsync(RunnerGateway gateway, CancellationToken cancellationToken)
        => await probe(gateway, cancellationToken) switch
        {
            GatewayAnswer.None => null,
            var answer => gateway with { ServesSites = answer == GatewayAnswer.AppsAndSites }
        };

    /// <summary>Only a plain http address with a private IP literal and a port: the server never calls out to names or public hosts.</summary>
    internal static bool TryParse(string? url, string? secret, out RunnerGateway? gateway)
    {
        gateway = null;
        if (string.IsNullOrWhiteSpace(secret) || secret.Length is < 16 or > 200 || secret.Any(c => c <= ' ' || c > '~')) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp) return false;
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.UserInfo.Length > 0 || uri.IsDefaultPort) return false;
        if (uri.Port < 1024 || !IPAddress.TryParse(uri.Host, out var address) || !IsPrivateIPv4(address)) return false;
        gateway = new RunnerGateway(new Uri($"http://{address}:{uri.Port}"), secret);
        return true;
    }

    private static bool IsPrivateIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    private static readonly HttpClient ProbeClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static async Task<GatewayAnswer> ProbeAsync(RunnerGateway gateway, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(gateway.Url, "/gateway-check"));
            request.Headers.Add(SecretHeader, gateway.Secret);
            using var response = await ProbeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.NoContent) return GatewayAnswer.None;
            return response.Headers.Contains(ServesSitesHeader) ? GatewayAnswer.AppsAndSites : GatewayAnswer.Apps;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return GatewayAnswer.None;
        }
    }
}
