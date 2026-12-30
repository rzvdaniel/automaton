using System.Net.WebSockets;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Automaton.Api.Tests;

[TestFixture, NonParallelizable]
public sealed class GatewayTunnelTests
{
    private const string Gateway = "0123456789ab";
    private RunnerTunnelRegistry registry = null!;
    private string database = null!;
    private WebApplication api = null!;
    private Guid runner;
    private Guid otherRunner;

    [SetUp]
    public async Task SetUp()
    {
        GatewayTunnelEndpoint.CheckInterval = TimeSpan.FromMilliseconds(100);
        database = Guid.NewGuid().ToString("N");
        await StartServerAsync();
        (runner, otherRunner) = (await AddRunnerAsync(), await AddRunnerAsync());
    }

    private async Task StartServerAsync()
    {
        registry = new RunnerTunnelRegistry();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(database));
        builder.Services.AddSingleton(registry).AddSingleton<TunnelHandOver>();
        builder.Services.AddScoped<GatewayTunnelKeyService>();
        builder.Services.AddAuthorization();
        api = builder.Build();
        api.Use((context, next) =>
        {
            if (context.Request.Headers.ContainsKey("From-Outside")) context.Connection.LocalIpAddress = System.Net.IPAddress.Parse("172.18.0.5");
            return next(context);
        });
        api.UseRouting();
        api.UseWebSockets();
        api.MapGatewayTunnel();
        api.MapTunnelHandOver();
        await api.StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        GatewayTunnelEndpoint.CheckInterval = TimeSpan.FromSeconds(30);
        await api.DisposeAsync();
    }

    [Test]
    public async Task TheKeyOpensTheTunnelOfItsOwnMachineOnly()
    {
        var key = await ReportAsync(runner, Gateway);
        await ReportAsync(otherRunner, Gateway);

        using (await ConnectAsync(runner, key)) await UntilAsync(() => registry.GatewayCarriesApps(runner));
        Assert.That(registry.IsConnected(runner), Is.False, "a gateway is not the Runner");
        Assert.That(registry.TryAcquire(runner), Is.Null, "files and commands never go to a gateway");
        foreach (var (machine, tried) in new[] { (otherRunner, key), (runner, "wrong"), (runner, ""), (Guid.NewGuid(), key) })
            Assert.That(async () => await ConnectAsync(machine, tried), Throws.TypeOf<WebSocketException>().With.Message.Contains("401"));
    }

    [TestCase("removed")]
    [TestCase("key off")]
    [TestCase("key expired")]
    [TestCase("replaced")]
    public async Task AKeyThatEndsClosesTheOpenTunnelAndOpensNoOther(string how)
    {
        var key = await ReportAsync(runner, Gateway);
        using var socket = await ConnectAsync(runner, key);
        await UntilAsync(() => registry.GatewayCarriesApps(runner));

        if (how == "replaced") Assert.That(await ReportAsync(runner, Gateway, keyHash: "lost"), Is.Not.Null.And.Not.EqualTo(key));
        else
            await ChangeAsync(async db =>
            {
                var row = await db.Runners.Include(item => item.ApiKey).SingleAsync(item => item.Id == runner);
                if (how == "removed") db.Runners.Remove(row);
                else if (how == "key off") row.ApiKey!.IsActive = false;
                else row.ApiKey!.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            });

        await UntilAsync(() => !registry.GatewayCarriesApps(runner));
        Assert.That(async () => await ConnectAsync(runner, key), Throws.TypeOf<WebSocketException>());
    }

    [Test]
    public async Task AfterAServerRestartTheGatewayCarriesAppsBeforeTheRunnerIsBack()
    {
        var key = await ReportAsync(runner, Gateway);
        await api.DisposeAsync();
        await StartServerAsync();
        Assert.That(registry.GatewayCarriesApps(runner), Is.False);

        using var socket = await ConnectAsync(runner, key);
        await UntilAsync(() => registry.GatewayCarriesApps(runner));
        using var lease = registry.TryAcquireForApps(runner);
        Assert.That(lease, Is.Not.Null);
    }

    [Test]
    public async Task TheApiThatIsBeingReplacedRefusesTheTunnelMeantForTheNewOne()
    {
        var key = await ReportAsync(runner, Gateway);
        Assert.That(async () => await ConnectAsync(runner, key, registry.ApiId), Throws.TypeOf<WebSocketException>().With.Message.Contains("409"));
        using var socket = await ConnectAsync(runner, key, "another");
        await UntilAsync(() => registry.GatewayCarriesApps(runner));
    }

    [Test]
    public async Task OnlyTheServerItselfCanMoveTunnels()
    {
        using var client = new HttpClient { BaseAddress = new Uri(api.Urls.First()) };
        Assert.That(await client.GetStringAsync(TunnelHandOverEndpoint.Route), Is.EqualTo("ready"));
        using var opened = await client.PostAsync(TunnelHandOverEndpoint.Route + "/open", null);
        Assert.That(await opened.Content.ReadAsStringAsync(), Does.StartWith("0 of 0 "));
        client.DefaultRequestHeaders.Add("From-Outside", "yes");
        foreach (var (method, path) in new[] { (HttpMethod.Get, ""), (HttpMethod.Post, "/open"), (HttpMethod.Post, "/release") })
        {
            using var refused = await client.SendAsync(new HttpRequestMessage(method, TunnelHandOverEndpoint.Route + path));
            Assert.That(refused.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound), path);
        }
    }

    [Test]
    public async Task AKeyThatStillWorksIsKeptAndIsStoredAsAHashOnly()
    {
        var key = await ReportAsync(runner, Gateway);
        Assert.That(await ReportAsync(runner, "ba9876543210", GatewayTunnelKeyService.Hash(key!)), Is.Null);
        await ChangeAsync(async db =>
        {
            var row = await db.Runners.SingleAsync(item => item.Id == runner);
            Assert.That((row.GatewayId, row.GatewayKeyHash), Is.EqualTo(("ba9876543210", GatewayTunnelKeyService.Hash(key!))));
        });
        Assert.That(await ReportAsync(otherRunner, null), Is.Null, "no gateway, no key");
    }

    [Test]
    public void VisitsGoToTheNamedGatewayThenTheRunnerThenAnotherGateway()
    {
        var tunnels = new RunnerTunnelRegistry();
        var machine = Guid.NewGuid();
        TunnelConnectionStream Add(string? gatewayId)
        {
            var stream = new TunnelConnectionStream(new MemoryStream());
            tunnels.Add(machine, stream, out _, gatewayId: gatewayId);
            return stream;
        }
        HttpMessageInvoker? Used() { using var lease = tunnels.TryAcquireForApps(machine); return lease?.Invoker; }

        Add("old");
        Assert.That(Used(), Is.Null, "a gateway the Runner has not named gets no visits");
        tunnels.UseGateway(machine, "old");
        var old = Used();
        var next = Add("new");
        Assert.That(Used(), Is.SameAs(old));
        tunnels.UseGateway(machine, "new");
        var used = Used();
        Assert.That(used, Is.Not.Null.And.Not.SameAs(old));
        next.Dispose();
        Assert.That(Used(), Is.SameAs(old), "the last gateway that is left");
        Add(null);
        using var runners = tunnels.TryAcquire(machine);
        Assert.That(Used(), Is.SameAs(runners!.Invoker));
        tunnels.UseGateway(machine, null);
        Assert.That(Used(), Is.SameAs(runners.Invoker));
    }

    private async Task<Guid> AddRunnerAsync()
    {
        var id = Guid.NewGuid();
        await ChangeAsync(db =>
        {
            db.Runners.Add(new Runner
            {
                Id = id, Name = id.ToString(), Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
                ApiKey = new ApiKey { Id = Guid.NewGuid(), Name = "Runner", HashedKey = id.ToString(), KeyPrefix = "test", IsActive = true }
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private async Task ChangeAsync(Func<ApplicationDbContext, Task> change)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    private async Task<string?> ReportAsync(Guid machine, string? gatewayId, string? keyHash = null)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GatewayTunnelKeyService>().ReportAsync(machine, gatewayId, keyHash, default);
    }

    private async Task<ClientWebSocket> ConnectAsync(Guid machine, string? key, string? leaving = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(GatewayTunnelProtocol.RunnerIdHeader, machine.ToString());
        socket.Options.SetRequestHeader(GatewayTunnelProtocol.GatewayIdHeader, Gateway);
        if (!string.IsNullOrEmpty(key)) socket.Options.SetRequestHeader(GatewayTunnelProtocol.KeyHeader, key);
        if (leaving is not null) socket.Options.SetRequestHeader(GatewayTunnelProtocol.LeavingApiHeader, leaving);
        await socket.ConnectAsync(new Uri(api.Urls.First().Replace("http:", "ws:") + GatewayTunnelProtocol.Route), default);
        return socket;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(50);
        Assert.That(condition(), Is.True, "not in time");
    }
}
