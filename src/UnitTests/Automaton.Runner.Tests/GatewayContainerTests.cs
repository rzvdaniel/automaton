using System.Net;
using System.Net.WebSockets;
using System.Text;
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
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class GatewayContainerTests
{
    private const string Secret = "gateway-secret-of-the-container-test";

    [Test]
    public async Task RealDocker_TheGatewayCommandCarriesAppsWithoutDockerRootOrARunner()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Needs Linux containers.");
            return;
        }
        if (Environment.GetEnvironmentVariable("CI") is null && !File.Exists("/var/run/docker.sock")) Assert.Ignore("Docker is not available on this host.");
        var name = $"automaton-gateway-test-{Guid.NewGuid():N}";
        var (app, target) = (Guid.NewGuid(), Guid.NewGuid());
        var folder = Directory.CreateTempSubdirectory("gateway-routes-");
        File.SetUnixFileMode(folder.FullName, (UnixFileMode)Convert.ToInt32("755", 8));
        var runner = AppContext.BaseDirectory.Replace("/UnitTests/Automaton.Runner.Tests/", "/Automaton.Runner/", StringComparison.Ordinal);
        Assert.That(File.Exists(Path.Combine(runner, "automaton-runner.dll")), runner);
        var registry = new RunnerRuntimeRegistry();
        var (site, release) = (Guid.NewGuid(), Guid.NewGuid());
        var releases = new Dictionary<Guid, Guid> { [site] = release };
        var writer = new GatewayRouteWriter(Path.Combine(folder.FullName, "routes.json"), registry, (_, _) => false, NullLogger.Instance,
            () => new(releases, new($"{name}-sites.{name}", 8080)));
        try
        {
            await Docker("network", "create", name);
            await Docker("create", "--name", $"{name}-sites", "--network", name, "nginx:alpine");
            var siteFolder = Directory.CreateDirectory(Path.Combine(folder.FullName, "sites", site.ToString("D"), release.ToString("D")));
            await File.WriteAllTextAsync(Path.Combine(siteFolder.FullName, "index.html"), "a static site");
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "default.conf"), MachineStaticSitePublisher.BuildNginxConfiguration(releases, 8080));
            await Docker("cp", Path.Combine(folder.FullName, "sites"), $"{name}-sites:/sites");
            await Docker("cp", Path.Combine(folder.FullName, "default.conf"), $"{name}-sites:/etc/nginx/conf.d/default.conf");
            await Docker("start", $"{name}-sites");
            foreach (var version in new[] { "v1", "v2" })
                await Docker("run", "-d", "--name", $"{name}-{version}", "--network", name, "-e", $"NAME={version}", "python:3-alpine", "python", "-c", RunnerRuntimeGatewayServiceTests.AppServer);
            registry.Register(app, target, 8080, $"{name}-v1");
            writer.Sync();
            await Docker("run", "-d", "--name", name, "--network", name, "-p", "127.0.0.1::8080",
                "--read-only", "--tmpfs", "/tmp", "--user", "1000:1000", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                "-v", $"{runner}:/app:ro", "-v", $"{folder.FullName}:/routes:ro", "-w", "/app",
                "-e", $"{RunnerGatewayAccess.SecretEnvironmentVariable}={Secret}", "-e", $"{GatewayRouteFile.PathEnvironmentVariable}=/routes/routes.json",
                "mcr.microsoft.com/dotnet/aspnet:10.0", "dotnet", "automaton-runner.dll", "gateway");
            var address = (await Docker("port", name, "8080")).Trim();
            using var client = new HttpClient { BaseAddress = new Uri($"http://{address}") };
            var path = $"/apps/{app:D}/targets/{target:D}/";
            await UntilAsync(async () => (await client.GetAsync("/ready")).IsSuccessStatusCode, name);

            using (var refused = await client.GetAsync(path)) Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            client.DefaultRequestHeaders.Add(RunnerGatewayAccess.SecretHeader, Secret);
            Assert.That(await client.GetStringAsync(path), Is.EqualTo("v1"));
            await UntilAsync(async () => await client.GetStringAsync($"/sites/{site:D}/") == "a static site", name);
            using (var missing = await client.GetAsync($"/sites/{site:D}/missing")) Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader(RunnerGatewayAccess.SecretHeader, Secret);
            await socket.ConnectAsync(new Uri($"ws://{address}{path}live"), default);
            var buffer = new byte[64];
            var frame = await socket.ReceiveAsync(buffer, default);
            Assert.That(Encoding.UTF8.GetString(buffer, 0, frame.Count), Is.EqualTo("v1"));

            registry.Register(app, target, 8080, $"{name}-v2");
            var version2 = writer.Sync();
            await UntilAsync(async () => (await client.GetStringAsync("/gateway-routes")).Contains(version2.ToString()!), name);
            Assert.That(await client.GetStringAsync(path), Is.EqualTo("v2"));
        }
        finally
        {
            foreach (var container in new[] { name, $"{name}-v1", $"{name}-v2", $"{name}-sites" }) await AppNetworkServiceTests.Docker("rm", "-f", container);
            await AppNetworkServiceTests.Docker("network", "rm", name);
            folder.Delete(recursive: true);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RealDocker_VisitorsAreAnsweredThroughADeployWhileTheRunnerIsAwayAndWhileTheGatewayIsReplaced(bool throughTheTunnel)
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Needs Linux containers.");
        if (Environment.GetEnvironmentVariable("CI") is null && !File.Exists("/var/run/docker.sock")) Assert.Ignore("Docker is not available on this host.");
        var (app, target) = (Guid.NewGuid(), Guid.NewGuid());
        var installation = $"sh_{Guid.NewGuid():N}";
        var gateway = $"automaton-gateway-{installation[3..]}";
        var folder = Directory.CreateTempSubdirectory("gateway-routes-");
        var routes = Directory.CreateDirectory(Path.Combine(folder.FullName, "gateway"));
        foreach (var directory in new[] { folder, routes }) File.SetUnixFileMode(directory.FullName, (UnixFileMode)Convert.ToInt32("755", 8));
        var runner = AppContext.BaseDirectory.Replace("/UnitTests/Automaton.Runner.Tests/", "/Automaton.Runner/", StringComparison.Ordinal);
        await Docker("network", "create", gateway);
        var environment = new Dictionary<string, string?>
        {
            ["AUTOMATON_RUNNER_INSTALLATION_ID"] = installation, ["AUTOMATON_RUNNER_ID"] = Guid.NewGuid().ToString(), [RunnerGatewayAccess.SecretEnvironmentVariable] = Secret,
            ["AUTOMATON_RUNTIME_HOST_ADDRESS"] = (await Docker("network", "inspect", "-f", "{{range .IPAM.Config}}{{.Gateway}}{{end}}", gateway)).Trim()
        };
        var before = environment.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var (name, value) in environment) Environment.SetEnvironmentVariable(name, value);
        Task<Automaton.Core.Models.InfrastructureCommandResponse> Execute(IReadOnlyList<string> arguments, TimeSpan _, CancellationToken __) => AppNetworkServiceTests.Docker([.. arguments.Skip(1)]);
        var networks = new AppNetworkService(Execute);
        var registry = new RunnerRuntimeRegistry();
        const string image = "mcr.microsoft.com/dotnet/aspnet:10.0";
        await Docker("pull", "-q", image);
        var setup = new AppGatewaySetup(image, gateway, ["-v", $"{runner}:/app:ro", "-v", $"{routes.FullName}:/routes:ro"], new GatewayFallback("192.0.2.1", 8080),
            (await Docker("image", "inspect", "-f", "{{.Id}}", image)).Trim());
        await using var server = throughTheTunnel ? await TunnelServer.StartAsync(environment["AUTOMATON_RUNTIME_HOST_ADDRESS"]!, routes.FullName) : null;
        string? address = null;
        async Task<bool> ReportAsync(AppGatewayService its)
        {
            if (server is not null) await server.ReportAsync(its.CurrentId);
            Volatile.Write(ref address, its.CurrentUrl);
            return true;
        }
        AppGatewayService NewRunner(AppGatewaySetup its, RunnerRuntimeRegistry apps, bool pending)
        {
            AppGatewayService created = null!;
            return created = new AppGatewayService(new AppGatewayContainer(Execute, _ => Task.FromResult<AppGatewaySetup?>(its)),
                new GatewayRouteWriter(Path.Combine(routes.FullName, "routes.json"), apps, (_, _) => pending, NullLogger.Instance), networks,
                _ => ReportAsync(created), NullLogger.Instance, () => true);
        }
        using var service = NewRunner(setup, registry, pending: false);
        try
        {
            var network = await networks.CreateOrFindAsync(app, target, default);
            Task Start(string version) => Docker("run", "-d", "--name", $"{gateway}-{version}", "--network", network, "-e", $"NAME={version}", "python:3-alpine", "python", "-c", RunnerRuntimeGatewayServiceTests.AppServer);
            await Start("v1");
            registry.Register(app, target, 8080, $"{gateway}-v1");
            await service.StartAsync(default);
            await UntilAsync(() => Task.FromResult(Volatile.Read(ref address) is not null), gateway);
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add(RunnerGatewayAccess.SecretHeader, Secret);
            var path = $"/apps/{app:D}/targets/{target:D}/";
            string Page() => (server?.Url ?? Volatile.Read(ref address)) + path;
            await UntilAsync(async () => await client.GetStringAsync(Page()) == "v1", gateway);

            await Start("v2");
            await Task.Delay(2000);
            using var stop = new CancellationTokenSource();
            var answered = 0;
            var visits = Task.Run(async () =>
            {
                var answers = new List<(string Text, TimeSpan Took)>();
                while (!stop.IsCancellationRequested) { var started = System.Diagnostics.Stopwatch.StartNew(); answers.Add((await client.GetStringAsync(Page()), started.Elapsed)); Interlocked.Increment(ref answered); await Task.Delay(20); }
                return answers;
            });
            await Task.Delay(500);
            registry.Register(app, target, 8080, $"{gateway}-v2");
            await service.WaitUntilSwitchedAsync(default);
            await Docker("rm", "-f", $"{gateway}-v1");
            await Task.Delay(500);
            await service.StopAsync(default);
            registry.Remove(app, target);
            var beforeStop = Volatile.Read(ref answered);
            await Task.Delay(1000);
            Assert.That(Volatile.Read(ref answered) - beforeStop, Is.GreaterThan(3), "answered while the Runner is away");

            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader(RunnerGatewayAccess.SecretHeader, Secret);
            await socket.ConnectAsync(new Uri(Page().Replace("http:", "ws:")), default);
            await socket.ReceiveAsync(new byte[64], default);
            var closed = socket.ReceiveAsync(new byte[64], default);
            var old = address;
            using var upgraded = NewRunner(setup with { ImageId = "sha256:newer" }, new RunnerRuntimeRegistry(), pending: true);
            await upgraded.StartAsync(default);
            await UntilAsync(() => Task.FromResult(Volatile.Read(ref address) != old), gateway);
            await UntilAsync(async () => (await AppNetworkServiceTests.Docker("container", "inspect", $"{gateway}-previous")).Success, gateway);
            await Task.Delay(500);
            await upgraded.StopAsync(default);
            Assert.That(upgraded.Problem, Is.Null);
            Assert.That(closed.IsCompleted, Is.False, "an open connection stays with the old gateway");
            stop.Cancel();
            var seen = await visits;
            Assert.That(service.CurrentUrl, Is.Not.Null, "the gateway took the route in time");
            foreach (var version in new[] { "v1", "v2" }) Assert.That(seen.Count(visit => visit.Text == version), Is.GreaterThan(3), version);
            Assert.That(seen.Max(visit => visit.Took), Is.LessThan(TimeSpan.FromSeconds(1)), "no visitor waits");
            Assert.That(seen.Select(visit => visit.Text).Distinct(), Is.EqualTo(new[] { "v1", "v2" }));
        }
        finally
        {
            foreach (var container in new[] { gateway, $"{gateway}-next", $"{gateway}-previous", $"{gateway}-v1", $"{gateway}-v2" }) await AppNetworkServiceTests.Docker("rm", "-f", container);
            await AppNetworkServiceTests.Docker("network", "rm", AppNetworkService.NetworkName(app, target));
            await AppNetworkServiceTests.Docker("network", "rm", gateway);
            foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value);
            folder.Delete(recursive: true);
        }
    }

    private sealed class TunnelServer(WebApplication api, Guid runner, string url, string folder) : IAsyncDisposable
    {
        private readonly GatewayTunnelFile file = new(folder);

        public string Url { get; } = $"{url}/runtime-tunnel";

        public static async Task<TunnelServer> StartAsync(string host, string folder)
        {
            var (runner, database) = (Guid.NewGuid(), Guid.NewGuid().ToString("N"));
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://{host}:0");
            builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(database));
            builder.Services.AddSingleton<RunnerTunnelRegistry>().AddScoped<GatewayTunnelKeyService>().AddAuthorization().AddHttpForwarder();
            builder.Services.AddSingleton<TunnelLongLivedLimiter>().AddSingleton<RuntimeTunnelRequestSender>();
            var api = builder.Build();
            api.UseWebSockets();
            api.MapGatewayTunnel();
            api.Map("/runtime-tunnel/apps/{app:guid}/targets/{target:guid}/{**path}", (HttpContext context, RuntimeTunnelRequestSender sender, Guid app, Guid target, string? path)
                => sender.ProxyAsync(context, app, target, new Automaton.Api.Entities.Runner { Id = runner }, path ?? string.Empty, staticSite: false));
            await using (var scope = api.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.Runners.Add(new Automaton.Api.Entities.Runner
                {
                    Id = runner, Name = "tunnel only", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
                    ApiKey = new ApiKey { Id = Guid.NewGuid(), Name = "Runner", HashedKey = "hash", KeyPrefix = "test", IsActive = true }
                });
                await db.SaveChangesAsync();
            }
            await api.StartAsync();
            return new TunnelServer(api, runner, api.Urls.First(), folder);
        }

        public async Task ReportAsync(string? gatewayId)
        {
            await using var scope = api.Services.CreateAsyncScope();
            var key = await scope.ServiceProvider.GetRequiredService<GatewayTunnelKeyService>().ReportAsync(runner, gatewayId, file.KeyHash(url, runner), default);
            if (key is null) return;
            file.Write(new GatewayTunnelSettings(url, runner, key));
            File.SetUnixFileMode(Path.Combine(folder, "tunnel.json"), (UnixFileMode)Convert.ToInt32("644", 8));
        }

        public ValueTask DisposeAsync() => api.DisposeAsync();
    }

    private static async Task<string> Docker(params string[] arguments)
    {
        var result = await AppNetworkServiceTests.Docker(arguments);
        Assert.That(result.Success, result.Error);
        return result.Output;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string container)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try { if (await condition()) return; }
            catch (HttpRequestException) { }
            await Task.Delay(200);
        }
        var logs = await AppNetworkServiceTests.Docker("logs", container);
        Assert.Fail($"The gateway did not get there: {logs.Output}{logs.Error}");
    }
}
