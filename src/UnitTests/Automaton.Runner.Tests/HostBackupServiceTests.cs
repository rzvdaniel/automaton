using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public sealed class HostBackupServiceTests
{
    private static readonly Guid App = Guid.NewGuid();
    private string root = "";

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "hb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data", App.ToString()));
        File.WriteAllText(Path.Combine(root, "data", App.ToString(), "f.txt"), "x");
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", null);
        Directory.Delete(root, true);
    }

    private static (int, string, string) Reply(IReadOnlyList<string> args) =>
        args[0] == "volume" ? (0, "", "") : args[0] == "ps" ? (0, "c1\n", "")
        : args[0] == "run" && args.Contains("backup") ? (0, "{\"message_type\":\"summary\",\"data_added\":42}\n", "") : (0, "", "");

    [Test]
    public async Task LocalOnlyWhenNoStorageAndTheAppIsPausedThenResumed()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => long.MaxValue, p => p);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Apps, Is.EqualTo(1));
        Assert.That(result.BytesAdded, Is.EqualTo(42));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(calls.Count(c => c[0] == "run" && c.Contains("backup")), Is.EqualTo(1));
        var order = calls.Select(c => c[0]).ToList();
        Assert.That(order.IndexOf("pause"), Is.LessThan(order.IndexOf("unpause")));
    }

    [Test]
    public async Task ARunnerOnAWorkspaceVolumeMountsOnlyTheAppFoldersOfThatVolume()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => long.MaxValue, _ => throw new InvalidOperationException("no host path"))
        { WorkspaceVolume = ("ws-vol", root.Replace('\\', '/')) };
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Errors, Is.Empty);
        var backup = calls.Single(c => c[0] == "run" && c.Contains("backup"));
        Assert.That(backup, Does.Contain($"type=volume,source=ws-vol,target=/source/data,volume-subpath=data/{App},readonly"));
        Assert.That(backup, Does.Contain("type=volume,source=ws-vol,target=/repository,volume-subpath=backups/restic"));
        Assert.That(backup, Does.Not.Contain("-v"));
    }

    [Test]
    public async Task StorageAddsABackupToTheBucketAndKeysStayOutOfArguments()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => long.MaxValue, p => p);
        var storage = new BackupStorageAccess("https://e.example", "bkt", "auto", "AKEYKEY", "SECRETSECRET");
        await service.RunAsync(new(Guid.NewGuid(), "pw", storage, 7), default);
        Assert.That(calls.Count(c => c[0] == "run" && c.Contains("backup")), Is.EqualTo(1));
        Assert.That(calls.Count(c => c[0] == "run" && c.Contains("copy")), Is.EqualTo(1));
        Assert.That(calls.Any(c => c.Any(a => a.StartsWith("s3:https://e.example/bkt/runner-"))), Is.True);
        Assert.That(calls.Any(c => c.Any(a => a.Contains("SECRETSECRET") || a.Contains("AKEYKEY"))), Is.False);
    }

    [Test]
    public async Task ANearlyFullDiskSkipsTheAppWithAWarning()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => 0, p => p);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Apps, Is.EqualTo(0));
        Assert.That(result.Errors.Single(), Does.Contain("Skipped").And.Contain("free disk space"));
        Assert.That(calls.Any(c => c[0] == "pause"), Is.False);
    }

    [Test]
    public async Task AFailedBackupStillResumesTheApp()
    {
        var calls = new List<string>();
        var service = new HostBackupService(new(), (args, env, _) =>
        {
            calls.Add(args[0]);
            return Task.FromResult(args[0] == "run" && args.Contains("backup") ? (1, "", "boom") : Reply(args));
        }, _ => long.MaxValue, p => p);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Errors.Single(), Does.Contain("boom"));
        Assert.That(calls, Does.Contain("unpause"));
    }

    [Test]
    public void ACancelledBackupStillResumesTheApp()
    {
        using var cancel = new CancellationTokenSource();
        var calls = new List<(string Kind, bool Cancelled)>();
        var copy = "";
        var service = new HostBackupService(new(), (args, env, token) =>
        {
            calls.Add((args[0] == "stop" ? "stop " + args[1] : args[0], token.IsCancellationRequested));
            if (args[0] == "run" && args.Contains("backup")) { copy = args[args.ToList().IndexOf("--name") + 1]; cancel.Cancel(); token.ThrowIfCancellationRequested(); }
            return Task.FromResult(Reply(args));
        }, _ => long.MaxValue, p => p);
        Assert.CatchAsync<OperationCanceledException>(() => service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), cancel.Token));
        Assert.That(calls.TakeLast(2), Is.EqualTo(new[] { ("stop " + copy, false), ("unpause", false) }));
    }

    [Test]
    public void ACancelDuringThePauseItselfStillResumesTheApp()
    {
        using var cancel = new CancellationTokenSource();
        var calls = new List<string>();
        var service = new HostBackupService(new(), (args, env, token) =>
        {
            calls.Add(args[0]);
            if (args[0] == "pause") { cancel.Cancel(); token.ThrowIfCancellationRequested(); }
            return Task.FromResult(Reply(args));
        }, _ => long.MaxValue, p => p);
        Assert.CatchAsync<OperationCanceledException>(() => service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), cancel.Token));
        Assert.That(calls.Last(), Is.EqualTo("unpause"));
        Assert.That(calls, Does.Not.Contain("run"));
    }

    [TestCase("backup")]
    [TestCase("restore")]
    public void ACancelledRestoreStartsTheAppAgainAndNeverStopsHalfwayThroughTheData(string cancelAt)
    {
        using var cancel = new CancellationTokenSource();
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, token) =>
        {
            calls.Add(args);
            if (args[0] == "run" && args.Contains(cancelAt)) { cancel.Cancel(); token.ThrowIfCancellationRequested(); }
            if (args[0] == "run" && args.Contains("snapshots")) return Task.FromResult((0, "[{\"short_id\":\"abc12345\"}]", ""));
            return Task.FromResult(Reply(args));
        }, _ => long.MaxValue, p => p);
        AsyncTestDelegate restore = () => service.RestoreAsync(new(Guid.NewGuid(), App, "pw", null, Guid.NewGuid(), "pw"), cancel.Token);
        if (cancelAt == "backup") Assert.CatchAsync<OperationCanceledException>(restore); else Assert.DoesNotThrowAsync(restore);
        Assert.That(calls.Last()[0], Is.EqualTo("start"));
        Assert.That(calls.Any(c => c[0] == "run" && c.Contains("restore")), Is.EqualTo(cancelAt == "restore"));
    }

    [Test]
    public async Task ABackupWaitsForACancelledRestoreThatIsStillReplacingData()
    {
        using var cancel = new CancellationTokenSource();
        var writing = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var calls = new List<string>();
        var service = new HostBackupService(new(), async (args, env, _) =>
        {
            lock (calls) calls.Add(args[0] == "run" && args.Contains("restore") ? "restore" : args[0]);
            if (args[0] == "run" && args.Contains("snapshots")) return (0, "[{\"short_id\":\"abc12345\"}]", "");
            if (args[0] == "run" && args.Contains("restore")) { writing.SetResult(); await finish.Task; }
            return Reply(args);
        }, _ => long.MaxValue, p => p);
        var restore = service.RestoreAsync(new(Guid.NewGuid(), App, "pw", null, Guid.NewGuid(), "pw"), cancel.Token);
        await writing.Task;
        await cancel.CancelAsync();
        var backup = service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(backup.IsCompleted, Is.False);
        Assert.That(calls, Does.Not.Contain("pause"));
        finish.SetResult();
        await Task.WhenAll(restore, backup);
        Assert.That(calls.IndexOf("start"), Is.LessThan(calls.IndexOf("pause")));
    }

    private static string Mounts(IReadOnlyList<string> call) => string.Join(' ', call.Zip(call.Skip(1), (a, b) => a == "-v" ? b : "").Where(m => m != ""));

    [Test]
    public async Task TheStorageCopyComesFromTheLocalSnapshotAfterTheAppResumesAndNeverReadsTheAppsFiles()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(args[0] == "volume" ? (0, "vol1|" + App + "\n", "") : Reply(args)); }, _ => long.MaxValue, p => p);
        await service.RunAsync(new(Guid.NewGuid(), "pw", new BackupStorageAccess("https://e.example", "bkt", "auto", "AK", "SK"), 7), default);
        var kinds = calls.Select(c => c[0] != "run" ? c[0] : c.Contains("backup") ? "backup" : c.Contains("copy") ? "copy" : c.Contains("init") && c.Contains("--copy-chunker-params") ? "init-bucket" : "run").ToList();
        Assert.That(kinds.IndexOf("unpause"), Is.LessThan(kinds.IndexOf("copy")));
        Assert.That(kinds.IndexOf("backup"), Is.LessThan(kinds.IndexOf("unpause")));
        Assert.That(kinds, Does.Contain("init-bucket").Or.Contains("run"));
        var copy = calls.Single(c => c[0] == "run" && c.Contains("copy"));
        Assert.That(copy.Any(a => a.Contains("/source") || a.Contains("volumes-from")), Is.False);
        Assert.That(copy, Does.Contain("--from-repo"));
        Assert.That(calls.Where(c => c[0] == "run" && !c.Contains("backup")).Any(c => Mounts(c).Contains("/source")), Is.False);
    }

    [Test]
    public async Task TheBackupContainerGetsOnlyTheAppsDataReadOnlyAndTheLocalRepository()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(args[0] == "volume" ? (0, "vol1|" + App + "\n", "") : Reply(args)); }, _ => long.MaxValue, p => p);
        await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        var backup = calls.Single(c => c[0] == "run" && c.Contains("backup"));
        Assert.That(backup, Does.Not.Contain("--volumes-from"));
        var mounts = backup.Zip(backup.Skip(1), (a, b) => a == "-v" ? b : null).Where(m => m is not null).ToList();
        Assert.That(mounts, Has.Count.EqualTo(3));
        Assert.That(mounts.Count(m => m!.EndsWith(":ro")), Is.EqualTo(2));
        Assert.That(mounts.Any(m => m!.EndsWith(":" + HostBackupService.FromRepository)), Is.True);
        Assert.That(backup, Does.Not.Contain("AWS_ACCESS_KEY_ID"));
        Assert.That(backup.Last(), Is.Not.Null);
        Assert.That(backup, Does.Contain(HostBackupService.ResticImage));
        Assert.That(HostBackupService.ResticImage, Does.Contain("@sha256:"));
    }

    [Test]
    public async Task AFailedPauseIsAnErrorForThatAppAndNothingIsBackedUp()
    {
        var calls = new List<string>();
        var service = new HostBackupService(new(), (args, env, _) =>
        {
            calls.Add(args[0]);
            return Task.FromResult(args[0] == "pause" ? (1, "", "cannot pause") : Reply(args));
        }, _ => long.MaxValue, p => p);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Errors.Single(), Does.Contain("pause").And.Contain("cannot pause"));
        Assert.That(result.Apps, Is.EqualTo(0));
        Assert.That(calls, Does.Not.Contain("run"));
    }

    [Test]
    public async Task AFailedCleanupOfOldBackupsIsAnErrorForThatApp()
    {
        var service = new HostBackupService(new(), (args, env, _) =>
            Task.FromResult(args[0] == "run" && args.Contains("forget") ? (1, "", "prune failed") : Reply(args)), _ => long.MaxValue, p => p);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Errors.Single(), Does.Contain("Cleaning up").And.Contain("prune failed"));
    }

    [Test]
    public async Task AnAppThatCannotResumeIsAnError()
    {
        var service = new HostBackupService(new(), (args, env, _) =>
            Task.FromResult(args[0] == "unpause" ? (1, "", "stuck") : Reply(args)), _ => long.MaxValue, p => p);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Errors.Single(), Does.Contain("resume").And.Contain("stuck"));
    }

    [Test]
    public async Task RestoreTakesASafetyBackupOfTheAppThenRestoresWhileItIsStoppedAndKeysStayOutOfArguments()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) =>
        {
            calls.Add(args);
            if (args[0] == "run" && args.Contains("snapshots")) return Task.FromResult((0, "[{\"short_id\":\"abc12345\"}]", ""));
            if (args[0] == "run" && args.Contains("backup")) return Task.FromResult((0, "{\"message_type\":\"summary\",\"snapshot_id\":\"safe9999\"}\n", ""));
            return Task.FromResult(Reply(args));
        }, _ => long.MaxValue, p => p);
        var storage = new BackupStorageAccess("https://e.example", "bkt", "auto", "AKEYKEY", "SECRETSECRET");
        var source = Guid.NewGuid();
        var result = await service.RestoreAsync(new(Guid.NewGuid(), App, "pw", storage, source, "oldpw"), default);
        Assert.That(result.SafetySnapshot, Is.EqualTo("safe9999"));
        Assert.That(result.Restored, Is.EqualTo("abc12345"));
        var order = calls.Select(c => c[0] == "run" ? c.Contains("restore") ? "restore" : c.Contains("backup") ? "safety" : c.Contains("copy") ? "copy" : "other" : c[0]).ToList();
        Assert.That(order.IndexOf("copy"), Is.LessThan(order.IndexOf("stop")));
        Assert.That(order.IndexOf("stop"), Is.LessThan(order.IndexOf("safety")));
        Assert.That(order.IndexOf("safety"), Is.LessThan(order.IndexOf("restore")));
        Assert.That(order.IndexOf("restore"), Is.LessThan(order.IndexOf("start")));
        var restore = calls.Single(c => c[0] == "run" && c.Contains("restore"));
        Assert.That(restore, Does.Contain("none"));
        Assert.That(restore.Any(a => a.EndsWith(":/source/data")), Is.True);
        Assert.That(calls.Any(c => c.Any(a => a.Contains("SECRETSECRET") || a.Contains("AKEYKEY") || a.Contains("oldpw"))), Is.False);
        Assert.That(calls.Single(c => c[0] == "run" && c.Contains("copy")).Any(a => a == $"s3:https://e.example/bkt/runner-{source:N}"), Is.True);
    }

    [Test]
    public async Task RestoreStartsTheAppAgainAndKeepsTheSafetyBackupWhenTheRestoreFails()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) =>
        {
            calls.Add(args);
            if (args[0] == "run" && args.Contains("snapshots")) return Task.FromResult((0, "[{\"short_id\":\"abc12345\"}]", ""));
            if (args[0] == "run" && args.Contains("restore")) return Task.FromResult((1, "", "boom"));
            return Task.FromResult(Reply(args));
        }, _ => long.MaxValue, p => p);
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(new(Guid.NewGuid(), App, "pw", null, Guid.NewGuid(), "pw"), default));
        Assert.That(error!.Message, Does.Contain("safety backup"));
        Assert.That(calls.Any(c => c[0] == "start"), Is.True);
        Assert.That(calls.Any(c => c[0] == "run" && c.Contains("copy")), Is.False);
    }

    [Test]
    public void RestoreRefusesAnAppThisMachineDoesNotHold()
        => Assert.ThrowsAsync<InvalidOperationException>(() => new HostBackupService(new(), (args, env, _) => Task.FromResult(Reply(args)), _ => long.MaxValue, p => p)
            .RestoreAsync(new(Guid.NewGuid(), Guid.NewGuid(), "pw", null, Guid.NewGuid(), "pw"), default));

    private (HostBackupService Service, List<IReadOnlyList<string>> Calls) DrillService(int checkExit, int restoreExit, bool writeFile, bool emptyFolders = false, ILogger<HostBackupService>? log = null)
    {
        Directory.CreateDirectory(Path.Combine(root, "backups", "restic"));
        var calls = new List<IReadOnlyList<string>>();
        var snapshots = $"[{{\"time\":\"2026-01-02T00:00:00Z\",\"tags\":[\"app-{App:D}\"]}},{{\"time\":\"2026-01-01T00:00:00Z\",\"tags\":[\"app-{Guid.NewGuid():D}\"]}}]";
        var service = new HostBackupService(new(), (args, env, _) =>
        {
            calls.Add(args);
            if (args[0] != "run") return Task.FromResult((0, "", ""));
            if (args.Contains("check")) return Task.FromResult((checkExit, "", "damaged"));
            if (args.Contains("find"))
            {
                if (!emptyFolders) return Task.FromResult((1, "", "not removable"));
                var folder = args.Single(a => a.EndsWith(":/drill"))[..^":/drill".Length];
                foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
                return Task.FromResult((0, "", ""));
            }
            if (args.Contains("snapshots")) return Task.FromResult((0, snapshots, ""));
            if (args.Contains("restore"))
            {
                return Task.FromResult((restoreExit, writeFile ? "1\n" : "0\n", "restore broke"));
            }
            return Task.FromResult((0, "", ""));
        }, _ => long.MaxValue, p => p, log);
        return (service, calls);
    }

    [Test]
    public async Task DrillChecksTheRepositoryAndRestoresTheNewestAppInsideTheContainerOnly()
    {
        var (service, calls) = DrillService(0, 0, true);
        var result = await service.DrillAsync(new(Guid.NewGuid(), "pw"), default);
        Assert.That(result.AppsInRepository, Is.EqualTo(2));
        Assert.That(result.AppRestored, Is.EqualTo(App));
        Assert.That(result.FilesRestored, Is.EqualTo(1));
        Assert.That(calls.Any(c => c.Contains("--delete")), Is.False);
        Assert.That(calls.Single(c => c.Contains("restore")).Count(a => a.Contains("/drill")), Is.EqualTo(2), "the target and the count, but no mount");
    }

    [Test]
    public async Task DrillSkipsAnAppWhoseSnapshotIsEmptyAndRestoresTheNextOne()
    {
        Directory.CreateDirectory(Path.Combine(root, "backups", "restic"));
        var withFiles = Guid.NewGuid();
        var snapshots = $"[{{\"time\":\"2026-01-02T00:00:00Z\",\"tags\":[\"app-{App:D}\"]}},{{\"time\":\"2026-01-01T00:00:00Z\",\"tags\":[\"app-{withFiles:D}\"]}}]";
        var service = new HostBackupService(new(), (args, env, _) =>
        {
            if (args[0] != "run") return Task.FromResult((0, "", ""));
            if (args.Contains("snapshots")) return Task.FromResult((0, snapshots, ""));
            if (args.Contains("restore")) return Task.FromResult((0, args.Contains("app-" + withFiles.ToString("D")) ? "1\n" : "0\n", ""));
            return Task.FromResult((0, "", ""));
        }, _ => long.MaxValue, p => p);
        var result = await service.DrillAsync(new(Guid.NewGuid(), "pw"), default);
        Assert.That(result.AppRestored, Is.EqualTo(withFiles));
    }

    [Test]
    public void DrillFailsWhenTheRepositoryCheckFails()
    {
        var (service, _) = DrillService(1, 0, true);
        Assert.That(async () => await service.DrillAsync(new(Guid.NewGuid(), "pw"), default), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("check failed"));
    }

    [Test]
    public void DrillFailsWhenTheRestoreFailsOrProducesNothing()
    {
        var (broken, _) = DrillService(0, 1, false);
        Assert.That(async () => await broken.DrillAsync(new(Guid.NewGuid(), "pw"), default), Throws.TypeOf<InvalidOperationException>());
        var (empty, _) = DrillService(0, 0, false);
        Assert.That(async () => await empty.DrillAsync(new(Guid.NewGuid(), "pw"), default), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("no files"));
    }

    private string LeaveDrill(string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "backups", name)).FullName;
        File.WriteAllText(Path.Combine(folder, "f.txt"), "x");
        return folder;
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ABackupAndADrillRemoveWhatEarlierDrillsLeft(bool drill)
    {
        var (service, _) = DrillService(0, 0, true, emptyFolders: true);
        var old = LeaveDrill("drill-" + Guid.NewGuid().ToString("N"));
        var other = LeaveDrill("drill-notes");
        if (drill) await service.DrillAsync(new(Guid.NewGuid(), "pw"), default);
        else await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(Directory.Exists(old), Is.False);
        Assert.That(File.Exists(Path.Combine(other, "f.txt")), Is.True, "not a folder of ours");
    }

    [Test]
    public async Task AnOldDrillFolderThatStaysIsLoggedAndTheDrillGoesOn()
    {
        var log = new ListLogger();
        var (service, _) = DrillService(0, 0, true, log: log);
        var old = LeaveDrill("drill-" + Guid.NewGuid().ToString("N"));
        var result = await service.DrillAsync(new(Guid.NewGuid(), "pw"), default);
        Assert.That(result.FilesRestored, Is.EqualTo(1));
        Assert.That(log.Lines.Single(), Does.Contain(old).And.Contain("not removable"));
    }

    private sealed class ListLogger : ILogger<HostBackupService>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { if (logLevel >= LogLevel.Warning) Lines.Add(formatter(state, exception)); }
    }
}
