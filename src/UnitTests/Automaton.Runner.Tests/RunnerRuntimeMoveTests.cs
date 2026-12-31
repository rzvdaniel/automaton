using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using LockingRuntime = Automaton.Runner.Console.Tests.RunnerRuntimeStopFirstUpdateTests.LockingRuntime;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
[NonParallelizable]
public sealed class RunnerRuntimeMoveTests
{
    private const string OwnNetworkHost = "localhost";
    private string? originalWorkspace;
    private string workspaceRoot = string.Empty;
    private LockingRuntime runtime = null!;
    private RunnerRuntimeRegistry registry = null!;
    private RunnerRuntimeContainerManager manager = null!;
    private RunnerDeploymentService deployments = null!;
    private Guid appId, targetId;

    [SetUp]
    public async Task SetUp()
    {
        originalWorkspace = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        workspaceRoot = Path.Combine(Path.GetTempPath(), "automaton-move", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspaceRoot);
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", workspaceRoot);
        var workspace = new RunnerWorkspaceService();
        (runtime, registry, appId, targetId) = (new LockingRuntime(), new RunnerRuntimeRegistry(), Guid.NewGuid(), Guid.NewGuid());
        manager = new RunnerRuntimeContainerManager(workspace, registry, runtime, NullLogger<RunnerRuntimeContainerManager>.Instance);
        deployments = new RunnerDeploymentService(workspace, manager, new AppActionDeploymentService(workspace));
        await manager.StartAsync(CancellationToken.None);
        await manager.ApplyAsync(appId, targetId, RunnerRuntimeStopFirstUpdateTests.Contract(null));
        runtime.HostAddress = OwnNetworkHost;
    }

    [TearDown]
    public async Task TearDown()
    {
        await manager.StopAsync(CancellationToken.None);
        manager.Dispose();
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", originalWorkspace);
        if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, true);
    }

    private Task<bool> MoveAsync(bool active = true) => manager.MoveNextToAppNetworkAsync(active, deployments.TryMoveAsync, CancellationToken.None);

    private RunnerRuntimeStateReport Report() => registry.StateReports().Single(report => report.AppId == appId);

    [Test]
    public async Task DuringARestoreNothingReplacesTheAppAndNothingIsMarkedFailed()
    {
        var contract = RunnerRuntimeStopFirstUpdateTests.Contract(null);
        using (manager.DataGate.BeginRestore(appId))
        {
            Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(appId, targetId, contract));
            Assert.ThrowsAsync<InvalidOperationException>(() => manager.RestartAsync(appId, targetId, CancellationToken.None));
            Assert.That(await MoveAsync(), Is.False);
        }
        Assert.That(runtime.Events, Is.EqualTo(new[] { "create c1", "start c1" }));
        Assert.That((Report().Failed, Report().Notice), Is.EqualTo((false, (string?)null)));

        Assert.That(await MoveAsync(), Is.True, "the move is tried again after the restore");
        Assert.That(await manager.PauseAsync(appId, targetId, CancellationToken.None), Is.True);
        using (manager.DataGate.BeginRestore(appId))
            Assert.ThrowsAsync<InvalidOperationException>(() => manager.ResumeAsync(appId, targetId, CancellationToken.None));
        Assert.That(await manager.ResumeAsync(appId, targetId, CancellationToken.None), Is.True);
    }

    [Test]
    public async Task AnAppIsReplacedOnceAndTheOldContainerGoesAfterTheNewOneIsReady()
    {
        Assert.That(await MoveAsync(active: false), Is.False);
        Assert.That(await MoveAsync(), Is.True);
        Assert.That(await MoveAsync(), Is.False, "an app on its own network is left alone");

        Assert.That(runtime.Events, Is.EqualTo(new[] { "create c1", "start c1", "create c2", "start c2", "remove c1" }));
        Assert.That(registry.TryGet(appId, targetId, out var registration) && registration.Host == OwnNetworkHost);
        Assert.That((Report().Failed, Report().Notice), Is.EqualTo((false, (string?)null)));
    }

    private const string RunningImages = "web@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa cache@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private async Task DeployComposeAsync(bool keepsData = false)
    {
        runtime.HostAddress = "127.0.0.1";
        var cache = new ApplicationComposeService { Name = "cache", Image = "cache:latest" };
        if (keepsData) cache.Mounts.Add(new() { Name = "data", Target = "/data" });
        await manager.ApplyAsync(appId, targetId, new ApplicationContract
        {
            Health = new() { StartupTimeoutSeconds = 1 },
            Compose = new() { PublicService = "web", Services = [new() { Name = "web", Image = "web:latest", Port = 8080 }, cache], Volumes = keepsData ? ["data"] : [] }
        });
        runtime.HostAddress = OwnNetworkHost;
    }

    [Test]
    public async Task AComposeAppMovesWithTheImagesItRuns()
    {
        await DeployComposeAsync();

        Assert.That(await MoveAsync(), Is.True);

        Assert.That(runtime.ComposeStarts, Is.EqualTo(new[] { "web:latest cache:latest", RunningImages }));
        Assert.That(registry.TryGet(appId, targetId, out var registration) && registration.Host == OwnNetworkHost);
    }

    [Test]
    public async Task AComposeAppWithDataMovesAndNeverRunsTwice()
    {
        await DeployComposeAsync(keepsData: true);
        var violations = runtime.LockViolations;

        Assert.That(await MoveAsync(), Is.True);

        Assert.That(runtime.LockViolations, Is.EqualTo(violations));
        Assert.That(runtime.ComposeStarts, Is.EqualTo(new[] { "web:latest cache:latest", RunningImages }));
        Assert.That(registry.TryGet(appId, targetId, out var registration) && registration.Host == OwnNetworkHost);
    }

    [Test]
    public async Task APausedComposeAppResumesWithTheImagesItRan()
    {
        await DeployComposeAsync(keepsData: true);

        Assert.That(await deployments.PauseRuntimeAsync(appId, targetId, CancellationToken.None), Is.True);
        Assert.That(await deployments.ResumeRuntimeAsync(appId, targetId, CancellationToken.None), Is.True);

        Assert.That(runtime.ComposeStarts, Is.EqualTo(new[] { "web:latest cache:latest", RunningImages }));
    }

    [Test]
    public async Task AChangeOfDataAccessDuringARestoreRemovesTheOldContainersAndTheAppStartsAfterIt([Values] bool runnerRestarts, [Values] bool removalFailsOnce)
    {
        await DeployComposeAsync(keepsData: true);
        var state = new RunnerRuntimeMetadataStore(new RunnerWorkspaceService()).GetPath(appId, targetId);
        var old = (await ReadStateAsync(state)).ContainerId!;
        using (manager.DataGate.BeginRestore(appId))
        {
            Assert.ThrowsAsync<InvalidOperationException>(() => deployments.RestartRuntimeAsync(appId, targetId, CancellationToken.None));
            Assert.That((await runtime.InspectAsync(new ApplicationContainerScope(appId, targetId), old)).Exists, Is.True);
            runtime.RemoveFails = removalFailsOnce;
            Assert.That(await deployments.RestartRuntimeAsync(appId, targetId, CancellationToken.None, replaceCompose: true), Is.True);
            Assert.That((await runtime.InspectAsync(new ApplicationContainerScope(appId, targetId), old)).Exists, Is.EqualTo(removalFailsOnce));
            runtime.RemoveFails = false;
            if (removalFailsOnce) await runtime.StartApplicationAsync(new ApplicationContainerScope(appId, targetId), old);
            Assert.That(runtime.ComposeStarts, Has.Count.EqualTo(1));
            if (runnerRestarts)
            {
                await manager.StopAsync(CancellationToken.None);
                manager.Dispose();
            }
        }
        if (runnerRestarts)
        {
            registry = new RunnerRuntimeRegistry();
            manager = new RunnerRuntimeContainerManager(new RunnerWorkspaceService(), registry, runtime, NullLogger<RunnerRuntimeContainerManager>.Instance);
            await manager.StartAsync(CancellationToken.None);
        }
        else await manager.RetryPendingReconciliationAsync(CancellationToken.None);
        Assert.That(() => registry.TryGet(appId, targetId, out _), Is.True.After(5000, 20));
        Assert.That(runtime.ComposeStarts, Is.EqualTo(new[] { "web:latest cache:latest", RunningImages }));
        await manager.RetryPendingReconciliationAsync(CancellationToken.None);
        var now = await ReadStateAsync(state);
        Assert.That(now.State, Is.EqualTo(RuntimeReadinessState.Ready));
        Assert.That(runtime.IsRunning(now.ContainerId!), Is.True);
        Assert.That((now.ReplaceContainers, now.ContainerId != old), Is.EqualTo((false, true)));
        Assert.That((await runtime.InspectAsync(new ApplicationContainerScope(appId, targetId), old)).Exists, Is.False);
    }

    [Test]
    public async Task ASecondChangeOfDataAccessWhileTheAppIsMadeAgainIsNotLost()
    {
        await DeployComposeAsync(keepsData: true);
        using (manager.DataGate.BeginRestore(appId))
            Assert.That(await deployments.RestartRuntimeAsync(appId, targetId, CancellationToken.None, replaceCompose: true), Is.True);
        var starting = runtime.NextStartBlocks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = manager.RetryPendingReconciliationAsync(CancellationToken.None);
        await starting.Task;

        Assert.That(await deployments.RestartRuntimeAsync(appId, targetId, CancellationToken.None, replaceCompose: true), Is.True);

        await retry;
        var now = await ReadStateAsync(new RunnerRuntimeMetadataStore(new RunnerWorkspaceService()).GetPath(appId, targetId));
        Assert.That((now.State, now.ReplaceContainers, runtime.IsRunning(now.ContainerId!)), Is.EqualTo((RuntimeReadinessState.Ready, false, true)));
        Assert.That(manager.IsRecoveryPending(appId, targetId), Is.False);
    }

    [Test]
    public async Task ContainersThatStillCannotBeRemovedAfterTheRestoreShowTheReason()
    {
        await DeployComposeAsync(keepsData: true);
        runtime.RemoveFails = true;
        using (manager.DataGate.BeginRestore(appId))
            Assert.That(await deployments.RestartRuntimeAsync(appId, targetId, CancellationToken.None, replaceCompose: true), Is.True);
        await manager.RetryPendingReconciliationAsync(CancellationToken.None);

        Assert.That(() => registry.PendingReports().Any(report => report.AppId == appId && report.Failed && report.Error!.Contains("Docker does not answer")),
            Is.True.After(5000, 20));
        runtime.RemoveFails = false;
    }

    [Test]
    public async Task AStopDoesNotWaitForAStartThatHangs([Values("deploy", "restart")] string operation)
    {
        var starting = runtime.NextStartBlocks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task hangs = operation == "deploy"
            ? manager.ApplyAsync(appId, targetId, RunnerRuntimeStopFirstUpdateTests.Contract(null))
            : manager.RestartAsync(appId, targetId, CancellationToken.None);
        await starting.Task;

        await manager.StopAsync(appId, targetId).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.CatchAsync<OperationCanceledException>(() => hangs);
        Assert.That(runtime.Events, Does.Contain("remove c1").And.Contain("remove c2"));
        Assert.That(registry.TryGet(appId, targetId, out _), Is.False);
    }

    [Test]
    public async Task OneAppMovesPerCall()
    {
        runtime.HostAddress = "127.0.0.1";
        await manager.ApplyAsync(Guid.NewGuid(), Guid.NewGuid(), RunnerRuntimeStopFirstUpdateTests.Contract(null));
        runtime.HostAddress = OwnNetworkHost;

        Assert.That(await MoveAsync(), Is.True);

        Assert.That(registry.Snapshot().Count(item => item.Host is null), Is.EqualTo(1));
    }

    [Test]
    public async Task AFailedMoveKeepsTheOldContainerAndIsANoticeNotAFailure()
    {
        runtime.FailNextStart = true;

        Assert.That(await MoveAsync(), Is.False);
        Assert.That(await MoveAsync(), Is.False, "not tried again until the Runner restarts");

        Assert.That(runtime.IsRunning("c1"), Is.True);
        Assert.That(runtime.Events, Is.EqualTo(new[] { "create c1", "start c1", "create c2", "start c2 (fails)", "remove c2" }));
        Assert.That(Report().Failed, Is.False, "the app still serves");
        Assert.That(Report().Notice, Does.StartWith("Could not move the app to its own network").And.Contain("flock.lock"));
        registry.MarkRecovered(appId, targetId);
        registry.Acknowledge(registry.StateReports());
        Assert.That(Report().Notice, Is.Not.Null, "the notice stays with every report");
    }

    [Test]
    public async Task APausedAppIsLeftAloneAndMovesWhenItIsResumed()
    {
        Assert.That(await deployments.PauseRuntimeAsync(appId, targetId, CancellationToken.None), Is.True);
        var before = runtime.Events.Count;

        Assert.That(await MoveAsync(), Is.False);
        Assert.That(runtime.Events, Has.Count.EqualTo(before));

        Assert.That(await deployments.ResumeRuntimeAsync(appId, targetId, CancellationToken.None), Is.True);
        Assert.That(registry.TryGet(appId, targetId, out var registration) && registration.Host == OwnNetworkHost);
    }

    [Test]
    public async Task DeletingAnAppStopsItsMoveAndLeavesNothingBehind()
    {
        var started = runtime.NextStartBlocks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var move = MoveAsync();
        await started.Task;

        await deployments.CleanupTargetAsync(appId, targetId);

        Assert.That(await move, Is.False);
        Assert.That(runtime.Events, Does.Contain("remove c1").And.Contain("remove c2"));
        Assert.That(registry.Snapshot(), Is.Empty);
        Assert.That(await MoveAsync(), Is.False);
    }

    [Test]
    public async Task ARestartGoesBeforeAMoveAndTheMoveIsNotCountedAsFailed()
    {
        var started = runtime.NextStartBlocks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var move = MoveAsync();
        await started.Task;

        Assert.That(await deployments.RestartRuntimeAsync(appId, targetId, CancellationToken.None), Is.True);

        Assert.That(await move, Is.False);
        Assert.That(runtime.IsRunning("c3"), Is.True);
        Assert.That(Report().Notice, Is.Null);
    }

    [Test]
    public async Task APauseWhileTheMoveRemovesTheOldContainerPausesTheApp()
    {
        var (started, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource());
        runtime.NextRemoveBlocks = (started, go.Task);
        var move = MoveAsync();
        await started.Task;
        var pause = deployments.PauseRuntimeAsync(appId, targetId, CancellationToken.None);

        go.SetResult();

        await move;
        Assert.That(await pause, Is.True);
        Assert.That(runtime.Events, Does.Contain("remove c1").And.Contain("remove c2"));
        Assert.That(await deployments.ResumeRuntimeAsync(appId, targetId, CancellationToken.None), Is.True);
    }

    [Test]
    public async Task AnAppMovesAndRestartsAfterTheRunnerStoppedWhileReplacingIt(
        [Values("running", "stopped", "compose", "compose with data")] string app, [Values("deploy", "restart", "move")] string interrupted)
    {
        var compose = app.StartsWith("compose");
        if (compose) await DeployComposeAsync(keepsData: app == "compose with data");
        var workspace = new RunnerWorkspaceService();
        var state = new RunnerRuntimeMetadataStore(workspace).GetPath(appId, targetId);
        var running = (await ReadStateAsync(state)).ContainerId!;
        var contract = compose
            ? RunnerRuntimeMetadataPolicy.CreateApplicationContract(await ReadStateAsync(state))
            : RunnerRuntimeStopFirstUpdateTests.Contract(null);
        var started = runtime.NextStartBlocks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        Task operation = interrupted switch
        {
            "deploy" => manager.ApplyAsync(appId, targetId, contract, stop.Token),
            "restart" => manager.RestartAsync(appId, targetId, stop.Token, replaceCompose: true),
            _ => manager.MoveNextToAppNetworkAsync(true, deployments.TryMoveAsync, stop.Token)
        };
        await started.Task;
        var stateWhenTheRunnerStopped = await File.ReadAllTextAsync(state);
        await stop.CancelAsync();
        try { await operation; } catch (OperationCanceledException) { }
        await manager.StopAsync(CancellationToken.None);
        manager.Dispose();
        await File.WriteAllTextAsync(state, stateWhenTheRunnerStopped);
        Assert.That((await ReadStateAsync(state)).State, Is.EqualTo(RuntimeReadinessState.Starting));
        runtime.HostAddress = "127.0.0.1";
        if (app is "stopped" or "compose with data") await runtime.StopAsync(new(appId, targetId), running);

        registry = new RunnerRuntimeRegistry();
        manager = new RunnerRuntimeContainerManager(workspace, registry, runtime, NullLogger<RunnerRuntimeContainerManager>.Instance);
        deployments = new RunnerDeploymentService(workspace, manager, new AppActionDeploymentService(workspace));
        await manager.StartAsync(CancellationToken.None);
        Assert.That(() => registry.TryGet(appId, targetId, out _), Is.True.After(5000, 20));

        Assert.That((await ReadStateAsync(state)).State, Is.EqualTo(RuntimeReadinessState.Ready));
        runtime.HostAddress = OwnNetworkHost;
        Assert.That(await MoveAsync(), Is.True);
        var moved = (await ReadStateAsync(state)).ContainerId;
        Assert.That(moved, Is.Not.EqualTo(running));
        Assert.That(await manager.RestartAsync(appId, targetId, CancellationToken.None, replaceCompose: true), Is.True);
        Assert.That((await ReadStateAsync(state)).ContainerId, Is.Not.EqualTo(moved));
    }

    private static async Task<RunnerRuntimeDeploymentMetadata> ReadStateAsync(string path)
        => (await new RunnerRuntimeMetadataStore(new RunnerWorkspaceService()).ReadAsync(path, CancellationToken.None))!;

    [Test]
    public async Task AMoveSkipsAnAppThatIsBusy()
    {
        var release = new TaskCompletionSource();
        var busy = deployments.TryMoveAsync(appId, targetId, _ => release.Task, CancellationToken.None);

        Assert.That(await MoveAsync(), Is.False);
        Assert.That(runtime.Events, Has.Count.EqualTo(2));

        release.SetResult();
        await busy;
        Assert.That(await MoveAsync(), Is.True, "tried again once the app is free");
    }
}
