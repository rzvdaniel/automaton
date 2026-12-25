using System.Security.Claims;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public class UserHardDeleteMembershipTests
{
    [Test]
    public async Task RemovedProjectMember_DoesNotBlockAndIsRemoved()
    {
        await using var db = UsersServiceAuditTests.CreateDbContext();
        var (service, user) = await Arrange(db);
        var project = AddProject(db, AddOwner(db), active: true);
        AddMember(db, project, user.Id, active: false);
        await db.SaveChangesAsync();

        await service.DeleteAsync(user.Id, Guid.NewGuid(), CancellationToken.None);

        Assert.That(await db.ProjectMembers.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task MemberOfDeletedProject_DoesNotBlockAndIsRemoved()
    {
        await using var db = UsersServiceAuditTests.CreateDbContext();
        var (service, user) = await Arrange(db);
        var project = AddProject(db, AddOwner(db), active: false);
        AddMember(db, project, user.Id, active: true);
        await db.SaveChangesAsync();

        await service.DeleteAsync(user.Id, Guid.NewGuid(), CancellationToken.None);

        Assert.That(await db.ProjectMembers.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ActiveMemberOfActiveProject_StillBlocks()
    {
        await using var db = UsersServiceAuditTests.CreateDbContext();
        var (service, user) = await Arrange(db);
        var project = AddProject(db, AddOwner(db), active: true);
        AddMember(db, project, user.Id, active: true);
        await db.SaveChangesAsync();

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DeleteAsync(user.Id, Guid.NewGuid(), CancellationToken.None));

        Assert.That(ex!.Message, Does.Contain("1 project memberships"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OwnerOfProject_StillBlocks(bool projectActive)
    {
        await using var db = UsersServiceAuditTests.CreateDbContext();
        var (service, user) = await Arrange(db);
        AddProject(db, user.Id, projectActive);
        await db.SaveChangesAsync();

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DeleteAsync(user.Id, Guid.NewGuid(), CancellationToken.None));

        Assert.That(ex!.Message, Does.Contain("1 owned projects"));
    }

    [Test]
    public async Task RemovedOrganizationMember_DoesNotBlockAndIsRemoved()
    {
        await using var db = UsersServiceAuditTests.CreateDbContext();
        var (service, user) = await Arrange(db);
        var organization = new Organization { Id = Guid.NewGuid(), Name = "Org", OwnerId = AddOwner(db), IsActive = true };
        db.Organizations.Add(organization);
        db.OrganizationMembers.Add(new OrganizationMember
        {
            Id = Guid.NewGuid(), OrganizationId = organization.Id, UserId = user.Id, IsActive = false
        });
        await db.SaveChangesAsync();

        await service.DeleteAsync(user.Id, Guid.NewGuid(), CancellationToken.None);

        Assert.That(await db.OrganizationMembers.CountAsync(), Is.Zero);
    }

    private static async Task<(UserHardDeleteService Service, ApplicationUser User)> Arrange(ApplicationDbContext db)
    {
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            Email = "member@automaton.test",
            UserName = "member@automaton.test",
            PublicUsername = "member-user",
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Test"))
            }
        };
        var audit = new AuditEventService(db, new UserContextService(accessor), accessor);
        return (new UserHardDeleteService(new DbUserManager(db, user), db, audit), user);
    }

    private static Guid AddOwner(ApplicationDbContext db)
    {
        var id = Guid.NewGuid();
        db.Users.Add(new ApplicationUser
        {
            Id = id,
            Email = $"{id:N}@automaton.test",
            UserName = $"{id:N}@automaton.test",
            PublicUsername = $"owner-{id:N}",
            SecurityStamp = Guid.NewGuid().ToString("N")
        });
        return id;
    }

    private static Project AddProject(ApplicationDbContext db, Guid ownerId, bool active)
    {
        var project = new Project { Id = Guid.NewGuid(), Name = "p" + Guid.NewGuid().ToString("N"), OwnerId = ownerId, IsActive = active };
        db.Projects.Add(project);
        return project;
    }

    private static void AddMember(ApplicationDbContext db, Project project, Guid userId, bool active) =>
        db.ProjectMembers.Add(new ProjectMember { ProjectId = project.Id, UserId = userId, IsActive = active });

    private sealed class DbUserManager(ApplicationDbContext db, ApplicationUser user) : UserManager<ApplicationUser>(
        new Microsoft.AspNetCore.Identity.EntityFrameworkCore.UserOnlyStore<ApplicationUser, ApplicationDbContext, Guid>(db),
        Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
        new PasswordHasher<ApplicationUser>(),
        [],
        [],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        new EmptyServiceProvider(),
        NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public override Task<ApplicationUser?> FindByIdAsync(string userId) =>
            Task.FromResult<ApplicationUser?>(user.Id.ToString() == userId ? user : null);

        public override async Task<IdentityResult> DeleteAsync(ApplicationUser target)
        {
            db.Users.Remove(target);
            await db.SaveChangesAsync();
            return IdentityResult.Success;
        }
    }
}
