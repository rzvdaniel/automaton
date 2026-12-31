using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
[NonParallelizable]
public sealed class HostBackupVolumeUsersTests
{
    private const string Volume = "automaton-volume-db";
    private static readonly Guid App = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Stopped = Guid.NewGuid();
    private readonly Dictionary<string, (Guid App, string State)> users = [];
    private HostBackupInterruptedTests.FakeDocker docker = new();
    private string? refusesStartOf;
    private Action? afterListing;
    private string root = "";

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "hbu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data", App.ToString()));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        docker = new();
        (refusesStartOf, afterListing) = (null, null);
        users.Clear();
        users["u1"] = (User, "running");
        users["u2"] = (Stopped, "exited");
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", null);
        Directory.Delete(root, true);
    }

    [Test]
    public async Task AppsThatUseTheDataStayStoppedDuringTheWholeRestoreAndOnlyThoseThatRanStartAgain([Values("backup", "restore")] string step)
    {
        docker.HangAt = step;
        var service = Service();
        var restore = service.RestoreAsync(Restore, default);
        Assert.That(restore.IsCompleted, Is.False);

        Assert.That(States, Is.EqualTo("exited exited"));
        foreach (var app in new[] { User, Stopped })
        {
            Assert.That(Assert.Throws<InvalidOperationException>(() => service.DataGate.BeginStart(app))!.Message, Does.Contain(App.ToString("D")));
            Assert.That(service.StartHold(app), Is.EqualTo(AppDataGate.UserText(App)));
        }
        Assert.That(service.DataGate.TryBeginStart(Guid.NewGuid(), [App], out var reason), Is.Null, "An app that was given access just now.");
        Assert.That(reason, Is.EqualTo(AppDataGate.UserText(App)));
        service.DataGate.TryBeginStart(Guid.NewGuid(), [User], out _)!.Dispose();

        docker.Continue.SetResult();
        await restore;
        Assert.That(States, Is.EqualTo("running exited"));
        Assert.That(docker.App, Is.EqualTo("running"));
        service.DataGate.BeginStart(User).Dispose();
    }

    [TestCase("backup", "0", "running")]
    [TestCase("restore", "0", "running")]
    [TestCase("restore", "137", "exited")]
    public async Task AfterAKilledRunnerTheyStartWhenTheRestoreEndedAlsoWhenItWasCutOff(string step, string exit, string app)
    {
        docker.HangAt = step;
        _ = Service().RestoreAsync(Restore, default);
        docker.HangAt = null;
        var next = Service();
        if (step == "restore") Assert.Throws<InvalidOperationException>(() => next.DataGate.BeginStart(User));
        var recovery = await next.RecoverAsync(default, default);
        Assert.That(States, Is.EqualTo(step == "restore" ? "exited exited" : "running exited"));

        docker.WriterExit.SetResult(exit);
        await recovery;
        Assert.That(States, Is.EqualTo("running exited"));
        Assert.That(docker.App, Is.EqualTo(app));
        next.DataGate.BeginStart(User).Dispose();
        Assert.That(next.StartHold(User), Is.Null);
        Assert.That(next.StartHold(App), app == "running" ? Is.Null : Does.Contain("cut off"));
    }

    [Test]
    public void ACutOffSeenByTheRunnerItselfStartsThemButNotTheRestoredApp()
    {
        docker.RestoreExit = 137;
        var service = Service();
        Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(Restore, default));
        Assert.That((docker.App, States), Is.EqualTo(("exited", "running exited")));
        Assert.That(service.StartHold(App), Does.Contain("cut off"));
    }

    [Test]
    public async Task ARestoreDoesNotBeginWhileAnAppThatUsesTheDataStarts([Values] bool newAccess)
    {
        var service = Service();
        using (newAccess ? service.DataGate.TryBeginStart(Guid.NewGuid(), [App], out _) : service.DataGate.BeginStart(User))
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(Restore, default))!.Message, Is.EqualTo(AppDataGate.UserStartingText));
        Assert.That((docker.App, States), Is.EqualTo(("running", "running exited")));
        await service.RestoreAsync(Restore, default);
    }

    [Test]
    public async Task AnAppThatStartedJustBeforeItWasHeldIsStoppedToo()
    {
        afterListing = () => users["u2"] = (Stopped, "running");
        docker.HangAt = "restore";
        var restore = Service().RestoreAsync(Restore, default);
        Assert.That(States, Is.EqualTo("exited exited"));
        docker.Continue.SetResult();
        await restore;
        Assert.That(States, Is.EqualTo("running running"));
    }

    [TestCase(0)]
    [TestCase(137)]
    public async Task OneThatCouldNotStartIsTriedAgainWithoutStartingTheRestoredAppAgain(int exit)
    {
        docker.RestoreExit = exit;
        users["u3"] = (Guid.NewGuid(), "running");
        refusesStartOf = "u1";
        var service = Service();
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(Restore, default))!.Message;
        Assert.That(error, Does.Contain(exit == 0 ? "uses this app's data" : "cut off"));
        if (exit != 0) service.AppServes(App);
        docker.App = "exited";
        Assert.That(States, Is.EqualTo("exited exited running"));
        users["u3"] = (users["u3"].App, "exited");
        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(Restore, default))!.Message, Does.Contain("Deploy or delete that app"));
        Assert.That(States, Is.EqualTo("exited exited exited"));
        refusesStartOf = null;
        await service.RetryOpenAsync(default);

        Assert.That(States, Is.EqualTo("running exited exited"), "u3 did start, and its owner stopped it meanwhile.");
        Assert.That(docker.App, Is.EqualTo("exited"), "Its owner stopped it meanwhile.");
        Assert.That(Directory.GetFiles(Path.Combine(root, "backups", "open")), Is.Empty);
    }

    [Test]
    public async Task OneThatWasDeletedMeanwhileDoesNotFailTheRestore()
    {
        docker.HangAt = "restore";
        var service = Service();
        var heldAtTheEnd = new List<string?>();
        service.HoldEnded += () => heldAtTheEnd.Add(service.StartHold(User));
        var restore = service.RestoreAsync(Restore, default);
        users.Remove("u1");
        docker.Continue.SetResult();
        await restore;
        Assert.That(docker.App, Is.EqualTo("running"));
        Assert.That(heldAtTheEnd[^1], Is.Null, "It is started again from its deployed files now.");
    }

    private string States => string.Join(' ', users.Values.Select(user => user.State));

    private static HostRestoreRequest Restore => new(Guid.NewGuid(), App, "pw", null, Guid.NewGuid(), "pw");

    private HostBackupService Service() => new(new(), RunAsync, _ => long.MaxValue, path => path);

    private Task<(int, string, string)> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, CancellationToken token)
    {
        if (args[0] == "volume") return Task.FromResult((0, $"{Volume}|{App:D}\n", ""));
        if (args[0] == "ps" && args.Contains("volume=" + Volume)) return Task.FromResult((0, List(), ""));
        if (args[0] is not ("start" or "stop") || !args[1].StartsWith('u')) return docker.RunAsync(args, env, token);
        if (!users.TryGetValue(args[1], out var user)) return Task.FromResult((1, "", "Error response from daemon: No such container: " + args[1]));
        if (args[0] == "start" && args[1] == refusesStartOf) return Task.FromResult((1, "", "port is already allocated"));
        users[args[1]] = (user.App, args[0] == "start" ? "running" : "exited");
        return Task.FromResult((0, "", ""));
    }

    private string List()
    {
        var listed = $"c1|{App:D}|{docker.App}\n" + string.Concat(users.Select(user => $"{user.Key}|{user.Value.App:D}|{user.Value.State}\n"));
        afterListing?.Invoke();
        afterListing = null;
        return listed;
    }
}
