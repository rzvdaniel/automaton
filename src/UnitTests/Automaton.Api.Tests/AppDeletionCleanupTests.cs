using Automaton.Api.Data;
using Automaton.Api.Models;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
namespace Automaton.Api.Tests;
[TestFixture]
public sealed class AppDeletionCleanupTests
{
    [Test]
    public async Task FailedEdgeCleanup_DoesNotDispatchDestructiveRunnerCommands()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        await ConfigureTargetsAsync(fixture);
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var deletion = await CreateDeletionWithBlockedRoutesAsync(fixture, directory.Path);

        Assert.ThrowsAsync<IOException>(() => deletion.DeleteResourcesAsync(fixture.App.Id, fixture.App, fixture.UserId));
        Assert.That(fixture.Commands.Requests, Is.Empty);
        Assert.That(await fixture.Db.WebApps.AnyAsync(app => app.Id == fixture.App.Id), Is.True);
    }

    private static async Task<AppDeletionService> CreateDeletionWithBlockedRoutesAsync(
        AppDeploymentTargetManagementServiceTests.TestFixtureContext fixture, string root)
    {
        var blockedRoot = Path.Combine(root, "routes");
        await File.WriteAllTextAsync(blockedRoot, "not a directory");
        AppAuthorizationTestServiceFactory.CreateAppsService(fixture.Db, fixture.UserId, root, out var storage);
        return new AppDeletionService(fixture.Db, storage, fixture.Service,
            BackendRouteConfigTestFixture.CreateService(fixture.Db, blockedRoot));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AppDeletion_CleansAllAssignedTargetsBeforeStorageAndReleasesClaimsOnFailure(bool failStorage)
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        await ConfigureTargetsAsync(fixture);
        fixture.Commands.FailStorageCleanup = failStorage;
        await DeleteAppAsync(fixture, failStorage);
        Assert.That(fixture.Commands.Requests.Select(r => r.DeleteApplicationStorage), Is.EqualTo(new[] { false, false, true }));
        Assert.That(await fixture.Db.WebApps.AnyAsync(a => a.Id == fixture.App.Id), Is.EqualTo(failStorage));
        if (failStorage)
        {
            var targets = await fixture.Db.AppDeploymentTargets.AsNoTracking().Where(t => t.WebAppId == fixture.App.Id).ToListAsync();
            Assert.That(targets.All(t => t.Status != DeploymentTargetStatus.Deploying), Is.True);
            Assert.That((await fixture.Db.WebApps.AsNoTracking().SingleAsync(a => a.Id == fixture.App.Id)).DeletionClaimId, Is.Null);
        }
    }

    [Test]
    public async Task AppDeletion_RemovesItsActionSchedulesAndKeepsOtherApps()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var otherAppId = Guid.NewGuid();
        foreach (var appId in new[] { fixture.App.Id, otherAppId })
            fixture.Db.ActionSchedules.Add(new ActionSchedule
            {
                Id = Guid.NewGuid(), OwnerUserId = fixture.UserId, ApplicationId = appId, ActionKey = "backup",
                Name = "Nightly", IntervalSeconds = 300
            });
        await fixture.Db.SaveChangesAsync();

        await DeleteAppAsync(fixture, false);

        var remaining = await fixture.Db.ActionSchedules.AsNoTracking().Select(x => x.ApplicationId).ToListAsync();
        Assert.That(remaining, Is.EqualTo(new[] { otherAppId }));
    }

    [Test]
    public async Task AppDeletion_WhoseRunnerWasDeleted_RemovesTheAppWithoutRunnerCleanup()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: false);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        target.Status = DeploymentTargetStatus.Running;
        await fixture.Db.SaveChangesAsync();
        fixture.Db.Runners.Remove(await fixture.Db.Runners.SingleAsync(r => r.Id == runner.Id));
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();

        await DeleteAppAsync(fixture, false);

        Assert.That(await fixture.Db.WebApps.AnyAsync(a => a.Id == fixture.App.Id), Is.False);
        Assert.That(fixture.Commands.Requests, Is.Empty);
    }

    [Test]
    public async Task WholeAppCleanup_OfflineAssignedRunnerPreventsStorageDeletionEvenWithoutRuntime()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: false);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id));
        Assert.That(fixture.Commands.Requests, Is.Empty);
        Assert.That(await fixture.Db.WebApps.AnyAsync(a => a.Id == fixture.App.Id), Is.True);
    }

    [Test]
    public async Task WholeAppCleanup_RunnerThatLooksOnlineButDoesNotAnswer_FailsFastAndKeepsTheApp()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: true);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        fixture.Commands.RunnerStopsAnswering = true;

        var error = Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id));

        Assert.That(error!.Message, Does.Contain("did not answer"));
        Assert.That(await fixture.Db.WebApps.AnyAsync(a => a.Id == fixture.App.Id), Is.True);
        var saved = await fixture.Db.AppDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == target.Id);
        Assert.That(saved.CleanupPending, Is.True);
    }

    [Test]
    public async Task ADeletionThatRunsLate_NeverSaysThatNothingWasRemoved_AndDeletingAgainWorks()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: true);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        string Attempt(bool started)
        {
            fixture.Commands.RunnerStopsAnswering = true;
            fixture.Commands.RunnerHasStarted = started;
            return Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id))!.Message;
        }

        var untouched = AppDeploymentTargetRuntimeCleanupService.NothingRemovedText(target.Name);
        Assert.That(Attempt(started: false), Is.EqualTo(untouched));
        Assert.That(Attempt(started: false), Is.EqualTo(untouched));
        Assert.That(Attempt(started: true), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.MayStillFinishText));
        Assert.That(Attempt(started: true), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.PartlyRemovedText));
        Assert.That(Attempt(started: false), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.PartlyRemovedText));

        fixture.Commands.RunnerStopsAnswering = false;
        await fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id);
        Assert.That(fixture.Commands.Requests.Select(request => request.DeleteApplicationStorage), Is.EqualTo(new[] { false, true }));
        Assert.That((await fixture.Db.AppDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == target.Id)).CleanupPending, Is.False);
    }

    [Test]
    public async Task AnEnvironmentThatWasRemovedBefore_IsNotCalledUntouched_UntilItIsDeployedAgain()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: true);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        var claims = await fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id);
        await fixture.Service.ReleaseAppDeletionClaimsAsync(fixture.App.Id, claims);
        fixture.Commands.RunnerStopsAnswering = true;
        async Task<string> AttemptAsync(DateTimeOffset? deployedAt)
        {
            fixture.Db.ChangeTracker.Clear();
            var current = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.Id == target.Id);
            (current.CleanupPending, current.LastCleanupError, current.LastSuccessfulDeploymentAt) = (false, null, deployedAt);
            await fixture.Db.SaveChangesAsync();
            return Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id))!.Message;
        }

        Assert.That(await AttemptAsync(null), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.PartlyRemovedText));
        Assert.That(await AttemptAsync(DateTimeOffset.UtcNow.AddDays(-1)), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.PartlyRemovedText));
        Assert.That(await AttemptAsync(DateTimeOffset.UtcNow.AddMinutes(1)), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.NothingRemovedText(target.Name)));
    }

    [Test]
    public async Task TwoEnvironments_TheOneThatWasRemovedIsNotCalledUntouched()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        await AppDeploymentTargetTestScenarios.CreateRunningTargetAsync(fixture, "Staging", "staging");
        var runner = fixture.AddRunner(online: true);
        await foreach (var target in fixture.Db.AppDeploymentTargets.Where(t => t.WebAppId == fixture.App.Id).AsAsyncEnumerable())
            target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        fixture.Commands.BeforeSend = () => { fixture.Commands.RunnerStopsAnswering = true; return Task.CompletedTask; };
        string Attempt() => Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id))!.Message;

        Assert.That(Attempt(), Does.Contain("Nothing was removed from the environment"));
        Assert.That(fixture.Commands.Requests, Has.Count.EqualTo(1));
        Assert.That(Attempt(), Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.PartlyRemovedText));
    }

    [Test]
    public async Task TheDataStep_NeverSaysThatNothingWasRemoved()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: true);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        fixture.Commands.BeforeSend = () => { fixture.Commands.RunnerStopsAnswering = true; return Task.CompletedTask; };

        var error = Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id));

        Assert.That(fixture.Commands.Requests, Has.Count.EqualTo(1));
        Assert.That(error!.Message, Is.EqualTo(AppDeploymentTargetRuntimeCleanupService.PartlyRemovedText));
    }

    [Test]
    public async Task WholeAppCleanup_RunnerThatLooksOnlineButDoesNotAnswer_IsAbandonedWhenOperatorConfirmed()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: true);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        await fixture.Db.SaveChangesAsync();
        fixture.Commands.RunnerStopsAnswering = true;
        var skipped = new List<string>();

        await fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id, abandonOfflineRuntimes: true, skippedHostCleanup: skipped);

        Assert.That(skipped, Has.Count.EqualTo(1).And.Some.Contain("containers and data may remain"));
        var saved = await fixture.Db.AppDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == target.Id);
        Assert.That(saved.CleanupPending, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InterruptedDeletion_AbandonsOnlyOfflineRunnerAfterOperatorVerification(bool online)
    {
        await using var fixture = await AppDeletionRecoveryFixture.CreateAsync(online);
        await fixture.DeleteAsync(recover: true, abandonOfflineRuntimes: true);
        Assert.That(await fixture.Context.Db.WebApps.AnyAsync(a => a.Id == fixture.Context.App.Id), Is.False);
        Assert.That(fixture.Context.Commands.Requests.Count, Is.EqualTo(online ? 2 : 0));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FreshDeletion_AbandonsOnlyOfflineRunnerAndListsSkippedCleanup(bool online)
    {
        await using var fixture = await AppDeletionRecoveryFixture.CreateAsync(online);
        var app = await fixture.Context.Db.WebApps.SingleAsync(a => a.Id == fixture.Context.App.Id);
        app.DeletionClaimId = null;
        (await fixture.Context.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == app.Id)).Status = DeploymentTargetStatus.Running;
        await fixture.Context.Db.SaveChangesAsync();
        var skipped = new List<string>();

        await fixture.DeleteAsync(recover: false, abandonOfflineRuntimes: true, skippedHostCleanup: skipped);

        Assert.That(await fixture.Context.Db.WebApps.AnyAsync(a => a.Id == app.Id), Is.False);
        Assert.That(fixture.Context.Commands.Requests.Count, Is.EqualTo(online ? 2 : 0));
        Assert.That(skipped, online ? Is.Empty : Has.Count.EqualTo(1).And.Some.Contain("containers and data may remain"));
    }

    [Test]
    public async Task FreshDeletion_RunnerWithoutConnectionButRecentHeartbeat_IsSkippedAndAppDeleted()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        var runner = fixture.AddRunner(online: true);
        runner.ConnectionId = null;
        runner.LastHeartbeatAtUtc = DateTime.UtcNow;
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        target.Status = DeploymentTargetStatus.Running;
        await fixture.Db.SaveChangesAsync();
        var skipped = new List<string>();

        await fixture.Service.ClaimAndCleanupAppRuntimesAsync(fixture.App.Id, abandonOfflineRuntimes: true, skippedHostCleanup: skipped);

        Assert.That(fixture.Commands.Requests, Is.Empty);
        Assert.That(skipped, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task DeletionClaim_RejectsNewTargetAndDeploymentFromAnotherApiDuringCleanup()
    {
        await using var fixture = await AppDeploymentTargetManagementServiceTests.TestFixtureContext.CreateAsync(successfulCleanup: true);
        await ConfigureTargetsAsync(fixture);
        await using var replica = new ApplicationDbContext(fixture.ContextOptions);
        // Deliberately cache the app before deletion: admission must read durable state.
        await replica.WebApps.SingleAsync(app => app.Id == fixture.App.Id);
        var checks = 0;
        fixture.Commands.BeforeSend = async () =>
        {
            await AppDeletionAdmissionAssertions.AssertRejectedAsync(fixture, replica);
            checks++;
        };
        await DeleteAppAsync(fixture, false);
        Assert.That(checks, Is.EqualTo(3));
        Assert.That(await replica.WebApps.AnyAsync(app => app.Id == fixture.App.Id), Is.False);
    }

    private static async Task DeleteAppAsync(
        AppDeploymentTargetManagementServiceTests.TestFixtureContext fixture, bool failStorage)
    {
        var filesRoot = Path.Combine(Path.GetTempPath(), "app-deletion-test-" + Guid.NewGuid());
        AppAuthorizationTestServiceFactory.CreateAppsService(fixture.Db, fixture.UserId, filesRoot, out var storage);
        var deletion = new AppDeletionService(fixture.Db, storage, fixture.Service);
        try
        {
            if (failStorage)
                Assert.ThrowsAsync<AppDeploymentTargetConflictException>(() => deletion.DeleteResourcesAsync(fixture.App.Id, fixture.App, fixture.UserId));
            else await deletion.DeleteResourcesAsync(fixture.App.Id, fixture.App, fixture.UserId);
        }
        finally { if (Directory.Exists(filesRoot)) Directory.Delete(filesRoot, true); }
    }

    private static async Task ConfigureTargetsAsync(AppDeploymentTargetManagementServiceTests.TestFixtureContext fixture)
    {
        var runner = fixture.AddRunner(online: true);
        var target = await fixture.Db.AppDeploymentTargets.SingleAsync(t => t.WebAppId == fixture.App.Id);
        target.ExecutionRunnerId = runner.Id;
        var sibling = new AppDeploymentTarget { Id = Guid.NewGuid(), WebAppId = fixture.App.Id,
            Name = "Second", Slug = "second", ExecutionRunnerId = runner.Id };
        fixture.Db.AppDeploymentTargets.Add(sibling);
        await fixture.Db.SaveChangesAsync();
    }
}
