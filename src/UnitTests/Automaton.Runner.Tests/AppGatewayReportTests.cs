using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class AppGatewayReportTests
{
    private const string Server = "https://server.example";
    private static readonly ConcurrentQueue<(string? Gateway, string? KeyHash)> Reports = new();
    private static string? key;
    private readonly Guid runner = Guid.NewGuid();
    private DirectoryInfo folder = null!;
    private GatewayTunnelFile file = null!;
    private WebApplication server = null!;

    [SetUp]
    public async Task SetUp()
    {
        Reports.Clear();
        key = null;
        folder = Directory.CreateTempSubdirectory("gateway-report-");
        file = new GatewayTunnelFile(folder.FullName);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        server = builder.Build();
        server.MapHub<NewServer>("/new");
        server.MapHub<OldServer>("/old");
        await server.StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await server.DisposeAsync();
        folder.Delete(recursive: true);
    }

    [Test]
    public async Task TheFirstReportSavesAKeyAndLaterOnesKeepIt()
    {
        await using var hub = await ConnectAsync("/new");
        var gateway = "0123456789ab";
        var report = new AppGatewayReport(file, () => gateway, Serilog.Log.Logger);

        var sent = await Task.WhenAll(report.SendAsync(hub, Server, runner, default), report.SendAsync(hub, Server, runner, default));
        gateway = "ba9876543210";
        await report.SendAsync(hub, Server, runner, default);

        Assert.That(sent, Is.All.True);
        Assert.That(file.Read(), Is.EqualTo(new GatewayTunnelSettings(Server, runner, key!)));
        var hash = Hash(key!);
        Assert.That(Reports, Is.EqualTo(new (string?, string?)[] { ("0123456789ab", null), ("0123456789ab", hash), ("ba9876543210", hash) }));
    }

    [Test]
    public async Task AnOlderServerCountsAsReportedAndGivesNoKey()
    {
        await using var hub = await ConnectAsync("/old");
        Assert.That(await new AppGatewayReport(file, () => "0123456789ab", Serilog.Log.Logger).SendAsync(hub, Server, runner, default), Is.True);
        Assert.That(file.Read(), Is.Null);
    }

    [Test]
    public async Task ALostConnectionIsNotCountedAsReported()
    {
        await using var hub = await ConnectAsync("/new");
        await hub.StopAsync();
        Assert.That(async () => await new AppGatewayReport(file, () => null, Serilog.Log.Logger).SendAsync(hub, Server, runner, default), Throws.Exception);
    }

    private async Task<HubConnection> ConnectAsync(string path)
    {
        var hub = new HubConnectionBuilder().WithUrl(server.Urls.First() + path).Build();
        await hub.StartAsync();
        return hub;
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public sealed class OldServer : Hub;

    public sealed class NewServer : Hub
    {
        [HubMethodName(GatewayTunnelProtocol.ReportMethod)]
        public string? Report(string? gatewayId, string? keyHash)
        {
            Reports.Enqueue((gatewayId, keyHash));
            return key is not null && keyHash == Hash(key) ? null : key = Guid.NewGuid().ToString("N");
        }
    }
}
