using Microsoft.Extensions.DependencyInjection;
using MediatR;
using System.Security.Claims;
using System.Text;
using Automaton.Api.Application.Commands;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Middleware;
using Automaton.Api.Constants;
using Automaton.Api.Controllers;
using Automaton.Api.Controllers.Admin;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Automaton.Api.Tests;

/// <summary>Administrators add users by invitation (emailed one-time link) or by creating them with a password.</summary>
[TestFixture]
public sealed class AdminUserProvisioningServiceTests
{
    [Test]
    public async Task CreatedUserCanSignInWithTheGeneratedPasswordShownOnce()
    {
        var fixture = await Fixture.CreateAsync();

        var created = await fixture.Service.CreateAsync(new AdminCreateUserRequest("Tester@Example.com"), false, default);

        var user = await fixture.Users.FindByIdAsync(created.UserId.ToString());
        Assert.Multiple(async () =>
        {
            Assert.That(created.GeneratedPassword, Has.Length.EqualTo(20));
            Assert.That(await fixture.Users.CheckPasswordAsync(user!, created.GeneratedPassword!), Is.True);
            Assert.That(user!.EmailConfirmed, Is.True);
            Assert.That(user.RegistrationProvider, Is.EqualTo(RegistrationProviders.AdminCreated));
            Assert.That(await fixture.Users.IsInRoleAsync(user, UserRole.Administrator), Is.False);
            Assert.That(fixture.Email.Sent, Is.Empty, "creating a user sends no email");
            var audit = await fixture.Db.AuditEvents.SingleAsync();
            Assert.That(audit.EventType, Is.EqualTo(AuditEventTypes.UserCreatedByAdministrator));
            Assert.That(audit.MetadataJson, Does.Not.Contain(created.GeneratedPassword!));
        });
    }

    [Test]
    public async Task AnEasyPasswordIsRefusedWithAMessageThePersonSees()
    {
        var fixture = await Fixture.CreateAsync();

        var created = Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.CreateAsync(
            new AdminCreateUserRequest("x@example.com", "Ana Popescu", "AnaPopescu123!"), false, default));
        var signUp = Assert.ThrowsAsync<PasswordChangeRejectedException>(() => fixture.UsersService.CreateUser(
            new ApplicationUser { UserName = "y@example.com", Email = "y@example.com", PublicUsername = "y", Name = "Y" }, "Password123!"));

        Assert.That(created!.Message, Does.Contain("easy to guess"));
        Assert.That(signUp!.Message, Does.StartWith("This password is easy to guess."));
    }

    [Test]
    public async Task CreatedUserMustChooseANewPasswordBeforeTheClaimIsDropped()
    {
        var fixture = await Fixture.CreateAsync();
        var created = await fixture.Service.CreateAsync(new AdminCreateUserRequest("first@example.com", Password: "Given-Pass-123"), false, default);
        var user = (await fixture.Users.FindByIdAsync(created.UserId.ToString()))!;
        Assert.That(user.MustChangePassword, Is.True, "on by default for real people");
        Assert.That(PasswordChangeRequirement.ClaimsFor(user), Does.ContainKey(PasswordChangeRequirement.ClaimType));

        Assert.ThrowsAsync<PasswordChangeRejectedException>(() => fixture.UsersService.UpdatePassword(user.Id, "Given-Pass-123", "Given-Pass-123"));
        await fixture.UsersService.UpdatePassword(user.Id, "Given-Pass-123", "Own-Pass-456");

        user = (await fixture.Users.FindByIdAsync(created.UserId.ToString()))!;
        Assert.Multiple(async () =>
        {
            Assert.That(user.MustChangePassword, Is.False);
            Assert.That(PasswordChangeRequirement.ClaimsFor(user), Is.Empty);
            Assert.That(await fixture.Users.CheckPasswordAsync(user, "Own-Pass-456"), Is.True);
            Assert.That(await fixture.Db.AuditEvents.CountAsync(e => e.EventType == AuditEventTypes.UserFirstSignInCompleted), Is.EqualTo(1));
            Assert.That((await fixture.Db.AuditEvents.SingleAsync(e => e.EventType == AuditEventTypes.UserCreatedByAdministrator)).MetadataJson,
                Does.Contain("\"changeAtFirstSignIn\":true"));
        });
    }

    [Test]
    public async Task TestAccountsCanSkipThePasswordChange()
    {
        var fixture = await Fixture.CreateAsync();
        var created = await fixture.Service.CreateAsync(
            new AdminCreateUserRequest("e2e@example.com", Password: "Given-Pass-123", MustChangePassword: false), false, default);
        var user = (await fixture.Users.FindByIdAsync(created.UserId.ToString()))!;
        Assert.That(user.MustChangePassword, Is.False);
        Assert.That(PasswordChangeRequirement.ClaimsFor(user), Is.Empty);
    }

    [Test]
    public async Task ChosenPasswordIsKeptAndNotReturned()
    {
        var fixture = await Fixture.CreateAsync();
        var created = await fixture.Service.CreateAsync(new AdminCreateUserRequest("chosen@example.com", "Chosen", "Chosen-Pass-123"), false, default);
        var user = await fixture.Users.FindByIdAsync(created.UserId.ToString());
        Assert.That(created.GeneratedPassword, Is.Null);
        Assert.That(await fixture.Users.CheckPasswordAsync(user!, "Chosen-Pass-123"), Is.True);
        Assert.That(user!.Name, Is.EqualTo("Chosen"));
    }

    [Test]
    public async Task InvitedUserSetsThePasswordOnceFromTheEmailedLink()
    {
        var fixture = await Fixture.CreateAsync();

        var invited = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com", "Person"), "Admin", false, default);

        var user = await fixture.Users.FindByIdAsync(invited.UserId.ToString());
        Assert.That(invited.InvitationSent, Is.True);
        Assert.That(await fixture.Users.HasPasswordAsync(user!), Is.False);
        Assert.That(user!.EmailConfirmed, Is.False);
        var email = fixture.Email.Sent.Single();
        Assert.That(email.Template, Is.EqualTo(AdminUserProvisioningService.InvitationTemplate));
        var link = new Uri(email.Variables["SetupPasswordUrl"]);
        Assert.That(link.AbsolutePath, Is.EqualTo("/reset-password"));
        var query = QueryHelpers.ParseQuery(link.Fragment.TrimStart('#'));
        Assert.That((string?)query["create"], Is.EqualTo("true"));

        // The Studio page posts the code to the reset endpoint, which this mirrors.
        var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(query["code"]!));
        await fixture.UsersService.ResetPasswordAsync(user.Id, token, "Fresh-Pass-123");

        user = await fixture.Users.FindByIdAsync(invited.UserId.ToString());
        Assert.That(await fixture.Users.CheckPasswordAsync(user!, "Fresh-Pass-123"), Is.True);
        Assert.That(user!.EmailConfirmed, Is.True, "setting the password from the emailed link proves the address");
        Assert.ThrowsAsync<InvalidResetLinkException>(() => fixture.UsersService.ResetPasswordAsync(user.Id, token, "Again-Pass-123"),
            "the link works only once");
    }

    [Test]
    public async Task ResetWithAnUnknownEmailLooksLikeABadLinkAndSendsNothing()
    {
        var fixture = await Fixture.CreateAsync();

        var ex = Assert.ThrowsAsync<InvalidResetLinkException>(() => fixture.ResetHandler().Handle(
            new ResetUserPasswordCommand("nobody@example.com", "Fresh-Pass-123", WebEncoders.Base64UrlEncode("x"u8.ToArray())), default));

        Assert.That(FilterResult(ex!).StatusCode, Is.EqualTo(400));
        Assert.That(fixture.Email.Sent, Is.Empty);
    }

    [Test]
    public async Task ResetSucceedsAndTheNewPasswordWorksWhenEmailIsNotConfigured()
    {
        var fixture = await Fixture.CreateAsync(emailThrows: true);
        var invited = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com", "Person"), "Admin", false, default);
        var user = await fixture.Users.FindByIdAsync(invited.UserId.ToString());
        var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await LinkTokenAsync(fixture, user!)));

        await fixture.ResetHandler().Handle(new ResetUserPasswordCommand("person@example.com", "Fresh-Pass-123", code), default);

        user = await fixture.Users.FindByIdAsync(invited.UserId.ToString());
        Assert.That(await fixture.Users.CheckPasswordAsync(user!, "Fresh-Pass-123"), Is.True);
    }

    [Test]
    public async Task RecentActivityIsSkippedForAnAnonymousRequest()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var anonymous = new UserContextService(new FixedHttpContextAccessor { HttpContext = new DefaultHttpContext() });
        var service = new RecentActivityService(db, anonymous);

        await service.LogActivityAsync(Automaton.Core.Enums.ActivityType.FlowCreated, "Flow");

        Assert.That(await db.RecentActivities.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ResetWithAWeakPasswordIsRejectedWithTheRuleMessages()
    {
        var fixture = await Fixture.CreateAsync();
        var invited = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com", "Person"), "Admin", false, default);
        var link = new Uri(fixture.Email.Sent.Single().Variables["SetupPasswordUrl"]);
        var code = (string)QueryHelpers.ParseQuery(link.Fragment.TrimStart('#'))["code"]!;

        var ex = Assert.ThrowsAsync<PasswordChangeRejectedException>(() => fixture.ResetHandler().Handle(
            new ResetUserPasswordCommand("person@example.com", "short", code), default));

        Assert.That(FilterResult(ex!).StatusCode, Is.EqualTo(400));
        Assert.That(ex!.Message, Does.Contain("at least 8"));
        var user = await fixture.Users.FindByIdAsync(invited.UserId.ToString());
        Assert.That(await fixture.Users.HasPasswordAsync(user!), Is.False);
    }

    private static async Task<(ApplicationUser Admin, string Token)> AdminWithLinkAsync(Fixture fixture, DateTimeOffset? now = null)
    {
        var created = await fixture.Service.CreateAsync(new AdminCreateUserRequest("owner@example.com", Password: "Generated-Pass-1", Administrator: true), true, default);
        var admin = (await fixture.Users.FindByIdAsync(created.UserId.ToString()))!;
        return (admin, await LinkTokenAsync(fixture, admin, now));
    }

    private static async Task<string> LinkTokenAsync(Fixture fixture, ApplicationUser admin, DateTimeOffset? now = null)
    {
        var (url, _) = await OneTimePasswordLink.CreateAsync(fixture.Users, admin, "https://studio.example.com", now ?? DateTimeOffset.UtcNow);
        return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode((string)QueryHelpers.ParseQuery(new Uri(url).Fragment.TrimStart('#'))["code"]!));
    }

    [Test]
    public async Task PasswordLinkSetsTheOwnPasswordOnceAndTheGeneratedOneStopsWorking()
    {
        var fixture = await Fixture.CreateAsync();
        var (admin, token) = await AdminWithLinkAsync(fixture);
        Assert.That(await fixture.Users.CheckPasswordAsync(admin, "Generated-Pass-1"), Is.True);

        await fixture.UsersService.ResetPasswordAsync(admin.Id, token, "Own-Pass-456");

        admin = (await fixture.Users.FindByIdAsync(admin.Id.ToString()))!;
        Assert.Multiple(async () =>
        {
            Assert.That(await fixture.Users.CheckPasswordAsync(admin, "Own-Pass-456"), Is.True);
            Assert.That(await fixture.Users.CheckPasswordAsync(admin, "Generated-Pass-1"), Is.False);
            Assert.That(admin.MustChangePassword, Is.False, "the link was the password change");
        });
        Assert.ThrowsAsync<InvalidResetLinkException>(() => fixture.UsersService.ResetPasswordAsync(admin.Id, token, "Again-Pass-789"),
            "the link works only once");
    }

    [Test]
    public async Task PasswordLinkExpiresAfterThirtyMinutes()
    {
        var fixture = await Fixture.CreateAsync();
        var (admin, token) = await AdminWithLinkAsync(fixture, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31));

        var ex = Assert.ThrowsAsync<InvalidResetLinkException>(() => fixture.UsersService.ResetPasswordAsync(admin.Id, token, "Own-Pass-456"));

        Assert.That(ex!.Reason, Is.EqualTo("expired"));
        Assert.That(await fixture.Users.CheckPasswordAsync(admin, "Generated-Pass-1"), Is.True, "nothing changed");
    }

    [Test]
    public async Task PasswordLinkWithAWrongTokenIsRejected()
    {
        var fixture = await Fixture.CreateAsync();
        var (admin, _) = await AdminWithLinkAsync(fixture);

        Assert.ThrowsAsync<InvalidResetLinkException>(() => fixture.UsersService.ResetPasswordAsync(admin.Id, "not-the-token", "Own-Pass-456"));

        Assert.That(await fixture.Users.CheckPasswordAsync(admin, "Generated-Pass-1"), Is.True);
    }

    [Test]
    public async Task ANewPasswordLinkVoidsTheEarlierOne()
    {
        var fixture = await Fixture.CreateAsync();
        var (admin, first) = await AdminWithLinkAsync(fixture);
        var second = await LinkTokenAsync(fixture, admin);

        Assert.ThrowsAsync<InvalidResetLinkException>(() => fixture.UsersService.ResetPasswordAsync(admin.Id, first, "Own-Pass-456"));
        await fixture.UsersService.ResetPasswordAsync(admin.Id, second, "Own-Pass-456");
    }

    [Test]
    public async Task OnlyARequestWithTheSetupTokenGetsALinkAndOnlyForAnAdministrator()
    {
        var fixture = await Fixture.CreateAsync();
        var (admin, _) = await AdminWithLinkAsync(fixture);
        await fixture.Service.CreateAsync(new AdminCreateUserRequest("plain@example.com", Password: "Plain-Pass-123"), false, default);
        InstallController Controller(string? token)
        {
            var controller = new InstallController(null!, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Bootstrap:Token"] = "server-token" }).Build(),
                new InstallationTestFixture.SetupEnvironment(), fixture.Db, null!, fixture.Audit)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            if (token is not null) controller.Request.Headers[InstallationSetupAccess.HeaderName] = token;
            return controller;
        }

        Task<IActionResult> Ask(string? token, string email) => Controller(token).CreatePasswordLink(
            new PasswordLinkRequest(email), fixture.Users, fixture.Configuration, default);

        Assert.Multiple(async () =>
        {
            Assert.That((await Ask(null, "owner@example.com") as ObjectResult)!.StatusCode, Is.EqualTo(403));
            Assert.That((await Ask("wrong", "owner@example.com") as ObjectResult)!.StatusCode, Is.EqualTo(403));
            Assert.That(await Ask("server-token", "plain@example.com"), Is.InstanceOf<NotFoundObjectResult>(), "not an administrator");
            Assert.That(await Ask("server-token", "nobody@example.com"), Is.InstanceOf<NotFoundObjectResult>());
            var ok = (await Ask("server-token", admin.Email!) as OkObjectResult)!.Value as PasswordLinkResponse;
            Assert.That(ok!.Url, Does.StartWith("https://studio.example.com/reset-password#"));
            Assert.That(await fixture.Db.AuditEvents.CountAsync(e => e.EventType == AuditEventTypes.OneTimeLinkCreated), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PasswordLinkAcceptsTheRotatedFileValueAndNotThePrintedToken()
    {
        var fixture = await Fixture.CreateAsync();
        var (admin, _) = await AdminWithLinkAsync(fixture);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "printed-token\n");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Bootstrap:TokenFile"] = path, ["Bootstrap:Token"] = "printed-token" }).Build();
            InstallationSetupAccess.Rotate(configuration);
            var current = File.ReadAllText(path).Trim();

            async Task<IActionResult> Ask(string token)
            {
                var controller = new InstallController(null!, configuration, new InstallationTestFixture.SetupEnvironment(), fixture.Db, null!, fixture.Audit)
                { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
                controller.Request.Headers[InstallationSetupAccess.HeaderName] = token;
                return await controller.CreatePasswordLink(new PasswordLinkRequest(admin.Email), fixture.Users, fixture.Configuration, default);
            }

            Assert.That((await Ask("printed-token") as ObjectResult)!.StatusCode, Is.EqualTo(403));
            Assert.That(await Ask(current), Is.InstanceOf<OkObjectResult>());
        }
        finally { File.Delete(path); }
    }

    private static ObjectResult FilterResult(Exception exception)
    {
        var context = new Microsoft.AspNetCore.Mvc.Filters.ExceptionContext(
            new ActionContext(new DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()), [])
        { Exception = exception };
        new GlobalExceptionFilter(NullLogger<GlobalExceptionFilter>.Instance).OnException(context);
        return (ObjectResult)context.Result!;
    }

    [Test]
    public async Task InvitingAPendingAccountResendsAndAnActiveOneIsAConflict()
    {
        var fixture = await Fixture.CreateAsync();
        var first = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com"), "Admin", false, default);
        var again = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com"), "Admin", false, default);
        Assert.That(again.UserId, Is.EqualTo(first.UserId));
        Assert.That(again.Resent, Is.True);
        Assert.That(fixture.Email.Sent, Has.Count.EqualTo(2));

        await fixture.Service.CreateAsync(new AdminCreateUserRequest("active@example.com"), false, default);
        Assert.ThrowsAsync<AdminUserConflictException>(() =>
            fixture.Service.InviteAsync(new AdminInviteUserRequest("active@example.com"), "Admin", false, default));
        Assert.ThrowsAsync<AdminUserConflictException>(() =>
            fixture.Service.CreateAsync(new AdminCreateUserRequest("person@example.com"), false, default));
    }

    [Test]
    public async Task OnlySystemAdministratorsCreateAdministrators()
    {
        var fixture = await Fixture.CreateAsync();
        Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            fixture.Service.CreateAsync(new AdminCreateUserRequest("admin2@example.com", Administrator: true), false, default));
        Assert.That(await fixture.Db.Users.CountAsync(), Is.Zero);

        var created = await fixture.Service.CreateAsync(new AdminCreateUserRequest("admin2@example.com", Administrator: true), true, default);
        var user = await fixture.Users.FindByIdAsync(created.UserId.ToString());
        Assert.That(await fixture.Users.IsInRoleAsync(user!, UserRole.Administrator), Is.True);
    }

    [Test]
    public async Task FailedEmailKeepsTheAccountAndSaysHowToResend()
    {
        var fixture = await Fixture.CreateAsync(emailWorks: false);
        var invited = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com"), "Admin", false, default);
        Assert.That(invited.InvitationSent, Is.False);
        Assert.That(invited.Warning, Does.Contain("invite the same address again"));
        Assert.That(await fixture.Db.Users.CountAsync(), Is.EqualTo(1));
    }

    [TestCase("not-an-email")]
    [TestCase("")]
    [TestCase("Name <a@b.com>")]
    public async Task RejectsInvalidEmail(string address)
    {
        var fixture = await Fixture.CreateAsync();
        Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.CreateAsync(new AdminCreateUserRequest(address), false, default));
    }

    [Test]
    public async Task ResendIsOnlyForUnusedInvitations()
    {
        var fixture = await Fixture.CreateAsync();

        var github = await fixture.Service.InviteAsync(new AdminInviteUserRequest("github@example.com"), "Admin", false, default);
        var githubUser = await fixture.Users.FindByIdAsync(github.UserId.ToString());
        await fixture.Users.AddLoginAsync(githubUser!, new UserLoginInfo("GitHub", "123", "GitHub"));

        var locked = await fixture.Service.InviteAsync(new AdminInviteUserRequest("locked@example.com"), "Admin", false, default);
        var lockedUser = await fixture.Users.FindByIdAsync(locked.UserId.ToString());
        await fixture.Users.SetLockoutEndDateAsync(lockedUser!, DateTimeOffset.UtcNow.AddYears(1));

        var deleted = await fixture.Service.InviteAsync(new AdminInviteUserRequest("deleted@example.com"), "Admin", false, default);
        var deletedUser = await fixture.Users.FindByIdAsync(deleted.UserId.ToString());
        deletedUser!.IsDeleted = true;
        await fixture.Users.UpdateAsync(deletedUser);

        foreach (var address in new[] { "github@example.com", "locked@example.com", "deleted@example.com" })
            Assert.ThrowsAsync<AdminUserConflictException>(() =>
                fixture.Service.InviteAsync(new AdminInviteUserRequest(address), "Admin", false, default), address);
    }

    [Test]
    public async Task ResendAppliesTheNewNameAndAdministratorChoice()
    {
        var fixture = await Fixture.CreateAsync();
        var first = await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com"), "Admin", false, default);

        Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.InviteAsync(
            new AdminInviteUserRequest("person@example.com", Administrator: true), "Admin", false, default));
        await fixture.Service.InviteAsync(new AdminInviteUserRequest("person@example.com", "Renamed", true), "Admin", true, default);

        var user = await fixture.Users.FindByIdAsync(first.UserId.ToString());
        Assert.That(user!.Name, Is.EqualTo("Renamed"));
        Assert.That(await fixture.Users.IsInRoleAsync(user, UserRole.Administrator), Is.True);
    }

    [Test]
    public async Task RejectedChosenPasswordExplainsThePolicyAndCreatesNothing()
    {
        var fixture = await Fixture.CreateAsync();
        var error = Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Service.CreateAsync(new AdminCreateUserRequest("weak@example.com", Password: "short"), false, default));
        Assert.That(error!.Message, Does.StartWith("The password is not accepted."));
        Assert.That(error.Message, Does.Not.Contain("Parameter").And.Not.Contain("Identity Exception"));
        Assert.That(await fixture.Db.Users.CountAsync(), Is.Zero);
    }

    [Test]
    public void AccountsAreAddedOnlyByAdministratorsSignedInToStudio()
    {
        var policy = typeof(AdminUsersController).GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>().Single();
        Assert.That(policy.Policy, Is.EqualTo("Administrators"));
        Assert.That(policy.AuthenticationSchemes, Is.Null.Or.Empty, "no API key scheme: app and runner keys cannot add users");
        foreach (var name in new[] { nameof(AdminUsersController.Invite), nameof(AdminUsersController.Create) })
        {
            var method = typeof(AdminUsersController).GetMethod(name)!;
            Assert.That(method.GetCustomAttributes(typeof(AllowAnonymousAttribute), true), Is.Empty, name);
            Assert.That(method.GetCustomAttributes(typeof(AuthorizeAttribute), true), Is.Empty, $"{name} keeps the controller policy");
        }
    }

    [Test]
    public async Task ControllerMapsTheOutcomesToStatusCodes()
    {
        var fixture = await Fixture.CreateAsync();
        var admin = Controller(fixture, UserRole.Administrator);
        var sysAdmin = Controller(fixture, UserRole.SystemAdministrator);

        Assert.That((await admin.Create(new AdminCreateUserRequest("a@example.com", Administrator: true), default)).Result,
            Is.TypeOf<ObjectResult>().With.Property("StatusCode").EqualTo(403), "a plain administrator cannot create administrators");
        Assert.That((await sysAdmin.Create(new AdminCreateUserRequest("a@example.com", Administrator: true), default)).Result,
            Is.TypeOf<OkObjectResult>());
        Assert.That((await admin.Create(new AdminCreateUserRequest("a@example.com"), default)).Result, Is.TypeOf<ConflictObjectResult>());
        Assert.That((await admin.Invite(new AdminInviteUserRequest("not-an-email"), default)).Result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That((await admin.Invite(new AdminInviteUserRequest("b@example.com"), default)).Result, Is.TypeOf<OkObjectResult>());
    }

    [TestCase(UserRole.Administrator, UserRole.SystemAdministrator, false)]
    [TestCase(UserRole.SystemAdministrator, UserRole.SystemAdministrator, true)]
    [TestCase(UserRole.Administrator, UserRole.User, true)]
    public async Task OnlySystemAdministratorsEditASystemAdministrator(string callerRole, string targetRole, bool allowed)
    {
        var fixture = await Fixture.CreateAsync();
        var target = new ApplicationUser { UserName = "target@example.com", Email = "target@example.com", PublicUsername = "target", Name = "Target" };
        await fixture.Users.CreateAsync(target);
        var role = await fixture.Db.Roles.FirstOrDefaultAsync(item => item.Name == targetRole);
        if (role is null) fixture.Db.Roles.Add(role = new ApplicationRole { Id = Guid.NewGuid(), Name = targetRole, NormalizedName = targetRole.ToUpperInvariant() });
        fixture.Db.UserRoles.Add(new ApplicationUserRole { UserId = target.Id, RoleId = role.Id });
        await fixture.Db.SaveChangesAsync();
        var controller = Controller(fixture, callerRole);
        controller.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton<IMediator>(new UpdateMediator(new UpdateUserInfoCommandHandler(fixture.Db, fixture.UsersService))).BuildServiceProvider();

        var result = await controller.UpdateUser(target.Id, new UpdateUserInfoCommand(null, "Changed", "changed@example.com"), default);

        Assert.That((result as ObjectResult)?.StatusCode, Is.EqualTo(allowed ? null : StatusCodes.Status403Forbidden));
        Assert.That((await fixture.Users.FindByIdAsync(target.Id.ToString()))!.Email, Is.EqualTo(allowed ? "changed@example.com" : "target@example.com"));
    }

    private static AdminUsersController Controller(Fixture fixture, string role) =>
        new(null!, fixture.UsersService, null!, fixture.Email, fixture.Service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, role)], "Test"))
                }
            }
        };

    [Test]
    public async Task ProjectAdminsAddOnlyPeopleWhoAlreadyHaveAnAccount()
    {
        var fixture = await Fixture.CreateAsync();
        var projectId = Guid.NewGuid();
        fixture.Db.Users.Add(new ApplicationUser { Id = fixture.CallerId, UserName = "owner@example.com", Email = "owner@example.com", PublicUsername = "owner", DisplayName = "Olivia Owner" });
        fixture.Db.Projects.Add(new Project { Id = projectId, OwnerId = fixture.CallerId, Name = "workspace", DisplayName = "Workspace" });
        fixture.Db.ProjectMembers.Add(new ProjectMember
        {
            ProjectId = projectId, UserId = fixture.CallerId, Role = ProjectRole.ProjectAdmin, IsActive = true, JoinedAt = DateTime.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        var members = new ProjectMemberService(fixture.Db, fixture.Context, fixture.Users, fixture.Email,
            fixture.Configuration, fixture.UsersService, fixture.Audit);

#pragma warning disable CS0618 // older clients still send the ignored flag
        var error = Assert.ThrowsAsync<ProjectMemberAccountMissingException>(() => members.AddMemberAsync(projectId,
            new AddProjectMemberRequest { Email = "stranger@example.com", Role = ProjectRole.Viewer, CreateAccountIfNotExists = true }));
#pragma warning restore CS0618
        Assert.That(error!.Message, Does.Contain("server administrator"));
        Assert.That(await fixture.Db.Users.AnyAsync(u => u.Email == "stranger@example.com"), Is.False, "no account is created");

        var existing = await fixture.Service.CreateAsync(new AdminCreateUserRequest("known@example.com"), false, default);
        var added = await members.AddMemberAsync(projectId, new AddProjectMemberRequest { Email = "known@example.com", Role = ProjectRole.Viewer });
        Assert.That(added!.UserId, Is.EqualTo(existing.UserId));
        Assert.That(added.InvitedByName, Is.EqualTo("Olivia Owner"), "the inviter is named by display name, not login");
    }

    [Test]
    public async Task ProjectInvitationGoesToTheAddressOnTheAccount()
    {
        var fixture = await Fixture.CreateAsync();
        var projectId = Guid.NewGuid();
        fixture.Db.Users.Add(new ApplicationUser { Id = fixture.CallerId, UserName = "owner@example.com", Email = "owner@example.com", PublicUsername = "owner" });
        fixture.Db.Projects.Add(new Project { Id = projectId, OwnerId = fixture.CallerId, Name = "workspace", DisplayName = "Workspace" });
        fixture.Db.ProjectMembers.Add(new ProjectMember
        {
            ProjectId = projectId, UserId = fixture.CallerId, Role = ProjectRole.ProjectAdmin, IsActive = true, JoinedAt = DateTime.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        await fixture.Users.CreateAsync(new ApplicationUser { UserName = "kim@example.com", Email = "kim@example.com", PublicUsername = "kim", Name = "Kim" });
        var members = new ProjectMemberService(fixture.Db, fixture.Context, fixture.Users, fixture.Email,
            fixture.Configuration, fixture.UsersService, fixture.Audit);

        await members.AddMemberAsync(projectId, new AddProjectMemberRequest { Email = "\u212Aim@example.com", Role = ProjectRole.Viewer });

        var email = fixture.Email.Sent.Single();
        Assert.That(email.Variables, Does.ContainKey("SetupPasswordUrl"));
        Assert.That(email.To.Single().Email, Is.EqualTo("kim@example.com"));
        Assert.That(email.Variables["StudioUrl"], Is.EqualTo("https://studio.example.com"));
        Assert.That(await fixture.Db.Set<InvitationToken>().AnyAsync(), Is.False);
    }

    [Test]
    public void AppSettingsDoNotRequireSummaryOrDescription()
    {
        var request = new Automaton.Api.Models.UpdateAppRequest { Name = "x" };
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        Assert.That(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            request, new System.ComponentModel.DataAnnotations.ValidationContext(request), results, true), Is.True);
        request.Summary = null!;
        request.Description = null!;
        var model = request.ToAppModel();
        Assert.That((model.Summary, model.Description), Is.EqualTo((string.Empty, string.Empty)), "an explicit null saves as empty");
    }

    [TestCase("\u212Aim+studio@example.com")]
    [TestCase("KIM+STUDIO@example.com")]
    public async Task ResetLinkGoesToTheAddressOnTheAccount(string typed)
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.Service.CreateAsync(new AdminCreateUserRequest("kim+studio@example.com", Password: "Given-Pass-123"), false, default);
        var handler = new ForgotUserPasswordHandler(fixture.Configuration, fixture.Email, fixture.Users,
            NullLogger<ForgotUserPasswordHandler>.Instance);

        await handler.Handle(new ForgotUserPasswordCommand(typed), default);

        var email = fixture.Email.Sent.Single();
        var link = new Uri(email.Variables["ResetPasswordUrl"]);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Fragment.TrimStart('#'));
        Assert.That(email.To.Single().Email, Is.EqualTo("kim+studio@example.com"));
        Assert.That(query["email"].ToString(), Is.EqualTo("kim+studio@example.com"));

        await fixture.ResetHandler().Handle(
            new ResetUserPasswordCommand(typed, "Own-Pass-456", query["code"].ToString()), default);

        var user = (await fixture.Users.FindByEmailAsync("kim+studio@example.com"))!;
        Assert.That(await fixture.Users.CheckPasswordAsync(user, "Own-Pass-456"), Is.True);
        Assert.That(fixture.Email.Sent.Last().Template, Is.EqualTo("AutomatonResetPasswordConfirmation"));
        Assert.That(fixture.Email.Sent.Last().To.Single().Email, Is.EqualTo("kim+studio@example.com"));
    }

    [Test]
    public async Task AnInterruptedResetStillEndsTheOldSignIns()
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.Service.CreateAsync(new AdminCreateUserRequest("kim@example.com", Password: "Given-Pass-123"), false, default);
        var user = (await fixture.Users.FindByEmailAsync("kim@example.com"))!;
        fixture.Db.RefreshTokens.Add(new Automaton.Api.Authentication.RefreshToken(user.Id, Automaton.Api.Entities.SignInOrigin.Password));
        await fixture.Db.SaveChangesAsync();
        var code = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
            System.Text.Encoding.UTF8.GetBytes(await fixture.Users.GeneratePasswordResetTokenAsync(user)));

        await fixture.ResetHandler().Handle(new ResetUserPasswordCommand("kim@example.com", "Own-Pass-456", code), new CancellationToken(true));

        Assert.That((await fixture.Db.RefreshTokens.SingleAsync()).Revoked, Is.True);
        Assert.That(fixture.Email.Sent.Single().Template, Is.EqualTo("AutomatonResetPasswordConfirmation"));
    }

    [TestCase("taken@example.com", false)]
    [TestCase("TAKEN@example.com", false)]
    [TestCase(" taken@example.com ", false)]
    [TestCase(" free@example.com ", true)]
    [TestCase("KIM@example.com", true)]
    [TestCase("free@example.com", true)]
    public async Task AnAddressBelongsToOneAccount(string address, bool accepted)
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.Service.CreateAsync(new AdminCreateUserRequest("taken@example.com", Password: "Given-Pass-123"), false, default);
        var kim = await fixture.Service.CreateAsync(new AdminCreateUserRequest("kim@example.com", Password: "Given-Pass-123"), false, default);

        Exception? refused = null;
        try { await fixture.UsersService.UpdateProfile(new UserProfile { Id = kim.UserId, Name = "Kim", Email = address }); }
        catch (Exception exception) { refused = exception; }

        Assert.That(refused is null, Is.EqualTo(accepted));
        if (refused is not null)
        {
            var answer = FilterResult(refused);
            Assert.That(answer.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(answer.Value), Is.EqualTo("{\"message\":\"This email address is already used by another account.\"}"));
        }
        Assert.That((await fixture.Users.FindByIdAsync(kim.UserId.ToString()))!.Email, Is.EqualTo(accepted ? address.Trim() : "kim@example.com"));
        Assert.That((await fixture.Users.FindByEmailAsync("taken@example.com"))!.Id, Is.Not.EqualTo(kim.UserId));
    }

    [Test]
    public async Task ResetRequestForAnUnknownAddressSendsNothing()
    {
        var fixture = await Fixture.CreateAsync();
        await new ForgotUserPasswordHandler(fixture.Configuration, fixture.Email, fixture.Users,
            NullLogger<ForgotUserPasswordHandler>.Instance).Handle(new ForgotUserPasswordCommand("nobody@example.com"), default);
        Assert.That(fixture.Email.Sent, Is.Empty);
    }

    [Test]
    public void GeneratedPasswordsUseEveryCharacterClass()
    {
        for (var i = 0; i < 50; i++)
        {
            var password = AdminUserProvisioningService.GeneratePassword();
            Assert.That(password.Any(char.IsUpper) && password.Any(char.IsLower) && password.Any(char.IsDigit)
                && password.Any(c => !char.IsLetterOrDigit(c)), Is.True, password.Length.ToString());
        }
    }

    private sealed class Fixture
    {
        public required ApplicationDbContext Db { get; init; }
        public required UserManager<ApplicationUser> Users { get; init; }
        public required UsersService UsersService { get; init; }
        public required AdminUserProvisioningService Service { get; init; }
        public required RecordingEmailService Email { get; init; }
        public required Guid CallerId { get; init; }
        public required UserContextService Context { get; init; }
        public required ConfigurationService Configuration { get; init; }
        public required IAuditEventService Audit { get; init; }

        public ResetUserPasswordCommandHandler ResetHandler() => new(UsersService, Configuration, Email,
            NullLogger<ResetUserPasswordCommandHandler>.Instance, new EphemeralDataProtectionProvider(),
            Options.Create(new DataProtectionTokenProviderOptions()));

        public static async Task<Fixture> CreateAsync(bool emailWorks = true, bool emailThrows = false)
        {
            var db = UsersServiceAuditTests.CreateDbContext();
            db.Roles.Add(new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.Administrator, NormalizedName = UserRole.Administrator.ToUpperInvariant() });
            db.Roles.Add(new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.SystemAdministrator, NormalizedName = UserRole.SystemAdministrator.ToUpperInvariant() });
            await db.SaveChangesAsync();

            var identity = new IdentityOptions();
            identity.Password.RequiredLength = 8;
            var users = new UserManager<ApplicationUser>(
                new UserStore<ApplicationUser, ApplicationRole, ApplicationDbContext, Guid, IdentityUserClaim<Guid>, ApplicationUserRole,
                    IdentityUserLogin<Guid>, IdentityUserToken<Guid>, IdentityRoleClaim<Guid>>(db),
                Options.Create(identity), new PasswordHasher<ApplicationUser>(),
                [new UserValidator<ApplicationUser>()], [new PasswordValidator<ApplicationUser>(), new Automaton.Api.Security.GuessablePasswordValidator()],
                new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
                NullLogger<UserManager<ApplicationUser>>.Instance);
            users.RegisterTokenProvider(TokenOptions.DefaultProvider, new DataProtectorTokenProvider<ApplicationUser>(
                new EphemeralDataProtectionProvider(), Options.Create(new DataProtectionTokenProviderOptions()),
                NullLogger<DataProtectorTokenProvider<ApplicationUser>>.Instance));

            var callerId = Guid.NewGuid();
            var accessor = new FixedHttpContextAccessor
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, callerId.ToString())], "Test"))
                }
            };
            var context = new UserContextService(accessor);
            IAuditEventService audit = new AuditEventService(db, context, accessor);
            var usersService = new UsersService(users, null!, db, context, audit, null!);
            var configuration = new ConfigurationService(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://studio.example.com" })
                .Build());
            var email = new RecordingEmailService(emailWorks, emailThrows);
            return new Fixture
            {
                Db = db, Users = users, UsersService = usersService, Email = email,
                CallerId = callerId, Context = context, Configuration = configuration, Audit = audit,
                Service = new AdminUserProvisioningService(users, usersService, email, configuration, audit)
            };
        }
    }

    private sealed class RecordingEmailService(bool works, bool throws = false) : IEmailService
    {
        public List<EmailData> Sent { get; } = [];

        public Task<bool> Send(EmailData emailDetails, CancellationToken cancellationToken)
        {
            if (throws) throw new InvalidOperationException("Email is not configured.");
            if (works) Sent.Add(emailDetails);
            return Task.FromResult(works);
        }
    }

    /// <summary>HttpContextAccessor keeps the context in an AsyncLocal, which is lost once the async fixture returns.</summary>
    private sealed class FixedHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
}

file sealed class UpdateMediator(UpdateUserInfoCommandHandler handler) : IMediator
{
    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        => handler.Handle((UpdateUserInfoCommand)(object)request, cancellationToken);

    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
}
