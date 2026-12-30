using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using static Automaton.Api.Tests.BackendRouteConfigTestFixture;

namespace Automaton.Api.Tests;

[TestFixture]
public class BackendRouteConfigServiceTests
{
    [Test]
    public async Task AnotherDeployKeepsTheRouteOfAnAppThatIsStillBeingDeployed()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var runnerId = Guid.NewGuid();
        AddMachineRunner(dbContext, runnerId);
        var first = AppDeploymentTarget.CreateDefault(Guid.NewGuid(), runnerId);
        var second = AppDeploymentTarget.CreateDefault(Guid.NewGuid(), runnerId);
        AddApp(dbContext, first.WebAppId, first);
        AddApp(dbContext, second.WebAppId, second);
        await dbContext.SaveChangesAsync();
        Task<string> Routes() => File.ReadAllTextAsync(Path.Combine(rootPath, "managed-runtime-routes.yml"));

        await CreateService(dbContext, rootPath).RefreshAsync(default, first.Id, true);
        await CreateService(dbContext, rootPath).RefreshAsync(default, second.Id, true);
        var duringBoth = await Routes();
        second.GenericRuntimeDeployed = true;
        await dbContext.SaveChangesAsync();
        await CreateService(dbContext, rootPath).RefreshAsync();
        var afterSecond = await Routes();

        Assert.Multiple(() =>
        {
            Assert.That(duringBoth, Does.Contain(first.WebAppId.ToString("D")), "the second deploy dropped the first app");
            Assert.That(duringBoth, Does.Contain(second.WebAppId.ToString("D")));
            Assert.That(afterSecond, Does.Contain(first.WebAppId.ToString("D")), "the end of the second deploy dropped the first app");
        });
    }

    [TestCase(null)]
    [TestCase("letsencrypt")]
    public async Task RefreshAsync_WritesAuthorizedRoute_ForMachineTarget(string? certificateResolver)
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();

        var runnerId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        AddMachineRunner(dbContext, runnerId);

        var defaultTarget = AppDeploymentTarget.CreateDefault(appId, runnerId);
        defaultTarget.GenericRuntimeDeployed = true;
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId,
            Name = "Managed App",
            Summary = string.Empty,
            Description = string.Empty,
            Definition = "{}",
            ApplicationContractJson = GenericRuntimeContractJson(),
            RequiresAuthentication = true,
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow,
            DeploymentTargets = { defaultTarget }
        });

        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, rootPath, certificateResolver);
        await service.RefreshAsync();

        var outputPath = Path.Combine(rootPath, "managed-runtime-routes.yml");
        var content = await File.ReadAllTextAsync(outputPath);

        Assert.Multiple(() =>
        {
            Assert.That(CountLines(content, "  routers:"), Is.EqualTo(1));
            Assert.That(CountLines(content, "  middlewares:"), Is.EqualTo(1));
            Assert.That(content, Does.Not.Contain("  services:"));
            Assert.That(content, Does.Contain($"Host(`app-{appId:N}.localhost`) && PathPrefix(`/`)\"{Environment.NewLine}      priority: 50"));
            if (certificateResolver is null)
                Assert.That(content, Does.Contain("tls: {}"));
            else
                Assert.That(content, Does.Contain($"certResolver: \"{certificateResolver}\""));
            Assert.That(content, Does.Contain(
                $"/apps/{appId}/targets/{defaultTarget.Id}/$1"));
            Assert.That(content, Does.Not.Contain("-api:"));
            Assert.That(content, Does.Not.Contain("-frontend"));
            Assert.That(content, Does.Contain("service: \"api-live-edge\""));
            Assert.That(content, Does.Contain($"private-{appId:N}-auth-headers"));
            Assert.That(content, Does.Contain("forwardAuth:"));
            foreach (var header in new[] { "Cookie", "Accept", "Content-Type", "Sec-Fetch-Mode" })
                Assert.That(content, Does.Contain($"          - {header}\n").Or.Contain($"          - {header}\r\n"), "the sign-in check reads it");
            Assert.That(content, Does.Contain($"private-{appId:N}-auth-strip"));
            Assert.That(content, Does.Contain("https://api.test/internal/runtime/auth"));
            Assert.That(content, Does.Contain("authResponseHeaders:"));
            Assert.That(content, Does.Contain("- X-Automaton-Viewer-Token"));
            Assert.That(content, Does.Contain("X-Automaton-Viewer-Role: \"\""));
            Assert.That(content.Split("X-Automaton-App: \"\""), Has.Length.EqualTo(content.Split("X-Automaton-Viewer-Role: \"\"").Length), "removed wherever viewer headers are");
            Assert.That(content, Does.Contain($"X-App-Id: \"{appId}\""));
            Assert.That(content, Does.Contain("X-App-Id: \"\""));
            Assert.That(content, Does.Contain("X-Automaton-Runtime-Auth: \"\""));
            Assert.That(content, Does.Contain(
                $"middlewares: [\"private-{appId:N}-auth-headers\", \"private-{appId:N}-auth\", \"private-{appId:N}-auth-strip\", \"private-{appId:N}-rewrite\"]"));
        });
    }

    private static int CountLines(string content, string expectedLine)
        => content.Split(Environment.NewLine, StringSplitOptions.None)
            .Count(line => line == expectedLine);

    [Test]
    public async Task RefreshAsync_PrivateAddressAsksForSignIn_EvenWhenAppDoesNotRequireIt()
    {
        var content = await RefreshWithAppAsync(app => app.RequiresAuthentication = false);
        var appId = AppIdOf(content);

        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Contain($"private-{appId}-auth:"));
            Assert.That(content, Does.Contain(
                $"middlewares: [\"private-{appId}-auth-headers\", \"private-{appId}-auth\", \"private-{appId}-auth-strip\", \"private-{appId}-rewrite\"]"));
        });
    }

    [Test]
    public async Task RefreshAsync_PublicAddressStaysOpen_WhenAppDoesNotRequireSignIn()
    {
        var content = await RefreshWithAppAsync(app =>
        {
            app.RequiresAuthentication = false;
            app.IsPublished = true;
            app.PublicUrl = "open-site";
            app.RuntimeVisibility = AppRuntimeVisibilities.Public;
            app.AccessStatus = AppAccessStatuses.Active;
        });
        var appId = AppIdOf(content);

        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Contain($"slug-{appId}-runtime"));
            Assert.That(content, Does.Not.Contain($"slug-{appId}-auth"));
            Assert.That(content, Does.Contain($"private-{appId}-auth:"));
            Assert.That(content, Does.Contain("viewer-strip:"));
            Assert.That(content, Does.Contain($"slug-{appId}-runtime:"));
            Assert.That(content, Does.Contain("middlewares: [\"viewer-strip\", \"slug-"));
        });
    }

    [Test]
    public async Task RefreshAsync_DeclaredOpenPaths_SkipSignInOnPrivateAddress()
    {
        var content = await RefreshWithAppAsync(app =>
        {
            var contract = ApplicationContractSerialization.Deserialize(app.ApplicationContractJson);
            contract.OpenPaths = ["/hooks/*", "/callback"];
            app.ApplicationContractJson = ApplicationContractSerialization.Serialize(contract);
        });
        var appId = AppIdOf(content);

        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Contain("&& PathPrefix(`/hooks/`) && !PathRegexp(`([.][.]|%2[eEfF]|%5[cC])`)\"" + Environment.NewLine + "      priority: 60"));
            Assert.That(content, Does.Contain("&& Path(`/callback`) && !PathRegexp(`([.][.]|%2[eEfF]|%5[cC])`)\"" + Environment.NewLine + "      priority: 60"));
            Assert.That(content, Does.Contain("!PathRegexp(`([.][.]|%2[eEfF]|%5[cC])`)"));
            Assert.That(content, Does.Contain($"private-{appId}-open0-runtime"));
            Assert.That(content, Does.Contain($"middlewares: [\"viewer-strip\", \"private-{appId}-rewrite\"]"));
        });
    }

    private static string AppIdOf(string content)
    {
        var start = content.IndexOf("private-", StringComparison.Ordinal) + "private-".Length;
        return content.Substring(start, 32);
    }

    private async Task<string> RefreshWithAppAsync(Action<WebApp> configure)
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddMachineRunner(dbContext, runnerId);
        AddApp(dbContext, appId, target, GenericRuntimeContractJson());
        configure(dbContext.WebApps.Local.Single());
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();
        return await File.ReadAllTextAsync(Path.Combine(rootPath, "managed-runtime-routes.yml"));
    }

    [Test]
    public async Task RefreshAsync_WritesEmptyConfig_WhenNoRuntimeEndpointExists()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();

        var appId = Guid.NewGuid();
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId,
            Name = "Unrouted App",
            Summary = string.Empty,
            Description = string.Empty,
            Definition = "{}",
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow,
            DeploymentTargets = { AppDeploymentTarget.CreateDefault(appId, null) }
        });

        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, rootPath);
        await service.RefreshAsync();

        Assert.That(File.Exists(Path.Combine(rootPath, "managed-runtime-routes.yml")), Is.False);
    }

    [Test]
    public async Task RefreshAsync_UsesTargetLocalPromotionWhenAnotherTargetChangesAppContract()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var targetA = AppDeploymentTarget.CreateDefault(appId, runnerId);
        targetA.GenericRuntimeDeployed = true;
        var targetB = new AppDeploymentTarget
        {
            Id = Guid.NewGuid(),
            WebAppId = appId,
            Name = "Preview",
            Slug = "preview",
            ExecutionRunnerId = runnerId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        targetB.SynchronizeDefaultConstraint();
        AddMachineRunner(dbContext, runnerId);
        AddApp(dbContext, appId, targetA, GenericRuntimeContractJson());
        var app = dbContext.WebApps.Local.Single();
        app.DeploymentTargets.Add(targetB);
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, rootPath);
        await service.RefreshAsync();
        var routePath = Path.Combine(rootPath, "managed-runtime-routes.yml");
        var routeBeforeTargetBDeployment = await File.ReadAllTextAsync(routePath);

        app.ApplicationContractJson = ApplicationContractSerialization.Serialize(new ApplicationContract());
        targetB.GenericRuntimeDeployed = false;
        await dbContext.SaveChangesAsync();
        await service.RefreshAsync();

        Assert.That(await File.ReadAllTextAsync(routePath), Is.EqualTo(routeBeforeTargetBDeployment));
    }

    [Test]
    public async Task RefreshAsync_Succeeds_WhenDeploysRefreshRoutesAtTheSameTime()
    {
        var rootPath = CreateTempDirectory();
        var databaseName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(databaseName).Options;
        await using (var seed = new ApplicationDbContext(options))
        {
            var runnerId = Guid.NewGuid();
            AddMachineRunner(seed, runnerId);
            foreach (var _ in Enumerable.Range(0, 2))
            {
                var appId = Guid.NewGuid();
                var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
                target.GenericRuntimeDeployed = true;
                AddApp(seed, appId, target, GenericRuntimeContractJson());
            }
            await seed.SaveChangesAsync();
        }

        // Two deploys of different apps finish together: each refresh used the same temporary file name,
        // so one could move the other's file away and fail with "Could not find file ...yml.tmp".
        for (var round = 0; round < 50; round++)
        {
            var refreshes = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                await using var context = new ApplicationDbContext(options);
                await CreateService(context, rootPath).RefreshAsync();
            }));
            Assert.DoesNotThrowAsync(() => Task.WhenAll(refreshes));
        }
    }

    [Test]
    public async Task RefreshAsync_WritesIndependentRoute_ForNamedTarget()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var runnerId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var defaultTarget = AppDeploymentTarget.CreateDefault(appId, runnerId);
        defaultTarget.GenericRuntimeDeployed = true;
        var namedTarget = new AppDeploymentTarget
        {
            Id = Guid.NewGuid(),
            WebAppId = appId,
            Name = "Server EU",
            Slug = "server-eu",
            ExecutionRunnerId = runnerId,
            GenericRuntimeDeployed = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        namedTarget.SynchronizeDefaultConstraint();
        AddMachineRunner(dbContext, runnerId);
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId,
            Name = "Multi-target App",
            Summary = string.Empty,
            Description = string.Empty,
            Definition = "{}",
            ApplicationContractJson = GenericRuntimeContractJson(),
            RequiresAuthentication = true,
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow,
            DeploymentTargets = { defaultTarget, namedTarget }
        });
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();
        var content = await File.ReadAllTextAsync(
            Path.Combine(rootPath, "managed-runtime-routes.yml"));
        var targetPrefix = $"/a/{appId}/t/{namedTarget.Id}";

        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Contain($"PathPrefix(`{targetPrefix}`)"));
            Assert.That(content, Does.Contain(
                $"/apps/{appId}/targets/{namedTarget.Id}/$1"));
            Assert.That(content, Does.Contain(
                $"middlewares: [\"target-{namedTarget.Id:N}-auth-headers\", \"target-{namedTarget.Id:N}-auth\", \"target-{namedTarget.Id:N}-auth-strip\", \"target-{namedTarget.Id:N}-rewrite\"]"));
            Assert.That(content, Does.Contain(
                $"/apps/{appId}/targets/{defaultTarget.Id}/$1"));
        });

        dbContext.AppDeploymentTargets.Remove(namedTarget);
        await dbContext.SaveChangesAsync();
        await CreateService(dbContext, rootPath).RefreshAsync();
        content = await File.ReadAllTextAsync(
            Path.Combine(rootPath, "managed-runtime-routes.yml"));

        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Not.Contain(targetPrefix));
            Assert.That(content, Does.Contain(
                $"/apps/{appId}/targets/{defaultTarget.Id}/$1"));
        });
    }

    [Test]
    public async Task RefreshAsync_RoutesSelfHostedRunnerThroughApiRuntimeTunnel()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var runnerId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        dbContext.Runners.Add(new Runner
        {
            Id = runnerId,
            Name = "Machine management",
            Status = "connected",
            Purpose = "Managed",
            ApplicationProfile = "MachineManagement"
        });
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId,
            Name = "Self-hosted app",
            Summary = string.Empty,
            Description = string.Empty,
            Definition = "{}",
            ApplicationContractJson = GenericRuntimeContractJson(),
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow,
            DeploymentTargets = { target }
        });
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();
        var content = await File.ReadAllTextAsync(Path.Combine(rootPath, "managed-runtime-routes.yml"));

        Assert.Multiple(() =>
        {
            Assert.That(content, Does.Contain("service: \"api-live-edge\""));
            Assert.That(content, Does.Contain($"Host(`app-{appId:N}.localhost`) && PathPrefix(`/`)\"{Environment.NewLine}      priority: 50"));
            Assert.That(content, Does.Contain(
                $"/runtime-tunnel/apps/{appId}/targets/{target.Id}/$1"));
            Assert.That(content, Does.Not.Contain("-api:"));
            Assert.That(content, Does.Not.Contain("-frontend"));
            Assert.That(content, Does.Not.Contain("http://runner-"));
        });
    }

    [Test]
    public async Task RefreshAsync_UsesStableLiveRuntimeTunnelServiceAcrossApiColorChanges()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var runnerId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        dbContext.Runners.Add(new Runner
            {
                Id = runnerId,
                Name = "Machine Management",
                Status = "connected",
                Purpose = "Managed",
                ApplicationProfile = "MachineManagement"
            });
        dbContext.WebApps.Add(new WebApp
            {
                Id = appId,
                Name = "Color-aware app",
                Summary = string.Empty,
                Description = string.Empty,
                Definition = "{}",
                ApplicationContractJson = GenericRuntimeContractJson(),
                Created = DateTime.UtcNow,
                Updated = DateTime.UtcNow,
                DeploymentTargets = { target }
            });
        await dbContext.SaveChangesAsync();

        var service = CreateService(dbContext, rootPath);

        await service.RefreshAsync();
        var routesPath = Path.Combine(rootPath, "managed-runtime-routes.yml");
        var firstContent = await File.ReadAllTextAsync(routesPath);
            Assert.That(firstContent, Does.Contain("service: \"api-live-edge\""));

        await service.RefreshAsync();
        var secondContent = await File.ReadAllTextAsync(routesPath);
            Assert.That(secondContent, Does.Contain("service: \"api-live-edge\""));
            Assert.That(secondContent, Does.Not.Contain("api-blue-edge"));
            Assert.That(secondContent, Does.Not.Contain("api-green-edge"));
    }

    [Test]
    public async Task RefreshAsync_RejectsUnsupportedRunnerPurpose()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var runnerId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        dbContext.Runners.Add(new Runner
        {
            Id = runnerId,
            Name = "Infrastructure runner",
            Status = "connected",
            Purpose = "Infrastructure"
        });
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId,
            Name = "Infrastructure target",
            Summary = string.Empty,
            Description = string.Empty,
            Definition = "{}",
            ApplicationContractJson = GenericRuntimeContractJson(),
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow,
            DeploymentTargets = { target }
        });
        await dbContext.SaveChangesAsync();

        Assert.ThrowsAsync<ArgumentException>(() => CreateService(dbContext, rootPath).RefreshAsync());
    }

    [Test]
    public async Task RefreshAsync_DoesNotWritePublicSlugRoute_ForPrivateMediaPreview()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var runnerId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddMachineRunner(dbContext, runnerId);
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId, Name = "Private preview", Summary = string.Empty, Description = string.Empty,
            Definition = "{}", ApplicationContractJson = GenericRuntimeContractJson(),
            Created = DateTime.UtcNow, Updated = DateTime.UtcNow,
            IsPublished = true, PublicUrl = "private-preview",
            RuntimeVisibility = AppRuntimeVisibilities.Private,
            CatalogVisibility = AppCatalogVisibilities.Listed,
            MarketplacePreviewMode = MarketplacePreviewModes.MediaOnly,
            DeploymentTargets = { target }
        });
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();
        var content = await File.ReadAllTextAsync(Path.Combine(rootPath, "managed-runtime-routes.yml"));

        Assert.That(content, Does.Not.Contain("private-preview"));
    }

    [Test]
    public async Task RefreshAsync_DoesNotRouteLegacyControllerOnlyDeployment()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        AddMachineRunner(dbContext, runnerId);
        AddApp(dbContext, appId, target);
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();

        Assert.That(File.Exists(Path.Combine(rootPath, "managed-runtime-routes.yml")), Is.False);
    }

    [Test]
    public async Task RefreshAsync_DoesNotRouteTargetWithoutGenericPromotionMarker()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        AddMachineRunner(dbContext, runnerId);
        AddApp(dbContext, appId, target);
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();

        Assert.That(File.Exists(Path.Combine(rootPath, "managed-runtime-routes.yml")), Is.False);
    }

    [Test]
    public async Task RefreshAsync_RoutesSuccessfullyPromotedGenericRuntime()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddMachineRunner(dbContext, runnerId);
        AddApp(dbContext, appId, target, GenericRuntimeContractJson());
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, rootPath).RefreshAsync();

        Assert.That(File.Exists(Path.Combine(rootPath, "managed-runtime-routes.yml")), Is.True);
    }

    [Test]
    public async Task RefreshAsync_FailedReplacementPreservesPreviouslyHealthyRoute()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddMachineRunner(dbContext, runnerId);
        AddApp(dbContext, appId, target, GenericRuntimeContractJson());
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, rootPath);

        await service.RefreshAsync();
        var routePath = Path.Combine(rootPath, "managed-runtime-routes.yml");
        var healthyRoute = await File.ReadAllTextAsync(routePath);

        var stateService = new AppDeploymentTargetStateService(dbContext);
        await stateService.MarkStartedAsync(appId, target.Id);
        await stateService.MarkCompletedAsync(
            appId,
            target.Id,
            success: false,
            genericRuntimeDeployed: false);
        await service.RefreshAsync();

        Assert.That(await File.ReadAllTextAsync(routePath), Is.EqualTo(healthyRoute));
    }

    [Test]
    public async Task RefreshAsync_LegacyCompletionAfterRunnerReassignmentDoesNotResurrectRoute()
    {
        var rootPath = CreateTempDirectory();
        await using var dbContext = CreateDbContext();
        var appId = Guid.NewGuid();
        var oldRunnerId = Guid.NewGuid();
        var newRunnerId = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(appId, oldRunnerId);
        target.GenericRuntimeDeployed = true;
        AddMachineRunner(dbContext, oldRunnerId);
        AddMachineRunner(dbContext, newRunnerId);
        AddApp(dbContext, appId, target, GenericRuntimeContractJson());
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, rootPath);

        await service.RefreshAsync();
        var routePath = Path.Combine(rootPath, "managed-runtime-routes.yml");
        Assert.That(File.Exists(routePath), Is.True);

        target.ExecutionRunnerId = newRunnerId;
        target.GenericRuntimeDeployed = false;
        await dbContext.SaveChangesAsync();

        var stateService = new AppDeploymentTargetStateService(dbContext);
        await stateService.MarkStartedAsync(appId, target.Id);
        await stateService.MarkCompletedAsync(
            appId,
            target.Id,
            success: true,
            genericRuntimeDeployed: false);
        await service.RefreshAsync();

        Assert.That(File.Exists(routePath), Is.False);
        Assert.That(target.GenericRuntimeDeployed, Is.False);
    }

}
