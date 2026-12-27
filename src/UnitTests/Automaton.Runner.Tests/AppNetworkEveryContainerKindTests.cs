using Automaton.Core.Enums;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class AppNetworkEveryContainerKindTests
{
    private static readonly HostContainerScope Scope = new(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: Guid.NewGuid());

    private static ApplicationComposeSpec Compose() => new()
    {
        PublicService = "web",
        Services =
        [
            new ApplicationComposeService { Name = "web", Image = "busybox@sha256:abc", Port = 8080 },
            new ApplicationComposeService { Name = "db", Image = "busybox@sha256:def" }
        ]
    };

    private static JsonElement Build(ComposeNetworks? networks, Guid candidate)
    {
        var document = HostContainerComposeDocumentBuilder.Build(Compose(),
            new Dictionary<string, string> { ["web"] = "busybox@sha256:abc", ["db"] = "busybox@sha256:def" },
            Scope, candidate, "10.20.30.40", new HostContainerResourceLimits(1m, 256, 64), 64, 16, 3, networks: networks);
        return JsonDocument.Parse(JsonSerializer.Serialize(document)).RootElement;
    }

    [Test]
    public void ComposeWithTheSettingOn_PublishesNoPortAndTheRunnerReachesTheServiceOnTheAppNetwork()
    {
        var candidate = Guid.NewGuid();
        var appNetwork = AppNetworkService.NetworkName(Scope.AppId, Scope.DeploymentTargetId);
        var candidateNetwork = HostContainerComposeDocumentBuilder.CandidateNetworkName(Scope, candidate);
        var document = Build(new ComposeNetworks(candidateNetwork, appNetwork), candidate);

        var web = document.GetProperty("services").GetProperty("web");
        var db = document.GetProperty("services").GetProperty("db");
        var alias = HostContainerRuntimeEndpoint.NetworkAlias(HostContainerComposeDocumentBuilder.ProjectName(Scope, candidate) + "-web-1");
        Assert.Multiple(() =>
        {
            Assert.That(web.TryGetProperty("ports", out _), Is.False);
            Assert.That(web.GetProperty("labels").GetProperty(HostContainerRuntimeEndpoint.PortLabel).GetString(), Is.EqualTo("8080"));
            Assert.That(web.GetProperty("networks").GetProperty("app").GetProperty("aliases")[0].GetString(), Is.EqualTo(alias));
            Assert.That(alias, Has.Length.LessThanOrEqualTo(63));
            Assert.That(web.GetProperty("networks").TryGetProperty("default", out _), Is.True);
            Assert.That(db.TryGetProperty("networks", out _), Is.False, "other services stay on the app's private network");
            Assert.That(document.GetProperty("networks").GetProperty("app").GetProperty("name").GetString(), Is.EqualTo(appNetwork));
            Assert.That(document.GetProperty("networks").GetProperty("default").GetProperty("name").GetString(), Is.EqualTo(candidateNetwork));
            Assert.That(candidateNetwork, Has.Length.LessThanOrEqualTo(63));
        });
    }

    [Test]
    public void ComposeWithTheSettingOff_PublishesThePortAsBefore()
    {
        var document = Build(null, Guid.NewGuid());

        var web = document.GetProperty("services").GetProperty("web");
        Assert.Multiple(() =>
        {
            Assert.That(web.GetProperty("ports")[0].GetProperty("host_ip").GetString(), Is.EqualTo("10.20.30.40"));
            Assert.That(web.TryGetProperty("networks", out _), Is.False);
            Assert.That(document.GetProperty("networks").GetProperty("default").TryGetProperty("labels", out _), Is.True);
        });
    }

    [Test]
    public void AComposeServiceOnTheAppNetworkIsReadByItsAlias()
    {
        using var json = JsonDocument.Parse("""{"Name":"/automaton-p-web-1","HostConfig":{"PortBindings":{}},"NetworkSettings":{"Ports":{"8080/tcp":null}}}""");
        var labels = new Dictionary<string, string> { [HostContainerRuntimeEndpoint.PortLabel] = "8080" };

        var result = HostContainerComposeProjectExecutor.ReadComposeEndpoint(json.RootElement, new string('a', 64), true, labels, "10.20.30.40");

        Assert.That((result.HostAddress, result.HostPort), Is.EqualTo((HostContainerRuntimeEndpoint.NetworkAlias("automaton-p-web-1"), (int?)8080)));
    }

    [Test]
    public void AComposeServiceOnTheAppNetworkThatPublishesAPortIsRefused()
    {
        using var json = JsonDocument.Parse("""{"Name":"/automaton-p-web-1","HostConfig":{"PortBindings":{"8080/tcp":[{"HostPort":"1"}]}}}""");
        var labels = new Dictionary<string, string> { [HostContainerRuntimeEndpoint.PortLabel] = "8080" };

        Assert.Throws<JsonException>(() => HostContainerComposeProjectExecutor.ReadComposeEndpoint(json.RootElement, new string('a', 64), true, labels, "10.20.30.40"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TheStaticSiteContainerPublishesOnlyWithTheSettingOff(bool settingOn)
    {
        var previous = (Environment.GetEnvironmentVariable(AppNetworkService.SettingName), AppNetworkService.InContainer,
            Environment.GetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS"), Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID"));
        Environment.SetEnvironmentVariable(AppNetworkService.SettingName, settingOn ? "true" : "false");
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, "test-secret");
        Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS", "172.22.0.1");
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID", $"sh_{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", RunnerPurposes.Managed);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_APPLICATION_PROFILE", RunnerApplicationProfiles.MachineManagement);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", RunnerCapabilities.ManagedContainerExecution);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_ID", Scope.MachineRunnerId.ToString("D"));
        AppNetworkService.InContainer = () => true;
        var calls = new List<string[]>();
        try
        {
            var installation = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID")!;
            var container = new MachineStaticServingContainer((args, _, _) =>
            {
                calls.Add([.. args]);
                var output = args[1] switch
                {
                    "volume" => JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["automaton.managed"] = "true", ["automaton.storage-scope"] = "workspace",
                        ["automaton.resource"] = "machine-workspace-volume", ["automaton.installation-id"] = installation
                    }),
                    "network" when args[2] == "inspect" => JsonSerializer.Serialize(MachineStaticServingContainer.NetworkLabels(Scope)),
                    _ => ""
                };
                var missing = args is ["docker", "container", "inspect", ..];
                return Task.FromResult(missing ? new InfrastructureCommandResponse { Error = "No such container" } : new InfrastructureCommandResponse { Success = true, Output = output });
            }, new MachineStaticServingOptions());

            await container.EnsureAsync(Scope, CancellationToken.None).ContinueWith(_ => { });

            var run = calls.Single(c => c[1] == "run").ToList();
            if (settingOn)
            {
                Assert.That(run, Does.Not.Contain("--publish"));
                Assert.That(run[run.IndexOf("--network") + 1], Is.EqualTo(MachineStaticServingContainer.NetworkName()));
                Assert.That(run, Does.Contain($"{HostContainerRuntimeEndpoint.PortLabel}=8080"));
                Assert.That(MachineStaticServingContainer.NetworkName(), Has.Length.LessThanOrEqualTo(63));
            }
            else
            {
                Assert.That(run, Does.Contain("--publish"));
                Assert.That(run, Does.Not.Contain("--network"));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, previous.Item1);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS", previous.Item3);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID", previous.Item4);
            AppNetworkService.InContainer = previous.Item2;
        }
    }

    [Test]
    public void AnActionGetsTheAppsAddressOnItsNetworkOnlyWithTheSettingOn()
    {
        var previous = (Environment.GetEnvironmentVariable(AppNetworkService.SettingName), AppNetworkService.InContainer);
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, "test-secret");
        AppNetworkService.InContainer = () => true;
        try
        {
            var registry = new RunnerRuntimeRegistry();
            Guid app = Guid.NewGuid(), target = Guid.NewGuid();
            registry.Register(app, target, 8080, "app-0123456789abcdef");
            var service = new AppActionExecutionService(new RunnerWorkspaceService(), null, null, registry);
            ExecuteAppActionModuleRequest Request() => new() { AppId = app, DeploymentTargetId = target };

            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, "true");
            var on = Request();
            service.AddAppInternalUrl(on, machineManagement: true);
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, "false");
            var off = Request();
            service.AddAppInternalUrl(off, machineManagement: true);

            Assert.That(on.Secrets["AUTOMATON_APP_INTERNAL_URL"], Is.EqualTo("http://app-0123456789abcdef:8080"));
            Assert.That(off.Secrets, Does.Not.ContainKey("AUTOMATON_APP_INTERNAL_URL"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, previous.Item1);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
            AppNetworkService.InContainer = previous.Item2;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ABuildStaysOnTheDefaultNetworkWhateverTheSetting(bool settingOn)
    {
        var previous = Environment.GetEnvironmentVariable(AppNetworkService.SettingName);
        Environment.SetEnvironmentVariable(AppNetworkService.SettingName, settingOn ? "true" : "false");
        try
        {
            var result = await HostContainerExecutionScenarios.RunLabeledMachineVolumeBuildAsync();
            Assert.That(result.BuildCommand, Does.Contain("--network bridge"));
            Assert.That(result.BuildCommand, Does.Not.Contain("automaton-workload-"));
        }
        finally { Environment.SetEnvironmentVariable(AppNetworkService.SettingName, previous); }
    }

    [Test]
    public async Task RealDocker_ComposeAppStaticSiteActionAndBuildStayOnTheirOwnNetworks()
    {
        if (!await AppNetworkServiceTests.Docker("compose", "version").ContinueWith(t => !t.IsFaulted && t.Result.Success)
            || !(await AppNetworkServiceTests.Docker("info", "--format", "{{.ServerVersion}}")).Success)
        {
            if (Environment.GetEnvironmentVariable("CI") is not null) Assert.Fail("Docker and Compose are required in CI for this proof.");
            Assert.Ignore("Docker with Compose is not available on this host.");
        }
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var runner = "automaton-appnet-runner-" + suffix;
        var scope = new HostContainerScope(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: Guid.NewGuid());
        var other = new HostContainerScope(Guid.Empty, Guid.Empty, Guid.NewGuid(), scope.DeploymentTargetId, MachineRunnerId: scope.MachineRunnerId);
        var candidate = Guid.NewGuid();
        var longName = new string('a', 40);
        var previous = (Environment.GetEnvironmentVariable(AppNetworkService.SettingName), AppNetworkService.InContainer,
            Environment.GetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS"), Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID"));
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID", $"sh_{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(AppNetworkService.SettingName, "true");
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, "test-secret");
        Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS", "10.99.99.99");
        AppNetworkService.InContainer = () => true;
        Task<InfrastructureCommandResponse> Real(IReadOnlyList<string> args, TimeSpan _, CancellationToken __) => AppNetworkServiceTests.Docker(args.Skip(1).ToArray());
        var networks = new AppNetworkService(Real, runnerContainer: runner);
        var otherNetworks = new AppNetworkService(Real);
        var compose = new HostContainerComposeProjectExecutor(Real, null, networks);
        var request = new HostContainerExecutionRequest
        {
            Scope = scope, Operation = HostContainerOperationKinds.ApplyComposeProject, CandidateId = candidate,
            Compose = new ApplicationComposeSpec
            {
                PublicService = "web",
                Services =
                [
                    new ApplicationComposeService { Name = "web", Image = "busybox:1.37", Port = 8080,
                        Command = ["sh", "-c", "echo web > /tmp/index.html; httpd -f -p 8080 -h /tmp"] },
                    new ApplicationComposeService { Name = "db", Image = "busybox:1.37",
                        Command = ["sh", "-c", "echo db > /tmp/index.html; httpd -f -p 9090 -h /tmp"] }
                ]
            },
            ContainerLimits = new(2m, 512, 128), SharedMemoryMb = 64, DockerLogMaxSizeMb = 10, DockerLogMaxFiles = 3
        };
        var staticNetwork = MachineStaticServingContainer.NetworkName();
        try
        {
            Assert.That((await AppNetworkServiceTests.Docker("run", "-d", "--name", runner, "busybox:1.37", "sleep", "300")).Success);

            var applied = await compose.ExecuteAsync(request, default);
            Assert.That(applied.Success, Is.True, applied.Error);
            Assert.That(applied.HostAddress, Is.Not.Null.And.StartWith("app-"));
            var project = HostContainerComposeDocumentBuilder.ProjectName(scope, candidate);
            async Task<string> FromRunner(string url) => (await AppNetworkServiceTests.Docker("exec", runner, "wget", "-q", "-O-", "-T", "5", url)).Output.Trim();
            Assert.That(await FromRunner($"http://{applied.HostAddress}:{applied.HostPort}/"), Is.EqualTo("web"), "the Compose app answers through the Runner");
            Assert.That((await AppNetworkServiceTests.Docker("exec", $"{project}-web-1", "wget", "-q", "-O-", "-T", "5", "http://db:9090/")).Output.Trim(), Is.EqualTo("db"), "services reach each other");
            Assert.That((await AppNetworkServiceTests.Docker("port", $"{project}-web-1")).Output.Trim(), Is.Empty, "no published port");
            Assert.That((await FromRunner("http://db:9090/")), Is.Empty, "the Runner does not reach the private service");

            var appNetwork = AppNetworkService.NetworkName(scope.AppId, scope.DeploymentTargetId);
            var otherNetwork = await otherNetworks.CreateOrFindAsync(other.AppId, other.DeploymentTargetId, default);
            Assert.That((await AppNetworkServiceTests.Docker("run", "-d", "--name", $"{longName}-{suffix}-other", "--network", otherNetwork, "busybox:1.37", "sh", "-c", "echo other > /tmp/index.html; httpd -f -p 8080 -h /tmp")).Success);

            async Task<InfrastructureCommandResponse> FromAction(string network, string url) => await AppNetworkServiceTests.Docker(
                "run", "--rm", "--network", network, "busybox:1.37", "wget", "-q", "-O-", "-T", "4", url);
            Assert.That((await FromAction(appNetwork, $"http://{applied.HostAddress}:8080/")).Output.Trim(), Is.EqualTo("web"), "an Action reaches its own app");
            var otherIp = (await AppNetworkServiceTests.Docker("inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", $"{longName}-{suffix}-other")).Output.Trim();
            var answer = "";
            for (var attempt = 0; attempt < 10 && answer != "other"; attempt++)
            {
                if (attempt > 0) await Task.Delay(500);
                answer = (await FromAction(otherNetwork, $"http://{otherIp}:8080/")).Output.Trim();
            }
            Assert.That(answer, Is.EqualTo("other"), "the other app answers on its own network");
            Assert.That((await FromAction(appNetwork, $"http://{otherIp}:8080/")).Success, Is.False, "an Action reaches no other app");
            Assert.That((await FromAction("bridge", $"http://{applied.HostAddress}:8080/")).Success, Is.False, "a build reaches no app by name");
            var webIp = (await AppNetworkServiceTests.Docker("inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}", $"{project}-web-1")).Output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var ip in webIp)
                Assert.That((await FromAction("bridge", $"http://{ip}:8080/")).Success, Is.False, "a build reaches no app by address");

            var labels = MachineStaticServingContainer.NetworkLabels(scope);
            var site = $"automaton-static-{suffix}";
            var siteNetwork = await networks.CreateOrFindNamedAsync(staticNetwork, labels, default);
            await networks.JoinRunnerToAsync(siteNetwork, default);
            Assert.That((await AppNetworkServiceTests.Docker(["run", "-d", "--name", site, .. HostContainerRuntimeEndpoint.NetworkArguments(siteNetwork, site, 8080),
                "busybox:1.37", "sh", "-c", "echo site > /tmp/index.html; httpd -f -p 8080 -h /tmp"])).Success);
            await Task.Delay(1000);
            Assert.That(await FromRunner($"http://{HostContainerRuntimeEndpoint.NetworkAlias(site)}:8080/"), Is.EqualTo("site"), "the static site answers through the Runner");
            Assert.That((await FromAction(appNetwork, $"http://{HostContainerRuntimeEndpoint.NetworkAlias(site)}:8080/")).Success, Is.False, "an app does not reach the static site");
        }
        finally
        {
            await AppNetworkServiceTests.Docker("rm", "-f", runner, $"{longName}-{suffix}-other", $"automaton-static-{suffix}");
            await compose.ExecuteAsync(request with { Operation = HostContainerOperationKinds.RemoveComposeProject }, default);
            await networks.RemoveAsync(scope.AppId, scope.DeploymentTargetId, default);
            await otherNetworks.RemoveAsync(other.AppId, other.DeploymentTargetId, default);
            await AppNetworkServiceTests.Docker("network", "rm", staticNetwork);
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, previous.Item1);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS", previous.Item3);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID", previous.Item4);
            AppNetworkService.InContainer = previous.Item2;
        }
        var left = await AppNetworkServiceTests.Docker("network", "ls", "--quiet", "--filter", $"label=com.automaton.deployment-target-id={scope.DeploymentTargetId}");
        Assert.That(left.Output.Trim(), Is.Empty);
    }
}
