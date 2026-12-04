using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Automaton.Api.Authentication;
using Automaton.Api.Controllers.Admin;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public class AdminAppFileAccessTests
{
    private const string App = "/api/admin/apps/11111111-1111-1111-1111-111111111111";

    [TestCase("GET", "/api/admin/apps", 200, 200)]
    [TestCase("GET", App, 200, 200)]
    [TestCase("POST", App + "/unpublish", 200, 200)]
    [TestCase("PUT", App + "/moderation", 200, 200)]
    [TestCase("GET", App + "/filesystem/root", 403, 200)]
    [TestCase("GET", App + "/filesystem/root/source/index.html", 403, 200)]
    [TestCase("GET", "/api/admin/app-permissions/pending", 403, 200)]
    public async Task Admin_routes_answer_by_role(string method, string path, int administrator, int systemAdministrator)
    {
        using var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddAuthentication("Identity.Application")
                    .AddScheme<AuthenticationSchemeOptions, RoleHeaderHandler>("Identity.Application", _ => { })
                    .AddScheme<AuthenticationSchemeOptions, RoleHeaderHandler>("Bearer", _ => { })
                    .AddScheme<AuthenticationSchemeOptions, RoleHeaderHandler>(ApiKeyAuthenticationSchemeOptions.DefaultScheme, _ => { });
                services.AddAuthorization(options =>
                {
                    options.AddPolicy("Administrators", policy =>
                        policy.RequireRole(UserRole.Administrator, UserRole.SystemAdministrator));
                    options.AddPolicy(PermissionsAdminKey.PolicyName, policy =>
                        policy.RequireRole(UserRole.SystemAdministrator));
                });
                services.AddControllers().AddApplicationPart(typeof(AdminAppsController).Assembly);
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.Use((HttpContext _, RequestDelegate _) => Task.CompletedTask);
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            });
        }).StartAsync();

        async Task<int> StatusAsync(string? role)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (role != null) request.Headers.Add("X-Role", role);
            using var response = await host.GetTestClient().SendAsync(request);
            return (int)response.StatusCode;
        }

        Assert.That(await StatusAsync(null), Is.EqualTo((int)HttpStatusCode.Unauthorized));
        Assert.That(await StatusAsync("Member"), Is.EqualTo((int)HttpStatusCode.Forbidden));
        Assert.That(await StatusAsync(UserRole.Administrator), Is.EqualTo(administrator));
        Assert.That(await StatusAsync(UserRole.SystemAdministrator), Is.EqualTo(systemAdministrator));
    }

    [TestCase(UserRole.Administrator, null)]
    [TestCase(UserRole.SystemAdministrator, "<p>private</p>")]
    public async Task Another_users_app_file_content_needs_a_system_administrator(string roleName, string? expected)
    {
        var ownerId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        using var root = new AppAuthorizationTestData.TemporaryDirectory();
        await using var db = AppAuthorizationTestData.CreateDbContext();
        AppAuthorizationTestData.SeedApp(db, appId, ownerId, "private-app");
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = roleName };
        db.Roles.Add(role);
        db.UserRoles.Add(new ApplicationUserRole { UserId = viewerId, RoleId = role.Id });
        await db.SaveChangesAsync();
        var service = AppAuthorizationTestServiceFactory.CreateAppsService(db, viewerId, root.Path, out var storage);
        await storage.SaveAppAsync(ownerId, appId, new AppDefinition { HtmlContent = "<p>private</p>", Version = 1 });

        var app = service.Get(appId);

        Assert.That(app, Is.Not.Null);
        Assert.That(app!.Definition?.HtmlContent, Is.EqualTo(expected));
    }

    private sealed class RoleHeaderHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Role"].ToString();
            if (role.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
