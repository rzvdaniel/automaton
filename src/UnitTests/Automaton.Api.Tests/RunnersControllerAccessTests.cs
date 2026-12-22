using System.Security.Claims;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Automaton.Api.Tests;

/// <summary>Someone who may not change a Runner gets a refusal, not a server error.</summary>
[TestFixture]
public sealed class RunnersControllerAccessTests
{
    [Test]
    public async Task AStrangerUpdatingSomeoneElsesRunnerIsRefused()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var stranger = Guid.NewGuid();
        var users = AppAuthorizationTestData.CreateUserContextService(stranger);
        var service = new RunnerService(db, users, new ResourceAuthorizationService(db, users),
            runnerDeletionService: null!, connectionSessionService: null!, runnerQueryService: null!,
                    connectionLifecycleService: null!);

        var result = await new RunnersController(service, Microsoft.Extensions.Options.Options.Create(new Automaton.Api.Config.HostedRunnerOptions()))
            .Put(Guid.NewGuid(), new Automaton.Api.Models.UpdateRunnerRequest { Name = "renamed" }, default);

        Assert.That(result, Is.TypeOf<ForbidResult>());
    }

    [TestCase(nameof(ApiKeyScope.Runner), false)]
    [TestCase(nameof(ApiKeyScope.Developer), true)]
    [TestCase(null, true)]
    public async Task ARunnerSeesAndChangesOnlyItself_WhileItsOwnerMayAll(string? keyScope, bool mayAll)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        Guid owner = Guid.NewGuid(), key = Guid.NewGuid();
        var own = AddRunner(db, owner, "own", key);
        var other = AddRunner(db, owner, "other", Guid.NewGuid());
        await db.SaveChangesAsync();
        var users = AppAuthorizationTestData.CreateUserContextService(owner);
        var authorization = new ResourceAuthorizationService(db, users);
        var sessions = new RunnerConnectionSessionService(db, null!, users);
        var service = new RunnerService(db, users, authorization, null!, sessions, new RunnerQueryService(db, authorization, users, sessions), null!);
        Claim[] claims = keyScope is null ? [] : [new("api_key_scope", keyScope), new("api_key_id", key.ToString())];
        var controller = new RunnersController(service, Microsoft.Extensions.Options.Options.Create(new Automaton.Api.Config.HostedRunnerOptions()))
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity(claims, "test")) } }
        };

        var listed = (IEnumerable<RunnerDetails>)((OkObjectResult)(await controller.Get(null, default)).Result!).Value!;
        Assert.That(listed.Select(runner => runner.Id), Is.EquivalentTo(mayAll ? new[] { own, other } : [own]));
        Assert.That((await controller.GetByName("own", default)).Result, Is.TypeOf<OkObjectResult>());
        Assert.That((await controller.GetByName("other", default)).Result, mayAll ? Is.TypeOf<OkObjectResult>() : Is.TypeOf<NotFoundResult>());
        Assert.That(await controller.Put(own, new Automaton.Api.Models.UpdateRunnerRequest { Name = "own" }, default), Is.TypeOf<NoContentResult>());
        Assert.That(await controller.Put(other, new Automaton.Api.Models.UpdateRunnerRequest { Name = "renamed" }, default), mayAll ? Is.TypeOf<NoContentResult>() : Is.TypeOf<ForbidResult>());
    }

    private static Guid AddRunner(ApplicationDbContext db, Guid owner, string name, Guid keyId)
    {
        var runner = new Runner { Id = Guid.NewGuid(), Name = name, ApiKeyId = keyId, Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement };
        db.Runners.Add(runner);
        db.RunnerUsers.Add(new RunnerUser { RunnerId = runner.Id, UserId = owner });
        return runner.Id;
    }

    [TestCase("owner", true)]
    [TestCase("ProjectAdmin", false)]
    [TestCase("Developer", false)]
    [TestCase("stranger", false)]
    public async Task OnlyTheRunnersOwnerMayChangeIt(string who, bool allowed)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        Guid runner = Guid.NewGuid(), project = Guid.NewGuid(), owner = Guid.NewGuid(), user = who == "owner" ? owner : Guid.NewGuid();
        db.RunnerUsers.Add(new Automaton.Api.Entities.RunnerUser { RunnerId = runner, UserId = owner });
        db.ProjectRunners.Add(new Automaton.Api.Entities.ProjectRunner { ProjectId = project, RunnerId = runner });
        if (Enum.TryParse<Automaton.Api.Enums.ProjectRole>(who, out var role))
            db.ProjectMembers.Add(new Automaton.Api.Entities.ProjectMember
            {
                ProjectId = project, UserId = user, Role = role, JoinedAt = DateTime.UtcNow, IsActive = true
            });
        await db.SaveChangesAsync();

        var users = AppAuthorizationTestData.CreateUserContextService(user);
        Assert.That(await new ResourceAuthorizationService(db, users).CanUpdateRunnerAsync(runner, user), Is.EqualTo(allowed));
    }

    private const string Image = "ghcr.io/rzvdaniel/automaton-runner@sha256:9c03fb8f4b85f227ed741fd7e5e51e0fddc64a9a700725900ce8ca4ffd226338";

    [TestCase("owner", true)]
    [TestCase("ProjectAdmin", false)]
    [TestCase("stranger", false)]
    public async Task TheOwnerUpgradesARunnerThatAnActiveProjectShares(string who, bool allowed)
    {
        var (db, runner, project, owner) = await SharedRunnerAsync(projectActive: true);
        var user = who == "owner" ? owner : Guid.NewGuid();
        if (who == "ProjectAdmin")
        {
            db.ProjectMembers.Add(new Automaton.Api.Entities.ProjectMember
            {
                ProjectId = project, UserId = user, Role = Automaton.Api.Enums.ProjectRole.ProjectAdmin, JoinedAt = DateTime.UtcNow, IsActive = true
            });
            await db.SaveChangesAsync();
        }
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var upgrade = new RunnerUpgradeService(db, new ResourceAuthorizationService(db, users), new FakeRunner(),
            Microsoft.Extensions.Options.Options.Create(new Automaton.Api.Config.HostedRunnerOptions { DockerImage = Image }));

        if (allowed)
            Assert.That((await upgrade.PrepareAsync(runner, default)).UpgradeCommand, Does.Contain(runner.ToString("D")));
        else
            Assert.ThrowsAsync<UnauthorizedAccessException>(() => upgrade.PrepareAsync(runner, default));
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task OnlyActiveProjectsKeepTheOwnerFromDeletingTheRunner(bool projectActive, bool canDelete)
    {
        var (db, runner, _, owner) = await SharedRunnerAsync(projectActive);
        var users = AppAuthorizationTestData.CreateUserContextService(owner);
        Assert.That(await new ResourceAuthorizationService(db, users).CanDeleteRunnerAsync(runner, owner), Is.EqualTo(canDelete));
    }

    [Test]
    public async Task ADeletedProjectStopsSharingItsRunnerUntilItIsReactivated()
    {
        var (db, runner, project, owner) = await SharedRunnerAsync(projectActive: true);
        var member = Guid.NewGuid();
        db.ProjectMembers.Add(new Automaton.Api.Entities.ProjectMember
        {
            ProjectId = project, UserId = member, Role = Automaton.Api.Enums.ProjectRole.Developer, JoinedAt = DateTime.UtcNow, IsActive = true
        });
        await db.SaveChangesAsync();
        var ownerContext = AppAuthorizationTestData.CreateUserContextService(owner);
        var projects = new ProjectService(db, ownerContext, new ResourceAuthorizationService(db, ownerContext), new NoAudit());
        var access = new ResourceAuthorizationService(db, ownerContext);
        Assert.That(await access.CanAccessRunnerAsync(runner, member), Is.True);

        Assert.That(await projects.DeleteProjectAsync(project), Is.True);
        Assert.Multiple(async () =>
        {
            Assert.That(await access.CanAccessRunnerAsync(runner, member), Is.False, "a deleted project shares nothing");
            Assert.That(await access.GetAccessibleRunnersQuery(member).AnyAsync(item => item.Id == runner), Is.False);
            Assert.That(await new ResourceAuthorizationService(db, ownerContext).CanDeleteRunnerAsync(runner, owner), Is.True);
        });

        (await db.Projects.SingleAsync(item => item.Id == project)).IsActive = true;
        await db.SaveChangesAsync();
        Assert.That(await access.CanAccessRunnerAsync(runner, member), Is.True, "reactivation brings the Runner back");
    }

    private static async Task<(Automaton.Api.Data.ApplicationDbContext Db, Guid Runner, Guid Project, Guid Owner)> SharedRunnerAsync(bool projectActive)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        Guid runner = Guid.NewGuid(), project = Guid.NewGuid(), owner = Guid.NewGuid();
        db.Runners.Add(new Automaton.Api.Entities.Runner
        {
            Id = runner, Name = "Shared", Purpose = Automaton.Core.Enums.RunnerPurposes.Managed, ConnectionId = "c", Status = "online",
            InstallationId = $"sh_{Guid.NewGuid():N}"
        });
        db.Projects.Add(new Automaton.Api.Entities.Project { Id = project, Name = "shared", DisplayName = "Shared", OwnerId = owner, IsActive = projectActive });
        db.RunnerUsers.Add(new Automaton.Api.Entities.RunnerUser { RunnerId = runner, UserId = owner });
        db.ProjectRunners.Add(new Automaton.Api.Entities.ProjectRunner { ProjectId = project, RunnerId = runner });
        await db.SaveChangesAsync();
        return (db, runner, project, owner);
    }

    private sealed class NoAudit : Automaton.Api.Services.Interfaces.IAuditEventService
    {
        public Task WriteAsync(Automaton.Api.Models.AuditEventWriteRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task WriteAsync(string action, string entityType, Guid? entityId, string message, object? metadata = null,
            string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
