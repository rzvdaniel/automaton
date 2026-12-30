using System.Diagnostics;
using Automaton.Api.Config;
using Automaton.Api.Constants;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.Extensions.Configuration;
using static Automaton.Api.Tests.BackendRouteConfigTestFixture;

namespace Automaton.Api.Tests;

[TestFixture]
public class RunnerGatewayDirectRouteTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";

    [TestCase("http://172.18.0.1:23456", true)]
    [TestCase("http://10.0.0.5:20001", true)]
    [TestCase("http://192.168.1.2:30000", true)]
    [TestCase("http://127.0.0.1:23456", false)]
    [TestCase("http://8.8.8.8:23456", false)]
    [TestCase("http://172.32.0.1:23456", false)]
    [TestCase("http://runner.local:23456", false)]
    [TestCase("https://172.18.0.1:23456", false)]
    [TestCase("http://172.18.0.1:23456/x", false)]
    [TestCase("http://172.18.0.1", false)]
    [TestCase("http://172.18.0.1:80", false)]
    [TestCase("http://u:p@172.18.0.1:23456", false)]
    public void OnlyAPrivateIpAddressWithAPortIsAccepted(string url, bool accepted)
        => Assert.That(RunnerGatewayRegistry.TryParse(url, Secret, out _), Is.EqualTo(accepted));

    [TestCase(null)]
    [TestCase("short")]
    [TestCase("has space in the secret 0123456789")]
    public void ASecretThatIsMissingOrWeirdIsRefused(string? secret)
        => Assert.That(RunnerGatewayRegistry.TryParse("http://172.18.0.1:23456", secret, out _), Is.False);

    [Test]
    public async Task OnlyAReachableGatewayIsRemembered_AndChangesAreReported()
    {
        var reachable = false;
        var registry = new RunnerGatewayRegistry((_, _) => Task.FromResult(reachable ? GatewayAnswer.Apps : GatewayAnswer.None));
        var runner = Guid.NewGuid();

        Assert.That(await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default), Is.False);
        Assert.That(registry.Find(runner), Is.Null);

        reachable = true;
        Assert.That(await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default), Is.True);
        Assert.That(await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default), Is.False);
        Assert.That(registry.Find(runner)!.Url.Port, Is.EqualTo(23456));

        reachable = false;
        Assert.That(await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default), Is.True);
        Assert.That(registry.Find(runner), Is.Null);
    }

    [Test]
    public async Task ARunnerWithAGatewayGetsDirectRoutes_OthersAndPausedAppsKeepTheTunnel()
    {
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var directRunner = Guid.NewGuid();
        var otherRunner = Guid.NewGuid();
        AddMachineRunner(db, directRunner);
        AddMachineRunner(db, otherRunner);
        var directApp = AddRoutedApp(db, directRunner, paused: false);
        var pausedApp = AddRoutedApp(db, directRunner, paused: true);
        var tunnelApp = AddRoutedApp(db, otherRunner, paused: false);
        await db.SaveChangesAsync();

        var registry = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        await registry.ReportAsync(directRunner, "http://172.18.0.1:23456", Secret, default);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            [new("Cors:AllowedOrigins:0", "https://studio.example.com"), new("Cors:AllowedOrigins:1", "bad\"\n origin")]).Build();
        await CreateService(db, root, gateways: registry, configuration: configuration).RefreshAsync();
        var content = await File.ReadAllTextAsync(Path.Combine(root, "managed-runtime-routes.yml"));

        var directTarget = db.AppDeploymentTargets.Single(t => t.WebAppId == directApp);
        var gateway = $"gateway-{directRunner:N}";
        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Contain("  services:"));
            Assert.That(content, Does.Contain($"    {gateway}:"));
            Assert.That(content, Does.Contain("- url: \"http://172.18.0.1:23456\""));
            Assert.That(content, Does.Contain($"{RunnerGatewayRegistry.SecretHeader}: \"{Secret}\""));
            Assert.That(content, Does.Contain("X-Automaton-Frame-Ancestors: \"'self' https://studio.example.com\""));
            Assert.That(content, Does.Contain($"replacement: \"/apps/{directApp}/targets/{directTarget.Id}/$1\""));
            Assert.That(content, Does.Not.Contain($"/runtime-tunnel/apps/{directApp}/"));
            Assert.That(content, Does.Contain($"/runtime-tunnel/apps/{pausedApp}/"));
            Assert.That(content, Does.Contain($"/runtime-tunnel/apps/{tunnelApp}/"));
            // Private apps keep their sign-in check on the direct route.
            Assert.That(content, Does.Contain($"private-{directApp:N}-auth:"));
            Assert.That(content, Does.Contain($"\"private-{directApp:N}-rewrite\", \"{gateway}-secret\"]"));
        });
    }

    [Test]
    public async Task AfterARestartARouteKeepsAGatewayThatStillAnswers_UntilTheRunnerReports()
    {
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var runner = Guid.NewGuid();
        AddMachineRunner(db, runner);
        var app = AddRoutedApp(db, runner, paused: false);
        await db.SaveChangesAsync();

        var before = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        await before.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default);
        await CreateService(db, root, gateways: before).RefreshAsync();

        var after = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        await CreateService(db, root, gateways: after).RefreshAsync();
        var content = await File.ReadAllTextAsync(Path.Combine(root, "managed-runtime-routes.yml"));
        Assert.Multiple(() =>
        {
            Assert.That(after.Find(runner)!.Url.Port, Is.EqualTo(23456));
            Assert.That(content, Does.Contain("- url: \"http://172.18.0.1:23456\""));
            Assert.That(content, Does.Not.Contain($"/runtime-tunnel/apps/{app}/"));
        });
    }

    [Test]
    public async Task TwoApisUseTheNewestReportOfARunner()
    {
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var runner = Guid.NewGuid();
        AddMachineRunner(db, runner);
        AddRoutedApp(db, runner, paused: false);
        await db.SaveChangesAsync();
        var first = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        var second = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        Task<string> RoutesAfter(RunnerGatewayRegistry api) => CreateService(db, root, gateways: api).RefreshAsync()
            .ContinueWith(_ => File.ReadAllText(Path.Combine(root, "managed-runtime-routes.yml")));

        await first.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default);
        await RoutesAfter(first);
        await RoutesAfter(second);
        await second.ReportAsync(runner, "http://172.18.0.1:34567", Secret, default);
        await RoutesAfter(second);
        Assert.That(await RoutesAfter(first), Does.Contain(":34567").And.Not.Contain(":23456"));

        var file = Path.Combine(root, ".runner-gateways");
        await File.WriteAllTextAsync(file, System.Text.RegularExpressions.Regex.Replace(await File.ReadAllTextAsync(file), "\"ReportedAt\":\"\\d+", "\"ReportedAt\":\"2999"));
        await RoutesAfter(first);
        await first.ReportAsync(runner, null, null, default);
        await RoutesAfter(first);
        Assert.That(await RoutesAfter(second), Does.Not.Contain(":34567").And.Contain("/runtime-tunnel/"));
    }

    [Test]
    public async Task AfterARestartAGatewayThatNoLongerAnswersOrWhoseRunnerWasRemovedIsNotUsed()
    {
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var silent = Guid.NewGuid();
        var removed = Guid.NewGuid();
        AddMachineRunner(db, silent);
        AddRoutedApp(db, silent, paused: false);
        await db.SaveChangesAsync();

        var before = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        await before.ReportAsync(silent, "http://172.18.0.1:23456", Secret, default);
        await before.ReportAsync(removed, "http://172.18.0.2:23457", Secret, default);
        await CreateService(db, root, gateways: before).RefreshAsync();

        var after = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.None));
        await CreateService(db, root, gateways: after).RefreshAsync();
        Assert.That(after.Find(silent), Is.Null);

        var answering = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        await CreateService(db, root, gateways: answering).RefreshAsync();
        Assert.Multiple(() =>
        {
            Assert.That(answering.Find(removed), Is.Null);
            Assert.That(File.ReadAllText(Path.Combine(root, ".runner-gateways")), Does.Not.Contain("172.18.0.2"));
        });
    }

    [Test]
    public async Task TheSavedGatewaySecretIsReadableByTheApiUserOnly()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Unix file modes only.");
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var registry = new RunnerGatewayRegistry((_, _) => Task.FromResult(GatewayAnswer.Apps));
        await registry.ReportAsync(Guid.NewGuid(), "http://172.18.0.1:23456", Secret, default);
        await CreateService(db, root, gateways: registry).RefreshAsync();

        Assert.That(File.GetUnixFileMode(Path.Combine(root, ".runner-gateways")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
    }

    [Test]
    public async Task WithoutAnyGatewayTheRoutesAreUnchanged()
    {
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var runner = Guid.NewGuid();
        AddMachineRunner(db, runner);
        var app = AddRoutedApp(db, runner, paused: false);
        await db.SaveChangesAsync();

        await CreateService(db, root).RefreshAsync();
        var content = await File.ReadAllTextAsync(Path.Combine(root, "managed-runtime-routes.yml"));
        Assert.That(content, Does.Not.Contain("  services:"));
        Assert.That(content, Does.Contain($"/runtime-tunnel/apps/{app}/"));
    }

    [Test]
    public async Task TheSharedGatewayShellIsValidAndPublishesOnlyOnThePrivateAddress()
    {
        var script = "docker() { echo ''; }\nruntime_host_address=172.18.0.1\n" + RunnerGatewayShell.Setup + "\nprintf '%s' \"$gateway_args\"\n";
        var output = await RunShAsync(script);
        Assert.That(output, Does.Match(@"^-p 172\.18\.0\.1:\d{5}:8080 -e AUTOMATON_GATEWAY_SECRET=[0-9a-f]{64} -e AUTOMATON_RUNTIME_GATEWAY_URL=http://172\.18\.0\.1:\d{5}$"));
        Assert.That(await RunShAsync("docker() { echo ''; }\n" + RunnerGatewayShell.Setup + "\nprintf '[%s]' \"$gateway_args\""), Is.EqualTo("[]"));

        var kept = await RunShAsync("docker() { echo ''; }\nruntime_host_address=10.1.1.1 gateway_port=23456 gateway_secret=abc123\n" + RunnerGatewayShell.Setup + "\nprintf '%s' \"$gateway_args\"");
        Assert.That(kept, Is.EqualTo("-p 10.1.1.1:23456:8080 -e AUTOMATON_GATEWAY_SECRET=abc123 -e AUTOMATON_RUNTIME_GATEWAY_URL=http://10.1.1.1:23456"));
    }

    [TestCase(GatewayAnswer.AppsAndSites, false)]
    [TestCase(GatewayAnswer.Apps, false)]
    [TestCase(GatewayAnswer.None, false)]
    [TestCase(GatewayAnswer.AppsAndSites, true)]
    public async Task AStaticSiteGoesToAGatewayThatServesSites_OtherwiseToTheApi(object answer, bool paused)
    {
        var root = CreateTempDirectory();
        await using var db = CreateDbContext();
        var runner = Guid.NewGuid();
        AddMachineRunner(db, runner);
        var (open, closed) = (AddSite(db, runner, "open-site", signIn: false, paused), AddSite(db, runner, "closed-site", signIn: true, paused));
        db.AppCustomDomains.Add(new AppCustomDomain { Id = Guid.NewGuid(), WebAppId = open, Host = "www.example.org", VerifiedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var registry = new RunnerGatewayRegistry((_, _) => Task.FromResult((GatewayAnswer)answer));
        await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default);
        var service = CreateService(db, root, gateways: registry);
        await service.RefreshAsync();
        var file = Path.Combine(root, "managed-runtime-routes.yml");
        var content = (await File.ReadAllTextAsync(file)).ReplaceLineEndings("\n");

        var direct = answer is GatewayAnswer.AppsAndSites && !paused;
        string Router(string host) => content.Split("\n  middlewares:\n")[0].Split("-runtime:\n").Single(part => part.Contains($"Host(`{host}`)", StringComparison.Ordinal));
        string Public(string slug) => Router(PublishedAppHostNames.BuildPublishedAppHost(slug, new PublishedAppsConfig().PublicBaseUrlHost));
        Assert.Multiple(() =>
        {
            foreach (var app in new[] { open, closed })
            {
                Assert.That(content, direct ? Does.Contain($"replacement: \"/sites/{app}/$1\"") : Does.Not.Contain("/sites/"));
                Assert.That(content, direct ? Does.Not.Contain($"/runtime-tunnel/apps/{app}/") : Does.Contain($"/runtime-tunnel/apps/{app}/"));
            }
            foreach (var router in new[] { Public("open-site"), Public("closed-site"), Router("www.example.org") })
                Assert.That(router, direct ? Does.Contain($"service: \"gateway-{runner:N}\"").And.Contain($"gateway-{runner:N}-secret") : Does.Not.Contain("gateway-"));
            Assert.That(Public("closed-site"), Does.Contain($"slug-{closed:N}-auth"));
            Assert.That(Public("open-site") + Router("www.example.org"), Does.Not.Contain("-auth"));
        });

        db.WebApps.Local.Single(app => app.Id == open).IsPublished = false;
        await db.SaveChangesAsync();
        await service.RefreshAsync();
        content = await File.ReadAllTextAsync(file);
        Assert.That(content, Does.Not.Contain("open-site").And.Not.Contain("www.example.org"), "unpublished");
        Assert.That(content, Does.Contain($"private-{open:N}-auth"), "its private address still asks for sign-in");
    }

    [Test]
    public async Task AGatewayThatStartsServingSitesChangesTheRoutes()
    {
        var answer = GatewayAnswer.Apps;
        var registry = new RunnerGatewayRegistry((_, _) => Task.FromResult(answer));
        var runner = Guid.NewGuid();
        Assert.That(await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default), Is.True);
        answer = GatewayAnswer.AppsAndSites;
        Assert.That(await registry.ReportAsync(runner, "http://172.18.0.1:23456", Secret, default), Is.True);
        Assert.That(registry.Find(runner)!.ServesSites, Is.True);
    }

    private static Guid AddSite(Automaton.Api.Data.ApplicationDbContext db, Guid runnerId, string slug, bool signIn, bool paused)
    {
        var appId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddApp(db, appId, target, ApplicationContractSerialization.Serialize(new ApplicationContract
        {
            Build = new ApplicationBuildSpec { Command = new ApplicationCommandSpec { Executable = "build" }, OutputDirectory = "dist" }
        }));
        var app = db.WebApps.Local.Single(item => item.Id == appId);
        (app.PublicUrl, app.IsPublished, app.RequiresAuthentication, app.IsPaused) = (slug, true, signIn, paused);
        (app.RuntimeVisibility, app.AccessStatus) = (Automaton.Api.Enums.AppRuntimeVisibilities.Public, Automaton.Api.Enums.AppAccessStatuses.Active);
        return appId;
    }

    private static Guid AddRoutedApp(Automaton.Api.Data.ApplicationDbContext db, Guid runnerId, bool paused)
    {
        var appId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddApp(db, appId, target, GenericRuntimeContractJson());
        var app = db.WebApps.Local.Single(a => a.Id == appId);
        app.RequiresAuthentication = true;
        app.IsPaused = paused;
        return appId;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "automaton-gw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<string> RunShAsync(string script)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-eu", "-c", script]) { RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.That(process.ExitCode, Is.EqualTo(0));
        return output;
    }
}
