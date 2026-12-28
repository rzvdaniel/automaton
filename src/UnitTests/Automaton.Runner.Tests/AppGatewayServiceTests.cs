using System.Net;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class AppGatewayServiceTests
{
    private const string Installation = "sh_0123456789abcdef0123456789abcdef";
    private const string Secret = "gateway-secret-of-the-service-test";
    private static readonly Guid App = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();
    private readonly Dictionary<string, string?> before = [];
    private DirectoryInfo folder = null!;
    private string file = null!;
    private RunnerRuntimeRegistry registry = null!;
    private FakeDocker docker = null!;
    private List<string?> reported = null!;
    private AppGatewayService service = null!;
    private bool on;
    private bool serverHears;

    [SetUp]
    public void SetUp()
    {
        foreach (var (name, value) in new Dictionary<string, string?>
        {
            ["AUTOMATON_RUNNER_INSTALLATION_ID"] = Installation, ["AUTOMATON_RUNNER_ID"] = Guid.NewGuid().ToString(),
            [RunnerGatewayAccess.SecretEnvironmentVariable] = Secret, ["AUTOMATON_RUNTIME_HOST_ADDRESS"] = "172.30.0.1"
        })
        {
            before[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
        folder = Directory.CreateTempSubdirectory("app-gateway-");
        file = Path.Combine(folder.FullName, "gateway", "routes.json");
        registry = new RunnerRuntimeRegistry();
        docker = new FakeDocker(file);
        reported = [];
        on = serverHears = true;
        RunnerLogRoute.Clear();
        service = Service();
    }

    [TearDown]
    public void TearDown()
    {
        service.Dispose();
        docker.Dispose();
        folder.Delete(recursive: true);
        foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value);
    }

    private AppGatewayService Service(bool pending = false)
    {
        AppGatewayService created = null!;
        created = new AppGatewayService(
            new AppGatewayContainer(docker.Execute, _ => Task.FromResult<AppGatewaySetup?>(new("sha256:runner", "runner-net", ["--mount", "routes"], new GatewayFallback("172.30.0.1", 22158)))),
            new GatewayRouteWriter(file, registry, (_, _) => pending, NullLogger.Instance),
            new AppNetworkService((arguments, _, token) => docker.Execute(arguments, default, token)),
            _ => { reported.Add(created.CurrentUrl); return Task.FromResult(serverHears); },
            NullLogger.Instance, () => on)
        { SwitchTimeout = TimeSpan.FromMilliseconds(500), RouteChangeTime = TimeSpan.Zero };
        return created;
    }

    [Test]
    public async Task TheServerHearsTheGatewaysAddressOnceItAnswersWithTheCurrentRoutes()
    {
        registry.Register(App, Target, 8080, "app-v1");
        await service.RunOnceAsync(check: true, default);

        Assert.That(reported, Is.EqualTo(new[] { docker.Url }));
        var run = docker.Calls.Single(call => call.StartsWith("docker run", StringComparison.Ordinal));
        foreach (var part in new[] { "--read-only", "--cap-drop ALL", "--user 1000", "no-new-privileges", "--memory 512m", "--env AUTOMATON_GATEWAY_SECRET --env", "sha256:runner dotnet /app/automaton-runner.dll gateway" })
            Assert.That(run, Does.Contain(part));
        Assert.That(string.Join('\n', docker.Calls), Does.Not.Contain(Secret).And.Not.Contain("docker.sock"));
        Assert.That(docker.Calls.FindIndex(call => call.StartsWith("docker network connect", StringComparison.Ordinal)), Is.GreaterThan(0), "joined before the route is written");

        await service.RunOnceAsync(check: true, default);
        await service.RunOnceAsync(check: false, default);
        Assert.That(reported, Has.Count.EqualTo(1));
        Assert.That(docker.Calls.Count(call => call.StartsWith("docker network connect", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task AnAppTheGatewayCannotJoinStaysWithTheRunner()
    {
        docker.NetworksExist = false;
        registry.Register(App, Target, 8080, "app");
        await service.RunOnceAsync(check: true, default);
        var routes = GatewayRouteFile.Parse(File.ReadAllText(file));
        Assert.That(routes.Routes, Is.Empty);
        Assert.That(routes.Fallback, Is.EqualTo(new GatewayFallback("172.30.0.1", 22158)));
        Assert.That(reported, Is.EqualTo(new[] { docker.Url }));
    }

    [Test]
    public async Task ADeployWaitsForTheNewRouteAndGoesBackToTheRunnerWhenTheGatewayDoesNotTakeIt()
    {
        registry.Register(App, Target, 8080, "app-v1");
        await service.RunOnceAsync(check: true, default);
        registry.Register(App, Target, 8080, "app-v2");
        await service.WaitUntilSwitchedAsync(default);
        Assert.That(reported, Has.Count.EqualTo(1), "the gateway took the route");

        docker.FixedVersion = 1;
        registry.Register(App, Target, 8080, "app-v3");
        await service.WaitUntilSwitchedAsync(default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null }));

        docker.FixedVersion = null;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null, docker.Url }), "used again once it answers");
    }

    [Test]
    public async Task AGatewayThatStopsAnsweringIsLeftAfterTwoChecks()
    {
        await service.RunOnceAsync(check: true, default);
        docker.FixedVersion = -1;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Has.Count.EqualTo(1));
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null }));
    }

    [Test]
    public async Task AStoppedRunnerLeavesTheRoutesAndAStartingOneKnowsTheGatewayBeforeItConnects()
    {
        registry.Register(App, Target, 8080, "app");
        await service.StartAsync(default);
        Assert.That(() => service.CurrentUrl, Is.EqualTo(docker.Url).After(5000, 50));
        await service.StopAsync(default);
        registry.Remove(App, Target);
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Routes, Has.Count.EqualTo(1));
        Assert.That(docker.Exists, Is.True);

        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_ID", null);
        reported.Clear();
        using var restarted = Service(pending: true);
        await restarted.StartAsync(default);
        Assert.That(restarted.CurrentUrl, Is.EqualTo(docker.Url));
        await Task.Delay(600);
        await restarted.StopAsync(default);
        Assert.That(reported, Is.Empty);
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Routes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task SwitchedOffTheRunnerTakesOverAndTheGatewayIsRemoved()
    {
        await service.RunOnceAsync(check: true, default);
        on = false;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null }));
        Assert.That(docker.Exists, Is.False);
        var calls = docker.Calls.Count;
        await service.RunOnceAsync(check: true, default);
        await service.RunOnceAsync(check: false, default);
        Assert.That(docker.Calls, Has.Count.EqualTo(calls), "nothing left to do");
    }

    [Test]
    public async Task AnAddressTheServerMissedIsSentAgainAndTheGatewayStaysUntilThen()
    {
        await service.RunOnceAsync(check: true, default);
        (on, serverHears) = (false, false);
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Exists, Is.True, "visitors may still be sent to it");
        serverHears = true;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null, null }));
        Assert.That(docker.Exists, Is.False);
    }

    [Test]
    public async Task AContainerOfSomeoneElseIsNotTouched()
    {
        docker.Exists = true;
        docker.InstallationLabel = "sh_ffffffffffffffffffffffffffffffff";
        await service.RunOnceAsync(check: true, default);
        on = false;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.Empty);
        Assert.That(docker.Calls, Has.All.StartsWith("docker container inspect"));
    }

    [Test]
    public void ItIsOffByDefaultAndStopsBeforeTheContainerManager()
    {
        Assert.That(AppGatewayService.Enabled, Is.False);
        var services = new ServiceCollection();
        RunnerRuntimeServicesRegistration.Add(services);
        var hosted = services.Where(entry => entry.ServiceType == typeof(IHostedService))
            .Select(entry => entry.ImplementationType ?? entry.ImplementationFactory!.Method.ReturnType).ToList<Type?>();
        Assert.That(hosted.IndexOf(typeof(AppGatewayService)), Is.EqualTo(hosted.IndexOf(typeof(RunnerRuntimeContainerHostedService)) + 1), "hosted services stop in the reverse order");
    }

    private sealed class FakeDocker : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly int port;
        private readonly string file;

        public FakeDocker(string file)
        {
            this.file = file;
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            _ = Task.Run(AnswerAsync);
        }

        public string Url => $"http://127.0.0.1:{port}";
        public List<string> Calls { get; } = [];
        public bool Exists { get; set; }
        public bool NetworksExist { get; set; } = true;
        public long? FixedVersion { get; set; }
        public string InstallationLabel { get; set; } = Installation;

        private async Task AnswerAsync()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception) { return; }
                var version = FixedVersion ?? (File.Exists(file) ? GatewayRouteFile.Parse(File.ReadAllText(file)).Version : 0);
                context.Response.StatusCode = version < 0 || context.Request.Headers[RunnerGatewayAccess.SecretHeader] != Secret ? 503 : 200;
                context.Response.Close(System.Text.Encoding.UTF8.GetBytes($"{{\"version\":{version}}}"), willBlock: false);
            }
        }

        public Task<InfrastructureCommandResponse> Execute(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            var call = string.Join(' ', arguments);
            lock (Calls) Calls.Add(call);
            if (call.StartsWith("docker container inspect", StringComparison.Ordinal))
                return Task.FromResult(Exists ? Success($$$"""{"Id":"g1","Config":{"Labels":{"automaton.managed":"true","automaton.installation-id":"{{{InstallationLabel}}}","automaton.resource":"app-gateway"}},"HostConfig":{"PortBindings":{"8080/tcp":[{"HostIp":"127.0.0.1","HostPort":"{{{port}}}"}]}},"State":{"Running":true}}""")
                    : Failure("Error: No such container: x"));
            if (call.StartsWith("docker run", StringComparison.Ordinal)) Exists = true;
            if (call.StartsWith("docker rm", StringComparison.Ordinal)) Exists = false;
            if (call.StartsWith("docker network inspect", StringComparison.Ordinal))
                return Task.FromResult(NetworksExist ? Success(System.Text.Json.JsonSerializer.Serialize(AppNetworkService.Labels(App, Target))) : Failure("No such network"));
            return Task.FromResult(Success(string.Empty));
        }

        private static InfrastructureCommandResponse Success(string output) => new() { Success = true, Output = output, Error = string.Empty };

        private static InfrastructureCommandResponse Failure(string error) => new() { Success = false, Output = string.Empty, Error = error };

        public void Dispose() => listener.Close();
    }
}
