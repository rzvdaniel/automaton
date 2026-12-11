using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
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
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => long.MaxValue);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Apps, Is.EqualTo(1));
        Assert.That(result.BytesAdded, Is.EqualTo(42));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(calls.Count(c => c[0] == "run" && c.Contains("backup")), Is.EqualTo(1));
        var order = calls.Select(c => c[0]).ToList();
        Assert.That(order.IndexOf("pause"), Is.LessThan(order.IndexOf("unpause")));
    }

    [Test]
    public async Task StorageAddsABackupToTheBucketAndKeysStayOutOfArguments()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => long.MaxValue);
        var storage = new BackupStorageAccess("https://e.example", "bkt", "auto", "AKEYKEY", "SECRETSECRET");
        await service.RunAsync(new(Guid.NewGuid(), "pw", storage, 7), default);
        Assert.That(calls.Count(c => c[0] == "run" && c.Contains("backup")), Is.EqualTo(2));
        Assert.That(calls.Any(c => c.Any(a => a.StartsWith("s3:https://e.example/bkt/runner-"))), Is.True);
        Assert.That(calls.Any(c => c.Any(a => a.Contains("SECRETSECRET") || a.Contains("AKEYKEY"))), Is.False);
    }

    [Test]
    public async Task ANearlyFullDiskSkipsTheAppWithAWarning()
    {
        var calls = new List<IReadOnlyList<string>>();
        var service = new HostBackupService(new(), (args, env, _) => { calls.Add(args); return Task.FromResult(Reply(args)); }, _ => 0);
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
        }, _ => long.MaxValue);
        var result = await service.RunAsync(new(Guid.NewGuid(), "pw", null, 7), default);
        Assert.That(result.Errors.Single(), Does.Contain("boom"));
        Assert.That(calls, Does.Contain("unpause"));
    }
}
