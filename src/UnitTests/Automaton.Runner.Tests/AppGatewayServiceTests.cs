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
    private string image = "sha256:runner";
    private TimeSpan drainTime = TimeSpan.FromMinutes(10);
    private bool serverHears;
    private PublishedStaticSites? sites;

    [SetUp]
    public void SetUp()
    {
        foreach (var (name, value) in new Dictionary<string, string?>
        {
            ["AUTOMATON_RUNNER_INSTALLATION_ID"] = Installation, ["AUTOMATON_RUNNER_ID"] = Guid.NewGuid().ToString(),
            [RunnerGatewayAccess.SecretEnvironmentVariable] = Secret, ["AUTOMATON_RUNTIME_HOST_ADDRESS"] = "172.30.0.1",
            [RunnerGatewayAccess.UrlEnvironmentVariable] = null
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
        sites = null;
        (image, drainTime) = ("sha256:runner", TimeSpan.FromMinutes(10));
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

    private AppGatewayContainer Container()
        => new(docker.Execute, _ => Task.FromResult<AppGatewaySetup?>(new(image, "runner-net", ["--mount", "routes"], new GatewayFallback("172.30.0.1", 22158)))) { CheckPublishedAddress = true };

    private AppGatewayService Service(bool pending = false)
    {
        AppGatewayService created = null!;
        created = new AppGatewayService(
            Container(),
            new GatewayRouteWriter(file, registry, (_, _) => pending, NullLogger.Instance, () => sites),
            new AppNetworkService((arguments, _, token) => docker.Execute(arguments, default, token)),
            _ => { reported.Add(created.CurrentUrl); return Task.FromResult(serverHears); },
            NullLogger.Instance, () => on)
        { SwitchTimeout = TimeSpan.FromMilliseconds(500), RouteChangeTime = TimeSpan.Zero, DrainTime = drainTime };
        return created;
    }

    [Test]
    public async Task TheServerHearsTheGatewaysAddressOnceItAnswersWithTheCurrentRoutes()
    {
        registry.Register(App, Target, 8080, "app-v1");
        await service.RunOnceAsync(check: true, default);

        Assert.That(reported, Is.EqualTo(new[] { docker.Url }));
        Assert.That(docker.Main.Id, Does.StartWith(service.CurrentId!));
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

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheGatewayJoinsTheStaticServersNetworkBeforeItsSitesAreInTheFile(bool joins)
    {
        sites = new(new Dictionary<Guid, Guid> { [App] = Target }, new("sites.net", 8080));
        docker.ConnectWorks = joins;
        registry.Register(App, Target, 8080, "app");
        await service.RunOnceAsync(check: true, default);
        await service.RunOnceAsync(check: false, default);
        var file = GatewayRouteFile.Parse(File.ReadAllText(this.file));
        Assert.That(file.Sites?.Published, joins ? Has.Count.EqualTo(1) : Is.Null);
        var connect = $"docker network connect {MachineStaticServingContainer.NetworkName()} {docker.Main.Id}";
        Assert.That(docker.Calls.Count(call => call == connect), joins ? Is.EqualTo(1) : Is.GreaterThan(0));
        Assert.That(reported, Is.EqualTo(new[] { docker.Url }));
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

        docker.Main.FixedVersion = 1;
        registry.Register(App, Target, 8080, "app-v3");
        await service.WaitUntilSwitchedAsync(default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null }));

        docker.Main.FixedVersion = null;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { docker.Url, null, docker.Url }), "used again once it answers");
    }

    [Test]
    public async Task AGatewayThatStopsAnsweringIsLeftAfterTwoChecks()
    {
        await service.RunOnceAsync(check: true, default);
        docker.Main.FixedVersion = -1;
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
        Assert.That(() => service.CurrentUrl, Is.Not.Null.After(5000, 50));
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
        Assert.That(reported, Has.All.EqualTo(docker.Url));
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Routes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task SwitchedOffTheRunnerTakesOverAndTheGatewayIsRemoved()
    {
        await service.RunOnceAsync(check: true, default);
        var url = docker.Url;
        on = false;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { url, null }));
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
        var url = docker.Url;
        (on, serverHears) = (false, false);
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Exists, Is.True, "visitors may still be sent to it");
        serverHears = true;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Is.EqualTo(new[] { url, null, null }));
        Assert.That(docker.Exists, Is.False);
    }

    [Test]
    public async Task ANewImageGetsAGatewayBesideTheOldOneWhichFinishesItsConnections()
    {
        registry.Register(App, Target, 8080, "app");
        await service.RunOnceAsync(check: true, default);
        var old = docker.Main;
        (image, drainTime) = ("sha256:newer", TimeSpan.FromMilliseconds(300));
        using var upgraded = Service();
        reported.Clear();
        await upgraded.RunOnceAsync(check: true, default);

        Assert.That(docker.Main.Image, Is.EqualTo("sha256:newer"));
        Assert.That(old.Name, Is.EqualTo(AppGatewayContainer.PreviousName));
        Assert.That(reported, Is.EqualTo(new[] { old.Url, docker.Url }));
        Assert.That(upgraded.Problem, Is.Null);
        Assert.That(docker.Calls.Count(call => call.StartsWith("docker network connect", StringComparison.Ordinal) && call.EndsWith(docker.Main.Id, StringComparison.Ordinal)), Is.EqualTo(1));

        await upgraded.RunOnceAsync(check: true, default);
        Assert.That(docker.Gateways, Has.Count.EqualTo(2), "still finishing");
        await Task.Delay(400);
        await upgraded.RunOnceAsync(check: true, default);
        Assert.That(docker.Gateways.Single().Image, Is.EqualTo("sha256:newer"));
        Assert.That(docker.Calls.Where(call => call.StartsWith("docker image rm", StringComparison.Ordinal)), Is.EqualTo(new[] { "docker image rm sha256:runner" }));
    }

    [Test]
    public async Task ANewGatewayThatDoesNotAnswerLeavesTheOldOneAndIsReported()
    {
        await service.RunOnceAsync(check: true, default);
        var old = docker.Main;
        (image, docker.NewOnesAnswer) = ("sha256:broken", false);
        using var upgraded = Service();
        await upgraded.RunOnceAsync(check: true, default);

        Assert.That(docker.Gateways, Is.EqualTo(new[] { old }));
        Assert.That(old.Name, Is.EqualTo(AppGatewayContainer.Name));
        Assert.That(upgraded.CurrentUrl, Is.EqualTo(old.Url));
        Assert.That(upgraded.Problem, Is.Not.Null);
        var runs = docker.Calls.Count(call => call.StartsWith("docker run", StringComparison.Ordinal));
        await upgraded.RunOnceAsync(check: true, default);
        Assert.That(docker.Calls.Count(call => call.StartsWith("docker run", StringComparison.Ordinal)), Is.EqualTo(runs), "not tried again at once");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARunnerStoppedInTheMiddleOfAReplacementFinishesIt(bool oldOneRenamed)
    {
        image = "sha256:newer";
        docker.Add(oldOneRenamed ? AppGatewayContainer.PreviousName : AppGatewayContainer.Name!, "sha256:runner");
        var next = docker.Add(AppGatewayContainer.NextName, image);
        await service.RunOnceAsync(check: true, default);

        Assert.That(docker.Main, Is.SameAs(next), "visitors may already use it");
        Assert.That(docker.Gateways.Select(gateway => gateway.Name), Is.EquivalentTo(new[] { AppGatewayContainer.Name, AppGatewayContainer.PreviousName }));
        Assert.That(service.CurrentUrl, Is.EqualTo(docker.Url));
    }

    [Test]
    public async Task AnUnfinishedGatewayOfAnotherVersionIsRemovedOnlyAfterTheServerLeftIt()
    {
        image = "sha256:newest";
        docker.Add(AppGatewayContainer.Name!, "sha256:runner");
        var unfinished = docker.Add(AppGatewayContainer.NextName, "sha256:newer");
        serverHears = false;
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Gateways, Does.Contain(unfinished));
        serverHears = true;
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Gateways, Does.Not.Contain(unfinished));
        Assert.That(docker.Main.Image, Is.EqualTo("sha256:newest"));
    }

    [Test]
    public async Task AfterARestartOfTheGatewayDeploysUseItsNewAddress()
    {
        registry.Register(App, Target, 8080, "app-v1");
        await service.RunOnceAsync(check: true, default);
        docker.Main.MoveToAnotherPort();
        await service.RunOnceAsync(check: true, default);
        registry.Register(App, Target, 8080, "app-v2");
        await service.WaitUntilSwitchedAsync(default);
        Assert.That(service.CurrentUrl, Is.EqualTo(docker.Url));
    }

    [Test]
    public async Task AnOldGatewayThatDoesNotStartIsReplacedByTheNewVersion()
    {
        docker.Add(AppGatewayContainer.Name!, "sha256:older").Running = false;
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Gateways.Single().Image, Is.EqualTo(image));
        Assert.That(service.CurrentUrl, Is.EqualTo(docker.Url));
    }

    [Test]
    public async Task AnUnfinishedGatewayTakesThePlaceOfAnOldOneThatDoesNotRun()
    {
        docker.Add(AppGatewayContainer.Name!, "sha256:older").Running = false;
        var unfinished = docker.Add(AppGatewayContainer.NextName, image);
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Gateways, Is.EqualTo(new[] { unfinished }));
        Assert.That(unfinished.Name, Is.EqualTo(AppGatewayContainer.Name));
        Assert.That(service.CurrentUrl, Is.EqualTo(docker.Url));
    }

    [Test]
    public async Task ADeployRightAfterSwitchingOffStillWaitsForTheGatewayInUse()
    {
        registry.Register(App, Target, 8080, "app-v1");
        await service.RunOnceAsync(check: true, default);
        on = false;
        registry.Register(App, Target, 8080, "app-v2");
        await service.WaitUntilSwitchedAsync(default);
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Routes.Single().Host, Is.EqualTo("app-v2"));
    }

    [Test]
    public async Task SwitchedOffWhileTheRunnerWasAwayTheGatewayStaysUntilTheServerHears()
    {
        docker.Add(AppGatewayContainer.Name!, image);
        (on, serverHears) = (false, false);
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Exists, Is.True);
        serverHears = true;
        await service.RunOnceAsync(check: true, default);
        Assert.That(docker.Exists, Is.False);
    }

    [Test]
    public async Task AContainerOfSomeoneElseIsNotTouched()
    {
        docker.Add(AppGatewayContainer.Name!, image);
        docker.InstallationLabel = "sh_ffffffffffffffffffffffffffffffff";
        await service.RunOnceAsync(check: true, default);
        on = false;
        await service.RunOnceAsync(check: true, default);
        Assert.That(reported, Has.All.Null);
        Assert.That(docker.Calls, Has.All.StartsWith("docker container inspect"));
    }

    [Test]
    public void ItIsOnUnlessItsOffFileExistsOrTheRunnerHasNoSecret()
    {
        var (inContainer, offFile) = (AppNetworkService.InContainer, AppGatewayService.OffFile);
        try
        {
            AppNetworkService.InContainer = () => true;
            AppGatewayService.OffFile = Path.Combine(folder.FullName, "app-gateway-off");
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.UrlEnvironmentVariable, "http://172.30.0.1:22158");
            Assert.That(AppGatewayService.Enabled, Is.True);
            File.WriteAllText(AppGatewayService.OffFile, string.Empty);
            Assert.That(AppGatewayService.Enabled, Is.False);
            File.Delete(AppGatewayService.OffFile);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
            Assert.That(AppGatewayService.Enabled, Is.False);
        }
        finally { (AppNetworkService.InContainer, AppGatewayService.OffFile) = (inContainer, offFile); }
    }

    [Test]
    public async Task ARunnerWithoutASecretStartsNoGatewayAndItsDeploysGoOn()
    {
        var inContainer = AppNetworkService.InContainer;
        AppNetworkService.InContainer = () => true;
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.UrlEnvironmentVariable, "http://172.30.0.1:22158");
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
        using var withoutSecret = new AppGatewayService(Container(), new GatewayRouteWriter(file, registry, (_, _) => false, NullLogger.Instance),
            new AppNetworkService((arguments, _, token) => docker.Execute(arguments, default, token)), _ => Task.FromResult(serverHears), NullLogger.Instance);
        registry.Register(App, Target, 8080, "app");
        try
        {
            await withoutSecret.RunOnceAsync(check: true, default);
            await withoutSecret.WaitUntilSwitchedAsync(default);
        }
        finally { AppNetworkService.InContainer = inContainer; }
        Assert.That(withoutSecret.CurrentUrl, Is.Null);
        Assert.That(docker.Exists, Is.False);
        Assert.That(registry.Snapshot().Single().Host, Is.EqualTo("app"));
    }

    [Test]
    public void ItStopsBeforeTheContainerManager()
    {
        var services = new ServiceCollection();
        RunnerRuntimeServicesRegistration.Add(services);
        var hosted = services.Where(entry => entry.ServiceType == typeof(IHostedService))
            .Select(entry => entry.ImplementationType ?? entry.ImplementationFactory!.Method.ReturnType).ToList<Type?>();
        Assert.That(hosted.IndexOf(typeof(AppGatewayService)), Is.EqualTo(hosted.IndexOf(typeof(RunnerRuntimeContainerHostedService)) + 1), "hosted services stop in the reverse order");
    }

    private sealed class FakeGateway(string name, string image, string file) : IDisposable
    {
        private readonly HttpListener listener = new();
        public string Name { get; set; } = name;
        public string Image => image;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public int Port { get; private set; }
        public string Url => $"http://127.0.0.1:{Port}";
        public long? FixedVersion { get; set; }
        public bool Running { get; set; } = true;

        public void MoveToAnotherPort()
        {
            listener.Prefixes.Clear();
            Listen();
        }

        public FakeGateway Start()
        {
            listener.Start();
            Listen();
            _ = Task.Run(AnswerAsync);
            return this;
        }

        private void Listen()
        {
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); Port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        }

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

        public void Dispose() => listener.Close();
    }

    [Test]
    public void TheTunnelKeyIsReadableByItsOwnerOnlyAndBelongsToOneServerAndRunner()
    {
        var (tunnel, runner) = (new GatewayTunnelFile(Path.Combine(folder.FullName, "gateway")), Guid.NewGuid());
        Assert.That(tunnel.KeyHash("https://one.example", runner), Is.Null);
        tunnel.Write(new("https://one.example", runner, "first"));
        tunnel.Write(new("https://one.example", runner, "second"));
        Assert.That(tunnel.Read()!.Key, Is.EqualTo("second"));
        Assert.That(tunnel.KeyHash("https://one.example", runner), Is.EqualTo(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("second"u8))));
        Assert.That(tunnel.KeyHash("https://two.example", runner), Is.Null);
        Assert.That(tunnel.KeyHash("https://one.example", Guid.NewGuid()), Is.Null);
        if (!OperatingSystem.IsWindows())
            Assert.That(File.GetUnixFileMode(Path.Combine(folder.FullName, "gateway", "tunnel.json")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
    }

    private sealed class FakeDocker(string file) : IDisposable
    {
        public List<FakeGateway> Gateways { get; } = [];
        public List<string> Calls { get; } = [];
        public bool NetworksExist { get; set; } = true;
        public bool NewOnesAnswer { get; set; } = true;
        public bool ConnectWorks { get; set; } = true;
        public string InstallationLabel { get; set; } = Installation;
        public FakeGateway Main => Gateways.Single(gateway => gateway.Name == AppGatewayContainer.Name);
        public string Url => Main.Url;
        public bool Exists => Gateways.Count > 0;

        public FakeGateway Add(string name, string image)
        {
            var added = new FakeGateway(name, image, file) { FixedVersion = NewOnesAnswer ? null : -1 }.Start();
            Gateways.Add(added);
            return added;
        }

        public Task<InfrastructureCommandResponse> Execute(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            var call = string.Join(' ', arguments);
            lock (Calls) Calls.Add(call);
            var found = Gateways.SingleOrDefault(gateway => gateway.Name == arguments[^1] || gateway.Id == arguments[^1]);
            if (call.StartsWith("docker container inspect", StringComparison.Ordinal))
                return Task.FromResult(found is null ? Failure("Error: No such container: x") : Success(System.Text.Json.JsonSerializer.Serialize(new
                {
                    found.Id, found.Image, State = new { found.Running },
                    Config = new { Labels = new Dictionary<string, string> { ["automaton.managed"] = "true", ["automaton.installation-id"] = InstallationLabel, ["automaton.resource"] = "app-gateway" } },
                    HostConfig = new { NetworkMode = "runner-net", PortBindings = new Dictionary<string, object> { ["8080/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = found.Port.ToString() } } } },
                    NetworkSettings = new { Networks = new Dictionary<string, object> { ["runner-net"] = new { IPAddress = "127.0.0.1" } } }
                })));
            if (call.StartsWith("docker run", StringComparison.Ordinal)) Add(arguments[arguments.ToList().IndexOf("--name") + 1], arguments[^4]);
            if (call.StartsWith("docker start", StringComparison.Ordinal)) return Task.FromResult(Failure("it does not start"));
            if (call.StartsWith("docker rename", StringComparison.Ordinal)) Gateways.Single(gateway => gateway.Id == arguments[2]).Name = arguments[3];
            if (call.StartsWith("docker rm", StringComparison.Ordinal)) { Gateways.Remove(found!); found!.Dispose(); }
            if (call.StartsWith("docker network connect", StringComparison.Ordinal) && !ConnectWorks) return Task.FromResult(Failure("no such network"));
            if (call.StartsWith("docker network inspect", StringComparison.Ordinal))
                return Task.FromResult(NetworksExist ? Success(System.Text.Json.JsonSerializer.Serialize(AppNetworkService.Labels(App, Target))) : Failure("No such network"));
            return Task.FromResult(Success(string.Empty));
        }

        private static InfrastructureCommandResponse Success(string output) => new() { Success = true, Output = output, Error = string.Empty };

        private static InfrastructureCommandResponse Failure(string error) => new() { Success = false, Output = string.Empty, Error = error };

        public void Dispose() => Gateways.ForEach(gateway => gateway.Dispose());
    }
}
