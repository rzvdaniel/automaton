using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class AppNetworkServiceTests
{
    private sealed class FakeDocker
    {
        public readonly List<string[]> Calls = [];
        public readonly Dictionary<string, (string Subnet, string Labels)> Networks = [];
        public string? ForeignSubnet;

        public Task<InfrastructureCommandResponse> Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
        {
            Calls.Add([.. args]);
            var verb = args[2];
            if (verb == "inspect" && args[3] == "--format" && args[4].Contains(".Labels"))
                return Task.FromResult(Networks.TryGetValue(args[5], out var found)
                    ? Ok(found.Labels) : new InfrastructureCommandResponse { Error = "No such network" });
            if (verb == "ls") return Task.FromResult(Ok(string.Join('\n', Networks.Keys.Append("bridge"))));
            if (verb == "inspect")
                return Task.FromResult(Ok(string.Join(' ', Networks.Values.Select(n => n.Subnet).Append("172.17.0.0/16").Append(ForeignSubnet ?? ""))));
            if (verb == "create")
            {
                var labels = args.Select((a, i) => (a, i)).Where(p => p.a == "--label").Select(p => args[p.i + 1].Split('=', 2))
                    .ToDictionary(p => p[0], p => p[1]);
                Networks[args[^1]] = (args[args.ToList().IndexOf("--subnet") + 1], System.Text.Json.JsonSerializer.Serialize(labels));
            }
            if (verb == "rm") Networks.Remove(args[3]);
            return Task.FromResult(Ok(""));
        }

        private static InfrastructureCommandResponse Ok(string output) => new() { Success = true, Output = output };
    }

    private static readonly Guid App = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();

    private static AppNetworkService Service(FakeDocker docker, params AppNetworkSubnet[] routes) => new(docker.Run, _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>(routes));

    [Test]
    public async Task Create_UsesLabelsAndASmallSubnet()
    {
        var docker = new FakeDocker();
        var name = await Service(docker).CreateOrFindAsync(App, Target, default);

        var create = docker.Calls.Single(c => c[2] == "create");
        Assert.That(create, Does.Contain("--subnet").And.Contain("10.200.0.0/28"));
        Assert.That(create, Does.Contain($"com.automaton.app-id={App}"));
        Assert.That(create, Does.Contain("com.automaton.managed=true"));
        Assert.That(create[^1], Is.EqualTo(name));
    }

    [Test]
    public async Task Create_TwiceForTheSameAppGivesOneNetwork()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        var first = await service.CreateOrFindAsync(App, Target, default);
        var second = await service.CreateOrFindAsync(App, Target, default);

        Assert.That(second, Is.EqualTo(first));
        Assert.That(docker.Calls.Count(c => c[2] == "create"), Is.EqualTo(1));
    }

    [Test]
    public async Task Create_AvoidsDockerNetworksAndHostRoutes()
    {
        var docker = new FakeDocker { ForeignSubnet = "10.200.0.0/27" };
        var route = AppNetworkSubnet.TryParse("10.200.0.32/28")!;
        await Service(docker, route).CreateOrFindAsync(App, Target, default);

        Assert.That(docker.Networks.Values.Single().Subnet, Is.EqualTo("10.200.0.48/28"));
    }

    [Test]
    public async Task ForeignLabels_AreRefusedByEveryOperation()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        docker.Networks[AppNetworkService.NetworkName(App, Target)] = ("10.1.0.0/28", "{\"com.automaton.managed\":\"true\"}");

        Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOrFindAsync(App, Target, default));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.JoinAsync(App, Target, "c", default));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.LeaveAsync(App, Target, "c", default));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(App, Target, default));
        Assert.That(docker.Calls.Any(c => c[2] is "rm" or "connect" or "disconnect"), Is.False);
    }

    [Test]
    public async Task JoinLeaveAndRemove_UseTheNetworkName()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        var name = await service.CreateOrFindAsync(App, Target, default);
        await service.JoinAsync(App, Target, "web", default);
        await service.LeaveAsync(App, Target, "web", default);
        await service.RemoveAsync(App, Target, default);

        Assert.That(docker.Calls.Any(c => c[2] == "connect" && c[3] == name && c[4] == "web"));
        Assert.That(docker.Calls.Any(c => c[2] == "disconnect" && c[^2] == name && c[^1] == "web"));
        Assert.That(docker.Networks, Is.Empty);
    }

    private const string RouteHeader = "Iface\tDestination\tGateway\tFlags\tRefCnt\tUse\tMetric\tMask\n";

    [Test]
    public async Task InAContainer_TheMachinesRoutesAreReadOnTheHostNetworkAndAvoided()
    {
        var docker = new FakeDocker();
        var machineRoute = RouteHeader + "eth0\t0000C80A\t00000000\t0001\t0\t0\t0\tF0FFFFFF\n";
        var service = new AppNetworkService((args, timeout, token) =>
        {
            if (args[2] == "inspect" && args[4] == "{{.Image}}") return Task.FromResult(new InfrastructureCommandResponse { Success = true, Output = "sha256:runner\n" });
            if (args[1] == "run")
            {
                Assert.That(args, Does.Contain("host").And.Contain("/proc/net/route"));
                return Task.FromResult(new InfrastructureCommandResponse { Success = true, Output = machineRoute });
            }
            return docker.Run(args, timeout, token);
        }, runnerContainer: "runner-1");

        await service.CreateOrFindAsync(App, Target, default);

        Assert.That(docker.Calls.Single(c => c[2] == "create"), Does.Contain("10.200.0.16/28"));
    }

    [Test]
    public void ParseRoutes_ReadsDestinationAndMask()
    {
        var routes = AppNetworkService.ParseRoutes(RouteHeader + "eth0\t0000C80A\t00000000\t0001\t0\t0\t0\tF0FFFFFF\neth0\t00000000\t0102A8C0\t0003\t0\t0\t0\t00000000\n");
        Assert.That(routes.Select(r => r.ToString()), Is.EqualTo(new[] { "10.200.0.0/28" }));
    }

    [Test]
    public async Task Remove_LeavesTheNetworkWithTheRunnerAndRemovesIt()
    {
        var docker = new FakeDocker();
        var service = new AppNetworkService(docker.Run, _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>([]), "runner-1");
        var name = await service.CreateOrFindAsync(App, Target, default);
        await service.JoinRunnerAsync(App, Target, default);

        await service.RemoveAsync(App, Target, default);

        Assert.That(docker.Calls.Any(c => c[2] == "disconnect" && c[^2] == name && c[^1] == "runner-1"));
        Assert.That(docker.Networks, Is.Empty);
    }

    [Test, NonParallelizable]
    public async Task Remove_AlsoDisconnectsTheAppGateway()
    {
        const string variable = "AUTOMATON_RUNNER_INSTALLATION_ID";
        var before = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "sh_0123456789abcdef0123456789abcdef");
        try
        {
            var docker = new FakeDocker();
            var service = new AppNetworkService(docker.Run, _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>([]), "runner-1");
            await service.CreateOrFindAsync(App, Target, default);
            await service.RemoveAsync(App, Target, default);
            var calls = docker.Calls.Select(call => call[2] + " " + call[^1]).ToList();
            Assert.That(calls.IndexOf("disconnect automaton-gateway-0123456789abcdef0123456789abcdef"), Is.InRange(0, calls.FindIndex(call => call.StartsWith("rm "))));
        }
        finally { Environment.SetEnvironmentVariable(variable, before); }
    }

    [Test]
    public async Task Remove_TriesAgainWhenAStatusCheckConnectsTheRunnerDuringTheDelete()
    {
        var docker = new FakeDocker();
        var connected = false;
        var statusChecks = 1;
        var service = new AppNetworkService((args, timeout, token) =>
        {
            if (args[2] == "connect") connected = true;
            if (args[2] == "disconnect") connected = statusChecks-- > 0;
            return args[2] == "rm" && connected
                ? Task.FromResult(new InfrastructureCommandResponse { Error = "error while removing network: network x has active endpoints" })
                : docker.Run(args, timeout, token);
        }, _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>([]), "runner-1");
        await service.CreateOrFindAsync(App, Target, default);
        await service.JoinRunnerAsync(App, Target, default);

        await service.RemoveAsync(App, Target, default);

        Assert.That(docker.Networks, Is.Empty);
    }

    [Test]
    public async Task Remove_ReportsADockerErrorInsteadOfSucceeding()
    {
        var docker = new FakeDocker();
        var failRemoval = false;
        var service = new AppNetworkService((args, timeout, token) => failRemoval && args[2] == "rm"
            ? Task.FromResult(new InfrastructureCommandResponse { Error = "network has active endpoints" })
            : docker.Run(args, timeout, token), _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>([]));
        await service.CreateOrFindAsync(App, Target, default);
        failRemoval = true;

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(App, Target, default));
        Assert.That(error!.Message, Does.Contain("active endpoints"));
    }

    [Test]
    public void Inspect_OtherDockerErrorsAreNotMissingNetworks()
    {
        var service = new AppNetworkService((_, _, _) => Task.FromResult(new InfrastructureCommandResponse { Error = "Cannot connect to the Docker daemon" }),
            _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>([]));

        Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(App, Target, default));
    }

    [Test]
    public async Task ContainerNamesStartingWithADashAreRefused()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        await service.CreateOrFindAsync(App, Target, default);

        Assert.ThrowsAsync<ArgumentException>(() => service.JoinAsync(App, Target, "--help", default));
        Assert.ThrowsAsync<ArgumentException>(() => service.LeaveAsync(App, Target, "-f", default));
        Assert.That(docker.Calls.Any(c => c[2] is "connect" or "disconnect"), Is.False);
    }

    [Test]
    public void NoFreeSubnet_FailsWithAClearMessage()
    {
        var docker = new FakeDocker();
        var service = Service(docker, AppNetworkSubnet.TryParse("10.200.0.0/16")!);

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOrFindAsync(App, Target, default));
        Assert.That(error!.Message, Does.Contain("No free subnet"));
    }

    [Test]
    public void TwoTargetsOfOneApp_GetDifferentNames()
    {
        Assert.That(AppNetworkService.NetworkName(App, Target), Is.GreaterThan("automaton-self-hosted-sh_").Using((IComparer<string>)StringComparer.Ordinal));
        Assert.That(AppNetworkService.NetworkName(App, Target), Is.Not.EqualTo(AppNetworkService.NetworkName(App, Guid.NewGuid())));
    }

    [Test]
    public void SettingIsOnByDefaultAndOffOnlyWhenFalse()
    {
        var previous = Environment.GetEnvironmentVariable(AppNetworkService.SettingName);
        var previousFile = AppNetworkService.OffFile;
        try
        {
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, null);
            Assert.That(AppNetworkService.Enabled, Is.True);
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, "false");
            Assert.That(AppNetworkService.Enabled, Is.False);
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, null);
            AppNetworkService.OffFile = typeof(AppNetworkServiceTests).Assembly.Location;
            Assert.That(AppNetworkService.Enabled, Is.False, "an administrator created the file");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, previous);
            AppNetworkService.OffFile = previousFile;
        }
    }

    [Test]
    public async Task ANewNetworkCarriesTheRunnerSoTheUninstallerFindsIt()
    {
        var previous = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID");
        var runner = Guid.NewGuid();
        IReadOnlyList<string>? create = null;
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_ID", runner.ToString("N"));
        try
        {
            await new AppNetworkService((args, _, _) =>
            {
                if (args is [_, "network", "create", ..]) create = args;
                var inspect = args is [_, "network", "inspect", ..];
                return Task.FromResult(new InfrastructureCommandResponse { Success = !inspect, Error = inspect ? "Error: No such network: x" : "" });
            }, _ => Task.FromResult<IReadOnlyList<AppNetworkSubnet>>([])).CreateOrFindAsync(Guid.NewGuid(), Guid.NewGuid(), default);
        }
        finally { Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_ID", previous); }
        Assert.That(create, Does.Contain($"com.automaton.machine-runner-id={runner:D}"));
    }

    [Test]
    public async Task RealDocker_FortyNetworksOneContainerAllRemoved()
    {
        if (!await Docker("info", "--format", "{{.ServerVersion}}").ContinueWith(t => !t.IsFaulted && t.Result.Success))
        {
            if (Environment.GetEnvironmentVariable("CI") is not null) Assert.Fail("Docker is required in CI for this proof.");
            Assert.Ignore("Docker is not available on this host.");
        }
        var service = new AppNetworkService(async (args, timeout, token) => await Docker(args.Skip(1).ToArray()));
        var target = Guid.NewGuid();
        var apps = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToList();
        var container = "automaton-appnet-test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            foreach (var app in apps) await service.CreateOrFindAsync(app, target, default);
            Assert.That((await Docker("run", "-d", "--name", container, "alpine:3", "sleep", "60")).Success
                || (await Docker("run", "-d", "--name", container, "busybox", "sleep", "60")).Success);
            foreach (var app in apps) await service.JoinAsync(app, target, container, default);
            foreach (var app in apps) await service.LeaveAsync(app, target, container, default);
        }
        finally
        {
            await Docker("rm", "-f", container);
            foreach (var app in apps) await service.RemoveAsync(app, target, default);
        }
        var left = await Docker("network", "ls", "--quiet", "--filter", $"label=com.automaton.deployment-target-id={target}");
        Assert.That(left.Output.Trim(), Is.Empty);
    }

    private static async Task<string> DefaultRoute(string container)
        => string.Join('\n', (await Docker("exec", container, "ip", "route")).Output.Split('\n').Where(line => line.StartsWith("default")).Select(line => line.Trim()));

    // Any one answer proves the route out; a single site can be down.
    private static async Task<bool> ReachesTheInternet(string container)
    {
        foreach (var url in new[] { "http://example.com/", "http://www.msftconnecttest.com/connecttest.txt", "http://detectportal.firefox.com/success.txt" })
            if ((await Docker("exec", container, "wget", "-q", "-O-", "-T", "10", url)).Success) return true;
        return false;
    }

    [Test]
    public async Task RealDocker_TwoAppsOnTheirOwnNetworks_AreReachedByTheRunnerAndNotByEachOther()
    {
        if (!await Docker("info", "--format", "{{.ServerVersion}}").ContinueWith(t => !t.IsFaulted && t.Result.Success))
        {
            if (Environment.GetEnvironmentVariable("CI") is not null) Assert.Fail("Docker is required in CI for this proof.");
            Assert.Ignore("Docker is not available on this host.");
        }
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var runner = "automaton-appnet-runner-" + suffix;
        var offline = "automaton-appnet-offline-" + suffix;
        var ownNetwork = $"automaton-self-hosted-sh_{suffix}-runtime";
        var target = Guid.NewGuid();
        var apps = new[] { Guid.NewGuid(), Guid.NewGuid() }.Select(id => (Id: id, Name: $"automaton-app-{id:N}-{target:N}-{Guid.NewGuid():N}")).ToArray();
        var service = new AppNetworkService(async (args, timeout, token) => await Docker(args.Skip(1).ToArray()), runnerContainer: runner);
        try
        {
            Assert.That((await Docker("network", "create", ownNetwork)).Success);
            Assert.That((await Docker("run", "-d", "--name", runner, "--network", ownNetwork, "busybox", "sleep", "120")).Success);
            var route = await DefaultRoute(runner);
            Assert.That(route, Does.Contain("default via"));
            foreach (var app in apps)
            {
                var network = await service.CreateOrFindAsync(app.Id, target, default);
                Assert.That((await Docker(["run", "-d", "--name", app.Name, .. HostContainerRuntimeEndpoint.NetworkArguments(network, app.Name, 8080), "busybox", "sh", "-c",
                    $"echo {app.Name} > /index.html; httpd -f -p 8080 -h /"])).Success);
                await service.JoinRunnerAsync(app.Id, target, default);
            }
            await Task.Delay(1000);
            Assert.That(await DefaultRoute(runner), Is.EqualTo(route),
                "joining an app's network must not move the Runner's connection to the server");
            foreach (var app in apps)
            {
                using var inspected = JsonDocument.Parse((await Docker("inspect", app.Name)).Output);
                var root = inspected.RootElement[0];
                var labels = root.GetProperty("Config").GetProperty("Labels").Deserialize<Dictionary<string, string>>()!;
                var endpoint = HostContainerRuntimeEndpoint.Read(root, app.Name, true, labels, appNetwork: AppNetworkService.NetworkName(app.Id, target));
                Assert.That((await Docker("exec", runner, "wget", "-q", "-O-", "-T", "5", $"http://{endpoint.HostAddress}:{endpoint.HostPort}/index.html")).Output, Does.Contain(app.Name));
            }
            Assert.That(await ReachesTheInternet(runner), "outbound internet");
            Assert.That((await Docker("run", "-d", "--name", offline, "--network", "none", "busybox", "sleep", "120")).Success);
            Assert.That(await ReachesTheInternet(offline), Is.False, "a container without a network");

            var otherIp = (await Docker("inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}", apps[1].Name)).Output.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            Assert.That((await Docker("exec", apps[0].Name, "wget", "-q", "-O-", "-T", "3", $"http://{HostContainerRuntimeEndpoint.NetworkAlias(apps[1].Name)}:8080/")).Success, Is.False, "by name");
            Assert.That((await Docker("exec", apps[0].Name, "wget", "-q", "-O-", "-T", "3", $"http://{otherIp}:8080/")).Success, Is.False, "by address");
            Assert.That(await ReachesTheInternet(apps[0].Name), "outbound internet from an app");
        }
        finally
        {
            await Docker("rm", "-f", runner, offline, apps[0].Name, apps[1].Name);
            foreach (var app in apps) await service.RemoveAsync(app.Id, target, default);
            await Docker("network", "rm", ownNetwork);
        }
        var left = await Docker("network", "ls", "--quiet", "--filter", $"label=com.automaton.deployment-target-id={target}");
        Assert.That(left.Output.Trim(), Is.Empty);
    }

    [Test]
    public void TheRunnersInnerServiceListensOnlyInsideItsOwnContainer()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "src", "Automaton.Runner", "docker-entrypoint.sh"))) directory = directory.Parent;
        Assert.That(File.ReadAllText(Path.Combine(directory.FullName, "src", "Automaton.Runner", "docker-entrypoint.sh")),
            Does.Contain("RUNNER_FASTAPI_HOST:-127.0.0.1"));
    }

    internal static async Task<InfrastructureCommandResponse> Docker(params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new() { Success = process.ExitCode == 0, ExitStatus = process.ExitCode, Output = await output, Error = await error };
    }
}
