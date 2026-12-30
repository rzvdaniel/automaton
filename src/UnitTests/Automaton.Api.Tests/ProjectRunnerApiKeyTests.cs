using System.Security.Claims;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Core.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

public sealed class ProjectRunnerApiKeyTests
{
    [Test]
    public async Task OwnerCanAddListAndRemoveOwnRunner()
    {
        var (db, project, owner, runner) = Setup();
        var controller = Controller(db, owner);

        Assert.That((await controller.AddRunnerToProject(project, runner)).Result, Is.TypeOf<OkObjectResult>());
        Assert.That((await controller.ListProjectRunners(project)).Result, Is.TypeOf<OkObjectResult>());
        Assert.That(await controller.RemoveRunnerFromProject(project, runner), Is.TypeOf<NoContentResult>());
        Assert.That(await db.ProjectRunners.AnyAsync(link => link.ProjectId == project && link.RunnerId == runner), Is.False);
    }

    [Test]
    public async Task NonmemberCannotAddRunnerAndOtherUsersRunnerIsHidden()
    {
        var (db, project, owner, runner) = Setup();
        var stranger = Guid.NewGuid();
        Assert.That((await Controller(db, stranger).AddRunnerToProject(project, runner)).Result, Is.TypeOf<ForbidResult>());
        db.RunnerUsers.Remove(db.RunnerUsers.Single(link => link.RunnerId == runner));
        db.RunnerUsers.Add(new RunnerUser { RunnerId = runner, UserId = stranger });
        await db.SaveChangesAsync();

        Assert.That((await Controller(db, owner).AddRunnerToProject(project, runner)).Result, Is.TypeOf<NotFoundObjectResult>());
        Assert.That(await db.ProjectRunners.AnyAsync(), Is.False);
    }

    [Test]
    public async Task RemovingARunnerRemovesTheRoutesOfItsApps()
    {
        var (db, project, owner, runner) = Setup();
        await AddDeployedAppAsync(db, project, owner, runner);
        var root = BackendRouteConfigTestFixture.CreateTempDirectory();
        await BackendRouteConfigTestFixture.CreateService(db, root).RefreshAsync();
        var routeFile = Path.Combine(root, "managed-runtime-routes.yml");
        Assert.That(File.Exists(routeFile), Is.True);

        Assert.That(await Controller(db, owner, root).RemoveRunnerFromProject(project, runner), Is.TypeOf<NoContentResult>());

        Assert.That(File.Exists(routeFile), Is.False);
    }

    [Test]
    public async Task ARunnerIsRemovedAlsoWhenTheRoutesCannotBeWritten()
    {
        var (db, project, owner, runner) = Setup();
        await AddDeployedAppAsync(db, project, owner, runner);
        var notADirectory = Path.Combine(BackendRouteConfigTestFixture.CreateTempDirectory(), "file");
        await File.WriteAllTextAsync(notADirectory, "");
        db.WebApps.Add(DeployedApp(runner));
        await db.SaveChangesAsync();

        Assert.That(await Controller(db, owner, notADirectory).RemoveRunnerFromProject(project, runner), Is.TypeOf<NoContentResult>());

        Assert.That(await db.ProjectRunners.AnyAsync(), Is.False);
    }

    private static async Task AddDeployedAppAsync(ApplicationDbContext db, Guid project, Guid owner, Guid runner)
    {
        await Controller(db, owner).AddRunnerToProject(project, runner);
        var app = DeployedApp(runner);
        app.ProjectId = project;
        db.WebApps.Add(app);
        await db.SaveChangesAsync();
    }

    private static WebApp DeployedApp(Guid runner)
    {
        var id = Guid.NewGuid();
        var target = AppDeploymentTarget.CreateDefault(id, runner);
        target.GenericRuntimeDeployed = true;
        return new WebApp { Id = id, Name = "app", Summary = "", Description = "", Definition = "{}",
            ApplicationContractJson = BackendRouteConfigTestFixture.GenericRuntimeContractJson(),
            Created = DateTime.UtcNow, Updated = DateTime.UtcNow, DeploymentTargets = { target } };
    }

    private static (ApplicationDbContext Db, Guid Project, Guid Owner, Guid Runner) Setup()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var project = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var runner = Guid.NewGuid();
        db.Projects.Add(AppAuthorizationTestData.CreateProject(project, owner, "runner-project"));
        db.ProjectMembers.Add(new ProjectMember { ProjectId = project, UserId = owner,
            Role = ProjectRole.ProjectAdmin, JoinedAt = DateTime.UtcNow, IsActive = true });
        db.Runners.Add(new Runner { Id = runner, Name = "runner", Purpose = RunnerPurposes.Managed,
            ApplicationProfile = RunnerApplicationProfiles.MachineManagement, Status = "Online" });
        db.RunnerUsers.Add(new RunnerUser { RunnerId = runner, UserId = owner });
        db.SaveChanges();
        return (db, project, owner, runner);
    }

    private static ProjectResourcesController Controller(ApplicationDbContext db, Guid userId, string? routeRoot = null)
    {
        var user = AppAuthorizationTestData.CreateUserContextService(userId);
        var audit = new NoAudit();
        var authorization = new ProjectResourceAuthorizationService(db, audit);
        var service = new ProjectResourceService(db, user, authorization,
            new ProjectCredentialResourceService(db, authorization, audit), audit,
            BackendRouteConfigTestFixture.CreateService(db, routeRoot ?? BackendRouteConfigTestFixture.CreateTempDirectory()));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"));
        return new ProjectResourcesController(service, NullLogger<ProjectResourcesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } }
        };
    }

    private sealed class NoAudit : IAuditEventService
    {
        public Task WriteAsync(AuditEventWriteRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task WriteAsync(string action, string entityType, Guid? entityId, string message,
            object? metadata = null, string outcome = "Success", bool failOnError = false,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
