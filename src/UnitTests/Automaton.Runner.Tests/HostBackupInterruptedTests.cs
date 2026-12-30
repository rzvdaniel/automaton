using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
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

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARestoreContainerThatNeverRanLeftTheDataAsItWas(bool created)
    {
        KilledDuring("restore", service => service.RestoreAsync(Restore, default));
        docker.Writer = created ? "created" : null;

        await await Service().RecoverAsync(default, default);

        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(OpenNotes, Is.Empty);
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

    private sealed class FakeDocker
    {
        public string App = "running";
        public string? Writer;
        public string? HangAt;
        public string? Refuses;
        public int RestoreExit;
        public TaskCompletionSource<string> WriterExit = new();
        public List<string> Calls { get; } = [];
        public List<string> Left { get; } = [];

        public async Task<(int, string, string)> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, CancellationToken token)
        {
            var step = args[0] == "run" ? new[] { "snapshots", "restore", "backup", "unlock" }.FirstOrDefault(args.Contains) ?? "other" : "";
            Calls.Add(args[0] switch { "run" => "run " + step, "ps" or "volume" => args[0], _ => $"{args[0]} {args[^1]}" });
            if (step == "restore") Writer = "running";
            if (step != "" && step == HangAt) Left.Add(args[args.ToList().IndexOf("--name") + 1]);
            if (step != "" && step == HangAt) await new TaskCompletionSource().Task;
            if (args[0] == Refuses) return (1, "", "Cannot connect to the Docker daemon");
            return args[0] switch
            {
                "ps" when args.Any(a => a.StartsWith("name=", StringComparison.Ordinal)) => Leftovers(args),
                "ps" => (0, App == "exited" && !args.Contains("-aq") ? "" : "c1\n", ""),
                "pause" => Move("running", "paused", "is not running"),
                "unpause" => Move("paused", "running", "Container c1 is not paused"),
                "stop" when args[1] == "c1" => Move(App, "exited", ""),
                "stop" => Ended(args[1]),
                "start" => Move(App, "running", ""),
                "container" => Writer is null ? (1, "", "Error response from daemon: No such container: x") : (0, Writer + "\n", ""),
                "wait" => (0, await WriterExit.Task + "\n", ""),
                "run" when step == "snapshots" => (0, "[{\"short_id\":\"abc12345\"}]", ""),
                "run" when step == "backup" => (0, "{\"message_type\":\"summary\",\"snapshot_id\":\"safe9999\",\"data_added\":1}\n", ""),
                "run" when step == "restore" => (RestoreExit, "", "boom"),
                _ => (0, "", "")
            };
        }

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
