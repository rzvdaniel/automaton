using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
[NonParallelizable]
public sealed class HostContainerComposeReplaceTests
{
    private readonly HostContainerScope scope = new(Guid.Empty, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), MachineRunnerId: Guid.NewGuid());
    private readonly Dictionary<string, (Guid Candidate, bool Running)> containers = [];
    private readonly List<string> events = [];
    private Guid old, next;
    private string foreign = string.Empty;
    private string mounts = string.Empty;
    private TaskCompletionSource? upBlocks;
    private TaskCompletionSource upStarted = null!;
    private bool stopFails;
    private const string AddressVariable = "AUTOMATON_RUNTIME_HOST_ADDRESS";
    private string? originalAddress;

    [SetUp]
    public void SetUp()
    {
        originalAddress = Environment.GetEnvironmentVariable(AddressVariable);
        Environment.SetEnvironmentVariable(AddressVariable, "172.17.0.1");
        (old, next, upBlocks, stopFails, foreign, mounts) = (Guid.NewGuid(), Guid.NewGuid(), null, false, string.Empty, string.Empty);
        upStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        containers.Clear();
        events.Clear();
        containers[new string('a', 64)] = (old, true);
    }

    [TearDown]
    public void TearDown() => Environment.SetEnvironmentVariable(AddressVariable, originalAddress);

    [Test]
    public async Task TheOldProjectStopsAfterTheDownloadAndBeforeTheNewOneStarts()
    {
        var result = await RunAsync(HostContainerOperationKinds.ApplyComposeProject, next);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(events, Is.EqualTo(new[] { "pull", "stop old", "up next" }));
    }

    [Test]
    public async Task WithoutVolumesTheOldProjectKeepsRunning()
    {
        await RunAsync(HostContainerOperationKinds.ApplyComposeProject, next, keepsData: false);
        Assert.That(events, Is.EqualTo(new[] { "pull", "up next" }));
    }

    [Test]
    public async Task NothingStartsWhenTheOldProjectCannotBeStopped()
    {
        stopFails = true;

        var result = await RunAsync(HostContainerOperationKinds.ApplyComposeProject, next);

        Assert.That(result.ErrorCode, Is.EqualTo("compose_stop"));
        Assert.That(events, Does.Not.Contain("up next"));
    }

    [Test]
    public async Task AContainerThatOnlyCarriesTheLabelsOfTheAppIsIgnored()
    {
        var invented = Guid.NewGuid();
        foreign = string.Concat(
            Line(invented.ToString("N"), "other-project"), Line("not-an-id", HostContainerComposeDocumentBuilder.ProjectName(scope, old)),
            Line($"x\",\"\"]\n{Line(invented.ToString("N"), HostContainerComposeDocumentBuilder.ProjectName(scope, invented))}", "automaton-apps"));

        var result = await RunAsync(HostContainerOperationKinds.ApplyComposeProject, next);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(events, Is.EqualTo(new[] { "pull", "stop old", "up next" }));
    }

    [TestCase(true, true, true)]
    [TestCase(true, false, false)]
    [TestCase(false, false, true)]
    [TestCase(null, false, false)]
    public async Task AStoppedProjectStartsOnlyWithDataItMayStillUse(bool? grantedReadOnly, bool mountedReadOnly, bool starts)
    {
        var grant = new HostContainerGrantedMount(Guid.NewGuid(), Guid.NewGuid(), "shared", "/shared", grantedReadOnly ?? false);
        mounts = $"{HostContainerComposeDocumentBuilder.VolumeName(scope, "data")} true\n{HostContainerComposeDocumentBuilder.GrantedVolumeName(grant)} {(mountedReadOnly ? "false" : "true")}\n";
        containers[new string('a', 64)] = (old, false);

        var result = await RunAsync(HostContainerOperationKinds.StartComposeProject, old, grants: grantedReadOnly is null ? [] : [grant]);

        Assert.That(result.Success, Is.EqualTo(starts), result.Error);
        Assert.That(events.Contains("start old"), Is.EqualTo(starts));
    }

    [Test]
    public async Task AStoppedProjectStartsAgainAndStopsAnyOtherOne()
    {
        containers[new string('a', 64)] = (old, false);
        containers[new string('b', 64)] = (next, true);

        var result = await RunAsync(HostContainerOperationKinds.StartComposeProject, old);

        Assert.That((result.Success, result.Running), Is.EqualTo((true, true)), result.Error);
        Assert.That(events, Is.EqualTo(new[] { "stop next", "start old" }));
    }

    [Test]
    public async Task ARemovalWaitsForAStartThatTheCallerGaveUpOn()
    {
        upBlocks = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = RunAsync(HostContainerOperationKinds.ApplyComposeProject, next);
        await upStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var removing = RunAsync(HostContainerOperationKinds.RemoveComposeProject, next);
        var restarting = RunAsync(HostContainerOperationKinds.StartComposeProject, old);

        upBlocks.SetResult();
        await Task.WhenAll(applying, removing, restarting).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(events, Is.EqualTo(new[] { "pull", "stop old", "up next", "remove next", "start old" }));
    }

    private Task<HostContainerExecutionResponse> RunAsync(string operation, Guid candidate, bool keepsData = true,
        IReadOnlyList<HostContainerGrantedMount>? grants = null)
        => new HostContainerComposeProjectExecutor(DockerAsync).ExecuteAsync(new HostContainerExecutionRequest
        {
            Scope = scope, Operation = operation, CandidateId = candidate, GrantedMounts = grants ?? [],
            Compose = new ApplicationComposeSpec
            {
                PublicService = "web", Volumes = keepsData ? ["data"] : [],
                Services = [new() { Name = "web", Image = "web:latest", Port = 8080, Mounts = keepsData ? [new() { Name = "data", Target = "/data" }] : [] }]
            },
            ContainerLimits = new(1m, 512, 128), SharedMemoryMb = 64, DockerLogMaxSizeMb = 10, DockerLogMaxFiles = 3
        }, CancellationToken.None);

    private async Task<InfrastructureCommandResponse> DockerAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
    {
        var line = string.Join(' ', arguments);
        if (line.StartsWith("docker compose")) return await ComposeAsync(arguments, line);
        if (line.StartsWith("docker pull")) events.Add("pull");
        if (line.StartsWith("docker rm"))
        {
            events.Add("remove " + Name(containers[arguments[^1]].Candidate));
            containers.Remove(arguments[^1]);
        }
        return Ok(Output(arguments, line));
    }

    private string Output(IReadOnlyList<string> arguments, string line)
    {
        if (line.StartsWith("docker ps --all"))
            return string.Join('\n', containers.Where(item => line.Contains(item.Value.Candidate.ToString("N"))).Select(item => item.Key));
        if (line.StartsWith("docker ps")) return foreign + string.Join('\n', containers.Values.Where(item => item.Running)
            .Select(item => Line(item.Candidate.ToString("N"), HostContainerComposeDocumentBuilder.ProjectName(scope, item.Candidate)).Trim()));
        if (line.StartsWith("docker image inspect")) return "web@sha256:" + new string('c', 64);
        if (line.Contains(".Mounts")) return mounts;
        if (line.StartsWith("docker container inspect")) return Container(arguments[^1]);
        return line.StartsWith("docker volume inspect") ? JsonSerializer.Serialize(Labels(new()
        {
            ["com.automaton.resource"] = "compose-app-volume", ["com.automaton.compose-volume"] = "data"
        })) : string.Empty;
    }

    private async Task<InfrastructureCommandResponse> ComposeAsync(IReadOnlyList<string> arguments, string line)
    {
        var candidate = arguments.Contains(HostContainerComposeDocumentBuilder.ProjectName(scope, old)) ? old : next;
        var verb = new[] { "up", "stop", "start" }.Single(arguments.Contains);
        if (verb == "stop" && stopFails) return new() { ExitStatus = 1, Error = "no" };
        if (verb == "up")
        {
            upStarted.TrySetResult();
            if (upBlocks is not null) await upBlocks.Task;
            containers[new string('b', 64)] = (candidate, true);
        }
        events.Add($"{verb} {Name(candidate)}");
        foreach (var id in containers.Where(item => item.Value.Candidate == candidate).Select(item => item.Key).ToArray())
            containers[id] = (candidate, verb != "stop");
        return Ok(line);
    }

    private static string Line(string candidate, string project) => JsonSerializer.Serialize(new[] { candidate, project }) + "\n";

    private string Name(Guid candidate) => candidate == old ? "old" : "next";

    private static InfrastructureCommandResponse Ok(string output) => new() { Success = true, Output = output };

    private string Container(string id) => JsonSerializer.Serialize(new
    {
        Id = id,
        State = new { containers[id].Running },
        Config = new { Labels = Labels(new()
        {
            ["com.automaton.compose-candidate"] = containers[id].Candidate.ToString("N"), ["com.docker.compose.service"] = "web"
        }) },
        NetworkSettings = new { Ports = new Dictionary<string, object>() }
    });

    private Dictionary<string, string> Labels(Dictionary<string, string> labels) => new(labels)
    {
        ["com.automaton.managed"] = "true", ["com.automaton.runtime-kind"] = "generic",
        ["com.automaton.app-id"] = scope.AppId.ToString(), ["com.automaton.deployment-target-id"] = scope.DeploymentTargetId.ToString(),
        ["com.automaton.machine-runner-id"] = scope.MachineRunnerId.ToString()
    };
}
