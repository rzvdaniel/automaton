using System.Collections.Concurrent;
using Automaton.Core.Models;

namespace Automaton.Api.Services;

/// <summary>
/// The tunnel connections Runners opened to this API instance. A Runner dials out (WebSocket) and both sides then speak
/// HTTP/2 over that socket with the roles swapped: the API is the HTTP client, the Runner serves. Each connection is
/// one HTTP/2 connection with its own flow control, so a Runner keeps a few and a loss on one does not stall the rest.
/// </summary>
public sealed class RunnerTunnelRegistry
{
    // Bandwidth-delay product at 1 Gbit/s and 100 ms is about 12 MB; one stream may use that much window.
    internal const int StreamWindowBytes = 16 * 1024 * 1024;

    private readonly ConcurrentDictionary<Guid, List<Connection>> connections = new();
    private readonly ConcurrentDictionary<Guid, string?> gateways = new();

    internal string ApiId { get; } = Guid.NewGuid().ToString("N");

    public IReadOnlyList<Guid> Machines => [.. connections.Keys];

    public bool IsConnected(Guid runnerId) => ConnectionCount(runnerId) > 0;

    public int ConnectionCount(Guid runnerId) => Count(runnerId, connection => connection.GatewayId is null);

    public bool CarriesApps(Guid runnerId) => IsConnected(runnerId) || GatewayCarriesApps(runnerId);

    public bool GatewayCarriesApps(Guid runnerId)
        => gateways.GetValueOrDefault(runnerId) is not null && Count(runnerId, connection => connection.GatewayId is not null) > 0;

    public void UseGateway(Guid runnerId, string? gatewayId) => gateways[runnerId] = gatewayId;

    public void StartWithGateway(Guid runnerId, string? gatewayId) => gateways.TryAdd(runnerId, gatewayId);

    public void CloseGateways(Guid runnerId)
    {
        if (!connections.TryGetValue(runnerId, out var list)) return;
        Connection[] closing;
        lock (list) closing = list.Where(connection => connection.GatewayId is not null).ToArray();
        foreach (var connection in closing) connection.Stream.Dispose();
    }

    /// <summary>
    /// Registers an accepted tunnel socket. Dispose the result when the socket ends. Returns null (and registers
    /// nothing) when the Runner already has <paramref name="maxConnections"/> open.
    /// </summary>
    public IDisposable? Add(Guid runnerId, TunnelConnectionStream stream, out Task closed, int maxConnections = int.MaxValue, string? gatewayId = null)
    {
        closed = stream.Closed;
        while (true)
        {
            var list = connections.GetOrAdd(runnerId, _ => []);
            lock (list)
            {
                // Remove() may have dropped this (then empty) list from the dictionary meanwhile: start over.
                if (!connections.TryGetValue(runnerId, out var current) || !ReferenceEquals(current, list)) continue;
                if (list.Count(connection => !connection.Stream.Closed.IsCompleted && connection.GatewayId is null == gatewayId is null) >= maxConnections) return null;
                var connection = new Connection(stream, gatewayId);
                list.Add(connection);
                return new Registration(this, runnerId, connection);
            }
        }
    }

    /// <summary>The least busy connection of the Runner, or null when it has none. Dispose the lease when the request ends.</summary>
    public TunnelLease? TryAcquire(Guid runnerId) => TryAcquire(runnerId, connection => connection.GatewayId is null);

    public TunnelLease? TryAcquireForApps(Guid runnerId)
        => gateways.GetValueOrDefault(runnerId) is not { } current ? TryAcquire(runnerId)
            : TryAcquire(runnerId, connection => connection.GatewayId == current)
                ?? TryAcquire(runnerId)
                ?? TryAcquire(runnerId, connection => connection.GatewayId is not null);

    internal TunnelLease? TryAcquireGateway(Guid runnerId)
        => gateways.GetValueOrDefault(runnerId) is { } current ? TryAcquire(runnerId, connection => connection.GatewayId == current) : null;

    internal async Task CloseWhenIdleAsync(Guid runnerId, TimeSpan limit)
    {
        if (!connections.TryGetValue(runnerId, out var list)) return;
        Connection[] closing;
        lock (list)
        {
            closing = [.. list];
            foreach (var connection in closing) connection.Leaving = true;
        }
        var end = DateTime.UtcNow + limit;
        await Task.WhenAll(closing.Select(async connection =>
        {
            while (Volatile.Read(ref connection.InFlight) > 0 && DateTime.UtcNow < end) await Task.Delay(100);
            connection.Stream.Dispose();
        }));
    }

    private TunnelLease? TryAcquire(Guid runnerId, Func<Connection, bool> usable)
    {
        if (!connections.TryGetValue(runnerId, out var list)) return null;
        lock (list)
        {
            var best = list.Where(connection => usable(connection) && !connection.Leaving && !connection.Stream.Closed.IsCompleted)
                .OrderBy(connection => connection.InFlight).FirstOrDefault();
            if (best is null) return null;
            Interlocked.Increment(ref best.InFlight);
            return new TunnelLease(best.Invoker, () => Interlocked.Decrement(ref best.InFlight));
        }
    }

    private int Count(Guid runnerId, Func<Connection, bool> counts)
    {
        if (!connections.TryGetValue(runnerId, out var list)) return 0;
        lock (list) return list.Count(connection => counts(connection) && !connection.Stream.Closed.IsCompleted);
    }

    private void Remove(Guid runnerId, Connection connection)
    {
        if (connections.TryGetValue(runnerId, out var list))
        {
            lock (list)
            {
                list.Remove(connection);
                if (list.Count == 0) connections.TryRemove(new KeyValuePair<Guid, List<Connection>>(runnerId, list));
            }
        }
        connection.Dispose();
    }

    private sealed class Registration(RunnerTunnelRegistry owner, Guid runnerId, Connection connection) : IDisposable
    {
        public void Dispose() => owner.Remove(runnerId, connection);
    }

    private sealed class Connection : IDisposable
    {
        private int used;
        public int InFlight;
        public bool Leaving;
        public string? GatewayId { get; }
        public TunnelConnectionStream Stream { get; }
        public HttpMessageInvoker Invoker { get; }

        public Connection(TunnelConnectionStream stream, string? gatewayId)
        {
            GatewayId = gatewayId;
            Stream = stream;
            Invoker = new HttpMessageInvoker(new SocketsHttpHandler
            {
                // The only "network" this handler has is the already open tunnel socket, handed out once.
                ConnectCallback = (_, _) => Interlocked.Exchange(ref used, 1) == 0
                    ? ValueTask.FromResult<Stream>(stream)
                    : throw new IOException("The tunnel connection is closed."),
                InitialHttp2StreamWindowSize = StreamWindowBytes,
                EnableMultipleHttp2Connections = false,
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
                PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(20),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always
            });
        }

        public void Dispose() => Invoker.Dispose();
    }
}

/// <summary>One request's hold on a tunnel connection; disposing it frees the connection for the next pick.</summary>
public sealed class TunnelLease(HttpMessageInvoker invoker, Action release) : IDisposable
{
    private int released;
    public HttpMessageInvoker Invoker { get; } = invoker;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0) release();
    }
}
