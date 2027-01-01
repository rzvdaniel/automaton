using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

/// <summary>The Runner is killed during a backup or restore; the next one, with the same workspace, must bring the app back.</summary>
[TestFixture]
[NonParallelizable]
public sealed class HostBackupInterruptedTests
{
    private static readonly Guid App = Guid.NewGuid();
    private string root = "";
    private FakeDocker docker = new();

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "hbi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data", App.ToString()));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        docker = new();
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", null);
        Directory.Delete(root, true);
    }

    [Test]
    public async Task AnAppPausedByAKilledRunnerResumesAfterItsLeftoverCopyStops()
    {
        KilledDuring("backup", service => service.RunAsync(Backup, default));
        Assert.That(docker.App, Is.EqualTo("paused"));

        var next = Service();
        await await next.RecoverAsync(default, default);

        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(docker.Calls, Is.EqualTo(new[] { "ps", "stop leftover", "ps", "unpause c1" }));
        Assert.That(OpenNotes, Is.Empty);
    }

    [Test]
    public async Task AnAppThatRunsAgainAfterAMachineRestartIsLeftAlone()
    {
        KilledDuring("backup", service => service.RunAsync(Backup, default));
        docker.App = "running";

        await await Service().RecoverAsync(default, default);

        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(OpenNotes, Is.Empty);
    }

    [Test]
    public async Task WhenDockerDoesNotAnswerTheNextBackupResumesTheAppFirst()
    {
        KilledDuring("backup", service => service.RunAsync(Backup, default));
        docker.Refuses = "unpause";
        var next = Service();
        await await next.RecoverAsync(default, default);
        Assert.That(OpenNotes, Has.Length.EqualTo(1), "The note stays until the app was resumed.");

        docker.Refuses = null;
        var result = await next.RunAsync(Backup, default);

        Assert.That(result.Errors, Is.Empty);
        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(OpenNotes, Is.Empty);
    }

    [Test]
    public async Task ALockLeftByAMachineThatStoppedIsRemovedBeforeTheNextBackupButNeverWhileALeftoverRuns()
    {
        KilledDuring("backup", service => service.RunAsync(Backup, default));
        var locks = Directory.CreateDirectory(Path.Combine(root, "backups", "restic", "locks"));
        File.WriteAllText(Path.Combine(locks.FullName, "old"), "x");
        docker.Refuses = "stop";
        var next = Service();
        await next.RunAsync(Backup, default);
        Assert.That(docker.Calls, Does.Not.Contain("run unlock"));

        docker.Refuses = null;
        docker.Calls.Clear();
        Assert.That((await next.RunAsync(Backup, default)).Errors, Is.Empty);
        Assert.That(docker.Calls.IndexOf("stop leftover"), Is.LessThan(docker.Calls.IndexOf("run unlock")));
        Assert.That(docker.Calls.IndexOf("run unlock"), Is.LessThan(docker.Calls.IndexOf("run backup")));
    }

    [Test]
    [Platform("Linux")]
    public async Task ABackupRunsWhenTheRunnerMayNotReadTheLocks()
    {
        var locks = Directory.CreateDirectory(Path.Combine(root, "backups", "restic", "locks"));
        File.SetUnixFileMode(locks.FullName, UnixFileMode.None);
        try { Assert.That((await Service().RunAsync(Backup, default)).Errors, Is.Empty); }
        finally { File.SetUnixFileMode(locks.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.That(docker.Calls.IndexOf("run unlock"), Is.InRange(0, docker.Calls.IndexOf("run backup")));
    }

    [Test]
    [Platform("Linux")]
    public async Task RealDocker_ASecondBackupWorksInARepositoryThatResticOwns()
    {
        await RequireDockerAsync();
        File.WriteAllText(Path.Combine(root, "data", App.ToString(), "note.txt"), "x");
        var service = RealRestic();
        try
        {
            foreach (var turn in new[] { "first", "second" })
            {
                var result = await service.RunAsync(Backup, default);
                Assert.That(result.Errors, Is.Empty, turn);
                Assert.That(result.Apps, Is.EqualTo(1), turn);
            }
        }
        finally
        {
            await AppNetworkServiceTests.Docker("run", "--rm", "-v", $"{root}:/work", "--entrypoint", "rm", HostBackupService.ResticImage, "-rf", "/work/backups");
        }
    }

    [Test]
    [Platform("Linux")]
    public async Task RealDocker_ABackupTestReadsAPrivateFolderAndLeavesNoCopy()
    {
        await RequireDockerAsync();
        var backups = Path.Combine(root, "backups");
        var old = Directory.CreateDirectory(Path.Combine(backups, "drill-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(root, "data", App.ToString(), "note.txt"), "x");
        try
        {
            // A database's folder: another user owns it and nobody else may open it. An earlier test left a copy of one.
            await AppNetworkServiceTests.Docker("run", "--rm", "-v", $"{root}:/work", "--entrypoint", "sh", HostBackupService.ResticImage, "-c",
                $"for d in /work/data/{App} /work/backups/{Path.GetFileName(old)}; do mkdir $d/pg && echo x > $d/pg/base && chown -R 999:999 $d/pg && chmod 700 $d/pg; done");
            var service = RealRestic();
            Assert.That((await service.RunAsync(Backup, default)).Errors, Is.Empty);
            Assert.That(Directory.Exists(old), Is.False, "the copy of an earlier test");
            var result = await service.DrillAsync(new(Guid.NewGuid(), Backup.RepositoryPassword), default);
            Assert.That(result.AppRestored, Is.EqualTo(App));
            Assert.That(result.FilesRestored, Is.EqualTo(Directory.GetFiles(Path.Combine(root, "data", App.ToString())).Length + 1));
            Assert.That(Directory.GetDirectories(backups, "drill-*"), Is.Empty);
        }
        finally
        {
            await AppNetworkServiceTests.Docker("run", "--rm", "-v", $"{root}:/work", "--entrypoint", "sh", HostBackupService.ResticImage, "-c", $"rm -rf /work/backups /work/data/{App}/pg");
        }
    }

    private static async Task RequireDockerAsync()
    {
        if (!await AppNetworkServiceTests.Docker("info", "--format", "{{.ServerVersion}}").ContinueWith(t => !t.IsFaulted && t.Result.Success))
        {
            if (Environment.GetEnvironmentVariable("CI") is not null) Assert.Fail("Docker is required in CI for this proof.");
            Assert.Ignore("Docker is not available on this host.");
        }
    }

    // Only restic's own containers are real: the apps of the machine that runs this test are never listed, paused or backed up.
    private static HostBackupService RealRestic() => new(new RunnerWorkspaceService(), (args, environment, token) => args[0] == "run"
            ? HostBackupService.RunDockerAsync(args, environment, token) : Task.FromResult((0, "", "")), hostPath: path => path);

    [Test]
    public async Task AnAppStoppedForItsSafetyBackupStartsAgain()
    {
        KilledDuring("backup", service => service.RestoreAsync(Restore, default));
        Assert.That(docker.App, Is.EqualTo("exited"));

        var next = Service();
        await await next.RecoverAsync(default, default);

        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(next.StartHold(App), Is.Null);
    }

    [Test]
    public async Task ARestoreThatOutlivesTheRunnerFinishesBeforeTheAppStartsAndBeforeTheNextBackup()
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        docker.WriterExit = new();
        var next = Service();
        var ended = 0;
        next.HoldEnded += () => ended++;

        var restores = await next.RecoverAsync(default, default);
        var backup = next.RunAsync(Backup, default);
        Assert.That(docker.App, Is.EqualTo("exited"));
        Assert.That(next.StartHold(App), Does.Contain("still replacing"));
        Assert.That(docker.Calls, Does.Not.Contain("pause c1"));

        docker.WriterExit.SetResult("0");
        await restores;
        Assert.That(ended, Is.GreaterThanOrEqualTo(1));
        Assert.That((await backup).Errors, Is.Empty);
        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(next.StartHold(App), Is.Null);
    }

    [Test]
    public async Task ACutOffRestoreKeepsTheAppStoppedUntilARestoreSucceedsAndKeepsTheGoodSafetyBackup()
    {
        var next = await AfterACutOffRestore();
        Assert.That(docker.App, Is.EqualTo("exited"));
        Assert.That(next.StartHold(App), Does.Contain("safe9999"));
        var refused = await next.RunAsync(Backup, default);
        Assert.That(refused.Errors.Single(), Does.Contain("cut off"));

        docker.RestoreExit = 1;
        Assert.ThrowsAsync<InvalidOperationException>(() => next.RestoreAsync(Restore, default));
        Assert.That(docker.App, Is.EqualTo("exited"), "The data is still incomplete.");

        docker.RestoreExit = 0;
        docker.Calls.Clear();
        var result = await next.RestoreAsync(Restore, default);
        Assert.That(result.SafetySnapshot, Is.EqualTo("safe9999"));
        Assert.That(docker.Calls, Does.Not.Contain("run backup"), "A safety backup now would hold incomplete data.");
        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(next.StartHold(App), Is.Null);
    }

    [Test]
    public async Task AnAppItsOwnerStartedAfterACutOffRestoreIsBackedUpAgain()
    {
        var next = await AfterACutOffRestore();
        docker.App = "running";

        Assert.That((await next.RunAsync(Backup, default)).Errors, Is.Empty);
        Assert.That(next.StartHold(App), Is.Null);
    }

    /// <summary>A machine that shuts down stops the restore first, and the Runner may still see that.</summary>
    [TestCase(130, null)]
    [TestCase(143, "start")]
    [TestCase(1, "container")]
    public async Task ARestoreStoppedByAShutdownNeverStartsTheAppOnIncompleteData(int exit, string? refused)
    {
        docker.RestoreExit = exit;
        docker.AfterRestore = refused;
        Assert.ThrowsAsync<InvalidOperationException>(() => Service().RestoreAsync(Restore, default));
        Assert.That(docker.App, Is.EqualTo("exited"));

        docker.Refuses = null;
        docker.WriterExit.TrySetResult("137");
        var next = Service();
        await await next.RecoverAsync(default, default);
        Assert.That(docker.App, Is.EqualTo("exited"));
        Assert.That(next.StartHold(App), Does.Contain("safe9999"));
    }

    [Test]
    public async Task AnAppCannotStartDuringItsWholeRestoreAndARestoreWaitsForAStart([Values("backup", "restore")] string step)
    {
        docker.HangAt = step;
        docker.Continue = new();
        var service = Service();
        var restore = service.RestoreAsync(Restore, default);
        Assert.That(restore.IsCompleted, Is.False);
        Assert.Throws<InvalidOperationException>(() => service.DataGate.BeginStart(App));
        Assert.That(service.StartHold(App), Is.EqualTo(AppDataGate.RestoringText));
        service.DataGate.BeginStart(Guid.NewGuid()).Dispose();

        docker.Continue.SetResult();
        await restore;
        docker.HangAt = null;
        docker.Calls.Clear();
        using (service.DataGate.BeginStart(App))
        using (service.DataGate.BeginStart(App))
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(Restore, default))!.Message, Is.EqualTo(AppDataGate.StartingText));
        Assert.That(docker.Calls, Does.Not.Contain("stop c1").And.Not.Contain("run restore"));
        await service.RestoreAsync(Restore, default);
        Assert.That(service.StartHold(App), Is.Null);
    }

    [Test]
    public async Task ARestoreThatOutlivedTheRunnerAlsoBlocksItsOwnerButACutOffOneDoesNot()
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        Assert.Throws<InvalidOperationException>(() => Service().DataGate.BeginStart(App));
        docker.WriterExit.SetResult("137");
        var next = Service();
        await await next.RecoverAsync(default, default);
        next.DataGate.BeginStart(App).Dispose();
        Assert.That(next.StartHold(App), Does.Contain("cut off"));
    }

    [Test]
    public async Task AnUnreadableNoteKeepsTheAppStopped()
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        File.WriteAllText(OpenNotes.Single(), "");
        var next = Service();
        await await next.RecoverAsync(default, default);
        Assert.That(docker.App, Is.EqualTo("exited"));
        Assert.That(next.StartHold(App), Does.Contain("Restore it again"));

        docker.Calls.Clear();
        Assert.That((await next.RestoreAsync(Restore, default)).SafetySnapshot, Is.EqualTo("safe9999"), "No safety backup is known, so the data is copied first.");
        Assert.That(docker.Calls.IndexOf("run backup"), Is.InRange(0, docker.Calls.IndexOf("run restore")));
    }

    [TestCase(125, "running")]
    [TestCase(137, "exited")]
    public void ARestoreContainerThatIsGoneCountsAsCutOffUnlessDockerNeverStartedIt(int exit, string app)
    {
        docker.RestoreExit = exit;
        docker.WriterVanishes = true;
        Assert.ThrowsAsync<InvalidOperationException>(() => Service().RestoreAsync(Restore, default));
        Assert.That(docker.App, Is.EqualTo(app));
    }

    [Test]
    public async Task ALockIsNeverRemovedWhileARestoreMayStillRunAndTheRestoreIsFollowedAgainLater()
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        var locks = Directory.CreateDirectory(Path.Combine(root, "backups", "restic", "locks"));
        File.WriteAllText(Path.Combine(locks.FullName, "live"), "x");
        docker.Refuses = "wait";
        var next = Service();
        await await next.RecoverAsync(default, default);
        await next.RunAsync(Backup, default);
        Assert.That(docker.Calls, Does.Not.Contain("run unlock"));

        docker.Refuses = null;
        docker.WriterExit.SetResult("0");
        await next.RetryOpenAsync(default);
        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(OpenNotes, Is.Empty);
    }

    [Test]
    public async Task AnAppItsOwnerPausedStaysPaused()
    {
        docker.App = "paused";
        KilledDuring("pause", service => service.RunAsync(Backup, default));
        var next = Service();
        await await next.RecoverAsync(default, default);
        await next.RetryOpenAsync(default);
        Assert.That(docker.App, Is.EqualTo("paused"));
    }

    [Test]
    public async Task AnAppItsOwnerDeployedAfterACutOffRestoreIsNoLongerHeld()
    {
        var next = await AfterACutOffRestore();
        next.AppServes(App);
        Assert.That(next.StartHold(App), Is.Null);
    }

    [Test]
    public async Task TheHostedServiceConnectsTheHoldAndKeepsTryingToResume()
    {
        KilledDuring("backup", service => service.RunAsync(Backup, default));
        docker.Refuses = "unpause";
        var backups = Service();
        var workspace = new RunnerWorkspaceService();
        var runtime = new RunnerRuntimeContainerManager(workspace, new RunnerRuntimeRegistry(), null!, NullLogger<RunnerRuntimeContainerManager>.Instance);
        var host = new HostContainerExecutionService((_, _, _) => throw new NotSupportedException());
        using var hosted = new InterruptedBackupHostedService(backups, runtime, host, NullLogger<InterruptedBackupHostedService>.Instance) { RetryInterval = TimeSpan.FromMilliseconds(20) };
        await hosted.StartAsync(default);
        Assert.That(runtime.StartHold, Is.EqualTo((Func<Guid, string?>)backups.StartHold));
        Assert.That(runtime.AppServes, Is.EqualTo((Action<Guid>)backups.AppServes));
        Assert.That((runtime.DataGate, host.DataGate), Is.EqualTo((backups.DataGate, backups.DataGate)));
        Assert.That(docker.App, Is.EqualTo("paused"));

        docker.Refuses = null;
        Assert.That(() => docker.App, Is.EqualTo("running").After(5000, 20));
        await hosted.StopAsync(default);
    }

    [Test]
    public void RecoveryStartsBeforeTheApps()
    {
        var services = new ServiceCollection();
        RunnerRuntimeServicesRegistration.Add(services);
        var hosted = services.Where(item => item.ServiceType == typeof(IHostedService)).Select(item => item.ImplementationType).ToList();
        Assert.That(hosted, Does.Contain(typeof(InterruptedBackupHostedService)));
        Assert.That(hosted.IndexOf(typeof(InterruptedBackupHostedService)), Is.LessThan(hosted.IndexOf(typeof(RunnerRuntimeContainerHostedService))));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARestoreContainerThatNeverRanLeftTheDataAsItWasButAMissingOneMayNotHave(bool created)
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        docker.Writer = created ? "created" : null;

        await await Service().RecoverAsync(default, default);

        Assert.That(docker.App, Is.EqualTo(created ? "running" : "exited"));
        Assert.That(OpenNotes, Has.Length.EqualTo(created ? 0 : 1));
    }

    private static HostBackupRequest Backup => new(Guid.NewGuid(), "pw", null, 7);
    private static HostRestoreRequest Restore => new(Guid.NewGuid(), App, "pw", null, Guid.NewGuid(), "pw");

    private string[] OpenNotes => Directory.GetFiles(Path.Combine(root, "backups", "open"));

    private HostBackupService Service() => new(new(), docker.RunAsync, _ => long.MaxValue, path => path);

    private async Task<HostBackupService> AfterACutOffRestore()
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        docker.WriterExit = new();
        docker.WriterExit.SetResult("137");
        var next = Service();
        await await next.RecoverAsync(default, default);
        return next;
    }

    /// <summary>Leaves the work hanging for good, as a killed process does: nothing after that docker call runs.</summary>
    private void KilledDuring(string step, Func<HostBackupService, Task> work)
    {
        docker.HangAt = step;
        var hanging = work(Service());
        Assert.That(hanging.IsCompleted, Is.False);
        docker.HangAt = null;
        docker.Calls.Clear();
    }

    internal sealed class FakeDocker
    {
        public string App = "running";
        public string? Writer;
        public string? HangAt;
        public TaskCompletionSource Continue = new();
        public string? Refuses;
        public int RestoreExit;
        public string? AfterRestore;
        public bool WriterVanishes;
        public TaskCompletionSource<string> WriterExit = new();
        public List<string> Calls { get; } = [];
        public List<string> Left { get; } = [];

        public async Task<(int, string, string)> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, CancellationToken token)
        {
            var step = args[0] == "run" ? new[] { "snapshots", "restore", "backup", "unlock" }.FirstOrDefault(args.Contains) ?? "other" : args[0] == "pause" ? "pause" : "";
            Calls.Add(args[0] switch { "run" => "run " + step, "ps" or "volume" => args[0], _ => $"{args[0]} {args[^1]}" });
            if (step == "restore") Writer = "running";
            if (args[0] == "run" && step == HangAt) Left.Add(args[args.ToList().IndexOf("--name") + 1]);
            if (step != "" && step == HangAt) await Continue.Task;
            if (step == "restore")
            {
                Writer = WriterVanishes ? null : "exited";
                if (AfterRestore is { } refuse) Refuses = refuse;
            }
            if (args[0] == Refuses) return (1, "", "Cannot connect to the Docker daemon");
            return args[0] switch
            {
                "run" => (step == "restore" ? RestoreExit : 0, Output(step), "boom"),
                "ps" => List(args),
                "wait" => (0, await WriterExit.Task + "\n", ""),
                "container" => Inspect(args),
                _ => Act(args)
            };
        }

        private static string Output(string step) => step switch
        {
            "snapshots" => "[{\"short_id\":\"abc12345\"}]",
            "backup" => "{\"message_type\":\"summary\",\"snapshot_id\":\"safe9999\",\"data_added\":1}\n",
            _ => ""
        };

        private (int, string, string) List(IReadOnlyList<string> args)
        {
            if (args.Any(a => a.StartsWith("name=", StringComparison.Ordinal))) return Leftovers(args);
            var hidden = args.Contains("status=running") ? App != "running" : App == "exited" && !args.Contains("-aq");
            return (0, hidden ? "" : "c1\n", "");
        }

        private (int, string, string) Inspect(IReadOnlyList<string> args)
            => Writer is null ? (1, "", "Error response from daemon: No such container: x")
                : (0, args[3].Contains("ExitCode") ? $"{Writer} {RestoreExit}\n" : Writer + "\n", "");

        private (int, string, string) Act(IReadOnlyList<string> args) => args[0] switch
        {
            "pause" => Move("running", "paused", "is not running"),
            "unpause" => Move("paused", "running", "Container c1 is not paused"),
            "stop" when args[1] == "c1" => Move(App, "exited", ""),
            "stop" => Ended(args[1]),
            "start" => Move(App, "running", ""),
            _ => (0, "", "")
        };

        private (int, string, string) Leftovers(IReadOnlyList<string> args)
        {
            var prefix = args.Single(a => a.StartsWith("name=^", StringComparison.Ordinal))["name=^".Length..];
            return (0, string.Join('\n', Left.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))), "");
        }

        private (int, string, string) Ended(string name)
        {
            Calls[^1] = "stop leftover";
            return (Left.Remove(name) ? 0 : 1, "", "");
        }

        private (int, string, string) Move(string from, string to, string error)
        {
            if (App != from) return (1, "", error);
            App = to;
            return (0, "", "");
        }
    }
}
