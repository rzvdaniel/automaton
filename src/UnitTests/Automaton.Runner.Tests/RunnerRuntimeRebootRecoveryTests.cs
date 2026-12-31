using System.Net;
using System.Net.Sockets;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

/// <summary>Docker stops app containers on a host reboot (restart policy `no`); the Runner starts them again and never removes one it cannot adopt.</summary>
[TestFixture]
[NonParallelizable]
public sealed class RunnerRuntimeRebootRecoveryTests
{
    private string? originalWorkspace;
    private string workspaceRoot = string.Empty;

    [SetUp]
    public void SetUp()
    {
        originalWorkspace = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        workspaceRoot = Path.Combine(Path.GetTempPath(), "automaton-reboot-recovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspaceRoot);
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", workspaceRoot);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", originalWorkspace);
        if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, true);
    }

    [Test]
    public async Task DeployedContainerGetsTheRestartPolicyAfterPromotion()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var manager = Manager(fake, registry, workspace);
        await manager.StartAsync(CancellationToken.None);

        await manager.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));

        Assert.That(fake.AutoRestart, Is.EqualTo(new[] { "container-1" }), "Only the promoted container; candidates never auto-restart.");
        await manager.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task AnAppHeldByARestoreIsNotStartedUntilTheHoldEnds()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var registryAfter = new RunnerRuntimeRegistry();
        var restarted = Manager(fake, registryAfter, workspace);
        string? hold = "A restore is still replacing the data.";
        restarted.StartHold = id => id == appId ? hold : null;
        await restarted.StartAsync(CancellationToken.None);
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        Assert.That(fake.StartedExisting, Is.Empty);

        hold = null;
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        Assert.That(fake.StartedExisting, Is.EqualTo(new[] { "container-1" }));
        Assert.That(registryAfter.Snapshot(), Has.Count.EqualTo(1));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ADeployEndsTheHoldAndARetryMeanwhileLeavesItsCandidateAlone()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var restarted = Manager(fake, new RunnerRuntimeRegistry(), workspace);
        var served = new List<Guid>();
        restarted.StartHold = _ => "Restore it again.";
        restarted.AppServes = served.Add;
        await restarted.StartAsync(CancellationToken.None);
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        Assert.That(served, Is.Empty);

        fake.WhileStarting = () => restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        await restarted.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        Assert.That(served, Is.EqualTo(new[] { appId }));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ADeployThatBeginsWhileARetryStartsAnotherAppKeepsItsNewContainer()
    {
        var (fake, registry, workspace, _, _) = Setup();
        var apps = new[] { (App: Guid.NewGuid(), Target: Guid.NewGuid()), (App: Guid.NewGuid(), Target: Guid.NewGuid()) };
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        foreach (var (app, target) in apps) await first.ApplyAsync(app, target, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var hold = true;
        var restarted = Manager(fake, new RunnerRuntimeRegistry(), workspace);
        restarted.StartHold = _ => hold ? "wait" : null;
        await restarted.StartAsync(CancellationToken.None);
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        hold = false;

        var (deployed, retryGoesOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        Task? deploy = null;
        var starts = 0;
        fake.WhileStarting = async () =>
        {
            if (++starts > 2) return;
            if (starts == 2)
            {
                retryGoesOn.TrySetResult();
                await deployed.Task;
                return;
            }
            var other = apps.Single(item => fake.OwnerOf(fake.StartedExisting[^1]) != item.App);
            deploy = restarted.ApplyAsync(other.App, other.Target, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
            await retryGoesOn.Task;
        };
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        deployed.SetResult();
        await deploy!;
        Assert.That(fake.Removed, Does.Not.Contain("container-3"));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task AnOperationOnAnAppThatARetryIsStartingKeepsItsNewContainer([Values("deploy", "restart", "stop")] string operation)
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var (otherApp, otherTarget) = (Guid.NewGuid(), Guid.NewGuid());
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var restarted = Manager(fake, new RunnerRuntimeRegistry(), workspace);
        var (retryStarts, retryGoesOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        fake.WhileStarting = async () =>
        {
            fake.WhileStarting = () => Task.CompletedTask;
            retryStarts.SetResult();
            await retryGoesOn.Task;
        };
        await restarted.StartAsync(CancellationToken.None);
        await retryStarts.Task;
        Task running = operation switch
        {
            "deploy" => restarted.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort)),
            "restart" => restarted.RestartAsync(appId, targetId, CancellationToken.None),
            _ => restarted.StopAsync(appId, targetId)
        };
        await Task.WhenAny(running, Task.Delay(300));
        Assert.That((running.IsCompleted, fake.CreateCalls, fake.Removed.Count), Is.EqualTo((false, 1, 0)), "it waits for the retry to step aside");
        await restarted.ApplyAsync(otherApp, otherTarget, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));

        _ = fake.NextPort;
        retryGoesOn.SetResult();
        await running;
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        Assert.That(fake.Removed, Is.EqualTo(new[] { "container-1" }));
        Assert.That(restarted.IsRecoveryPending(appId, targetId), Is.False);
        var saved = await RunnerRuntimeContainerManagerTests.ReadMetadataAsync(workspace, appId, targetId);
        if (operation != "stop") Assert.That((saved.ContainerId, saved.State), Is.EqualTo(("container-3", RuntimeReadinessState.Ready)));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task AnAppStoppedWhileARetryStartsAnotherOneIsNotStartedAgain()
    {
        var (fake, registry, workspace, _, _) = Setup();
        var apps = new[] { (App: Guid.NewGuid(), Target: Guid.NewGuid()), (App: Guid.NewGuid(), Target: Guid.NewGuid()) };
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        foreach (var (app, target) in apps) await first.ApplyAsync(app, target, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var registryAfter = new RunnerRuntimeRegistry();
        var restarted = Manager(fake, registryAfter, workspace);
        fake.WhileStarting = async () =>
        {
            fake.WhileStarting = () => Task.CompletedTask;
            var other = apps.Single(item => fake.OwnerOf(fake.StartedExisting[^1]) != item.App);
            await restarted.StopAsync(other.App, other.Target);
        };
        await restarted.StartAsync(CancellationToken.None);
        await WaitAsync(() => registryAfter.Snapshot().Count == 1);
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);

        Assert.That((fake.CreateCalls, registryAfter.Snapshot().Count), Is.EqualTo((2, 1)));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task APortRefreshDuringADeployLeavesItsDetailsAlone()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var manager = Manager(fake, registry, workspace);
        await manager.StartAsync(CancellationToken.None);
        await manager.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        _ = fake.NextPort;
        int? refreshed = 0;
        fake.WhileStarting = async () => refreshed = await manager.RefreshPortAsync(appId, targetId, 1, CancellationToken.None);
        await manager.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.CurrentPort));

        Assert.That(refreshed, Is.EqualTo(fake.CurrentPort), "the visitor is still served");
        Assert.That((await RunnerRuntimeContainerManagerTests.ReadMetadataAsync(workspace, appId, targetId)).ContainerId, Is.EqualTo("container-2"));
        Assert.That(await manager.RefreshPortAsync(appId, targetId, 1, CancellationToken.None), Is.EqualTo(fake.CurrentPort));
        await manager.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task PortRefreshesOfOneAppNeverRetryAnotherOne()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var restarted = Manager(fake, new RunnerRuntimeRegistry(), workspace);
        var asked = 0;
        restarted.StartHold = _ => { Interlocked.Increment(ref asked); return "wait"; };
        await restarted.StartAsync(CancellationToken.None);
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        var (app, target) = (Guid.NewGuid(), Guid.NewGuid());
        await restarted.ApplyAsync(app, target, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        var before = Volatile.Read(ref asked);
        for (var i = 0; i < 40; i++)
        {
            var ports = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => restarted.RefreshPortAsync(app, target, 1, CancellationToken.None))));
            Assert.That(ports, Is.All.EqualTo(fake.CurrentPort));
        }

        Assert.That(Volatile.Read(ref asked) - before, Is.LessThanOrEqualTo(2), "only the Runner's own schedule");
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ARetryDuringADeployOfTheSameAppChangesNothing()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);

        var restarted = Manager(fake, new RunnerRuntimeRegistry(), workspace);
        restarted.StartHold = _ => "wait";
        fake.Reboot();
        await restarted.StartAsync(CancellationToken.None);
        await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        restarted.StartHold = _ => null;
        fake.WhileStarting = async () =>
        {
            fake.WhileStarting = () => Task.CompletedTask;
            await restarted.RetryPendingReconciliationAsync(CancellationToken.None);
        };
        await restarted.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));

        Assert.That((fake.StartedExisting.Count, restarted.IsRecoveryPending(appId, targetId)), Is.EqualTo((0, false)));
        Assert.That((await RunnerRuntimeContainerManagerTests.ReadMetadataAsync(workspace, appId, targetId)).ContainerId, Is.EqualTo("container-2"));
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task StoppedOwnedContainerIsStartedNotRecreatedAndItsNewPortIsRegistered()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();

        var registryAfter = new RunnerRuntimeRegistry();
        var restarted = Manager(fake, registryAfter, workspace);
        await restarted.StartAsync(CancellationToken.None);
        await WaitAsync(() => registryAfter.Snapshot().Count == 1);

        var metadata = await RunnerRuntimeContainerManagerTests.ReadMetadataAsync(workspace, appId, targetId);
        Assert.Multiple(() =>
        {
            Assert.That(fake.CreateCalls, Is.EqualTo(1), "No new container.");
            Assert.That(fake.Removed, Is.Empty);
            Assert.That(fake.StartedExisting, Is.EqualTo(new[] { "container-1" }));
            Assert.That(metadata.ContainerId, Is.EqualTo("container-1"));
            Assert.That(metadata.EffectivePort, Is.EqualTo(fake.CurrentPort), "Docker assigned a new port; metadata follows it.");
            Assert.That(registryAfter.Snapshot().Single().Port, Is.EqualTo(fake.CurrentPort));
            Assert.That(fake.AutoRestart, Has.Count.EqualTo(2));
        });
        await restarted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task MissingContainerFallsBackToAFreshApply()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Forget("container-1");

        var restarted = Manager(fake, new RunnerRuntimeRegistry(), workspace);
        await restarted.StartAsync(CancellationToken.None);
        await WaitAsync(() => fake.CreateCalls == 2);
        await restarted.StopAsync(CancellationToken.None);

        Assert.That(fake.CreateCalls, Is.EqualTo(2));
    }

    [Test]
    public async Task ContainerThatCannotBeStartedIsKeptAndReportedFailed()
    {
        var (fake, registry, workspace, appId, targetId) = Setup();
        var first = Manager(fake, registry, workspace);
        await first.StartAsync(CancellationToken.None);
        await first.ApplyAsync(appId, targetId, RunnerRuntimeContainerManagerTests.Contract(fake.NextPort));
        await first.StopAsync(CancellationToken.None);
        fake.Reboot();
        fake.StartFailure = new InvalidOperationException("port is already allocated");

        var failedRegistry = new RunnerRuntimeRegistry();
        var restarted = Manager(fake, failedRegistry, workspace);
        await restarted.StartAsync(CancellationToken.None);
        await WaitAsync(() => failedRegistry.PendingReports().Count == 1);
        await restarted.StopAsync(CancellationToken.None);

        var report = failedRegistry.PendingReports().Single();
        Assert.Multiple(() =>
        {
            Assert.That(report.Failed, Is.True);
            Assert.That(report.Error, Does.Contain("port is already allocated"));
            Assert.That(report.AppId, Is.EqualTo(appId));
            Assert.That(fake.Removed, Is.Empty, "A container that could not be started is never removed.");
            Assert.That(fake.CreateCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public void RegistryReportsAFailureUntilTheRuntimeIsBackThenReportsRecoveryOnce()
    {
        var registry = new RunnerRuntimeRegistry();
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        registry.MarkFailed(appId, targetId, "boom");
        registry.Acknowledge(registry.PendingReports());
        Assert.That(registry.PendingReports().Single().Failed, Is.True, "Sent again until the runtime is back.");

        registry.Register(appId, targetId, 19000);
        var recovered = registry.PendingReports();
        Assert.That(recovered.Single().Failed, Is.False);
        registry.Acknowledge(recovered);
        Assert.That(registry.PendingReports(), Is.Empty);
    }

    [Test]
    public void StateReportsIncludeEveryRegisteredRuntimeAsRunningUnlessItFailed()
    {
        var registry = new RunnerRuntimeRegistry();
        var (okApp, okTarget, badApp, badTarget) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        registry.Register(okApp, okTarget, 19000);
        registry.Register(badApp, badTarget, 19001);
        registry.MarkFailed(badApp, badTarget, "crash loop");

        var reports = registry.StateReports();
        Assert.That(reports.Single(item => item.AppId == okApp).Failed, Is.False, "A running runtime is reported so a stale failed status clears.");
        Assert.That(reports.Single(item => item.AppId == badApp).Failed, Is.True);

        registry.MarkRecovered(badApp, badTarget);
        Assert.That(registry.StateReports().All(item => !item.Failed), Is.True);
    }

    [Test]
    public void StoppingARuntimeDropsItsFailureReport()
    {
        var registry = new RunnerRuntimeRegistry();
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        registry.MarkFailed(appId, targetId, "boom");
        registry.Remove(appId, targetId);
        Assert.That(registry.PendingReports(), Is.Empty);
    }

    private (RebootRuntime Fake, RunnerRuntimeRegistry Registry, RunnerWorkspaceService Workspace, Guid AppId, Guid TargetId) Setup()
        => (new RebootRuntime(), new RunnerRuntimeRegistry(), new RunnerWorkspaceService(), Guid.NewGuid(), Guid.NewGuid());

    private static RunnerRuntimeContainerManager Manager(RebootRuntime fake, RunnerRuntimeRegistry registry, RunnerWorkspaceService workspace)
        => new RunnerRuntimeContainerManager(workspace, registry, fake, NullLogger<RunnerRuntimeContainerManager>.Instance);

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.That(condition(), Is.True, "Timed out waiting for start-up recovery.");
    }

    /// <summary>A brokered runtime whose containers stay (stopped) across a simulated reboot, with a new host port each start.</summary>
    private sealed class RebootRuntime : IApplicationContainerRuntime, IStagedApplicationContainerRuntime, IScopedApplicationContainerRuntime
    {
        private readonly Dictionary<string, (bool Running, TcpListener? Listener)> containers = [];
        private readonly Dictionary<string, (Guid AppId, Guid TargetId)> owners = [];
        public int CreateCalls { get; private set; }
        public Guid OwnerOf(string id) => owners[id].AppId;
        public int CurrentPort { get; private set; }
        public List<string> Removed { get; } = [];
        public List<string> StartedExisting { get; } = [];
        public List<string> AutoRestart { get; } = [];
        public Exception? StartFailure { get; set; }
        public Func<Task> WhileStarting { get; set; } = () => Task.CompletedTask;

        public int NextPort => CurrentPort = FreePort();

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private void Listen(string id)
        {
            containers[id].Listener?.Stop();
            var listener = new TcpListener(IPAddress.Loopback, CurrentPort);
            listener.Start();
            containers[id] = (true, listener);
        }

        public void Reboot()
        {
            foreach (var id in containers.Keys.ToArray())
            {
                containers[id].Listener?.Stop();
                containers[id] = (false, null);
            }
            CurrentPort = FreePort();
        }

        public void Forget(string id)
        {
            containers[id].Listener?.Stop();
            containers.Remove(id);
        }

        public Task<DockerApplicationContainer> CreateApplicationAsync(DockerApplicationContainerRequest request, CancellationToken cancellationToken = default)
        {
            var id = "container-" + (++CreateCalls);
            containers[id] = (false, null);
            owners[id] = (request.AppId, request.DeploymentTargetId);
            return Task.FromResult(new DockerApplicationContainer(id, request.Name, new(request.Image, request.Image + "@sha256:" + new string('a', 64))));
        }

        public async Task<ApplicationContainerStartResult> StartApplicationAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        {
            if (StartFailure is not null) throw StartFailure;
            // The first start of a container the Runner just created is part of the deployment, not a recovery.
            if (!started.Add(id)) StartedExisting.Add(id);
            Listen(id);
            await WhileStarting();
            return new ApplicationContainerStartResult(true, "127.0.0.1", CurrentPort, 8080);
        }

        private readonly HashSet<string> started = [];

        public Task<DockerContainerIdentity> InspectAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        {
            var exists = containers.TryGetValue(id, out var state);
            var labels = new Dictionary<string, string>();
            if (exists && owners.TryGetValue(id, out var owner))
            {
                labels["com.automaton.managed"] = "true";
                labels["com.automaton.app-id"] = owner.AppId.ToString();
                labels["com.automaton.deployment-target-id"] = owner.TargetId.ToString();
                labels["com.automaton.runtime-kind"] = "generic";
            }
            return Task.FromResult(new DockerContainerIdentity(id, exists, exists && state.Running, labels, "127.0.0.1", exists ? CurrentPort : null, 8080));
        }

        public async Task<bool> IsRunningAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
            => (await InspectAsync(scope, id, cancellationToken)).Running;

        public Task<string> GetLogsAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);

        public Task StopAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAndRemoveAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        {
            Removed.Add(id);
            Forget(id);
            return Task.CompletedTask;
        }

        public Task EnableAutoRestartAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        {
            AutoRestart.Add(id);
            return Task.CompletedTask;
        }

        public Task<DockerImageIdentity> ResolveImageAsync(string image, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RunBuildAsync(DockerBuildRequest request, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DockerApplicationContainer> StartApplicationAsync(DockerApplicationContainerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartApplicationAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopAndRemoveAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsRunningAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DockerContainerIdentity> InspectAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GetLogsAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
