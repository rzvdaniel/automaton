using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class HostContainerRuntimeTests
{
    private static readonly string ContainerId = new('a', 64);
    private static readonly string Digest = "example/runtime@sha256:" + new string('b', 64);
    private HostContainerScope scope = null!;
    private MachineContainerTestEnvironment machine = null!;
    private readonly List<IReadOnlyList<string>> calls = [];

    [SetUp]
    public void SetUp()
    {
        machine = MachineContainerTestEnvironment.Create();
        scope = MachineContainerTestEnvironment.CurrentScope();
        calls.Clear();
        Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HOST_ADDRESS", "172.17.0.1");
    }

    [TearDown]
    public void TearDown() => machine.Dispose();

    private HostContainerExecutionRequest CreateRequest() => new()
    {
        Scope = scope, Operation = HostContainerOperationKinds.CreateApplicationContainer,
        CandidateId = Guid.NewGuid(), RequestedImage = Digest, ContainerPort = 8080,
        Resources = new("source", "artifact", "data"),
        SharedMemoryMb = 64, DockerLogMaxSizeMb = 10, DockerLogMaxFiles = 3,
        ContainerLimits = new(1m, 1024, 256), MinimumFreeDiskMb = 256,
        Command = new() { Executable = "scripts/serve", WorkingDirectory = "output", Arguments = ["space separated", "--flag"] },
        Storage = new() { DataDirectory = "database", Mounts = [new() { Name = "uploads", RelativePath = "media/files" }] }
    };

    private HostContainerExecutionRequest Operation(string operation, string reference = "candidate-name") => new()
    {
        Scope = scope, Operation = operation, ContainerId = reference
    };

    private HostContainerExecutionService Service(Func<IReadOnlyList<string>, InfrastructureCommandResponse>? execute = null)
        => new((args, _, _) =>
        {
            calls.Add(args.ToArray());
            var candidateMissing = args.Count > 3 && args[1] == "container" && args[2] == "inspect"
                && args[^1].StartsWith("automaton-app-", StringComparison.Ordinal);
            return Task.FromResult(execute?.Invoke(args) ?? new InfrastructureCommandResponse
            {
                Success = !candidateMissing,
                Error = candidateMissing ? $"Error: No such object: {args[^1]}" : string.Empty,
                Output = args[1] == "volume" ? VolumeLabels()
                    : args[1] == "image" ? Digest
                    : args[1] == "create" ? ContainerId : Inspection().ToJsonString()
            });
        }, new MachineWorkloadDiskAdmission(_ => long.MaxValue));

    private static string VolumeLabels() => MachineContainerTestEnvironment.CurrentVolumeLabels();

    [TestCase(HostContainerOperationKinds.StartContainer, false)]
    [TestCase(HostContainerOperationKinds.StartComposeProject, false)]
    [TestCase(HostContainerOperationKinds.ApplyComposeProject, false)]
    [TestCase(HostContainerOperationKinds.StopContainer, true)]
    public async Task NothingStartsAnAppWhileARestoreReplacesItsData(string operation, bool allowed)
    {
        var service = Service();
        var request = Operation(operation);
        using (service.DataGate.BeginRestore(scope.AppId))
        {
            var result = await service.ExecuteAsync(request);
            Assert.That(result.ErrorCode == "restore_running", Is.EqualTo(!allowed));
            Assert.That(calls.Any(), Is.EqualTo(allowed));
        }
        Assert.That((await service.ExecuteAsync(request)).ErrorCode, Is.Not.EqualTo("restore_running"));
    }

    [TestCase(HostContainerOperationKinds.StartComposeProject)]
    [TestCase(HostContainerOperationKinds.ApplyComposeProject)]
    public async Task AnAppWithAccessToAnotherAppsDataDoesNotStartWhileThatDataIsRestored(string operation)
    {
        var service = Service();
        var source = Guid.NewGuid();
        var request = Operation(operation) with { GrantedMounts = [new(source, Guid.NewGuid(), "db", "/granted/shop/db", false)] };
        using (service.DataGate.BeginRestore(source))
        {
            var result = await service.ExecuteAsync(request);
            Assert.That((result.ErrorCode, result.Error), Is.EqualTo(("restore_running", AppDataGate.UserText(source))));
        }
        Assert.That(calls, Is.Empty);
        Assert.That((await service.ExecuteAsync(request)).ErrorCode, Is.Not.EqualTo("restore_running"));
    }

    [Test]
    public async Task ARequestForAnotherRunnerIsRefusedBeforeTheRestoreIsLookedAt()
    {
        var service = Service();
        var request = Operation(HostContainerOperationKinds.StartContainer) with { Scope = scope with { MachineRunnerId = Guid.NewGuid() } };
        using (service.DataGate.BeginRestore(scope.AppId))
            Assert.That((await service.ExecuteAsync(request)).ErrorCode, Is.EqualTo("scope"));
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task ApplicationContainerHasReadOnlyRootBoundedScratchAndConfiguredLogs()
    {
        var result = await Service().ExecuteAsync(CreateRequest());
        Assert.That(result.Success, Is.True);
        var create = calls.Single(arguments => arguments.Count > 1 && arguments[1] == "create");
        var command = string.Join(' ', create);
        Assert.Multiple(() =>
        {
            Assert.That(command, Does.Contain("--read-only"));
            Assert.That(command, Does.Contain("/tmp:rw,nosuid,nodev,size=32m,mode=1777"));
            Assert.That(command, Does.Contain("--shm-size 64m"));
            Assert.That(command, Does.Contain("--log-driver local"));
            Assert.That(command, Does.Contain("max-size=10m"));
            Assert.That(command, Does.Contain("max-file=3"));
            Assert.That(command, Does.Contain("target=/automaton/data"));
        });
    }

    [TestCase(HostContainerOperationKinds.CreateApplicationContainer)]
    [TestCase(HostContainerOperationKinds.RunBuild)]
    public async Task ApplicationAndBuildContainersRequireServerProvidedLimits(string operation)
    {
        var request = CreateRequest() with
        {
            Operation = operation,
            SharedMemoryMb = null,
            DockerLogMaxSizeMb = null,
            DockerLogMaxFiles = null
        };

        var result = await Service().ExecuteAsync(request);

        Assert.That(result.ErrorCode, Is.EqualTo("trusted_policy_unavailable"));
        Assert.That(calls, Is.Empty);
    }

    private JsonObject Inspection(bool running = true, string? port = "49152") => new()
    {
        ["Id"] = ContainerId,
        ["State"] = new JsonObject { ["Running"] = running },
        ["Config"] = new JsonObject
        {
            ["Labels"] = new JsonObject
            {
                ["com.automaton.managed"] = "true", ["com.automaton.runtime-kind"] = "generic",
                ["com.automaton.app-id"] = scope.AppId.ToString(),
                ["com.automaton.deployment-target-id"] = scope.DeploymentTargetId.ToString(),
                ["com.automaton.machine-runner-id"] = scope.MachineRunnerId.ToString()
            }
        },
        ["HostConfig"] = new JsonObject
        {
            ["NetworkMode"] = "bridge", ["PortBindings"] = new JsonObject { ["8080/tcp"] = Bindings("0") }
        },
        ["NetworkSettings"] = new JsonObject
        {
            ["Ports"] = port is null ? new JsonObject() : new JsonObject { ["8080/tcp"] = Bindings(port) }
        }
    };

    private static JsonArray Bindings(string port) => new(new JsonObject { ["HostIp"] = "172.17.0.1", ["HostPort"] = port });

    private async Task<(string Hash, HostContainerExecutionRequest Request)> CreatedCandidateAsync()
    {
        var request = CreateRequest() with { Environment = new Dictionary<string, string> { ["SECRET"] = "old" } };
        await Service().ExecuteAsync(request);
        var create = calls.Single(arguments => arguments.Count > 1 && arguments[1] == "create");
        var label = create.Single(argument => argument.StartsWith(HostContainerExecutionService.EnvironmentHashLabel + "=", StringComparison.Ordinal));
        
        calls.Clear();
        return (label[(label.IndexOf('=') + 1)..], request);
    }

    private Func<IReadOnlyList<string>, InfrastructureCommandResponse> StoppedCandidate(string? hash, HostContainerExecutionRequest request)
    {
        var removed = false;
        return args =>
        {
            if (args.Count > 3 && args[1] == "container" && args[2] == "inspect"
                && args[^1].StartsWith("automaton-app-", StringComparison.Ordinal))
            {
                if (removed) return new() { Success = false, Error = $"Error: No such object: {args[^1]}" };
                var state = Inspection(running: false);
                var labels = (JsonObject)state["Config"]!["Labels"]!;
                labels["automaton.requested-image"] = Digest;
                labels["automaton.resolved-image"] = Digest;
                if (hash is not null) labels[HostContainerExecutionService.EnvironmentHashLabel] = hash;
                return new() { Success = true, Output = state.ToJsonString() };
            }
            if (args[1] == "rm") { removed = true; return new() { Success = true }; }
            return args[1] == "volume" ? new() { Success = true, Output = VolumeLabels() }
                : args[1] == "image" ? new() { Success = true, Output = Digest }
                : args[1] == "create" ? new() { Success = true, Output = ContainerId }
                : new() { Success = true, Output = Inspection().ToJsonString() };
        };
    }

    [Test]
    public async Task StoppedCandidateWithMatchingEnvironmentIsReused()
    {
        var (hash, request) = await CreatedCandidateAsync();
        var result = await Service(StoppedCandidate(hash, request)).ExecuteAsync(request);
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(calls.Any(call => call[1] is "rm" or "create"), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StoppedCandidateWithChangedOrUnlabeledEnvironmentIsRecreated(bool labeled)
    {
        var (hash, request) = await CreatedCandidateAsync();
        var changed = request with { Environment = new Dictionary<string, string> { ["SECRET"] = "new" } };
        var result = await Service(StoppedCandidate(labeled ? hash : null, changed)).ExecuteAsync(changed);
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(calls.Any(call => call[1] == "rm" && call[2] == "-f"), Is.True);
        var create = calls.Single(call => call[1] == "create");
        Assert.That(string.Join(' ', create), Does.Not.Contain(hash));
    }

    [Test]
    public async Task CreateUsesOnlyScopedVolumeSubpathsAndSandboxedImmutableCommand()
    {
        var request = CreateRequest();
        request.Command!.Environment["AUTOMATON_PORT"] = "9999";
        request.Command.Environment["MODE"] = "command";
        request = request with { Environment = new Dictionary<string, string> { ["MODE"] = "request" } };
        var result = await Service().ExecuteAsync(request);
        HostContainerRuntimeCreateAssertions.Verify(scope, request, result, calls, Digest);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreateReusesDirectRuntimeCommandSemantics(bool shell)
    {
        var request = CreateRequest();
        request.Command!.Executable = "echo";
        request.Command.UseShell = shell;
        request.Command.Arguments = ["a'b", "$HOME", "two words"];
        Assert.That((await Service().ExecuteAsync(request)).Success, Is.True);
        var args = calls.Last().ToList();
        Assert.That(args[args.IndexOf("--entrypoint") + 1], Is.EqualTo(shell ? "/bin/sh" : "echo"));
        Assert.That(args.Skip(args.IndexOf(Digest) + 1), Is.EqualTo(shell
            ? new[] { "-c", "'echo' 'a'\\''b' '$HOME' 'two words'" }
            : new[] { "a'b", "$HOME", "two words" }));
    }

    [TestCase("app-id")]
    [TestCase("deployment-target-id")]
    [TestCase("machine-runner-id")]
    [TestCase("managed")]
    [TestCase("runtime-kind")]
    public async Task EveryOperationRejectsWrongOwnershipBeforeMutationOrLogs(string label)
    {
        foreach (var operation in new[] { HostContainerOperationKinds.StartContainer, HostContainerOperationKinds.InspectContainer,
            HostContainerOperationKinds.GetContainerLogs, HostContainerOperationKinds.RemoveContainer,
            HostContainerOperationKinds.StopContainer, HostContainerOperationKinds.EnableAutoRestart })
        {
            calls.Clear();
            var state = Inspection();
            state["Config"]!["Labels"]![$"com.automaton.{label}"] = "wrong";
            var result = await Service(_ => new() { Success = true, Output = state.ToJsonString() }).ExecuteAsync(Operation(operation));
            Assert.That(result.ErrorCode, Is.EqualTo("container_ownership"), operation);
            Assert.That(calls, Has.Count.EqualTo(1));
        }
    }

    [TestCase(HostContainerOperationKinds.StartContainer, "start")]
    [TestCase(HostContainerOperationKinds.StopContainer, "stop")]
    [TestCase(HostContainerOperationKinds.EnableAutoRestart, "update")]
    [TestCase(HostContainerOperationKinds.GetContainerLogs, "logs")]
    [TestCase(HostContainerOperationKinds.RemoveContainer, "rm")]
    public async Task OperationsInspectThenUseFullIdInsteadOfCallerName(string operation, string command)
    {
        var result = await Service().ExecuteAsync(Operation(operation));
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(calls[0], Is.EqualTo(new[] { "docker", "container", "inspect", "--format", "{{json .}}", "candidate-name" }));
        Assert.That(calls[1][1], Is.EqualTo(command));
        Assert.That(calls[1].Last(), Is.EqualTo(ContainerId));
    }

    [Test]
    public async Task StartInspectsBeforeAndAfterStartAndReturnsSecondEndpoint()
    {
        var inspectionCount = 0;
        var result = await Service(args =>
        {
            if (args.Contains("inspect"))
                return new() { Success = true, Output = Inspection(inspectionCount++ == 1, inspectionCount == 1 ? null : "49152").ToJsonString() };
            return new() { Success = true };
        }).ExecuteAsync(Operation(HostContainerOperationKinds.StartContainer));
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(calls.Select(call => call[1]), Is.EqualTo(new[] { "container", "start", "container" }));
        Assert.That(calls[2].Last(), Is.EqualTo(ContainerId));
        Assert.That(calls[2], Does.Not.Contain("candidate-name"));
        Assert.That(result.Running, Is.True);
        Assert.That(result.HostPort, Is.EqualTo(49152));
    }

    [TestCase(true, "49152")]
    [TestCase(false, "49152")]
    [TestCase(false, null)]
    [TestCase(false, "0")]
    public async Task InspectAcceptsAllocatedOrUnknownPortWithoutAssumingTiming(bool running, string? port)
    {
        var result = await Service(_ => new() { Success = true, Output = Inspection(running, port).ToJsonString() })
            .ExecuteAsync(Operation(HostContainerOperationKinds.InspectContainer));
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(result.Exists, Is.True);
        Assert.That(result.Running, Is.EqualTo(running));
        Assert.That(result.HostPort, Is.EqualTo(port is null or "0" ? null : (int?)49152));
        Assert.That(result.HostAddress, Is.EqualTo(result.HostPort.HasValue ? "172.17.0.1" : null));
    }

    [TestCase("not-json")]
    [TestCase("running-string")]
    [TestCase("short-id")]
    [TestCase("public-ip")]
    [TestCase("multiple-bindings")]
    [TestCase("bad-port")]
    [TestCase("missing-port")]
    [TestCase("host-network")]
    [TestCase("extra-publication")]
    [TestCase("duplicate")]
    public async Task InspectRejectsMalformedOrUnsafeState(string kind)
    {
        var state = Inspection();
        switch (kind)
        {
            case "running-string": state["State"]!["Running"] = "true"; break;
            case "short-id": state["Id"] = "abc"; break;
            case "public-ip": state["NetworkSettings"]!["Ports"]!["8080/tcp"]![0]!["HostIp"] = "0.0.0.0"; break;
            case "multiple-bindings": state["NetworkSettings"]!["Ports"]!["8080/tcp"]!.AsArray().Add(new JsonObject()); break;
            case "bad-port": state["NetworkSettings"]!["Ports"]!["8080/tcp"]![0]!["HostPort"] = "65536"; break;
            case "missing-port": state["NetworkSettings"]!["Ports"] = new JsonObject(); break;
            case "host-network": state["HostConfig"]!["NetworkMode"] = "host"; break;
            case "extra-publication": state["NetworkSettings"]!["Ports"]!["9999/tcp"] = Bindings("12345"); break;
        }
        var json = kind == "not-json" ? "not-json" : state.ToJsonString();
        if (kind == "duplicate") json = json.Replace("\"Running\":true", "\"Running\":false,\"Running\":true");
        var result = await Service(_ => new() { Success = true, Output = json })
            .ExecuteAsync(Operation(HostContainerOperationKinds.InspectContainer));
        Assert.That(result.ErrorCode, Is.EqualTo("container_inspect"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RemoveTreatsOnlyExactNotFoundAsIdempotentSuccess(bool missing)
    {
        var result = await Service(_ => new()
        {
            Error = missing ? "Error: No such container: candidate-name" : "Cannot connect to Docker daemon"
        }).ExecuteAsync(Operation(HostContainerOperationKinds.RemoveContainer));
        Assert.That(result.Success, Is.EqualTo(missing));
        Assert.That(calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RemoveFreesTheContainersImageAndCapsBuildCache()
    {
        var state = Inspection();
        state["Config"]!["Labels"]!["automaton.resolved-image"] = Digest;
        var result = await Service(args => new() { Success = true, Output = state.ToJsonString() })
            .ExecuteAsync(Operation(HostContainerOperationKinds.RemoveContainer));
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(calls.Select(call => string.Join(' ', call.Skip(1).Take(2))),
            Is.EqualTo(new[] { "container inspect", "rm -f", "rmi " + Digest, "builder prune" }));
        Assert.That(calls[3], Does.Contain("--keep-storage"));
    }

    [Test]
    public async Task RemoveSucceedsWhenTheImageIsStillInUse()
    {
        var state = Inspection();
        state["Config"]!["Labels"]!["automaton.resolved-image"] = Digest;
        var result = await Service(args => args[1] is "rmi" or "builder"
            ? new() { Error = "conflict: image is being used by running container" }
            : new() { Success = true, Output = state.ToJsonString() })
            .ExecuteAsync(Operation(HostContainerOperationKinds.RemoveContainer));
        Assert.That(result.Success, Is.True, result.Error);
    }

    [TestCase("success")]
    [TestCase("wrong-owner")]
    [TestCase("remove-failure")]
    [TestCase("list-failure")]
    public async Task TargetCleanup_DiscoversOrphansAndChecksFullOwnership(string scenario)
    {
        var state = Inspection();
        if (scenario == "wrong-owner") state["Config"]!["Labels"]!["com.automaton.machine-runner-id"] = Guid.NewGuid().ToString();
        var removed = false;
        var service = Service(args =>
        {
            if (args[1] == "network") return new() { Error = "Error: No such network: x" };
            if (args[1] == "ps") return new() { Success = scenario != "list-failure", Output = removed ? "" : ContainerId };
            if (args[1] == "rm")
            {
                removed = scenario != "remove-failure";
                return new() { Success = removed };
            }
            return new() { Success = true, Output = state.ToJsonString() };
        });
        var request = new HostContainerExecutionRequest { Scope = scope, Operation = HostContainerOperationKinds.RemoveTargetContainers };
        var result = await service.ExecuteAsync(request);
        Assert.That(result.Success, Is.EqualTo(scenario == "success"));
        if (scenario == "success") Assert.That((await service.ExecuteAsync(request)).Success, Is.True);
        if (scenario is "wrong-owner" or "list-failure") Assert.That(calls.Any(args => args[1] == "rm"), Is.False);
        Assert.That(calls[0], Does.Contain($"label=com.automaton.machine-runner-id={scope.MachineRunnerId}"));
        Assert.That(calls[0], Does.Contain($"label=com.automaton.app-id={scope.AppId}"));
        Assert.That(calls[0], Does.Contain($"label=com.automaton.deployment-target-id={scope.DeploymentTargetId}"));
    }

    [Test]
    public async Task LogsAreTail200AndBoundedEvenForOneHugeLine()
    {
        var logs = new string('x', 200_000) + "last";
        var result = await Service(args => new()
        {
            Success = true, Output = args[1] == "logs" ? logs : Inspection().ToJsonString()
        }).ExecuteAsync(Operation(HostContainerOperationKinds.GetContainerLogs));
        Assert.That(calls[1], Is.EqualTo(new[] { "docker", "logs", "--tail", "200", ContainerId }));
        Assert.That(result.Logs, Has.Length.EqualTo(65_536));
        Assert.That(result.Logs, Does.EndWith("last"));
    }

    [TestCase("../another-app")]
    [TestCase("/host")]
    [TestCase("C:\\host")]
    public async Task CreateRejectsUntrustedStoragePathsBeforeDocker(string path)
    {
        var request = CreateRequest();
        request.Storage!.DataDirectory = path;
        var result = await Service().ExecuteAsync(request);
        Assert.That(result.Success, Is.False);
        Assert.That(calls, Is.Empty);
    }

    [TestCase("host-port")]
[TestCase("no-candidate")]
    [TestCase("bad-volume")]
    public async Task CreateRejectsCallerAuthorityInputs(string kind)
    {
        var request = CreateRequest();
        request = kind switch
        {
            "host-port" => request with { HostPort = 49152 },
            "mutable-image" => request with { RequestedImage = "example/runtime:latest" },
            "no-candidate" => request with { CandidateId = Guid.Empty },
            _ => request with { Resources = new("arbitrary-volume", "artifact", "data") }
        };
        Assert.That((await Service().ExecuteAsync(request)).Success, Is.False);
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task CreateAcceptsMutableImageAndResolvesImmutableDigest()
    {
        var request = CreateRequest() with { RequestedImage = "example/runtime:latest" };
        var result = await Service().ExecuteAsync(request);
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(result.RequestedImage, Is.EqualTo("example/runtime:latest"));
        Assert.That(result.ResolvedImage, Is.EqualTo(Digest));
        var create = calls.Single(x => x[1] == "create");
        Assert.That(create, Does.Contain(Digest));
        Assert.That(create, Does.Not.Contain("example/runtime:latest"));
    }

    [Test]
    public async Task CreateRejectsVolumeWithExtraOrWrongOwnershipLabels()
    {
        foreach (var json in new[] { VolumeLabels().Replace("\"workspace\"", "\"shared\""), VolumeLabels().Replace("}", ",\"extra\":\"value\"}") })
        {
            calls.Clear();
            var result = await Service(_ => new() { Success = true, Output = json }).ExecuteAsync(CreateRequest());
            Assert.That(result.ErrorCode, Is.EqualTo("trusted_storage"));
            Assert.That(calls, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task TwoCreatesOfOneAppPublishItsOwnFixedPort()
    {
        var service = Service();
        await service.ExecuteAsync(CreateRequest());
        await service.ExecuteAsync(CreateRequest());
        var creates = calls.Where(x => x[1] == "create").Select(x => x.ToList()).ToArray();
        Assert.That(creates, Has.Length.EqualTo(2));
        Assert.That(creates.Select(x => x[x.IndexOf("--publish") + 1]).Distinct().Single(), Does.Match(@"^172\.17\.0\.1:\d+:8080$"));
        Assert.That(creates.Select(x => x[x.IndexOf("--name") + 1]).Distinct().Count(), Is.EqualTo(2));
    }

    private InfrastructureCommandResponse NetworkDocker(IReadOnlyList<string> args, ref bool created)
    {
        if (args[1] == "network" && args[2] == "inspect" && args[3] == "--format" && args[4].Contains(".Labels"))
            return created ? new() { Success = true, Output = JsonSerializer.Serialize(Labels(args)) } : new() { Error = "Error: No such network: x" };
        if (args[1] == "network" && args[2] == "create") { created = true; return new() { Success = true }; }
        if (args[1] == "network") return new() { Success = true, Output = "" };
        if (args[1] == "container" && args[2] == "inspect" && args[4] == "{{.Image}}") return new() { Success = true, Output = "sha256:runner" };
        if (args[1] == "run") return new() { Success = true, Output = "Iface\tDestination\tGateway\tFlags\tRefCnt\tUse\tMetric\tMask\n" };
        return null!;
    }

    private Dictionary<string, string> Labels(IReadOnlyList<string> _) => new()
    {
        ["com.automaton.managed"] = "true", ["com.automaton.runtime-kind"] = "app-network",
        ["com.automaton.app-id"] = scope.AppId.ToString(), ["com.automaton.deployment-target-id"] = scope.DeploymentTargetId.ToString()
    };

    [Test]
    public async Task WithAppNetworksOn_TheContainerJoinsItsNetworkAndPublishesNothing()
    {
        var previousSetting = Environment.GetEnvironmentVariable(AppNetworkService.SettingName);
        var previousProbe = AppNetworkService.InContainer;
        Environment.SetEnvironmentVariable(AppNetworkService.SettingName, "true");
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, "test-secret");
        AppNetworkService.InContainer = () => true;
        try
        {
            var created = false;
            var result = await Service(args => NetworkDocker(args, ref created) ?? Default(args)).ExecuteAsync(CreateRequest());

            Assert.That(result.Success, Is.True, result.Error);
            var create = calls.Single(x => x[1] == "create").ToList();
            Assert.That(create, Does.Not.Contain("--publish"));
            Assert.That(create[create.IndexOf("--network") + 1], Is.EqualTo(AppNetworkService.NetworkName(scope.AppId, scope.DeploymentTargetId)));
            Assert.That(create, Does.Contain("automaton.container-port=8080"));
            var alias = create[create.IndexOf("--network-alias") + 1];
            Assert.That(alias, Is.EqualTo(HostContainerRuntimeEndpoint.NetworkAlias(create[create.IndexOf("--name") + 1])));
            Assert.That(alias, Has.Length.LessThanOrEqualTo(63));
            Assert.That(calls.Any(x => x[1] == "network" && x[2] == "connect" && x[^1] == Environment.MachineName));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppNetworkService.SettingName, previousSetting);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
            AppNetworkService.InContainer = previousProbe;
        }
    }

    [Test]
    public async Task WithAppNetworksOff_TheContainerPublishesAndNoNetworkIsMade()
    {
        var result = await Service().ExecuteAsync(CreateRequest());

        Assert.That(result.Success, Is.True, result.Error);
        var create = calls.Single(x => x[1] == "create").ToList();
        Assert.That(create, Does.Contain("--publish"));
        Assert.That(create[create.IndexOf("--network") + 1], Is.EqualTo("bridge"));
        Assert.That(calls.Any(x => x[1] == "network"), Is.False);
    }

    [Test]
    public async Task ARestartedRunnerReadsBothAnAppOnItsOwnNetworkAndAPublishedOne()
    {
        var networkName = AppNetworkService.NetworkName(scope.AppId, scope.DeploymentTargetId);
        var onNetwork = Inspection();
        onNetwork["Name"] = "/automaton-app-x";
        onNetwork["HostConfig"] = new JsonObject { ["NetworkMode"] = networkName, ["PortBindings"] = new JsonObject() };
        onNetwork["Config"]!["ExposedPorts"] = new JsonObject { ["80/tcp"] = new JsonObject(), ["443/tcp"] = new JsonObject() };
        onNetwork["Config"]!["Labels"]!["automaton.container-port"] = "8080";
        var joined = false;
        var previousProbe = AppNetworkService.InContainer;
        AppNetworkService.InContainer = () => true;
        var runner = Service(args =>
        {
            if (args[1] == "network") { joined |= args[2] == "connect"; return new() { Success = true, Output = JsonSerializer.Serialize(Labels(args)) }; }
            return new() { Success = true, Output = onNetwork.ToJsonString() };
        });
        AppNetworkService.InContainer = previousProbe;
        var network = await runner.ExecuteAsync(Operation(HostContainerOperationKinds.InspectContainer));
        var published = await Service(_ => new() { Success = true, Output = Inspection().ToJsonString() })
            .ExecuteAsync(Operation(HostContainerOperationKinds.InspectContainer));

        Assert.That(network.Success, Is.True, network.Error);
        Assert.That((network.HostAddress, network.HostPort), Is.EqualTo((HostContainerRuntimeEndpoint.NetworkAlias("automaton-app-x"), (int?)8080)));
        Assert.That((published.HostAddress, published.HostPort), Is.EqualTo(("172.17.0.1", (int?)49152)));
        Assert.That(joined, "the restarted Runner joins the app's network again");
    }

    private InfrastructureCommandResponse Default(IReadOnlyList<string> args) => new()
    {
        Success = !(args.Count > 3 && args[1] == "container" && args[2] == "inspect" && args[^1].StartsWith("automaton-app-", StringComparison.Ordinal)),
        Error = $"Error: No such object: {args[^1]}",
        Output = args[1] == "volume" ? VolumeLabels() : args[1] == "image" ? Digest : args[1] == "create" ? ContainerId : Inspection().ToJsonString()
    };

    [Test]
    public async Task RetriedApplicationCreateReusesOwnedCandidateInsteadOfCreatingAnotherContainer()
    {
        var request = CreateRequest();
        var created = false;
        var service = Service(args =>
        {
            if (args[1] == "container" && args[2] == "inspect")
            {
                if (!created)
                    return new() { Error = $"Error: No such object: {args[^1]}" };

                var inspection = Inspection();
                inspection["Config"]!["Labels"]!["automaton.requested-image"] = request.RequestedImage;
                inspection["Config"]!["Labels"]!["automaton.resolved-image"] = Digest;
                return new() { Success = true, Output = inspection.ToJsonString() };
            }

            if (args[1] == "create")
            {
                created = true;
                return new() { Success = true, Output = ContainerId };
            }

            return new()
            {
                Success = true,
                Output = args[1] == "volume" ? VolumeLabels() : Digest
            };
        });

        var first = await service.ExecuteAsync(request);
        var retry = await service.ExecuteAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(first.Success, Is.True, first.Error);
            Assert.That(retry.Success, Is.True, retry.Error);
            Assert.That(retry.ContainerId, Is.EqualTo(ContainerId));
            Assert.That(retry.ResolvedImage, Is.EqualTo(Digest));
            Assert.That(calls.Count(arguments => arguments[1] == "create"), Is.EqualTo(1));
        });
    }

}
