using System.IO.Compression;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Hubs;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Core.Constants;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Automaton.Messaging.Abstractions;
using Automaton.Messaging.Events;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Automaton.Api.Hubs.AutomatonHub;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ApplicationDeploymentServiceTests
{
    [Test]
    public async Task IncompatibleRunnerFailsBeforeManagedArtifactDeployment()
    {
        await using var fixture = await DeploymentFixture.CreateAsync(
            runnerApiCompatibilityVersion: RunnerApiCompatibilityVersions.Legacy);
        await DeploymentPackageTestScenarios.AssertIncompatibleRunnerIsRejectedAsync(
            fixture,
            "Upgrade the Runner before deploying",
            expectedGenericRuntimeDeployed: false,
            expectedStatus: DeploymentTargetStatus.Failed);
    }

    [Test]
    public async Task ManagedArtifactRunnerV2FailsBeforeContainerApplicationUpload()
    {
        await using var fixture = await DeploymentFixture.CreateAsync(
            runnerApiCompatibilityVersion: RunnerApiCompatibilityVersions.ManagedApplicationArtifacts);

        var package = fixture.CreatePackage(hasRuntime: true);
        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fixture.Service.DeployPackageAsync(
                fixture.AppId,
                fixture.OwnerId,
                fixture.Target.Slug,
                package,
                clean: true,
                CancellationToken.None));

        Assert.That(exception!.Message, Does.Contain("container-based application execution"));
        Assert.That(fixture.RunnerInvocationStarted.Task.IsCompleted, Is.False);
    }

    [Test]
    public async Task IncompatibleRunnerDoesNotClearAnExistingGenericRuntimeDeployment()
    {
        await using var fixture = await DeploymentFixture.CreateAsync(
            initialGenericMarker: true,
            runnerApiCompatibilityVersion: RunnerApiCompatibilityVersions.Legacy);

        var package = fixture.CreatePackage(hasRuntime: true);
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fixture.Service.DeployPackageAsync(
                fixture.AppId,
                fixture.OwnerId,
                fixture.Target.Slug,
                package,
                clean: true,
                CancellationToken.None));

        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(item => item.Id == fixture.Target.Id);
        Assert.That(target.GenericRuntimeDeployed, Is.True);
    }

    [Test]
    public async Task ADeployThatFailsBeforeTheRunnerCanBeRepeated()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        var failed = false;
        fixture.Db.SavingChanges += (_, _) =>
        {
            if (failed || !fixture.Db.ChangeTracker.Entries<WebApp>().Any(entry => entry.State == EntityState.Modified)) return;
            failed = true;
            throw new InvalidOperationException("not stored");
        };
        var app = await fixture.Db.WebApps.SingleAsync(item => item.Id == fixture.AppId);
        var stored = ApplicationContractSerialization.Deserialize(app.ApplicationContractJson);
        stored.Settings = [new() { Name = "GONE_WITH_THE_NEXT_DEPLOY" }];
        app.ApplicationContractJson = ApplicationContractSerialization.Serialize(stored);
        failed = true;
        await fixture.Db.SaveChangesAsync();
        failed = false;

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.DeployPackageAsync(
            fixture.AppId, fixture.OwnerId, fixture.Target.Slug, fixture.CreatePackage(hasRuntime: true), clean: true, CancellationToken.None));

        Assert.That(exception!.Message, Is.EqualTo("not stored"));
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(item => item.Id == fixture.Target.Id);
        Assert.That((target.Status, target.ActiveDeploymentOperationId), Is.EqualTo((DeploymentTargetStatus.Failed, (Guid?)null)));
    }

    [Test]
    public async Task ADeployedAppHasItsRouteWhenTheRoutesAreRewrittenDuringItsDeploy()
    {
        await using var fixture = await DeploymentFixture.CreateAsync(routesRewrittenDuringDeploy: true);

        var deployed = await DeploymentPackageTestScenarios.DeployRuntimeAsync(fixture);

        Assert.That(deployed.Succeeded, Is.True);
        Assert.That(File.Exists(fixture.RouteFilePath), Is.True, "the app lost its route");
        Assert.That(await File.ReadAllTextAsync(fixture.RouteFilePath), Does.Contain(fixture.AppId.ToString("D")));
    }

    [Test]
    public async Task AFailedFirstDeployLeavesNoRouteBehind()
    {
        await using var fixture = await DeploymentFixture.CreateAsync(failAfterRouteWrite: new IOException("publishing failed"));

        await DeploymentPackageTestScenarios.FailFinalizationAsync(fixture);

        Assert.That(File.Exists(fixture.RouteFilePath), Is.False);
    }

    [Test]
    public async Task ADeployHandedToAnotherAttemptNoLongerDecidesTheRoute()
    {
        await using var fixture = await DeploymentFixture.CreateAsync(
            failAfterRouteWrite: new DeploymentOperationRunnerOwnershipChangedException(Guid.NewGuid()));

        Assert.ThrowsAsync<DeploymentOperationRunnerOwnershipChangedException>(() => fixture.Service.DeployPackageAsync(
            fixture.AppId, fixture.OwnerId, fixture.Target.Slug, fixture.CreatePackage(hasRuntime: true), clean: false, CancellationToken.None));
        await BackendRouteConfigTestFixture.CreateService(fixture.Db, Path.GetDirectoryName(fixture.RouteFilePath)!).RefreshAsync();

        Assert.That(File.Exists(fixture.RouteFilePath), Is.False);
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task OnlyANewAppWaitsUntilItsRouteCanBeLoaded(bool deployedBefore, bool waits)
    {
        var loadTime = TimeSpan.FromSeconds(2);
        await using var fixture = await DeploymentFixture.CreateAsync(initialGenericMarker: deployedBefore, routeLoadTime: loadTime);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var deploy = DeploymentPackageTestScenarios.DeployRuntimeAsync(fixture);
        while (!File.Exists(fixture.RouteFilePath) && !deploy.IsCompleted) await Task.Delay(5);
        var routeWritten = started.Elapsed;

        await deploy;

        Assert.That(started.Elapsed - routeWritten, waits
            ? Is.GreaterThan(loadTime - TimeSpan.FromMilliseconds(200)) : Is.LessThan(loadTime));
    }

    [Test]
    public async Task AFinishedDeployNoLongerDecidesTheRoute()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        await DeploymentPackageTestScenarios.DeployRuntimeAsync(fixture);
        Assert.That(File.Exists(fixture.RouteFilePath), Is.True);

        (await fixture.Db.AppDeploymentTargets.SingleAsync(item => item.Id == fixture.Target.Id)).GenericRuntimeDeployed = false;
        await fixture.Db.SaveChangesAsync();
        await BackendRouteConfigTestFixture.CreateService(fixture.Db, Path.GetDirectoryName(fixture.RouteFilePath)!).RefreshAsync();

        Assert.That(File.Exists(fixture.RouteFilePath), Is.False);
    }

    [Test]
    public async Task AcceptingPackage_PersistsOperationBeforeReturning()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        var acceptance = await DeploymentAcceptanceTestScenarios.AcceptPackageAsync(fixture);

        Assert.Multiple(() =>
        {
            Assert.That(acceptance.Status, Is.EqualTo(DeploymentOperationStatuses.Pending));
            Assert.That(acceptance.PersistedOperationId, Is.EqualTo(acceptance.ResponseOperationId));
            Assert.That(acceptance.PackageExists, Is.True);
            Assert.That(acceptance.PublishedOperationId, Is.EqualTo(acceptance.ResponseOperationId));
        });
    }

    [Test]
    public async Task AcceptingPackage_RequiresAppUpdatePermission()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        await DeploymentAcceptanceTestScenarios.AssertViewerCannotDeployAsync(fixture);
    }

    [Test]
    public async Task InterruptedRunningOperation_IsReclaimedByANewApiInstance()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        var result = await DeploymentOperationTestScenarios.ReclaimExpiredOperationAsync(fixture);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DeploymentOperationStatuses.Failed));
            Assert.That(result.Reclaimed, Is.True);
            Assert.That(result.ErrorMessage, Does.Contain("missing-deployment.zip"));
        });
    }

    [Test]
    public async Task LiveExecutionLease_PreventsDuplicateExecutionFromStealingOperation()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        var attemptId = Guid.NewGuid();
        var operation = await DeploymentOperationTestData.CreateAsync(
            fixture.Db,
            fixture.AppId,
            fixture.OwnerId,
            DeploymentOperationStatuses.Running,
            Path.Combine(TestContext.CurrentContext.WorkDirectory, "missing-deployment.zip"),
            executorInstanceId: "another-live-api-instance",
            executionAttemptId: attemptId,
            leaseExpiresAtUtc: DateTime.UtcNow.AddMinutes(5));

        var operations = DeploymentOperationTestScenarios.CreateService(fixture);

        Assert.ThrowsAsync<DeploymentOperationLeaseActiveException>(
            async () => await operations.ExecuteAsync(operation.Id, CancellationToken.None));
        var unchanged = await fixture.Db.DeploymentOperations.SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(unchanged.Status, Is.EqualTo(DeploymentOperationStatuses.Running));
            Assert.That(unchanged.ExecutorInstanceId, Is.EqualTo("another-live-api-instance"));
            Assert.That(unchanged.ExecutionAttemptId, Is.EqualTo(attemptId));
        });
    }

    [Test]
    public async Task TerminalOperation_IsNotReexecuted()
    {
        await using var fixture = await DeploymentFixture.CreateAsync();
        var operation = await DeploymentOperationTestData.CreateAsync(
            fixture.Db,
            fixture.AppId,
            fixture.OwnerId,
            DeploymentOperationStatuses.Succeeded,
            Path.Combine(TestContext.CurrentContext.WorkDirectory, "missing-deployment.zip"),
            completedAtUtc: DateTime.UtcNow);

        var operations = DeploymentOperationTestScenarios.CreateService(fixture);

        await operations.ExecuteAsync(operation.Id, CancellationToken.None);

        var unchanged = await fixture.Db.DeploymentOperations.SingleAsync();
        Assert.That(unchanged.Status, Is.EqualTo(DeploymentOperationStatuses.Succeeded));
    }

    internal sealed class DeploymentFixture : IAsyncDisposable
    {
        private readonly string rootPath;
        private readonly string packagePath;
        private readonly bool routeRootAsFile;

        public ApplicationDbContext Db { get; }
        public ApplicationDeploymentService Service { get; }
        public ApiInstanceIdentityService ApiIdentity { get; }
        public Guid OwnerId { get; }
        public Guid AppId { get; }
        public AppDeploymentTarget Target { get; }
        public DeployAppPackageResult RunnerResult { get; }
        public TaskCompletionSource<bool> RunnerInvocationStarted { get; }
        public string PackagePath => packagePath;
        public string RootPath => rootPath;
        public string RouteFilePath => Path.Combine(rootPath, "routes", "managed-runtime-routes.yml");

        internal DeploymentFixture(
            ApplicationDbContext db,
            ApplicationDeploymentService service,
            Guid ownerId,
            Guid appId,
            AppDeploymentTarget target,
            DeployAppPackageResult runnerResult,
            string rootPath,
            string packagePath,
            bool routeRootAsFile,
            TaskCompletionSource<bool> runnerInvocationStarted,
            ApiInstanceIdentityService apiIdentity)
        {
            Db = db;
            ApiIdentity = apiIdentity;
            Service = service;
            OwnerId = ownerId;
            AppId = appId;
            Target = target;
            RunnerResult = runnerResult;
            this.rootPath = rootPath;
            this.packagePath = packagePath;
            this.routeRootAsFile = routeRootAsFile;
            RunnerInvocationStarted = runnerInvocationStarted;
        }

        public static Task<DeploymentFixture> CreateAsync(
            bool initialGenericMarker = false,
            bool routeRootAsFile = false,
            bool routeStateConflict = false,
            bool routeThenStateConflict = false,
            DeployAppPackageResult? runnerResult = null,
            TimeSpan? runnerInvocationDelay = null,
            string? runnerApiCompatibilityVersion = null,
            bool routesRewrittenDuringDeploy = false,
            Exception? failAfterRouteWrite = null,
            TimeSpan? routeLoadTime = null)
            => DeploymentFixtureFactory.CreateAsync(new DeploymentFixtureSettings(
                initialGenericMarker,
                routeRootAsFile,
                routeStateConflict,
                routeThenStateConflict,
                runnerResult,
                runnerInvocationDelay,
                runnerApiCompatibilityVersion,
                routesRewrittenDuringDeploy,
                failAfterRouteWrite,
                routeLoadTime));
        public IFormFile CreatePackage(bool hasRuntime, IReadOnlyDictionary<string, string>? sourceFiles = null)
            => DeploymentPackageArchiveFactory.Create(AppId, packagePath, hasRuntime, sourceFiles);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            if (Directory.Exists(rootPath))
                Directory.Delete(rootPath, recursive: true);
            else if (routeRootAsFile && File.Exists(Path.Combine(rootPath, "routes")))
                File.Delete(Path.Combine(rootPath, "routes"));
        }
    }

}
