using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

using Microsoft.AspNetCore.Http;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public sealed class MachineStaticSitePublisherTests
{
    private string? previousWorkspaceRoot;
    private string? previousRunnerId;
    private string workspaceRoot = string.Empty;

    [SetUp]
    public void SetUp()
    {
        previousWorkspaceRoot = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        previousRunnerId = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID");
        workspaceRoot = Path.Combine(Path.GetTempPath(), "automaton-static-sites", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", workspaceRoot);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_ID", Guid.NewGuid().ToString("D"));
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", previousWorkspaceRoot);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNNER_ID", previousRunnerId);
        if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
    }

    [Test]
    public async Task PublishAsync_ServesTheIndexFallbackOnlyForDeclaredSinglePageApps()
    {
        var app = Guid.NewGuid();
        var target = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(), new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)),
            (_, _) => Task.FromResult(true));
        var workspace = new RunnerWorkspaceService();
        var versions = workspace.GetPublishedStaticSiteVersionsRoot(app);
        var configPath = Path.Combine(workspace.GetPublishedStaticMetadataRoot(), "nginx", "default.conf");
        WriteOutput(app, target, "dist", "site");

        await publisher.PublishAsync(first, app, target, "dist", CancellationToken.None);
        var plain = await File.ReadAllTextAsync(configPath);
        await publisher.PublishAsync(first, app, target, "dist", CancellationToken.None, singlePageApp: true);
        var retriedAsSpa = await File.ReadAllTextAsync(configPath);
        WriteOutput(app, target, "dist", "site v2");
        await publisher.PublishAsync(second, app, target, "dist", CancellationToken.None, singlePageApp: true);
        var replacedAsSpa = await File.ReadAllTextAsync(configPath);
        var markersWhilePublished = Directory.GetFiles(versions, "*.spa").Select(Path.GetFileName).ToArray();
        await publisher.UnpublishAsync(app, target, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(plain, Does.Contain("=404;").And.Not.Contain($"/{first:D}/index.html;"));
            Assert.That(retriedAsSpa, Does.Contain($"/{first:D}/index.html;"));
            Assert.That(replacedAsSpa, Does.Contain($"/{second:D}/index.html;"));
            Assert.That(markersWhilePublished, Is.EquivalentTo(new[] { $"{first:D}.spa", $"{second:D}.spa" }));
            Assert.That(Directory.Exists(versions), Is.False);
        });
    }

    [Test]
    public async Task PublishAsync_WaitsUntilTheGatewayKnowsTheNewRelease()
    {
        var (app, target) = (Guid.NewGuid(), Guid.NewGuid());
        var seen = new List<Guid>();
        MachineStaticSitePublisher publisher = null!;
        var gateway = new RouteSwitch(() => seen.Add(publisher.ReadPublished()!.Releases[app]));
        publisher = new MachineStaticSitePublisher(new RunnerWorkspaceService(), new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("sites.net", 8080)), (_, _) => Task.FromResult(true), routeSwitch: () => gateway);
        WriteOutput(app, target, "dist", "site");
        var releases = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var release in releases) await publisher.PublishAsync(release, app, target, "dist", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(seen, Is.EqualTo(releases));
        Assert.That(publisher.ReadPublished()!.Server, Is.EqualTo(new MachineStaticServerEndpoint("sites.net", 8080)));
        await publisher.UnpublishAsync(app, target, CancellationToken.None);
        Assert.That(publisher.ReadPublished()!.Releases, Is.Empty);
        File.WriteAllText(Path.Combine(new RunnerWorkspaceService().GetPublishedStaticMetadataRoot(), "sites.json"), "{broken");
        Assert.That(publisher.ReadPublished(), Is.Null, "app routes do not depend on it");
    }

    [Test, NonParallelizable]
    public async Task TheRunnersOwnGatewayServesASiteAndStartsItsServerAgain()
    {
        const string secret = "gateway-secret-of-the-site-test";
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var before = new[] { RunnerGatewayAccess.SecretEnvironmentVariable, "AUTOMATON_RUNTIME_HTTP_PORT" }.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, secret);
        Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HTTP_PORT", port.ToString());
        var (app, target, release, starts) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0);
        var publisher = new MachineStaticSitePublisher(new RunnerWorkspaceService(), new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new(++starts == 1 ? "gone.net" : "sites.net", 8080)), (_, _) => Task.FromResult(true));
        var gateway = new RunnerRuntimeGatewayService(new RunnerRuntimeRegistry(), new HttpClient(new SiteServer()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RunnerRuntimeGatewayService>.Instance, sites: publisher);
        try
        {
            WriteOutput(app, target, "dist", "site");
            await publisher.PublishAsync(release, app, target, "dist", CancellationToken.None);
            await gateway.StartAsync(default);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using (var refused = await client.GetAsync($"/sites/{app:D}/x")) Assert.That((int)refused.StatusCode, Is.EqualTo(403), "the tunnel does not come this way");
            client.DefaultRequestHeaders.Add(RunnerGatewayAccess.SecretHeader, secret);
            Assert.That(await client.GetStringAsync($"/sites/{app:D}/x"), Is.EqualTo($"sites.net/{app:D}/{release:D}/x"));
            Assert.That(starts, Is.EqualTo(2));
            foreach (var _ in new[] { 1, 2 })
                using (var unknown = await client.GetAsync($"/sites/{Guid.NewGuid():D}/x")) Assert.That((int)unknown.StatusCode, Is.EqualTo(502));
            await client.GetStringAsync($"/sites/{app:D}/x");
            Assert.That(starts, Is.EqualTo(2), "an unknown site does not make the Runner look for the server again");
            using var check = await client.GetAsync("/gateway-check");
            Assert.That(check.Headers.Contains(RunnerGatewayAccess.ServesSitesHeader));
        }
        finally
        {
            await gateway.StopAsync(default);
            foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class SiteServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.Host == "gone.net" ? throw new HttpRequestException("refused")
                : Task.FromResult(new HttpResponseMessage { Content = new StringContent(request.RequestUri.Host + request.RequestUri.AbsolutePath) });
    }

    private sealed class RouteSwitch(Action asked) : IAppRouteSwitch
    {
        public Task WaitUntilSwitchedAsync(CancellationToken token)
        {
            asked();
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task PublishAsync_SeparatesSitesAndRetainsWorkingVersionWhenReplacementFails()
    {
        var firstApp = Guid.NewGuid();
        var secondApp = Guid.NewGuid();
        var target = Guid.NewGuid();
        var firstOperation = Guid.NewGuid();
        var secondOperation = Guid.NewGuid();
        var failedOperation = Guid.NewGuid();
        var ensureCalls = 0;
        var settings = new MachineStaticServingOptions();
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(),
            settings,
            (_, _) => Task.FromResult(++ensureCalls == 3
                ? null
                : new MachineStaticServerEndpoint("127.0.0.1", 32123)),
            (_, _) => Task.FromResult(true));
        WriteOutput(firstApp, target, "dist", "first site v1");
        WriteOutput(secondApp, target, "dist", "second site");

        Assert.That(await publisher.PublishAsync(firstOperation, firstApp, target, "dist", CancellationToken.None),
            Is.Not.Null);
        Assert.That(await publisher.PublishAsync(secondOperation, secondApp, target, "dist", CancellationToken.None),
            Is.Not.Null);

        WriteOutput(firstApp, target, "dist", "first site v2");
        var replacement = await publisher.PublishAsync(
            failedOperation, firstApp, target, "dist", CancellationToken.None);

        var metadataRoot = new RunnerWorkspaceService().GetPublishedStaticMetadataRoot();
        var published = JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(
            await File.ReadAllTextAsync(Path.Combine(metadataRoot, "sites.json")));
        var firstPublishedFile = Path.Combine(
            new RunnerWorkspaceService().GetPublishedStaticSiteVersionsRoot(firstApp),
            firstOperation.ToString("D"), "index.html");
        var secondPublishedFile = Path.Combine(
            new RunnerWorkspaceService().GetPublishedStaticSiteVersionsRoot(secondApp),
            secondOperation.ToString("D"), "index.html");
        var config = await File.ReadAllTextAsync(Path.Combine(metadataRoot, "nginx", "default.conf"));

        Assert.Multiple(() =>
        {
            Assert.That(replacement, Is.Null);
            Assert.That(published![firstApp], Is.EqualTo(firstOperation));
            Assert.That(published[secondApp], Is.EqualTo(secondOperation));
            Assert.That(File.ReadAllText(firstPublishedFile), Is.EqualTo("first site v1"));
            Assert.That(File.ReadAllText(secondPublishedFile), Is.EqualTo("second site"));
            Assert.That(config, Does.Contain($"location ^~ /{firstApp:D}/"));
            Assert.That(config, Does.Contain($"location ^~ /{secondApp:D}/"));
            Assert.That(config, Does.Contain($"location ^~ /{firstApp:D}/{firstOperation:D}/"));
            Assert.That(config, Does.Contain($"location ^~ /{secondApp:D}/{secondOperation:D}/"));
            Assert.That(config, Does.Not.Contain("rewrite "));
        });
    }

    [Test]
    public async Task PublishAsync_RefusesLowDiskReplacementWithoutReplacingCurrentVersion()
    {
        var availableBytes = 2L * 1024 * 1024 * 1024;
        var appId = Guid.NewGuid();
        var target = Guid.NewGuid();
        var firstOperation = Guid.NewGuid();
        var replacementOperation = Guid.NewGuid();
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(),
            new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)),
            (_, _) => Task.FromResult(true),
            new MachineWorkloadDiskAdmission(_ => availableBytes));
        WriteOutput(appId, target, "dist", "healthy publication");
        Assert.That(await publisher.PublishAsync(firstOperation, appId, target, "dist", CancellationToken.None), Is.Not.Null);
        WriteOutput(appId, target, "dist", "replacement publication");
        availableBytes = 0;

        var failure = Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            replacementOperation, appId, target, "dist", CancellationToken.None));

        var indexPath = Path.Combine(new RunnerWorkspaceService().GetPublishedStaticMetadataRoot(), "sites.json");
        var index = JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(await File.ReadAllTextAsync(indexPath));
        var healthyFile = Path.Combine(new RunnerWorkspaceService().GetPublishedStaticSiteVersionsRoot(appId),
            firstOperation.ToString("D"), "index.html");
        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("configured minimum is 1024 MB"));
            Assert.That(index![appId], Is.EqualTo(firstOperation));
            Assert.That(File.ReadAllText(healthyFile), Is.EqualTo("healthy publication"));
        });
    }

    [Test]
    public async Task PublishAsync_ProvidesCurrentVersionPrefixForTheTunnelRequest()
    {
        var appId = Guid.NewGuid();
        var target = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        WriteOutput(appId, target, "dist", "site content");
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(),
            new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)),
            (_, _) => Task.FromResult(true));

        var published = await publisher.PublishAsync(operationId, appId, target, "dist", CancellationToken.None);
        var current = await publisher.GetEndpointAsync(appId, target, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(published?.PathPrefix, Is.EqualTo($"/{appId:D}/{operationId:D}/"));
            Assert.That(current?.PathPrefix, Is.EqualTo($"/{appId:D}/{operationId:D}/"));
        });
    }

    [Test]
    public void PublishAsync_RefusesNewPublicationBelowConfiguredFreeDiskReserve()
    {
        var appId = Guid.NewGuid();
        var target = Guid.NewGuid();
        WriteOutput(appId, target, "dist", "site content");
        var containerStarted = false;
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(),
            new MachineStaticServingOptions(),
            (_, _) =>
            {
                containerStarted = true;
                return Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123));
            },
            (_, _) => Task.FromResult(true),
            new MachineWorkloadDiskAdmission(_ => 0));

        var failure = Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            Guid.NewGuid(), appId, target, "dist", CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("configured minimum is 1024 MB"));
            Assert.That(containerStarted, Is.False);
            Assert.That(Directory.Exists(new RunnerWorkspaceService().GetPublishedStaticSitesRoot()), Is.False);
        });
    }

    [Test]
    public void DiskAdmissionMeasuresWorkspaceAndRunnerFilesystems()
    {
        var paths = new List<string>();
        var admission = new MachineWorkloadDiskAdmission(path =>
        {
            paths.Add(path);
            return 2L * 1024 * 1024 * 1024;
        });

        admission.EnsureAvailable(new RunnerWorkspaceService(), 1024);

        Assert.That(paths, Does.Contain(workspaceRoot));
        Assert.That(paths, Does.Contain(Path.GetPathRoot(AppContext.BaseDirectory)));
    }

    [Test]
    public async Task PublishAsync_RejectsSymlinkToExternalFileWithoutChangingSentinel()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Symlink sentinel regression requires Linux filesystem semantics.");

        var appId = Guid.NewGuid();
        var target = Guid.NewGuid();
        var output = WriteOutput(appId, target, "dist", "site content");
        var sentinel = Path.Combine(Path.GetTempPath(), $"automaton-static-sentinel-{Guid.NewGuid():N}.json");
        const string sentinelContents = "external private file";
        await File.WriteAllTextAsync(sentinel, sentinelContents);
        try
        {
            File.CreateSymbolicLink(Path.Combine(output, "external.json"), sentinel);
            var publisher = new MachineStaticSitePublisher(
                new RunnerWorkspaceService(),
                new MachineStaticServingOptions(),
                (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)),
                (_, _) => Task.FromResult(true));

            Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
                Guid.NewGuid(), appId, target, "dist", CancellationToken.None));
            Assert.That(await File.ReadAllTextAsync(sentinel), Is.EqualTo(sentinelContents));
            Assert.That(Directory.Exists(new RunnerWorkspaceService().GetPublishedStaticSitesRoot()), Is.False);
        }
        finally
        {
            File.Delete(sentinel);
        }
    }

    [TestCase("source.js")]
    [TestCase("secrets.json")]
    [TestCase("logs/error.txt")]
    [TestCase("private-data.json")]
    public async Task PublishAsync_RejectsPrivateFilesFromDeclaredOutput(string relativePath)
    {
        var appId = Guid.NewGuid();
        var target = Guid.NewGuid();
        var output = WriteOutput(appId, target, "dist", "site content");
        var privateFile = Path.Combine(output, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(privateFile)!);
        await File.WriteAllTextAsync(privateFile, "not public");
        var containerStarted = false;
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(),
            new MachineStaticServingOptions(),
            (_, _) =>
            {
                containerStarted = true;
                return Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123));
            },
            (_, _) => Task.FromResult(true));

        Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            Guid.NewGuid(), appId, target, "dist", CancellationToken.None));
        Assert.That(containerStarted, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AppCleanup_RemovesOnlyDeletedSiteAndPreservesFilesWhenReloadFails(bool reloadSucceeds)
    {
        var workspace = new RunnerWorkspaceService();
        var deletedApp = Guid.NewGuid();
        var siblingApp = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var reloadAllowed = true;
        var publisher = new MachineStaticSitePublisher(workspace, new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)),
            (_, _) => Task.FromResult(reloadAllowed));
        WriteOutput(deletedApp, targetId, "dist", "deleted site");
        WriteOutput(siblingApp, targetId, "dist", "sibling site");
        await publisher.PublishAsync(Guid.NewGuid(), deletedApp, targetId, "dist", CancellationToken.None);
        await publisher.PublishAsync(Guid.NewGuid(), siblingApp, targetId, "dist", CancellationToken.None);
        var data = workspace.GetAppDataDirectory(deletedApp);
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(data, "tasks.json"), "persistent tasks");
        var command = CreateCleanupExecutor(workspace, publisher);
        reloadAllowed = reloadSucceeds;

        if (reloadSucceeds)
        {
            await DeleteAppAsync(command, deletedApp, targetId);
            // Repeated cleanup must succeed even after the app's files have gone.
            await DeleteAppAsync(command, deletedApp, targetId);
        }
        else
        {
            Assert.ThrowsAsync<InvalidOperationException>(() => DeleteAppAsync(command, deletedApp, targetId));
        }

        var sites = await ReadPublishedSitesAsync(workspace);
        Assert.That(sites.ContainsKey(siblingApp), Is.True);
        Assert.That(sites.ContainsKey(deletedApp), Is.EqualTo(!reloadSucceeds));
        var config = await File.ReadAllTextAsync(Path.Combine(workspace.GetPublishedStaticMetadataRoot(), "nginx", "default.conf"));
        Assert.That(config.Contains(deletedApp.ToString("D")), Is.EqualTo(!reloadSucceeds));
        Assert.That(config, Does.Contain(siblingApp.ToString("D")));
        Assert.That(Directory.Exists(workspace.GetPublishedStaticSiteVersionsRoot(siblingApp)), Is.True);
        Assert.That(Directory.Exists(data), Is.EqualTo(!reloadSucceeds));
    }

    private static AppActionCommandExecutor CreateCleanupExecutor(RunnerWorkspaceService workspace, MachineStaticSitePublisher publisher)
        => new(null!, null!, new RunnerDeploymentService(workspace, new CleanupRuntime(), new AppActionDeploymentService(workspace)),
            publisher, new MachineApplicationStorageCleanup((_, _) => Task.FromResult(
                new InfrastructureCommandResponse { Success = true })));

    private static async Task DeleteAppAsync(AppActionCommandExecutor command, Guid appId, Guid targetId)
        => await command.ExecuteAsync(AppActionCommand.Create("cleanup-app-resources",
            new CleanupAppDeploymentTargetRequest(appId, targetId, true)), CancellationToken.None);

    private static async Task<Dictionary<Guid, Guid>> ReadPublishedSitesAsync(RunnerWorkspaceService workspace)
        => JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(await File.ReadAllTextAsync(
            Path.Combine(workspace.GetPublishedStaticMetadataRoot(), "sites.json")))!;

    private sealed class CleanupRuntime : IAppRuntimeProcessManager
    {
        public Task StopAsync(Guid appId, Guid deploymentTargetId) => Task.CompletedTask;
        public Task<RuntimeApplyResult> ApplyAsync(Guid appId, Guid deploymentTargetId, ApplicationContract contract,
            CancellationToken cancellationToken = default, string? artifactRoot = null,
            Guid? candidateId = null, Guid? deploymentAttemptId = null)
            => throw new NotSupportedException();
    }

    [Test]
    public async Task GetEndpointAsync_AnswersManyVisitsWithoutAnotherDockerCall()
    {
        var (publisher, app, target, calls) = await PublishedAsync();
        await publisher.GetEndpointAsync(app, target, CancellationToken.None);
        var afterFirst = calls.Count;

        for (var i = 0; i < 100; i++) await publisher.GetEndpointAsync(app, target, CancellationToken.None);

        Assert.That(calls.Count, Is.EqualTo(afterFirst));
    }

    [Test]
    public async Task GetEndpointAsync_IsNotHeldUpWhilePublishingAnotherSite()
    {
        var app = Guid.NewGuid();
        var otherApp = Guid.NewGuid();
        var target = Guid.NewGuid();
        WriteOutput(app, target, "dist", "site");
        WriteOutput(otherApp, target, "dist", "other");
        var block = false;
        var release = new TaskCompletionSource();
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(), new MachineStaticServingOptions(),
            async (_, _) =>
            {
                if (block) await release.Task;
                return new MachineStaticServerEndpoint("127.0.0.1", 32123);
            },
            (_, _) => Task.FromResult(true));
        await publisher.PublishAsync(Guid.NewGuid(), app, target, "dist", CancellationToken.None);
        await publisher.GetEndpointAsync(app, target, CancellationToken.None);
        block = true;
        var publishing = publisher.PublishAsync(Guid.NewGuid(), otherApp, target, "dist", CancellationToken.None);

        var visit = publisher.GetEndpointAsync(app, target, CancellationToken.None);

        Assert.That(await Task.WhenAny(visit, Task.Delay(2000)), Is.SameAs(visit));
        release.SetResult();
        await publishing;
    }

    [Test]
    public async Task GetEndpointAsync_FindsTheContainerAgainAfterItWasForgotten()
    {
        var (publisher, app, target, calls) = await PublishedAsync();
        await publisher.GetEndpointAsync(app, target, CancellationToken.None);
        var before = calls.Count;

        publisher.ForgetEndpoint();
        var found = await publisher.GetEndpointAsync(app, target, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.Not.Null);
            Assert.That(calls.Count, Is.EqualTo(before + 1));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task GetEndpointAsync_NamesTheOldReleaseUntilTheWebServerKnowsTheNewOne(bool reloads)
    {
        var (app, target, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        WriteOutput(app, target, "dist", "site");
        MachineStaticSitePublisher publisher = null!;
        string? duringReload = null;
        var configuration = string.Empty;
        var updating = false;
        publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(), new MachineStaticServingOptions(),
            (_, _) => Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)),
            async (_, token) =>
            {
                if (!updating) return true;
                updating = false;
                duringReload = (await publisher.GetEndpointAsync(app, target, token))!.PathPrefix;
                configuration = File.ReadAllText(Path.Combine(new RunnerWorkspaceService().GetPublishedStaticMetadataRoot(), "nginx", "default.conf"));
                return reloads;
            });
        await publisher.PublishAsync(first, app, target, "dist", CancellationToken.None);
        updating = true;

        await publisher.PublishAsync(second, app, target, "dist", CancellationToken.None);

        var after = await publisher.GetEndpointAsync(app, target, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(duringReload, Is.EqualTo($"/{app:D}/{first:D}/"));
            Assert.That(configuration, Does.Contain($"/{app:D}/{first:D}/").And.Contain($"/{app:D}/{second:D}/"));
            Assert.That(after!.PathPrefix, Is.EqualTo($"/{app:D}/{(reloads ? second : first):D}/"));
        });
    }

    [Test]
    public async Task GetEndpointAsync_StopsAnsweringAtOnceForAnUnpublishedSite()
    {
        var (publisher, app, target, _) = await PublishedAsync();
        await publisher.GetEndpointAsync(app, target, CancellationToken.None);

        await publisher.UnpublishAsync(app, target, CancellationToken.None);

        Assert.That(await publisher.GetEndpointAsync(app, target, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task HandleAsync_AsksForTheContainerAgainAfterAStaticSiteForwardFails()
    {
        var (publisher, app, target, calls) = await PublishedAsync();
        var handler = new RunnerTunnelRequestHandler(new FailingForwarder(), new TunnelForwarderConfig(), publisher);
        await handler.HandleAsync(VisitContext(app, target));
        var before = calls.Count;

        await handler.HandleAsync(VisitContext(app, target));

        Assert.That(calls.Count, Is.EqualTo(before + 1));
    }

    private static DefaultHttpContext VisitContext(Guid app, Guid target)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/index.html";
        context.Request.Headers[TunnelHeaders.Destination] = TunnelDestinations.StaticSite;
        context.Request.Headers[TunnelHeaders.AppId] = app.ToString("D");
        context.Request.Headers[TunnelHeaders.TargetId] = target.ToString("D");
        return context;
    }

    private sealed class FailingForwarder : Yarp.ReverseProxy.Forwarder.IHttpForwarder
    {
        public ValueTask<Yarp.ReverseProxy.Forwarder.ForwarderError> SendAsync(HttpContext context, string destinationPrefix, HttpMessageInvoker httpClient)
            => new(Yarp.ReverseProxy.Forwarder.ForwarderError.Request);

        public ValueTask<Yarp.ReverseProxy.Forwarder.ForwarderError> SendAsync(HttpContext context, string destinationPrefix, HttpMessageInvoker httpClient, Yarp.ReverseProxy.Forwarder.ForwarderRequestConfig requestConfig)
            => new(Yarp.ReverseProxy.Forwarder.ForwarderError.Request);

        public ValueTask<Yarp.ReverseProxy.Forwarder.ForwarderError> SendAsync(HttpContext context, string destinationPrefix, HttpMessageInvoker httpClient, Yarp.ReverseProxy.Forwarder.ForwarderRequestConfig requestConfig, Yarp.ReverseProxy.Forwarder.HttpTransformer transformer)
            => new(Yarp.ReverseProxy.Forwarder.ForwarderError.Request);
    }

    private static async Task<(MachineStaticSitePublisher Publisher, Guid App, Guid Target, List<int> Calls)> PublishedAsync()
    {
        var app = Guid.NewGuid();
        var target = Guid.NewGuid();
        WriteOutput(app, target, "dist", "site");
        var calls = new List<int>();
        var publisher = new MachineStaticSitePublisher(
            new RunnerWorkspaceService(),
            new MachineStaticServingOptions(),
            (_, _) => { lock (calls) calls.Add(calls.Count); return Task.FromResult<MachineStaticServerEndpoint?>(new("127.0.0.1", 32123)); },
            (_, _) => Task.FromResult(true));
        await publisher.PublishAsync(Guid.NewGuid(), app, target, "dist", CancellationToken.None);
        return (publisher, app, target, calls);
    }

    private static string WriteOutput(Guid appId, Guid targetId, string outputDirectory, string indexContents)
    {
        var root = new RunnerWorkspaceService().GetAppRuntimeApplicationDirectory(appId, targetId);
        var output = Path.Combine(root, outputDirectory);
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "index.html"), indexContents);
        return output;
    }
}
