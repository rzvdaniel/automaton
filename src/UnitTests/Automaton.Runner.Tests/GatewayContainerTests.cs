using System.Net;
using System.Net.WebSockets;
using System.Text;
using Automaton.Runner.Console.Services;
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
        var writer = new GatewayRouteWriter(Path.Combine(folder.FullName, "routes.json"), registry, (_, _) => false, NullLogger.Instance);
        try
        {
            await Docker("network", "create", name);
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
            foreach (var container in new[] { name, $"{name}-v1", $"{name}-v2" }) await AppNetworkServiceTests.Docker("rm", "-f", container);
            await AppNetworkServiceTests.Docker("network", "rm", name);
            folder.Delete(recursive: true);
        }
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
