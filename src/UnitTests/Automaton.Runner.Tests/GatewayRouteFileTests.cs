using System.CommandLine;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class GatewayRouteFileTests
{
    private static readonly Guid App = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();
    private DirectoryInfo folder = null!;
    private string file = null!;

    [SetUp]
    public void SetUp()
    {
        folder = Directory.CreateTempSubdirectory("gateway-routes-");
        file = Path.Combine(folder.FullName, "routes", "routes.json");
        RunnerLogRoute.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        folder.Delete(recursive: true);
        RunnerLogRoute.Clear();
        Environment.SetEnvironmentVariable(GatewayRouteFile.PathEnvironmentVariable, null);
    }

    private GatewayRouteWriter Writer(RunnerRuntimeRegistry registry, bool pending = false) => new(file, registry, (_, _) => pending, NullLogger.Instance);

    private GatewayRouteLoader Loader(RunnerRuntimeRegistry registry) => new(file, registry, NullLogger<GatewayRouteLoader>.Instance);

    private static string? Address(RunnerRuntimeRegistry registry, Guid app) => registry.TryGet(app, Target, out var route) ? $"{route.Host}:{route.Port}" : null;

    [Test]
    public void AChangedFileGivesTheNewRouteAndTheNewVersion()
    {
        var (runner, gateway) = (new RunnerRuntimeRegistry(), new RunnerRuntimeRegistry());
        var (writer, loader) = (Writer(runner), Loader(gateway));
        loader.Load();
        Assert.That(loader.Version, Is.Zero, "no file yet");

        runner.Register(App, Target, 8080, "app-v1");
        var first = writer.Sync();
        loader.Load();
        Assert.That((Address(gateway, App), loader.Version), Is.EqualTo(("app-v1:8080", first)));
        Assert.That(writer.Sync(), Is.EqualTo(first), "nothing changed");

        runner.Register(App, Target, 8080, "app-v2");
        var second = writer.Sync();
        loader.Load();
        Assert.That(second, Is.GreaterThan(first));
        Assert.That((Address(gateway, App), loader.Version), Is.EqualTo(("app-v2:8080", second)));

        runner.Remove(App, Target);
        writer.Sync();
        loader.Load();
        Assert.That(Address(gateway, App), Is.Null);
    }

    [TestCase("")]
    [TestCase("{\"version\":9999999999999,\"rou")]
    [TestCase("null")]
    [TestCase("{\"version\":9999999999999}")]
    [TestCase("{\"routes\":[]}")]
    [TestCase("{\"version\":9999999999999,\"routes\":[null]}")]
    [TestCase("{\"version\":9999999999999,\"routes\":[{\"appId\":\"APP\",\"targetId\":\"APP\",\"host\":\"a b\",\"port\":80}]}")]
    [TestCase("{\"version\":9999999999999,\"routes\":[{\"appId\":\"APP\",\"targetId\":\"APP\",\"host\":\"app\",\"port\":0}]}")]
    [TestCase("{\"version\":9999999999999,\"routes\":[{\"appId\":\"APP\",\"targetId\":\"APP\",\"host\":\"app\"}]}")]
    [TestCase("{\"version\":9999999999999,\"routes\":[{\"appId\":\"APP\",\"targetId\":\"APP\",\"host\":\"a\",\"port\":80},{\"appId\":\"APP\",\"targetId\":\"APP\",\"host\":\"b\",\"port\":80}]}")]
    [TestCase("{\"version\":1,\"routes\":[]}")]
    [TestCase(null)]
    public void ABrokenMissingOrOlderFileLeavesTheRoutesAsTheyAre(string? text)
    {
        var (runner, gateway) = (new RunnerRuntimeRegistry(), new RunnerRuntimeRegistry());
        var (writer, loader) = (Writer(runner), Loader(gateway));
        runner.Register(App, Target, 8080, "app");
        var version = writer.Sync();
        loader.Load();

        if (text is null) File.Delete(file);
        else File.WriteAllText(file, text.Replace("APP", Guid.NewGuid().ToString()));
        loader.Load();
        Assert.That((Address(gateway, App), loader.Version), Is.EqualTo(("app:8080", version)));

        runner.Register(App, Target, 8081, "app");
        writer.Sync();
        loader.Load();
        Assert.That(Address(gateway, App), Is.EqualTo("app:8081"), "the next good file is used");
    }

    [Test]
    public void AStartingRunnerKeepsTheRoutesOfAppsItHasNotFoundAgainYet()
    {
        var (pending, gone, found) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var before = new RunnerRuntimeRegistry();
        foreach (var app in new[] { pending, gone, found }) before.Register(app, Target, 8080, "before");
        var version = Writer(before).Sync();

        var after = new RunnerRuntimeRegistry();
        after.Register(found, Target, 8080, "after");
        var stillPending = true;
        var writer = new GatewayRouteWriter(file, after, (app, _) => app == pending && stillPending, NullLogger.Instance);
        Assert.That(writer.Sync(), Is.GreaterThan(version));
        var gateway = new RunnerRuntimeRegistry();
        var loader = Loader(gateway);
        loader.Load();
        Assert.That(new[] { pending, gone, found }.Select(app => Address(gateway, app)), Is.EqualTo(new[] { "before:8080", null, "after:8080" }));

        stillPending = false;
        writer.Sync();
        loader.Load();
        Assert.That(Address(gateway, pending), Is.Null, "the container is gone for good");
    }

    [Test]
    public void AStartingRunnerKeepsTheLogRouteUntilTheServerHasDecided()
    {
        var registry = new RunnerRuntimeRegistry();
        registry.Register(App, Target, 8080, "logs-app");
        RunnerLogRoute.Choose(App, Target);
        Writer(registry).Sync();

        RunnerLogRoute.ForgetDecision();
        var writer = Writer(registry);
        writer.Sync();
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Logs, Is.EqualTo(new GatewayLogRoute(App, Target)));
        RunnerLogRoute.Clear();
        writer.Sync();
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Logs, Is.Null);
    }

    [Test]
    public void AnAppFoundWhileTheFileIsWrittenKeepsItsRoute()
    {
        var before = new RunnerRuntimeRegistry();
        before.Register(App, Target, 8080, "before");
        Writer(before).Sync();

        var after = new RunnerRuntimeRegistry();
        var writer = new GatewayRouteWriter(file, after, (_, _) =>
        {
            after.Register(App, Target, 8080, "after");
            return false;
        }, NullLogger.Instance);
        writer.Sync();
        Assert.That(GatewayRouteFile.Parse(File.ReadAllText(file)).Routes.Single().Host, Is.EqualTo("after"));
    }

    [TestCase("automaton-self-hosted-0123456789ab", false)]
    [TestCase("172.30.0.1", true)]
    public void TheFallbackMustBeAnAddressBecauseAnAppCanTakeOverAName(string host, bool accepted)
    {
        var json = $$$"""{"version":1,"routes":[],"fallback":{"host":"{{{host}}}","port":8080}}""";
        if (accepted) Assert.That(GatewayRouteFile.Parse(json).Fallback?.Host, Is.EqualTo(host));
        else Assert.Throws<System.Text.Json.JsonException>(() => GatewayRouteFile.Parse(json));
    }

    [Test]
    public void OnlyAppsWithANetworkOfTheirOwnAreInTheFileAndTheFallbackNamesTheRunner()
    {
        var registry = new RunnerRuntimeRegistry();
        registry.Register(App, Target, 8080, "own-network");
        registry.Register(Guid.NewGuid(), Target, 31_000);
        Writer(registry).Sync(new GatewayFallback("172.30.0.1", 22158));
        var gateway = new RunnerRuntimeRegistry();
        var loader = Loader(gateway);
        loader.Load();
        Assert.That(gateway.Snapshot().Single().AppId, Is.EqualTo(App));
        Assert.That(loader.Fallback, Is.EqualTo(new GatewayFallback("172.30.0.1", 22158)));
    }

    [Test]
    public async Task TheCommandNeedsASecretAndARouteFile()
    {
        var before = Environment.GetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, "a-secret");
            Assert.That(GatewayCommand.Problem(), Does.Contain(GatewayRouteFile.PathEnvironmentVariable));
            Environment.SetEnvironmentVariable(GatewayRouteFile.PathEnvironmentVariable, file);
            Assert.That(GatewayCommand.Problem(), Is.Null);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
            Assert.That(GatewayCommand.Problem(), Does.Contain(RunnerGatewayAccess.SecretEnvironmentVariable));
            Assert.That(await GatewayCommand.Create().InvokeAsync(""), Is.EqualTo(1));
        }
        finally { Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, before); }
    }
}
