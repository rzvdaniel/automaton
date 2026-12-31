using System.IO.Compression;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class AppDeletionTests
{
    private readonly Guid app = Guid.NewGuid();
    private readonly Guid target = Guid.NewGuid();
    private string root = "";
    private readonly Dictionary<string, string?> previous = [];
    private HostBackupInterruptedTests.FakeDocker docker = new();
    private RunnerWorkspaceService workspace = null!;
    private Runtime runtime = null!;
    private Build build = null!;
    private RunnerDeploymentService deployments = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "app-deletion-" + Guid.NewGuid().ToString("N"));
        Set("AUTOMATON_WORKSPACE_ROOT", root);
        Set("AUTOMATON_RUNNER_ID", Guid.NewGuid().ToString("D"));
        Set("AUTOMATON_RUNNER_APPLICATION_PROFILE", "MachineManagement");
        docker = new();
        workspace = new();
        runtime = new();
        build = new();
        deployments = new(workspace, runtime, new AppActionDeploymentService(workspace), build);
        Directory.CreateDirectory(Data);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value);
        Directory.Delete(root, true);
    }

    [Test]
    public async Task AnAppIsNotDeletedDuringItsRestoreButItIsAfterwards(
        [Values("backup", "restore")] string step, [Values("cleanup-target", "cleanup-app")] string command)
    {
        docker.HangAt = step;
        docker.Continue = new();
        var backups = Backups();
        var restore = backups.RestoreAsync(Restore, default);
        Assert.That(restore.IsCompleted, Is.False);

        var refused = Assert.ThrowsAsync<InvalidOperationException>(() => DeleteAsync(backups, command));
        Assert.That(refused!.Message, Is.EqualTo(AppDataGate.NotDeletedText));
        Assert.That(runtime.Stops, Is.Zero);
        Assert.That(Directory.Exists(Data), Is.True);

        docker.Continue.SetResult();
        await restore;
        await DeleteAsync(backups, "cleanup-target");
        await DeleteAsync(backups, "cleanup-app");
        Assert.That(LeftOfTheApp(), Is.Empty);
    }

    [Test]
    public async Task AnAppIsDeletedAfterItsRestoreWasCutOffButNotWhileThatStillWrites()
    {
        docker.HangAt = "restore";
        _ = Backups().RestoreAsync(Restore, default);
        docker.HangAt = null;
        var next = Backups();
        Assert.ThrowsAsync<InvalidOperationException>(() => DeleteAsync(next, "cleanup-app"));
        Assert.That(Directory.Exists(Data), Is.True);

        docker.WriterExit.SetResult("137");
        await await next.RecoverAsync(default, default);
        Assert.That(next.StartHold(app), Does.Contain("cut off"));
        await DeleteAsync(next, "cleanup-app");
        Assert.That(LeftOfTheApp(), Is.Empty);
    }

    [Test]
    public async Task ARestoreDoesNotBeginDuringADeletion()
    {
        runtime.StopBlocks = new();
        var backups = Backups();
        var deletion = DeleteAsync(backups, "cleanup-app");
        Assert.That(deletion.IsCompleted, Is.False);

        var refused = Assert.ThrowsAsync<InvalidOperationException>(() => backups.RestoreAsync(Restore, default));
        Assert.That(refused!.Message, Is.EqualTo(AppDataGate.DeletingText));
        Assert.That(docker.Calls, Does.Not.Contain("stop c1").And.Not.Contain("run restore"));

        runtime.StopBlocks.SetResult();
        await deletion;
        Assert.That(LeftOfTheApp(), Is.Empty);
    }

    [Test]
    public async Task ARestoreDoesNotBringBackAnAppThatWasDeletedWhileItsBackupWasRead()
    {
        docker.HangAt = "snapshots";
        docker.Continue = new();
        var backups = Backups();
        var restore = backups.RestoreAsync(Restore, default);
        await DeleteAsync(backups, "cleanup-app");
        docker.Continue.SetResult();

        Assert.ThrowsAsync<InvalidOperationException>(() => restore);
        Assert.That(docker.Calls, Does.Not.Contain("run restore"));
        Assert.That(LeftOfTheApp(), Is.Empty);
    }

    [Test]
    public async Task ADeletionCancelsTheDeployThatBuildsAndTheOneThatWaits([Values("cleanup-target", "cleanup-app")] string command)
    {
        var running = deployments.DeployPackage(Request(Guid.NewGuid()));
        var first = await Task.WhenAny(running, build.Started.Task);
        if (first == running) Assert.Fail((await running).Message);
        var waiting = deployments.DeployPackage(Request(attempt: null));

        await DeleteAsync(Backups(), command).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That((await running).Success, Is.False);
        Assert.That((await waiting).Message, Does.Contain("the app was deleted"));
        Assert.That((build.Count, runtime.Applies), Is.EqualTo((1, 0)));
        if (command == "cleanup-app") Assert.That(LeftOfTheApp(), Is.Empty);
    }

    [Test]
    public async Task ADeployThatADeletionCanceledDoesNotRunWhenItsCommandArrivesAgain()
    {
        var release = new TaskCompletionSource();
        var busy = deployments.TryMoveAsync(app, target, _ => release.Task, default);
        var request = Request(Guid.NewGuid());
        var waiting = deployments.DeployPackage(request);
        var deletion = deployments.CleanupTargetAsync(app, target);
        release.SetResult();
        await busy;
        await deletion;
        Assert.That((await waiting).Success, Is.False);

        request.ExecutionAttemptId = Guid.NewGuid();
        Assert.That((await deployments.DeployPackage(request)).Success, Is.False);
        Assert.That((build.Count, runtime.Applies), Is.EqualTo((0, 0)));
    }

    private void Set(string name, string value)
    {
        previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private string Data => workspace.GetAppDataDirectory(app);

    private HostRestoreRequest Restore => new(Guid.NewGuid(), app, "pw", null, Guid.NewGuid(), "pw");

    private HostBackupService Backups() => new(workspace, docker.RunAsync, _ => long.MaxValue, path => path);

    private string[] LeftOfTheApp()
        => [.. Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Where(path => path.Contains(app.ToString("D")) || path.Contains(app.ToString("N")))];

    private Task DeleteAsync(HostBackupService backups, string command)
    {
        var publisher = new MachineStaticSitePublisher(workspace, new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)), (_, _) => Task.FromResult(true));
        var cleanup = new MachineApplicationStorageCleanup((_, _) => Task.FromResult(new InfrastructureCommandResponse { Success = true }));
        return new AppActionCommandExecutor(null!, null!, deployments, publisher, cleanup, hostBackup: backups)
            .ExecuteAsync(AppActionCommand.Create(command, new CleanupAppDeploymentTargetRequest(app, target, command == "cleanup-app")), default);
    }

    private DeployAppPackageRequest Request(Guid? attempt)
    {
        var path = Path.Combine(root, $"{Guid.NewGuid():N}.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var application = ApplicationContractDefaults.Create();
            application.Runtime.Image = "test/runtime:1";
            application.Runtime.Command = new ApplicationCommandSpec { Executable = "serve" };
            application.Build = new ApplicationBuildSpec { Image = "test/build:1", Command = new ApplicationCommandSpec { Executable = "build" } };
            Write(archive, "manifest.json", JsonSerializer.Serialize(new AppDeploymentPackageManifest { AppId = app.ToString(), Application = application }));
            Write(archive, "source/placeholder.txt", "source");
            Write(archive, "runtime/application/index.html", "runtime");
        }
        return new()
        {
            AppId = app, DeploymentTargetId = target, PackagePath = path, ExecutionAttemptId = attempt,
            DeploymentOperationId = Guid.NewGuid(), ActionContainerPolicy = new(new(1m, 256, 128), 64, 10, 3, "test/actions:1")
        };
    }

    private static void Write(ZipArchive archive, string path, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open());
        writer.Write(content);
    }

    private sealed class Build : IRunnerApplicationBuildExecutor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count { get; private set; }

        public async Task<ApplicationBuildExecutionResult> ExecuteAsync(ApplicationBuildSpec build, ApplicationRuntimeSpec runtime, string workspaceRoot,
            RunnerApplicationBuildContext? context = null, CancellationToken cancellationToken = default)
        {
            Count++;
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new() { Succeeded = true };
        }
    }

    private sealed class Runtime : IAppRuntimeProcessManager
    {
        public int Stops { get; private set; }
        public int Applies { get; private set; }
        public TaskCompletionSource? StopBlocks { get; set; }

        public Task StopAsync(Guid appId, Guid deploymentTargetId)
        {
            Stops++;
            return StopBlocks?.Task ?? Task.CompletedTask;
        }

        public Task<RuntimeApplyResult> ApplyAsync(Guid appId, Guid deploymentTargetId, ApplicationContract contract,
            CancellationToken cancellationToken = default, string? artifactRoot = null, Guid? candidateId = null, Guid? deploymentAttemptId = null)
        {
            Applies++;
            return Task.FromResult(new RuntimeApplyResult());
        }
    }
}
