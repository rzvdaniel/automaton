using System.Net.WebSockets;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog;

namespace Automaton.Runner.Console.Services;

internal sealed record TunnelDial(Uri Address, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// The Runner's end of the app tunnel. It opens a few outbound WebSocket connections to the API (no inbound port, no
/// extra setup) and serves HTTP/2 on each with Kestrel, so the API's requests arrive as real HTTP/2 streams with
/// flow control, cancellation and multiplexing from the framework instead of our own protocol.
/// </summary>
public sealed class RunnerTunnel(
    ConfigurationService configService,
    IOptions<TunnelForwarderConfig> options,
    MachineStaticSitePublisher? staticSitePublisher = null,
    AppFilesTunnelHandler? appFiles = null,
    string? gatewaySecret = null) : IAsyncDisposable
{
    internal const string ConnectPath = "api/runner-tunnel/connect";
    private static readonly Serilog.ILogger Logger = Log.ForContext<RunnerTunnel>();

    private readonly TunnelForwarderConfig config = options.Value;
    private readonly RunnerTunnelListener listener = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource disposed = new();
    private WebApplication? app;
    private RunnerTunnelRequestHandler? handler;
    private CancellationTokenSource? dialing;
    private Task[] dialLoops = [];
    private int openConnections;
    private TunnelDial? lastDial;
    private CancellationTokenSource? watching;

    /// <summary>Called before each request; false while the Runner is switching to another API instance.</summary>
    internal Func<bool> TryBeginRequest { get; set; } = () => true;

    /// <summary>Called when an accepted request has ended.</summary>
    internal Action CompleteRequest { get; set; } = () => { };

    /// <summary>Called when the tunnel stayed closed even after dialing again; the Runner should connect to the API again.</summary>
    internal Action Stalled { get; set; } = () => { };

    internal Func<string, CancellationToken, Task<bool>>? OpenNext { get; set; }

    internal TimeSpan StallRedialAfter { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan StallReconnectAfter { get; set; } = TimeSpan.FromSeconds(40);
    internal TimeSpan StallCheckInterval { get; set; } = TimeSpan.FromSeconds(5);
    internal int OpenConnections => Volatile.Read(ref openConnections);

    /// <summary>Opens the tunnel connections, replacing any open ones (a new hub connection means a new API instance may be active).</summary>
    public Task StartAsync(string apiKey, CancellationToken cancellationToken)
        => StartAsync(new TunnelDial(BuildAddress(configService.BaseUrl, ConnectPath),
            new Dictionary<string, string> { ["X-API-Key"] = apiKey, ["RunnerId"] = configService.RunnerId }), cancellationToken);

    internal async Task StartAsync(TunnelDial dial, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await StopDialingAsync();
            await EnsureServerAsync(cancellationToken);
            var source = new CancellationTokenSource();
            dialing = source;
            dialLoops = Enumerable.Range(0, Math.Max(1, config.TunnelConnections))
                .Select(index => Task.Run(() => DialLoopAsync(index, dial, source.Token), CancellationToken.None))
                .ToArray();
            lastDial = dial;
            if (watching is null)
            {
                watching = new CancellationTokenSource();
                var token = watching.Token;
                _ = Task.Run(() => WatchAsync(token), CancellationToken.None);
            }
        }
        finally { gate.Release(); }
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        var watch = new RunnerTunnelStallWatch(StallRedialAfter, StallReconnectAfter);
        try
        {
            using var timer = new PeriodicTimer(StallCheckInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                switch (watch.Observe(OpenConnections, DateTimeOffset.UtcNow))
                {
                    case RunnerTunnelStallAction.RedialTunnel:
                        Logger.Warning("No tunnel connection is open; dialing the API again");
                        _ = Task.Run(RedialAsync, CancellationToken.None);
                        break;
                    case RunnerTunnelStallAction.ReconnectHub:
                        Logger.Warning("The tunnel stayed closed; connecting to the API again");
                        watching = null;
                        Stalled();
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RedialAsync()
    {
        try { if (lastDial is { } dial) await StartAsync(dial, CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Debug(ex, "Dialing the tunnel again failed"); }
    }

    /// <summary>Closes the tunnel connections; requests in flight on them end.</summary>
    public async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            watching?.Cancel();
            watching?.Dispose();
            watching = null;
            await StopDialingAsync();
        }
        finally { gate.Release(); }
    }

    private async Task StopDialingAsync()
    {
        if (dialing is null) return;
        dialing.Cancel();
        try { await Task.WhenAll(dialLoops).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        dialing.Dispose();
        dialing = null;
        dialLoops = [];
    }

    /// <summary>Serves HTTP/2 on an open tunnel connection. The dial loops call this with each socket they open.</summary>
    public async Task AcceptConnectionAsync(TunnelConnectionStream stream, CancellationToken cancellationToken)
    {
        await EnsureServerAsync(cancellationToken);
        listener.Enqueue(stream);
    }

    private async Task EnsureServerAsync(CancellationToken cancellationToken)
    {
        if (app is not null) return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton<IConnectionListenerFactory>(listener);
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Limits.Http2.InitialStreamWindowSize = config.Http2StreamWindowBytes;
            kestrel.Limits.Http2.InitialConnectionWindowSize = config.Http2ConnectionWindowBytes;
            kestrel.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
            kestrel.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(20);
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Listen(listener.EndPoint, endpoint => endpoint.Protocols = HttpProtocols.Http2);
        });
        var built = builder.Build();
        handler = new RunnerTunnelRequestHandler(
            built.Services.GetRequiredService<Yarp.ReverseProxy.Forwarder.IHttpForwarder>(), config, staticSitePublisher, appFiles, gatewaySecret)
        {
            TryBeginRequest = () => TryBeginRequest(),
            CompleteRequest = () => CompleteRequest(),
            OpenNext = OpenNext
        };
        built.UseWebSockets();
        built.Run(handler.HandleAsync);
        await built.StartAsync(cancellationToken);
        app = built;
    }

    // http(s)://host/ -> ws(s)://host/api/runner-tunnel/connect
    internal static Uri BuildAddress(string baseUrl, string path)
    {
        var uri = new UriBuilder(new Uri(baseUrl.TrimEnd('/') + "/" + path.TrimStart('/')));
        uri.Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        if (uri.Uri.IsDefaultPort) uri.Port = -1;
        return uri.Uri;
    }

    internal async Task<bool> OpenOnceAsync(TunnelDial dial, CancellationToken cancellationToken)
    {
        var opened = await Task.WhenAll(Enumerable.Range(0, Math.Max(1, config.TunnelConnections)).Select(async index =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    _ = ServeOnceAsync(await ConnectAsync(dial, cancellationToken));
                    return true;
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
                {
                    Logger.Debug(ex, "Tunnel connection {Index} does not reach the new API yet", index);
                    await Task.WhenAny(Task.Delay(500, cancellationToken));
                }
            }
            return false;
        }));
        return Array.TrueForAll(opened, open => open);
    }

    private async Task ServeOnceAsync(ClientWebSocket socket)
    {
        using (socket)
        {
            try { await ServeAsync(socket, disposed.Token); }
            catch (Exception ex) { Logger.Debug(ex, "A tunnel connection to the new API ended"); }
        }
    }

    private static async Task<ClientWebSocket> ConnectAsync(TunnelDial dial, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in dial.Headers) socket.Options.SetRequestHeader(name, value);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            await socket.ConnectAsync(dial.Address, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ServeAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        await using var stream = new TunnelConnectionStream(WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false));
        await AcceptConnectionAsync(stream, cancellationToken);
        await Task.WhenAny(stream.Closed, Task.Delay(Timeout.Infinite, cancellationToken));
    }

    private async Task DialLoopAsync(int index, TunnelDial dial, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = await ConnectAsync(dial, cancellationToken);
                failures = 0;
                Interlocked.Increment(ref openConnections);
                try
                {
                    Logger.Debug("Tunnel connection {Index} open", index);
                    await ServeAsync(socket, cancellationToken);
                }
                finally { Interlocked.Decrement(ref openConnections); }
                Logger.Debug("Tunnel connection {Index} ended", index);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                failures++;
                Logger.Debug(ex, "Tunnel connection {Index} failed (attempt {Failures})", index, failures);
            }

            // A short pause after a clean end, longer and jittered after repeated failures.
            var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures, 5))) + Random.Shared.NextDouble());
            try { await Task.Delay(failures == 0 ? TimeSpan.FromSeconds(1) : delay, cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await disposed.CancelAsync();
        if (app is not null) await app.DisposeAsync();
    }
}
