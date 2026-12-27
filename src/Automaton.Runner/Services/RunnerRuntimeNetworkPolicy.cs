using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed class RunnerRuntimeNetworkPolicy
{
    private readonly RunnerRuntimeRegistry registry;
    private readonly int portStart = ReadPort("AUTOMATON_RUNTIME_PORT_START", 18000);
    private readonly int portEnd = ReadPort("AUTOMATON_RUNTIME_PORT_END", 18999);
    private readonly string runtimeHostAddress = RunnerRuntimeEndpointConfiguration.HostAddress;
    private readonly bool canProbeRuntimeHost;

    private readonly AppHostPortLedger? ledger;

    public RunnerRuntimeNetworkPolicy(RunnerRuntimeRegistry registry, AppHostPortLedger? ledger = null)
    {
        this.registry = registry;
        this.ledger = ledger;
        canProbeRuntimeHost = IPAddress.IsLoopback(IPAddress.Parse(runtimeHostAddress));
    }

    public async Task WaitForReadinessAsync(
        int port,
        ApplicationHealthSpec health,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? isStillRunning = null,
        string? host = null)
    {
        host ??= runtimeHostAddress;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(health.StartupTimeoutSeconds));
        using var client = health.Path is null ? null : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMilliseconds(500) };
        var nextAliveCheck = DateTime.UtcNow.AddSeconds(2);
        while (!timeout.IsCancellationRequested)
        {
            if (await IsReadyAsync(host, port, health.Path, client, timeout.Token, cancellationToken)) return;
            // A container that already exited will never answer: fail now with its exit, not after the whole startup timeout.
            if (isStillRunning is not null && DateTime.UtcNow >= nextAliveCheck)
            {
                nextAliveCheck = DateTime.UtcNow.AddSeconds(2);
                bool alive;
                try { alive = await isStillRunning(timeout.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { break; }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { alive = true; } // an unanswered check is not an exit
                if (!alive) throw new InvalidOperationException("The app container exited before it became ready.");
            }
            if (!await DelayBeforeReadinessRetryAsync(timeout.Token, cancellationToken)) break;
        }
        throw new TimeoutException($"Runtime container did not become ready on {host}:{port}.");
    }

    /// <summary>The app's own fixed host port that its running container does not use (#1791).</summary>
    public int ReservePort(Guid appId, Guid targetId, int? inUse, int requested)
        => ledger is null
            ? AllocatePort(requested)
            : ledger.Reserve(appId, targetId, inUse is > 0 ? new HashSet<int> { inUse.Value } : new HashSet<int>(), CanBind);

    public void ReleasePorts(Guid appId, Guid targetId) => ledger?.Release(appId, targetId);

    public int AllocatePort(int requested)
    {
        if (requested is >= 1 and <= 65535
            && requested != RunnerPlatformPorts.GetRuntimeGatewayPort()
            && !registry.IsPortRegistered(requested)
            && CanBind(requested)) return requested;
        for (var port = portStart; port <= portEnd; port++)
        {
            if (port == RunnerPlatformPorts.GetRuntimeGatewayPort()
                || registry.IsPortRegistered(port)
                || !CanBind(port)) continue;
            return port;
        }
        throw new InvalidOperationException("No managed runtime ports are available.");
    }

    private static async Task<bool> IsReadyAsync(
        string host,
        int port,
        string? healthPath,
        HttpClient? client,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        try
        {
            if (healthPath is null)
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(host, port, timeoutToken);
                return true;
            }

            using var response = await client!.GetAsync(
                new UriBuilder("http", host, port) { Path = healthPath }.Uri,
                timeoutToken);
            return (int)response.StatusCode is >= 200 and < 400;
        }
        catch (Exception ex) when (IsReadinessProbeFailure(ex, callerToken))
        {
            return false;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeoutToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool IsReadinessProbeFailure(Exception error, CancellationToken callerToken)
        => !callerToken.IsCancellationRequested
            && error is SocketException or HttpRequestException or TaskCanceledException;

    private static async Task<bool> DelayBeforeReadinessRetryAsync(
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        try
        {
            await Task.Delay(100, timeoutToken);
            return true;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeoutToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool CanBind(int port)
    {
        if (!canProbeRuntimeHost) return true;
        try
        {
            using var listener = new TcpListener(IPAddress.Parse(runtimeHostAddress), port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static int ReadPort(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;
}
