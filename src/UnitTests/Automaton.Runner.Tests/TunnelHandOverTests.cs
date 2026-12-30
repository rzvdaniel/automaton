using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Yarp.ReverseProxy.Forwarder;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class TunnelHandOverTests
{
    private const string Port = "AUTOMATON_RUNTIME_HTTP_PORT";
    private readonly string database = Guid.NewGuid().ToString("N");
    private readonly string gatewayId = GatewayTunnel.GatewayId;
    private DirectoryInfo folder = null!;
    private WebApplication app = null!;
    private WebApplication front = null!;
    private WebApplication oldApi = null!;
    private WebApplication newApi = null!;
    private HttpClient visitor = null!;
    private string? portBefore;
    private volatile string current = null!;
    private volatile string? next;

    [SetUp]
    public async Task SetUp()
    {
        GatewayTunnel.GatewayId = "0123456789ab";
        folder = Directory.CreateTempSubdirectory("tunnel-hand-over-");
        var port = FreePort();
        portBefore = Environment.GetEnvironmentVariable(Port);
        Environment.SetEnvironmentVariable(Port, port.ToString());
        app = Create($"http://127.0.0.1:{port}");
        app.Run(context => context.Response.WriteAsync("the app"));
        await app.StartAsync();
        (oldApi, newApi) = (await StartApiAsync("old"), await StartApiAsync("new"));
        front = await StartFrontAsync();
        current = oldApi.Urls.First();
        visitor = new HttpClient { BaseAddress = new Uri(front.Urls.First()), Timeout = TimeSpan.FromSeconds(10) };
    }

    [TearDown]
    public async Task TearDown()
    {
        visitor.Dispose();
        foreach (var server in new[] { front, oldApi, newApi, app })
        {
            await StopAsync(server);
            await server.DisposeAsync();
        }
        Environment.SetEnvironmentVariable(Port, portBefore);
        GatewayTunnel.GatewayId = gatewayId;
        folder.Delete(recursive: true);
    }

    [Test]
    public async Task AnAppOnAnotherMachineAnswersEveryVisitWhileTheApiIsReplaced()
    {
        var machine = await AddMachineAsync();
        new GatewayTunnelFile(folder.FullName).Write(new GatewayTunnelSettings(front.Urls.First(), machine, await KeyAsync(machine)));
        var registry = new RunnerRuntimeRegistry();
        registry.Register(Guid.NewGuid(), Guid.NewGuid(), 80, "app");
        new GatewayRouteWriter(Path.Combine(folder.FullName, "routes.json"), registry, (_, _) => false, NullLogger.Instance).Sync();
        var routes = new GatewayRouteLoader(Path.Combine(folder.FullName, "routes.json"), registry, NullLogger<GatewayRouteLoader>.Instance);
        routes.Load();
        using var gateway = new GatewayTunnel(new GatewayTunnelFile(folder.FullName), routes, NullLogger<GatewayTunnel>.Instance);
        await gateway.StartAsync(default);
        await UntilAnsweredAsync(machine);

        var answers = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var visits = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                answers.Add(await VisitAsync(machine));
                await Task.Delay(10);
            }
        })).ToArray();

        next = newApi.Urls.First();
        Assert.That(await HandOver(oldApi).OpenAsync(default), Does.StartWith("1 of 1 "));
        (current, next) = (next, null);
        await Task.Delay(500);
        HandOver(oldApi).Release();
        await StopAsync(oldApi);
        var tunnels = newApi.Services.GetRequiredService<RunnerTunnelRegistry>();
        await Task.Delay(TimeSpan.FromSeconds(4));
        await stop.CancelAsync();
        await Task.WhenAll(visits);
        Assert.That(tunnels.GatewayCarriesApps(machine));
        await gateway.StopAsync(default);

        Assert.That(answers.Distinct(), Is.EquivalentTo(new[] { "OK the app old", "OK the app new" }));
    }

    [Test]
    public async Task AnOlderRunnerAndASilentGatewayDoNotHoldTheUpdateAndReconnectAfterIt()
    {
        var (older, silent) = (await AddMachineAsync(), await AddMachineAsync());
        await using var olderTunnel = Tunnel();
        await using var silentTunnel = Tunnel();
        silentTunnel.OpenNext = async (_, _) =>
        {
            await Task.Delay(Timeout.Infinite);
            return true;
        };
        foreach (var (machine, tunnel) in new[] { (older, olderTunnel), (silent, silentTunnel) })
        {
            await tunnel.StartAsync(Dial(machine, await KeyAsync(machine)), default);
            await UntilAnsweredAsync(machine);
        }

        next = newApi.Urls.First();
        var handOver = HandOver(oldApi);
        handOver.OpenLimit = TimeSpan.FromSeconds(2);
        var watch = Stopwatch.StartNew();
        Assert.That(await handOver.OpenAsync(default), Does.StartWith("0 of 2 "));
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)));
        (current, next) = (next, null);
        handOver.Release();

        await UntilAnsweredAsync(older, "new");
        await UntilAnsweredAsync(silent, "new");
    }

    private static TunnelHandOver HandOver(WebApplication api) => api.Services.GetRequiredService<TunnelHandOver>();

    private RunnerTunnel Tunnel() => new(null!, Options.Create(new TunnelForwarderConfig { RuntimeGatewayUrl = app.Urls.First() }), gatewaySecret: "secret");

    private TunnelDial Dial(Guid machine, string key) => new(RunnerTunnel.BuildAddress(front.Urls.First(), GatewayTunnelProtocol.Route), new Dictionary<string, string>
    {
        [GatewayTunnelProtocol.RunnerIdHeader] = machine.ToString("D"), [GatewayTunnelProtocol.GatewayIdHeader] = GatewayTunnel.GatewayId, [GatewayTunnelProtocol.KeyHeader] = key
    });

    private async Task<string> VisitAsync(Guid machine)
    {
        try
        {
            using var response = await visitor.GetAsync($"/runtime-tunnel/{machine:D}");
            return $"{response.StatusCode} {await response.Content.ReadAsStringAsync()} {response.Headers.GetValues("X-Api").Single()}";
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException) { return exception.Message; }
    }

    private async Task UntilAnsweredAsync(Guid machine, string by = "old")
    {
        var answer = string.Empty;
        for (var attempt = 0; attempt < 150 && answer != $"OK the app {by}"; attempt++)
        {
            answer = await VisitAsync(machine);
            await Task.Delay(100);
        }
        Assert.That(answer, Is.EqualTo($"OK the app {by}"));
    }

    private async Task<Guid> AddMachineAsync()
    {
        await using var scope = oldApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = Guid.NewGuid();
        db.Runners.Add(new Automaton.Api.Entities.Runner
        {
            Id = id, Name = id.ToString(), Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
            ApiKey = new ApiKey { Id = Guid.NewGuid(), Name = "Runner", HashedKey = id.ToString(), KeyPrefix = "test", IsActive = true }
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<string> KeyAsync(Guid machine)
    {
        await using var scope = oldApi.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<GatewayTunnelKeyService>().ReportAsync(machine, GatewayTunnel.GatewayId, null, default))!;
    }

    private async Task<WebApplication> StartApiAsync(string name)
    {
        var api = Create("http://127.0.0.1:0", services =>
        {
            services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(database));
            services.AddSingleton<RunnerTunnelRegistry>().AddSingleton<TunnelHandOver>().AddScoped<GatewayTunnelKeyService>().AddAuthorization();
            services.AddSingleton<TunnelLongLivedLimiter>().AddSingleton<RuntimeTunnelRequestSender>();
        });
        api.UseWebSockets();
        api.MapGatewayTunnel();
        api.Map("/runtime-tunnel/{machine:guid}", (HttpContext context, RuntimeTunnelRequestSender sender, Guid machine) =>
        {
            context.Response.Headers["X-Api"] = name;
            return sender.ProxyAsync(context, Guid.NewGuid(), Guid.NewGuid(), new Automaton.Api.Entities.Runner { Id = machine }, string.Empty, staticSite: false);
        });
        await api.StartAsync();
        return api;
    }

    private async Task<WebApplication> StartFrontAsync()
    {
        var proxy = Create("http://127.0.0.1:0");
        var forwarder = proxy.Services.GetRequiredService<IHttpForwarder>();
        var client = new HttpMessageInvoker(new SocketsHttpHandler { UseProxy = false, UseCookies = false });
        proxy.UseWebSockets();
        proxy.Run(async context =>
        {
            var leaving = context.Request.Headers[GatewayTunnelProtocol.LeavingApiHeader].ToString().Length > 0;
            await forwarder.SendAsync(context, leaving && next is { } target ? target : current, client);
        });
        await proxy.StartAsync();
        return proxy;
    }

    private static WebApplication Create(string url, Action<IServiceCollection>? add = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        builder.Services.AddHttpForwarder();
        add?.Invoke(builder.Services);
        return builder.Build();
    }

    private static async Task StopAsync(WebApplication server)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await server.StopAsync(limit.Token); }
        catch (OperationCanceledException) { }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
