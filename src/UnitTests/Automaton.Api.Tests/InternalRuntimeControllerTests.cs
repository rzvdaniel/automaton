using System.Security.Claims;
using Automaton.Api.Authentication;
using Automaton.Api.Config;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public class InternalRuntimeControllerTests
{
    [Test]
    public async Task AuthorizeRuntimeRequest_WithoutProxyAuthHeader_ReturnsUnauthorized()
    {
        await using var dbContext = CreateDbContext();
        var userContextService = CreateUserContextService(Guid.NewGuid());
        var controller = new InternalRuntimeController(
            dbContext,
            new ResourceAuthorizationService(dbContext, userContextService),
            CreateRuntimeCookieService(),
            new ViewerTokenService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("viewer-tests")),
            NullLogger<InternalRuntimeController>.Instance,
            Options.Create(new PublishedAppsConfig
            {
                RuntimeProxyAuthKey = "expected-proxy-key"
            }),
            StudioConfiguration(),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        controller.Request.Headers[RuntimeCookieConstants.AppIdHeader] = Guid.NewGuid().ToString();

        var result = await controller.AuthorizeRuntimeRequest(
            controller.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            proxyAuthHeaders: null,
            cancellationToken: CancellationToken.None);

        Assert.That(result, Is.InstanceOf<UnauthorizedResult>());
    }

    [Test]
    public async Task AuthorizeRuntimeRequest_WithoutCookie_SendsBrowsersToSignInAndGivesApiCalls401()
    {
        var appId = Guid.NewGuid();
        await using var dbContext = CreateDbContext();
        var request = CreateAuthorizedRequest(appId, Guid.NewGuid());
        request.HttpContext.Request.Headers.Cookie = string.Empty;
        request.HttpContext.Request.Headers["X-Forwarded-Method"] = "GET";
        request.HttpContext.Request.Headers["X-Forwarded-Uri"] = "/board?x=1";
        request.HttpContext.Request.Headers.Accept = "text/html,application/xhtml+xml";
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService);
        var ids = request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray();
        var key = request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray();

        var browser = await controller.AuthorizeRuntimeRequest(ids, key, CancellationToken.None);
        request.HttpContext.Request.Headers.Accept = "application/json";
        var api = await controller.AuthorizeRuntimeRequest(ids, key, CancellationToken.None);

        Assert.That(browser, Is.InstanceOf<RedirectResult>());
        Assert.That(((RedirectResult)browser).Url, Does.StartWith("https://studio.test/apps/" + appId + "/launch?to=%2Fboard%3Fx%3D1"));
        Assert.That(api, Is.InstanceOf<UnauthorizedResult>());
    }

    [Test]
    public async Task AuthorizeRuntimeRequest_BehindProxyHopWithoutForwardedHeaders_StillSendsBrowsersToSignIn()
    {
        var appId = Guid.NewGuid();
        await using var dbContext = CreateDbContext();
        var request = CreateAuthorizedRequest(appId, Guid.NewGuid());
        request.HttpContext.Request.Headers.Cookie = string.Empty;
        request.HttpContext.Request.Headers.Accept = "text/html";
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService);

        var result = await controller.AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(),
            CancellationToken.None);

        Assert.That(((RedirectResult)result).Url, Does.EndWith("/launch?to=%2F"));
    }

    [TestCase("//evil.test/x")]
    [TestCase("/\\evil.test/x")]
    [TestCase("/a\tb")]
    public async Task AuthorizeRuntimeRequest_SignInRedirect_NeverCarriesAReturnPathToAnotherHost(string forwardedUri)
    {
        var appId = Guid.NewGuid();
        await using var dbContext = CreateDbContext();
        var request = CreateAuthorizedRequest(appId, Guid.NewGuid());
        request.HttpContext.Request.Headers.Cookie = string.Empty;
        request.HttpContext.Request.Headers["X-Forwarded-Method"] = "GET";
        request.HttpContext.Request.Headers["X-Forwarded-Uri"] = forwardedUri;
        request.HttpContext.Request.Headers.Accept = "text/html";
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService);

        var result = await controller.AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(),
            CancellationToken.None);

        Assert.That(((RedirectResult)result).Url, Does.EndWith("/launch?to=%2F"));
    }

    [Test]
    public async Task AuthorizeRuntimeRequest_SignedInUserWithoutAccess_Gets403_AdministratorToo_AndSystemAdministratorGetsThrough()
    {
        var appId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var systemAdmin = Guid.NewGuid();
        await using var dbContext = CreateDbContext();
        await SeedRestrictedAppAsync(dbContext, appId, owner);
        var roleId = Guid.NewGuid();
        var systemRoleId = Guid.NewGuid();
        dbContext.Roles.Add(new ApplicationRole { Id = roleId, Name = UserRole.Administrator, NormalizedName = UserRole.Administrator.ToUpperInvariant() });
        dbContext.Roles.Add(new ApplicationRole { Id = systemRoleId, Name = UserRole.SystemAdministrator, NormalizedName = UserRole.SystemAdministrator.ToUpperInvariant() });
        dbContext.UserRoles.Add(new ApplicationUserRole { UserId = admin, RoleId = roleId });
        dbContext.UserRoles.Add(new ApplicationUserRole { UserId = systemAdmin, RoleId = systemRoleId });
        await dbContext.SaveChangesAsync();

        async Task<IActionResult> AuthorizeAs(Guid userId)
        {
            var request = CreateAuthorizedRequest(appId, userId);
            var controller = CreateController(dbContext, request.HttpContext, request.CookieService);
            return await controller.AuthorizeRuntimeRequest(
                request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
                request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(),
                CancellationToken.None);
        }

        Assert.That(await AuthorizeAs(stranger), Is.InstanceOf<StatusCodeResult>().With.Property("StatusCode").EqualTo(403));
        Assert.That(await AuthorizeAs(admin), Is.InstanceOf<StatusCodeResult>().With.Property("StatusCode").EqualTo(403));
        Assert.That(await AuthorizeAs(systemAdmin), Is.InstanceOf<NoContentResult>());
        Assert.That(await AuthorizeAs(owner), Is.InstanceOf<NoContentResult>());
    }

    [Test]
    public async Task AuthorizeRuntimeRequest_WithProxyAuthHeaderAndValidCookie_ReturnsNoContent()
    {
        var appId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        await using var dbContext = CreateDbContext();
        await SeedRestrictedAppAsync(dbContext, appId, userId);
        var request = CreateAuthorizedRequest(appId, userId);
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService);

        var result = await controller.AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(),
            CancellationToken.None);

        Assert.That(result, Is.InstanceOf<NoContentResult>());
    }

    [Test]
    public async Task AuthorizeRuntimeRequest_ASavedAccessChangeEndsTheBriefReuseAtOnce()
    {
        var appId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using var dbContext = CreateDbContext();
        await SeedRestrictedAppAsync(dbContext, appId, userId);
        var request = CreateAuthorizedRequest(appId, userId);
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService);
        Task<IActionResult> Ask() => controller.AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(),
            CancellationToken.None);

        Assert.That(await Ask(), Is.InstanceOf<NoContentResult>());
        Assert.That(await Ask(), Is.InstanceOf<NoContentResult>());

        dbContext.WebAppUsers.RemoveRange(dbContext.WebAppUsers);
        await dbContext.SaveChangesAsync();
        Assert.That(await Ask(), Is.Not.InstanceOf<NoContentResult>());
    }

    [TestCase(false, 1)]
    [TestCase(true, 0)]
    public async Task AnAnswerIsNotKeptWhileAnotherApiMayChangeAccess(bool waitsForAnotherApi, int kept)
    {
        var (appId, userId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var dbContext = CreateDbContext();
        await SeedRestrictedAppAsync(dbContext, appId, userId);
        var request = CreateAuthorizedRequest(appId, userId);
        using var answers = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        using var waiting = new ActiveApiService([], null!, null!, null!, null!, ActiveApiTimings.Default, null!);
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService, answers, waitsForAnotherApi ? waiting : null);

        var answer = await controller.AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(), CancellationToken.None);
        Assert.That(answer, Is.InstanceOf<NoContentResult>());
        Assert.That(answers.Count, Is.EqualTo(kept));
    }

    [Test]
    public async Task ACookieOfAStudioSignIn_WorksUntilThatSignInEnds_AlsoAfterTheTokenIsReplaced()
    {
        var (appId, userId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var dbContext = CreateDbContext();
        await SeedRestrictedAppAsync(dbContext, appId, userId);
        var first = new RefreshToken(userId, SignInOrigin.Password);
        dbContext.RefreshTokens.Add(first);
        await dbContext.SaveChangesAsync();
        var request = CreateAuthorizedRequest(appId, userId);
        request.HttpContext.Request.Headers.Cookie = $"{RuntimeCookieConstants.GetCookieName(appId)}={request.CookieService.CreateRuntimeCookie(appId, userId, sessionId: first.SessionId)}";

        var signedIn = await AskAsync();
        dbContext.RefreshTokens.Remove(first);
        var second = new RefreshToken(userId, SignInOrigin.Password, 4, first.SessionId);
        dbContext.RefreshTokens.Add(second);
        await dbContext.SaveChangesAsync();
        var replaced = await AskAsync();
        second.Revoke();
        await dbContext.SaveChangesAsync();
        var signedOut = await AskAsync();
        dbContext.RefreshTokens.Add(new RefreshToken(userId, SignInOrigin.Password));
        await dbContext.SaveChangesAsync();
        var otherSignIn = await AskAsync();

        Assert.That(signedIn, Is.InstanceOf<NoContentResult>());
        Assert.That(replaced, Is.InstanceOf<NoContentResult>());
        Assert.That(signedOut, Is.InstanceOf<UnauthorizedResult>());
        Assert.That(otherSignIn, Is.InstanceOf<UnauthorizedResult>());

        // A new controller has an empty cache, as after the ten seconds an answer is kept.
        Task<IActionResult> AskAsync() => CreateController(dbContext, request.HttpContext, request.CookieService).AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(), CancellationToken.None);
    }

    [TestCase(29.9, false)]
    [TestCase(28.0, true)]
    public async Task APageLoad_PassesThroughStudioOnceADay_AndOtherRequestsNever(double daysLeft, bool viaStudio)
    {
        var (appId, userId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var dbContext = CreateDbContext();
        await SeedRestrictedAppAsync(dbContext, appId, userId);
        var token = new RefreshToken(userId, SignInOrigin.Password);
        dbContext.RefreshTokens.Add(token);
        await dbContext.SaveChangesAsync();
        var request = CreateAuthorizedRequest(appId, userId);
        var headers = request.HttpContext.Request.Headers;
        headers.Cookie = $"{RuntimeCookieConstants.GetCookieName(appId)}={request.CookieService.CreateRuntimeCookie(appId, userId, DateTimeOffset.UtcNow.AddDays(daysLeft), token.SessionId)}";
        var controller = CreateController(dbContext, request.HttpContext, request.CookieService);
        var ids = headers[RuntimeCookieConstants.AppIdHeader].ToArray();
        var key = headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray();

        headers.Accept = "text/html";
        headers["Sec-Fetch-Mode"] = "navigate";
        var page = await controller.AuthorizeRuntimeRequest(ids, key, CancellationToken.None);
        headers["Sec-Fetch-Mode"] = "cors";
        var data = await controller.AuthorizeRuntimeRequest(ids, key, CancellationToken.None);
        headers["Sec-Fetch-Mode"] = "navigate";
        headers.ContentType = "application/x-www-form-urlencoded";
        var form = await controller.AuthorizeRuntimeRequest(ids, key, CancellationToken.None);

        Assert.That(page is RedirectResult, Is.EqualTo(viaStudio));
        Assert.That(data, Is.InstanceOf<NoContentResult>());
        Assert.That(form, Is.InstanceOf<NoContentResult>());
    }

    private static ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        return new ApplicationDbContext(options);
    }

    internal static async Task SeedRestrictedAppAsync(
        ApplicationDbContext dbContext,
        Guid appId,
        Guid userId)
    {
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId,
            Name = "Restricted App",
            Summary = string.Empty,
            Description = string.Empty,
            Definition = "{}",
            PublicUrl = "restricted-app",
            AccessStatus = AppAccessStatuses.Active,
            RequiresAuthentication = true,
            Created = DateTime.UtcNow,
            Updated = DateTime.UtcNow
        });
        dbContext.WebAppUsers.Add(new WebAppUser { WebAppId = appId, UserId = userId });
        await dbContext.SaveChangesAsync();
    }

    private static ConfigurationService StudioConfiguration() => new(
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://studio.test" })
            .Build());

    internal static AuthorizedRuntimeRequest CreateAuthorizedRequest(Guid appId, Guid userId)
    {
        var cookieService = CreateRuntimeCookieService();
        var cookie = cookieService.CreateRuntimeCookie(appId, userId, DateTimeOffset.UtcNow.AddMinutes(5));
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader] = "expected-proxy-key";
        httpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader] = appId.ToString();
        httpContext.Request.Headers.Cookie = $"{RuntimeCookieConstants.GetCookieName(appId)}={cookie}";
        return new AuthorizedRuntimeRequest(httpContext, cookieService);
    }

    internal static InternalRuntimeController CreateController(
        ApplicationDbContext dbContext,
        DefaultHttpContext httpContext,
        RuntimeCookieService cookieService,
        Microsoft.Extensions.Caching.Memory.MemoryCache? answers = null,
        ActiveApiService? activeApi = null)
    {
        var userContextService = CreateUserContextService(Guid.NewGuid());
        var authorizationService = new ResourceAuthorizationService(dbContext, userContextService);
        return new InternalRuntimeController(
            dbContext,
            authorizationService,
            cookieService,
            new ViewerTokenService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("viewer-tests")),
            NullLogger<InternalRuntimeController>.Instance,
            Options.Create(new PublishedAppsConfig { RuntimeProxyAuthKey = "expected-proxy-key" }),
            StudioConfiguration(),
            answers ?? new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            activeApi)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    internal sealed record AuthorizedRuntimeRequest(
        DefaultHttpContext HttpContext,
        RuntimeCookieService CookieService);

    private static UserContextService CreateUserContextService(Guid userId)
    {
        return new UserContextService(new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString())
                ], "Test"))
            }
        });
    }

    internal static RuntimeCookieService CreateRuntimeCookieService()
    {
        var provider = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(
            Directory.CreateTempSubdirectory("automaton-runtime-internal-auth-"));

        return new RuntimeCookieService(
            provider,
            Options.Create(new PublishedAppsConfig
            {
                PublicBaseUrl = "https://apps.automaton.monster",
                ApiBaseUrl = "https://api.automaton.monster"
            }));
    }
}
[TestFixture]
public sealed class AssignedOrganizationRuntimeAuthorizationTests
{
    [Test]
    public async Task AssignedMemberCanUseRuntimeAndRevocationStopsRequests()
    {
        var evidence = await AssignedRuntimeScenario.RunAsync();
        Assert.That(evidence.Allowed, Is.True);
        Assert.That(evidence.MembershipRevoked, Is.True);
        Assert.That(evidence.AssignmentRevoked, Is.True);
    }
}

internal sealed record AssignedRuntimeEvidence(bool Allowed, bool MembershipRevoked, bool AssignmentRevoked);

internal static class AssignedRuntimeScenario
{
    public static async Task<AssignedRuntimeEvidence> RunAsync()
    {
        var dbContext = CreateDbContext();
        await using (dbContext)
        {
            var fixture = await SeedAssignedAppAsync(dbContext);
            var request = CreateRequest(fixture.AppId, fixture.UserId);
            var controller = CreateController(dbContext, request);
            var allowed = await AuthorizeAsync(controller, request);
            dbContext.OrganizationMembers.Single().IsActive = false;
            await dbContext.SaveChangesAsync();
            var membershipRevoked = await AuthorizeAsync(controller, request);
            dbContext.OrganizationMembers.Single().IsActive = true;
            fixture.Assignment.IsActive = false;
            await dbContext.SaveChangesAsync();
            var assignmentRevoked = await AuthorizeAsync(controller, request);
            return new AssignedRuntimeEvidence(
                allowed is NoContentResult,
                membershipRevoked is StatusCodeResult { StatusCode: 403 },
                assignmentRevoked is StatusCodeResult { StatusCode: 403 });
        }
    }

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    internal static async Task<AssignedRuntimeFixture> SeedAssignedAppAsync(ApplicationDbContext dbContext)
    {
        var organizationId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        dbContext.Organizations.Add(new Organization
        {
            Id = organizationId, Name = "Org", Slug = $"org-{organizationId:N}", OwnerId = Guid.NewGuid(),
            CreatedAt = now, IsActive = true
        });
        var project = AppAuthorizationTestData.CreateProject(projectId, Guid.NewGuid(), "assigned-project");
        project.OrganizationId = organizationId;
        dbContext.Projects.Add(project);
        dbContext.WebApps.Add(new WebApp
        {
            Id = appId, Name = "Assigned", Summary = "", Description = "", Definition = "{}",
            ProjectId = projectId, Scope = AccessScope.Project,
            AccessStatus = AppAccessStatuses.Active, Created = now, Updated = now
        });
        dbContext.ProjectApps.Add(new ProjectApp { ProjectId = projectId, WebAppId = appId, AddedAt = now });
        dbContext.OrganizationMembers.Add(new OrganizationMember
        {
            Id = Guid.NewGuid(), OrganizationId = organizationId, UserId = userId,
            Role = OrganizationRole.AppUser, JoinedAt = now, IsActive = true
        });
        var assignment = new OrganizationAppAssignment
        {
            Id = Guid.NewGuid(), OrganizationId = organizationId, AppId = appId, UserId = userId,
            AssignedAt = now, IsActive = true
        };
        dbContext.OrganizationAppAssignments.Add(assignment);
        await dbContext.SaveChangesAsync();
        return new AssignedRuntimeFixture(appId, userId, assignment);
    }

    private static InternalRuntimeControllerTests.AuthorizedRuntimeRequest CreateRequest(Guid appId, Guid userId)
        => InternalRuntimeControllerTests.CreateAuthorizedRequest(appId, userId);

    private static InternalRuntimeController CreateController(
        ApplicationDbContext dbContext,
        InternalRuntimeControllerTests.AuthorizedRuntimeRequest request)
        => InternalRuntimeControllerTests.CreateController(dbContext, request.HttpContext, request.CookieService);

    private static Task<IActionResult> AuthorizeAsync(
        InternalRuntimeController controller,
        InternalRuntimeControllerTests.AuthorizedRuntimeRequest request)
        => controller.AuthorizeRuntimeRequest(
            request.HttpContext.Request.Headers[RuntimeCookieConstants.AppIdHeader].ToArray(),
            request.HttpContext.Request.Headers[RuntimeCookieConstants.ProxyAuthHeader].ToArray(),
            CancellationToken.None);

    internal sealed record AssignedRuntimeFixture(Guid AppId, Guid UserId, OrganizationAppAssignment Assignment);
}
