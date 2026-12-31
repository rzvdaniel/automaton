using Automaton.Core.Enums;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public sealed class HostContainerComposeFailureOutputTests
{
    private const string Secret = "s3cr3t-value-xyz";

    [TestCase("example/app:1", true)]
    [TestCase("example/app@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    public async Task FailingUp_ShowsDockerMessageInLogAndError_WithoutEnvironmentValues(string image, bool pulls)
    {
        var logger = new CapturingLogger();
        var pulled = false;
        var service = new HostContainerExecutionService((arguments, _, _) =>
        {
            pulled |= arguments.Contains("pull");
            return Task.FromResult(arguments.Contains("up")
                ? new InfrastructureCommandResponse { ExitStatus = 1, Error = $"Error response: bind port in use\nenv DB={Secret} rejected" }
                : new InfrastructureCommandResponse { Success = true, Output = arguments.Contains("ps") ? "" : "example/app@sha256:" + new string('a', 64) });
        }, logger: logger);
        using var machine = MachineContainerTestEnvironment.Create();
        using var testWorkspace = RunnerRuntimeContainerTestWorkspace.Create();
        var priorPurpose = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE");
        var priorCapabilities = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES");
        HostContainerExecutionResponse result;
        try
        {
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", RunnerPurposes.Managed);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", RunnerCapabilities.ManagedContainerExecution);
        result = await service.ExecuteAsync(new HostContainerExecutionRequest
        {
            Scope = MachineContainerTestEnvironment.CurrentScope(),
            Operation = HostContainerOperationKinds.ApplyComposeProject,
            CandidateId = Guid.NewGuid(),
            Resources = new(HostContainerResourceKinds.Source, HostContainerResourceKinds.Artifact, HostContainerResourceKinds.ApplicationData),
            ContainerLimits = new(1m, 1024, 256), MinimumFreeDiskMb = 256,
            SharedMemoryMb = 64, DockerLogMaxSizeMb = 10, DockerLogMaxFiles = 3,
            Compose = new ApplicationComposeSpec
            {
                PublicService = "web",
                Services = [new() { Name = "web", Image = image, Port = 8080, Environment = { ["DB"] = Secret } }]
            }
        });
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", priorPurpose);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", priorCapabilities);
        }
        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorCode, Is.EqualTo("compose_start"));
            Assert.That(result.Error, Does.Contain("bind port in use"));
            Assert.That(pulled, Is.EqualTo(pulls), "an image that is already pinned and on the machine is not downloaded again");
            Assert.That(result.Error, Does.Not.Contain(Secret));
            Assert.That(logger.Text, Does.Contain("bind port in use"));
            Assert.That(logger.Text, Does.Not.Contain(Secret));
        });
    }

    [Test]
    public async Task InspectingAProjectAsTheServerSendsIt_ReturnsTheImageOfEveryServiceAlsoWhenItIsStopped([Values] bool running)
    {
        using var machine = MachineContainerTestEnvironment.Create();
        using var testWorkspace = RunnerRuntimeContainerTestWorkspace.Create();
        var scope = MachineContainerTestEnvironment.CurrentScope();
        var candidate = Guid.NewGuid();
        var (web, cache) = (new string('b', 64), new string('c', 64));
        string Container(string id, string name) => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Id"] = id,
            ["State"] = new { Running = running },
            ["Config"] = new { Labels = new Dictionary<string, string>
            {
                ["com.automaton.managed"] = "true", ["com.automaton.runtime-kind"] = "generic",
                ["com.automaton.app-id"] = scope.AppId.ToString(),
                ["com.automaton.deployment-target-id"] = scope.DeploymentTargetId.ToString(),
                ["com.automaton.machine-runner-id"] = scope.MachineRunnerId.ToString(),
                ["com.automaton.compose-candidate"] = candidate.ToString("N"),
                ["com.automaton.resolved-image"] = $"{name}@sha256:{id}",
                ["com.docker.compose.service"] = name
            } },
            ["NetworkSettings"] = new { Ports = new Dictionary<string, object>() }
        });
        var service = new HostContainerExecutionService((arguments, _, _) => Task.FromResult(new InfrastructureCommandResponse
        {
            Success = true,
            Output = arguments.Contains("ps") ? $"{web}\n{cache}" : arguments.Contains(web) ? Container(web, "web") : Container(cache, "cache")
        }));
        var priorPurpose = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE");
        var priorCapabilities = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES");
        HostContainerExecutionResponse result;
        try
        {
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", RunnerPurposes.Managed);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", RunnerCapabilities.ManagedContainerExecution);
            result = await service.ExecuteAsync(new HostContainerExecutionRequest
            {
                Scope = scope,
                Operation = HostContainerOperationKinds.InspectComposeProject,
                CandidateId = candidate,
                Compose = new ApplicationComposeSpec
                {
                    PublicService = "web",
                    Services = [new() { Name = "web", Image = "web:latest", Port = 8080 }, new() { Name = "cache", Image = "cache:latest" }]
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", priorPurpose);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", priorCapabilities);
        }
        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(result.ComposeImages, Is.EqualTo(new Dictionary<string, string> { ["web"] = $"web@sha256:{web}", ["cache"] = $"cache@sha256:{cache}" }));
    }

    [Test]
    public async Task ExitedService_NamesTheServiceAndItsState()
    {
        using var machine = MachineContainerTestEnvironment.Create();
        using var testWorkspace = RunnerRuntimeContainerTestWorkspace.Create();
        var scope = MachineContainerTestEnvironment.CurrentScope();
        var candidate = Guid.NewGuid();
        var id = new string('b', 64);
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Id"] = id,
            ["State"] = new { Running = false },
            ["Config"] = new { Labels = new Dictionary<string, string>
            {
                ["com.automaton.managed"] = "true", ["com.automaton.runtime-kind"] = "generic",
                ["com.automaton.app-id"] = scope.AppId.ToString(),
                ["com.automaton.deployment-target-id"] = scope.DeploymentTargetId.ToString(),
                ["com.automaton.machine-runner-id"] = scope.MachineRunnerId.ToString(),
                ["com.automaton.compose-candidate"] = candidate.ToString("N"),
                ["com.docker.compose.service"] = "web"
            } },
            ["NetworkSettings"] = new { Ports = new Dictionary<string, object>() }
        });
        var created = false;
        var service = new HostContainerExecutionService((arguments, _, _) =>
        {
            created |= arguments.Contains("up");
            return Task.FromResult(new InfrastructureCommandResponse
            {
                Success = true,
                Output = arguments.Contains("ps") ? (created ? id : "")
                    : arguments.Contains("{{json .}}") ? json
                    : arguments.Contains("logs") ? "nginx: mkdir() \"/var/cache/nginx\" failed (13: Permission denied) DB=" + Secret
                    : arguments.Contains("inspect") && arguments.Any(a => a.Contains("State.Status")) ? "exited (exit code 1) "
                    : "example/app@sha256:" + new string('a', 64)
            });
        });
        var priorPurpose = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE");
        var priorCapabilities = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES");
        HostContainerExecutionResponse result;
        try
        {
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", RunnerPurposes.Managed);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", RunnerCapabilities.ManagedContainerExecution);
            result = await service.ExecuteAsync(new HostContainerExecutionRequest
            {
                Scope = scope,
                Operation = HostContainerOperationKinds.ApplyComposeProject,
                CandidateId = candidate,
                Resources = new(HostContainerResourceKinds.Source, HostContainerResourceKinds.Artifact, HostContainerResourceKinds.ApplicationData),
                ContainerLimits = new(1m, 1024, 256), MinimumFreeDiskMb = 256,
                SharedMemoryMb = 64, DockerLogMaxSizeMb = 10, DockerLogMaxFiles = 3,
                Compose = new ApplicationComposeSpec { PublicService = "web", Services = [new() { Name = "web", Image = "example/app:1", Port = 8080, Environment = { ["DB"] = Secret } }] }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_PURPOSE", priorPurpose);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_CAPABILITIES", priorCapabilities);
        }
        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorCode, Is.EqualTo("compose_start"));
            Assert.That(result.Error, Does.Contain("/var/cache/nginx"));
            Assert.That(result.Error, Does.Contain("Runner's limits"));
            Assert.That(result.Error, Does.Not.Contain(Secret));
            Assert.That(result.Error, Does.Contain("'web'"));
            Assert.That(result.Error, Does.Contain("exited (exit code 1)"));
        });
    }

    [Test]
    public void ComposeFailureOutput_KeepsErrorLineAndDropsUsageText()
    {
        var usage = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"  command{i}  Does thing {i}"));
        var result = new InfrastructureCommandResponse
        {
            ExitStatus = 125,
            Error = $"unknown flag: --wait-timeout\n\nUsage:  docker [OPTIONS] COMMAND\n\n{usage}"
        };
        var text = HostContainerComposeProjectExecutor.ComposeFailureOutput(result, new ApplicationComposeSpec());
        Assert.That(text, Does.Contain("unknown flag: --wait-timeout"));
        Assert.That(text, Does.Not.Contain("command59"));
    }

    [Test]
    public void ComposeFailureOutput_KeepsErrorThatFollowsManyProgressLines()
    {
        var progress = string.Join('\n', Enumerable.Range(0, 40).Select(i => $" Container app-{i}  Creating"));
        var result = new InfrastructureCommandResponse
        {
            ExitStatus = 1,
            Error = $"{progress}\nError response from daemon: bind port in use"
        };
        var text = HostContainerComposeProjectExecutor.ComposeFailureOutput(result, new ApplicationComposeSpec());
        Assert.That(text, Does.Contain("bind port in use"));
    }

    private sealed class CapturingLogger : ILogger
    {
        public string Text { get; private set; } = "";
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Text += formatter(state, exception) + "\n";
    }
}
