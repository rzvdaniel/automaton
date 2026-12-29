using System.Text.Json;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class MachineStaticServingContainerTests
{
    private readonly Dictionary<string, string?> previousEnvironment = new(StringComparer.Ordinal);

    [SetUp]
    public void SetUp()
    {
        Set("AUTOMATON_RUNNER_PURPOSE", RunnerPurposes.Managed);
        Set("AUTOMATON_RUNNER_APPLICATION_PROFILE", RunnerApplicationProfiles.MachineManagement);
        Set("AUTOMATON_RUNNER_CAPABILITIES", RunnerCapabilities.ManagedContainerExecution);
        Set("AUTOMATON_RUNTIME_HOST_ADDRESS", "172.22.0.1");
        Set("AUTOMATON_RUNNER_ID", Guid.NewGuid().ToString("D"));
        Set("AUTOMATON_RUNNER_INSTALLATION_ID", $"sh_{Guid.NewGuid():N}");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var (name, value) in previousEnvironment)
            Environment.SetEnvironmentVariable(name, value);
    }

    [Test]
    public async Task WithAppNetworksOffANewRunnerStillJoinsAStaticContainerThatIsOnItsOwnNetwork()
    {
        var runnerId = Guid.Parse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID")!);
        var installationId = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID")!;
        var calls = new List<IReadOnlyList<string>>();
        var name = $"automaton-static-{installationId[3..]}";
        var previousProbe = AppNetworkService.InContainer;
        Set(AppNetworkService.SettingName, "false");
        AppNetworkService.InContainer = () => true;
        try
        {
            var container = new MachineStaticServingContainer((args, _, _) =>
            {
                calls.Add(args.ToArray());
                object? output = args[1] switch
                {
                    "volume" => new Dictionary<string, string>
                    {
                        ["automaton.managed"] = "true", ["automaton.storage-scope"] = "workspace",
                        ["automaton.resource"] = "machine-workspace-volume", ["automaton.installation-id"] = installationId
                    },
                    "container" => new
                    {
                        Name = "/" + name,
                        Config = new { Labels = new Dictionary<string, string>
                        {
                            ["automaton.managed"] = "true", ["automaton.machine-runner-id"] = runnerId.ToString("D"),
                            ["automaton.installation-id"] = installationId, ["automaton.resource"] = "machine-static-server",
                            [HostContainerRuntimeEndpoint.PortLabel] = "8080"
                        } },
                        State = new { Running = true },
                        HostConfig = new { PortBindings = new { } }
                    },
                    _ => null
                };
                return Task.FromResult(new InfrastructureCommandResponse { Success = true, Output = output is null ? "" : JsonSerializer.Serialize(output) });
            }, new MachineStaticServingOptions());

            var endpoint = await container.EnsureAsync(new HostContainerScope(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: runnerId), CancellationToken.None);

            Assert.That(endpoint?.Address, Is.EqualTo($"{HostContainerRuntimeEndpoint.NetworkAlias(name)}.{MachineStaticServingContainer.NetworkName()}"));
            Assert.That(calls.Any(call => call is ["docker", "network", "connect", var network, _] && network == MachineStaticServingContainer.NetworkName()));
        }
        finally { AppNetworkService.InContainer = previousProbe; }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnOldStaticContainerIsReplacedOnlyWhenTheNewOneAnswers(bool answers)
        => await MoveStaticContainerAsync(answers, pulls: true, answers ? ["rename", "run", "rm"] : ["rename", "run", "rm", "rename"]);

    [Test]
    public async Task AnImageThatCannotBeDownloadedLeavesTheOldStaticContainerAndIsNotPulledForARequest()
        => await MoveStaticContainerAsync(answers: false, pulls: false, []);

    private async Task MoveStaticContainerAsync(bool answers, bool pulls, string[] changes)
    {
        var runnerId = Guid.Parse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID")!);
        var installationId = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID")!;
        var name = $"automaton-static-{installationId[3..]}";
        var scope = new HostContainerScope(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: runnerId);
        var docker = new FakeDocker(scope, installationId, name) { Pulls = pulls };
        var containers = docker.Containers;
        var previousProbe = AppNetworkService.InContainer;
        Set(AppNetworkService.SettingName, "true");
        Set(RunnerGatewayAccess.SecretEnvironmentVariable, "test-secret");
        AppNetworkService.InContainer = () => true;
        try
        {
            var container = new MachineStaticServingContainer(docker.ExecuteAsync, new MachineStaticServingOptions(), _ => Task.FromResult(answers));

            await container.EnsureAsync(scope, CancellationToken.None);
            Assert.That(docker.PullCount, Is.Zero, "a request never moves the container");
            await container.MoveExistingAsync(scope, new SemaphoreSlim(1, 1), CancellationToken.None);
            var endpoint = await container.EnsureAsync(scope, CancellationToken.None);

            Assert.That(containers, Is.EqualTo(new Dictionary<string, bool> { [name] = answers }), "one container is left, under its own name");
            Assert.That(endpoint?.Address, Is.EqualTo(answers ? $"{HostContainerRuntimeEndpoint.NetworkAlias(name)}.{MachineStaticServingContainer.NetworkName()}" : "172.22.0.1"));
            Assert.That(docker.Changes, Is.EqualTo(changes));
            Assert.That(docker.PullCount, Is.EqualTo(1));
            docker.Pulls = true;

            (containers[$"{name}-previous"], containers[name]) = (false, true);
            await new MachineStaticServingContainer(docker.ExecuteAsync, new MachineStaticServingOptions(), _ => Task.FromResult(true)).MoveExistingAsync(scope, new SemaphoreSlim(1, 1), CancellationToken.None);
            Assert.That(containers, Is.EqualTo(new Dictionary<string, bool> { [name] = true }), "a move that was interrupted is finished");
        }
        finally { AppNetworkService.InContainer = previousProbe; }
    }

    [Test]
    public async Task EnsureAsync_BindsToConfiguredPrivateAddressAndAllowsImageMetadataLabels()
    {
        var runnerId = Guid.Parse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID")!);
        var installationId = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID")!;
        var calls = new List<IReadOnlyList<string>>();
        var containerInspections = 0;
        var labels = new Dictionary<string, string>
        {
            ["automaton.managed"] = "true",
            ["automaton.machine-runner-id"] = runnerId.ToString("D"),
            ["automaton.installation-id"] = installationId,
            ["automaton.resource"] = "machine-static-server",
            ["maintainer"] = "NGINX Docker Maintainers <docker-maint@nginx.com>"
        };
        var execute = (IReadOnlyList<string> args, TimeSpan _, CancellationToken _) =>
        {
            calls.Add(args.ToArray());
            if (args[1] == "volume")
                return Task.FromResult(new InfrastructureCommandResponse { Success = true, Output = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["automaton.managed"] = "true",
                    ["automaton.storage-scope"] = "workspace",
                    ["automaton.resource"] = "machine-workspace-volume",
                    ["automaton.installation-id"] = installationId
                }) });
            if (args[1] == "container")
            {
                containerInspections++;
                return containerInspections == 1
                    ? Task.FromResult(new InfrastructureCommandResponse { Error = "No such container" })
                    : Task.FromResult(new InfrastructureCommandResponse
                    {
                        Success = true,
                        Output = JsonSerializer.Serialize(new
                        {
                            Config = new { Labels = labels },
                            State = new { Running = true },
                            NetworkSettings = new
                            {
                                Ports = new Dictionary<string, object[]>
                                {
                                    ["8080/tcp"] = [new { HostIp = "172.22.0.1", HostPort = "43210" }]
                                }
                            }
                        })
                    });
            }
            return Task.FromResult(new InfrastructureCommandResponse { Success = true });
        };
        var asked = new List<MachineStaticServerEndpoint>();
        var container = new MachineStaticServingContainer(execute, new MachineStaticServingOptions(), started =>
        {
            asked.Add(started);
            return Task.FromResult(true);
        });
        var scope = new HostContainerScope(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: runnerId);

        var endpoint = await container.EnsureAsync(scope, CancellationToken.None);
        var run = calls.Single(arguments => arguments.Count > 1 && arguments[1] == "run");

        Assert.Multiple(() =>
        {
            Assert.That(endpoint?.Address, Is.EqualTo("172.22.0.1"));
            Assert.That(endpoint?.Port, Is.EqualTo(43210));
            Assert.That(asked, Is.EqualTo(new[] { endpoint }), "a new container is used once it answers");
            Assert.That(run, Does.Contain("172.22.0.1::8080/tcp"));
            Assert.That(labels.ContainsKey("maintainer"), Is.True);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AReloadIsFinishedOnceTheOldWorkersAreGone(bool reloads)
    {
        var runnerId = Guid.Parse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID")!);
        var installationId = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID")!;
        var scope = new HostContainerScope(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: runnerId);
        var docker = new FakeDocker(scope, installationId, $"automaton-static-{installationId[3..]}");
        var sinceReload = new System.Diagnostics.Stopwatch();
        var container = new MachineStaticServingContainer((args, timeout, token) =>
        {
            if (args[^1] != "reload") return docker.ExecuteAsync(args, timeout, token);
            sinceReload.Start();
            return Task.FromResult(new InfrastructureCommandResponse { Success = reloads });
        }, new MachineStaticServingOptions());

        Assert.That(await container.ReloadAsync(scope, CancellationToken.None), Is.EqualTo(reloads));

        Assert.That(sinceReload.Elapsed >= MachineStaticServingContainer.OldWorkersStopWithin * 0.9, Is.EqualTo(reloads));
    }

    private void Set(string name, string value)
    {
        previousEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class FakeDocker(HostContainerScope scope, string installationId, string name)
    {
        public Dictionary<string, bool> Containers { get; } = new() { [name] = false };
        public List<string> Changes { get; } = [];
        public bool Pulls { get; set; } = true;
        public int PullCount { get; private set; }

        public Task<InfrastructureCommandResponse> ExecuteAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
        {
            if (args[1] == "pull") PullCount++;
            if (args[1] == "pull" && !Pulls) return Task.FromResult(new InfrastructureCommandResponse { Error = "registry unavailable" });
            if (args[1] == "container" && !Containers.ContainsKey(args[^1]))
                return Task.FromResult(new InfrastructureCommandResponse { Error = "No such container" });
            object? output = args[1] switch
            {
                "volume" => new Dictionary<string, string>
                {
                    ["automaton.managed"] = "true", ["automaton.storage-scope"] = "workspace",
                    ["automaton.resource"] = "machine-workspace-volume", ["automaton.installation-id"] = installationId
                },
                "network" when args[2] == "inspect" => MachineStaticServingContainer.NetworkLabels(scope),
                "container" => Inspect(args[^1]),
                _ => null
            };
            Change(args);
            return Task.FromResult(new InfrastructureCommandResponse { Success = true, Output = output is null ? "" : JsonSerializer.Serialize(output) });
        }

        private void Change(IReadOnlyList<string> args)
        {
            if (args[1] is not ("rename" or "rm" or "run")) return;
            Changes.Add(args[1]);
            if (args[1] == "run") Containers.Add(name, true);
            else if (Containers.Remove(args[1] == "rm" ? args[^1] : args[2], out var state) && args[1] == "rename") Containers[args[3]] = state;
        }

        private object Inspect(string container)
        {
            var labels = new Dictionary<string, string>
            {
                ["automaton.managed"] = "true", ["automaton.machine-runner-id"] = scope.MachineRunnerId.ToString("D"),
                ["automaton.installation-id"] = installationId, ["automaton.resource"] = "machine-static-server"
            };
            if (Containers[container]) labels[HostContainerRuntimeEndpoint.PortLabel] = "8080";
            return new
            {
                Name = "/" + container, Config = new { Labels = labels }, State = new { Running = true }, HostConfig = new { PortBindings = new { } },
                NetworkSettings = new { Ports = new Dictionary<string, object[]> { ["8080/tcp"] = [new { HostIp = "172.22.0.1", HostPort = "43210" }] } }
            };
        }
    }
}
