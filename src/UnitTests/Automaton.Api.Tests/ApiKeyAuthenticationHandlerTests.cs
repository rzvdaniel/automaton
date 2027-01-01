using System.Security.Claims;
using System.Text.Encodings.Web;
using Automaton.Api.Authentication;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Core.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ApiKeyAuthenticationHandlerTests
{
    [TestCase("Admin")]
    [TestCase("SysAdmin")]
    public async Task AuthenticateAsync_EmitsCurrentUserRoleClaims(string role)
    {
        await using var setup = await AuthenticationSetup.CreateAsync(role);

        var result = await setup.AuthenticateAsync();

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Principal!.IsInRole(role), Is.True);
    }

    [Test]
    public async Task AuthenticateAsync_DoesNotGrantAdministratorRoleToOrdinaryUsers()
    {
        await using var setup = await AuthenticationSetup.CreateAsync("User");

        var result = await setup.AuthenticateAsync();

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Principal!.IsInRole("Admin"), Is.False);
        Assert.That(result.Principal.IsInRole("SysAdmin"), Is.False);
    }

    [TestCase(ApiKeyScope.Developer, ApiKeySource.Manual, "/api/apps", false)]
    [TestCase(ApiKeyScope.Developer, ApiKeySource.CliAuthorization, "/api/apps", false)]
    [TestCase(ApiKeyScope.Developer, ApiKeySource.McpConnector, "/mcp", false)]
    [TestCase(ApiKeyScope.FullAccess, ApiKeySource.Manual, "/api/apps", false)]
    [TestCase(ApiKeyScope.Developer, ApiKeySource.Manual, "/api/runner-executions/configuration", false)]
    [TestCase(ApiKeyScope.Runner, ApiKeySource.RunnerProvisioning, "/api/runner-executions/configuration", true)]
    [TestCase(ApiKeyScope.Runner, ApiKeySource.RunnerProvisioning, "/api/workflow/hub", true)]
    public async Task ADisabledPersonsKey_IsRefusedUntilTheyAreEnabled_ExceptOnRunnerRoutes(ApiKeyScope scope, ApiKeySource source, string path, bool worksWhileDisabled)
    {
        await using var setup = await AuthenticationSetup.CreateAsync("User", scope, source: source);

        await setup.LockOwnerAsync(DateTimeOffset.MaxValue);
        Assert.That((await setup.AuthenticateAsync(path)).Succeeded, Is.EqualTo(worksWhileDisabled));

        await setup.LockOwnerAsync(null);
        Assert.That((await setup.AuthenticateAsync(path)).Succeeded, Is.True);
    }

    [TestCase(ApiKeySource.McpConnector, true)]
    [TestCase(ApiKeySource.Manual, false)]
    [TestCase(ApiKeySource.CliAuthorization, false)]
    public async Task OnlyAConnectorKeySignsInAsAConnector(ApiKeySource source, bool expected)
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.Developer, source: source);

        Assert.That(ApiKeyAuthenticationHandler.IsMcpConnector((await setup.AuthenticateAsync("/mcp")).Principal), Is.EqualTo(expected));
    }

    [TestCase("User")]
    [TestCase("SysAdmin")]
    public async Task ARunnerKey_CannotReachItsOwnersApps(string role)
    {
        await using var setup = await AuthenticationSetup.CreateAsync(role, ApiKeyScope.Runner, source: ApiKeySource.RunnerProvisioning);

        Assert.That((await setup.AuthenticateAsync("/api/apps")).Succeeded, Is.False);
        Assert.That((await setup.AuthenticateAsync("/api/apps/6b7b591e-6283-453a-a24c-dcdb6d582b73/secrets/NAME")).Succeeded, Is.False);
        Assert.That((await setup.AuthenticateAsync("/api/runner-executions/configuration")).Succeeded, Is.True);
    }

    [TestCase("/api/apps")]
    [TestCase("/api/workflow/hub")]
    [TestCase("/api/runner-tunnel/connect")]
    [TestCase("/api/runner-executions/configuration")]
    [TestCase("/api/runner-runtime/apps/6b7b591e-6283-453a-a24c-dcdb6d582b73/targets/6b7b591e-6283-453a-a24c-dcdb6d582b73/secrets")]
    public async Task AGatewaysTunnelKey_IsNobodysApiKey(string path)
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.Runner, source: ApiKeySource.RunnerProvisioning);
        Assert.That((await setup.AuthenticateAsync(path, key: await setup.AddGatewayAsync())).Succeeded, Is.False);
    }

    [TestCase("GET", "/api/runner-runtime/apps/6b7b591e-6283-453a-a24c-dcdb6d582b73/targets/6b7b591e-6283-453a-a24c-dcdb6d582b73/secrets", true)]
    [TestCase("POST", "/api/runner-storage/machine", true)]
    [TestCase("POST", "/api/runner-health/machine", true)]
    [TestCase("GET", "/api/runner-tunnel/connect", true)]
    [TestCase("POST", "/api/host-container-executions", true)]
    [TestCase("POST", "/api/workflow/hub/negotiate", true)]
    [TestCase("GET", "/api/runners", true)]
    [TestCase("GET", "/api/runners/by-name/my%20box", true)]
    [TestCase("PUT", "/api/runners/6b7b591e-6283-453a-a24c-dcdb6d582b73", true)]
    [TestCase("POST", "/api/runners", false)]
    [TestCase("POST", "/api/runners/6b7b591e-6283-453a-a24c-dcdb6d582b73/upgrade-command", false)]
    [TestCase("GET", "/api/runner-enrollments/x", false)]
    [TestCase("GET", "/api/workflow/hubs", false)]
    [TestCase("PUT", "/api/apps/6b7b591e-6283-453a-a24c-dcdb6d582b73/secrets/NAME", false)]
    [TestCase("GET", "/mcp", false)]
    public void RunnerRoutes_AreOnlyTheOnesARunnerCalls(string method, string path, bool expected)
        => Assert.That(RunnerKey.IsRunnerRoute(method, path), Is.EqualTo(expected));

    [TestCase(ApiKeyScope.FullAccess, typeof(UnauthorizedObjectResult))]
    [TestCase(ApiKeyScope.Runner, typeof(OkObjectResult))]
    public async Task TheKeyCheck_AcceptsOnlyTheRunnerKeyOfADisabledPerson(ApiKeyScope scope, Type whileDisabled)
    {
        await using var setup = await AuthenticationSetup.CreateAsync("User", scope);
        Assert.That(await setup.ValidateAsync(), Is.TypeOf<OkObjectResult>());

        await setup.LockOwnerAsync(DateTimeOffset.MaxValue);

        Assert.That(await setup.ValidateAsync(), Is.TypeOf(whileDisabled));
    }

    [Test]
    public async Task AKey_KeepsWorkingWhileItsOwnerIsLockedAfterWrongPasswords()
    {
        await using var setup = await AuthenticationSetup.CreateAsync("User");

        await setup.LockOwnerAsync(DateTimeOffset.UtcNow.AddMinutes(15));

        Assert.That((await setup.AuthenticateAsync()).Succeeded, Is.True);
    }

    private static readonly string AppId = Guid.NewGuid().ToString();

    [TestCase("/api/admin/apps/{0}/permissions")]
    [TestCase("/api/admin/apps/{0}/permissions/runner:maintain")]
    [TestCase("/api/admin/apps/{0}/runner-permissions")]
    [TestCase("/api/admin/app-permissions/pending")]
    [TestCase("/api/admin/app-connections")]
    [TestCase("/api/apps/{0}/connections")]
    [TestCase("/api/apps/{0}/connections/LOGS/decision")]
    public async Task PermissionsAdminKey_AuthenticatesOnTheApprovalPathsWithOnlyTheSysAdminRole(string path)
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.PermissionsAdmin);

        var result = await setup.AuthenticateAsync(string.Format(path, AppId));

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Principal!.IsInRole("SysAdmin"), Is.True);
        Assert.That(result.Principal.FindFirst("api_key_scope")!.Value, Is.EqualTo("PermissionsAdmin"));
    }

    [TestCase("/api/apps")]
    [TestCase("/api/apps/{0}")]
    [TestCase("/api/apps/{0}/connections/LOGS/other")]
    [TestCase("/api/admin/users")]
    [TestCase("/api/admin/backups")]
    [TestCase("/api/admin/apps/{0}")]
    [TestCase("/api/admin/apps/{0}/permissions/../files")]
    [TestCase("/api/admin/apps/{0}/permissions/a/b")]
    [TestCase("/api/api-keys")]
    public async Task PermissionsAdminKey_IsRefusedEverywhereElse(string path)
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.PermissionsAdmin);

        var result = await setup.AuthenticateAsync(string.Format(path, AppId));

        Assert.That(result.Succeeded, Is.False);
    }

    [TestCase("User")]
    [TestCase("Admin")]
    public async Task PermissionsAdminKey_StopsWorkingWhenItsOwnerIsNoLongerASystemAdministrator(string role)
    {
        await using var setup = await AuthenticationSetup.CreateAsync(role, ApiKeyScope.PermissionsAdmin);

        var result = await setup.AuthenticateAsync($"/api/admin/apps/{AppId}/permissions");

        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task PermissionsAdminKey_IsRefusedInTheQueryString()
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.PermissionsAdmin);

        var result = await setup.AuthenticateAsync($"/api/admin/apps/{AppId}/permissions", viaQuery: true);

        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task PermissionsAdminKey_ExpiredKeyIsRefused()
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.PermissionsAdmin, DateTime.UtcNow.AddMinutes(-1));

        var result = await setup.AuthenticateAsync($"/api/admin/apps/{AppId}/permissions");

        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task RejectedKey_IsCountedAgainstItsAddressAndMarkedForFail2ban_ButAcceptedKeyIsNot()
    {
        await using var setup = await AuthenticationSetup.CreateAsync("SysAdmin", ApiKeyScope.PermissionsAdmin);
        var tracker = new Automaton.Api.Security.ApiKeyFailureTracker(
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new Automaton.Api.Security.RateLimitingOptions
            {
                ApiKeyFailures = new Automaton.Api.Security.RateLimitPolicyOptions(1, 60)
            }));

        var accepted = await setup.AuthenticateAsync($"/api/admin/apps/{AppId}/permissions", tracker: tracker);
        Assert.That(accepted.Succeeded, Is.True);
        Assert.That(tracker.IsBlocked(null), Is.False);

        var rejected = await setup.AuthenticateAsync("/api/apps", wrongKey: true, tracker: tracker);
        Assert.That(rejected.Succeeded, Is.False);
        Assert.That(tracker.IsBlocked(null), Is.True);
        Assert.That(setup.LastResponseHeaders[Automaton.Api.Security.ApiKeyFailureTracker.HeaderName].ToString(),
            Is.EqualTo(Automaton.Api.Security.ApiKeyFailureTracker.HeaderValue));
    }

    private sealed class AuthenticationSetup : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly ApplicationDbContext db;
        private readonly ApiKeyService apiKeyService;
        private readonly string apiKey;

        private AuthenticationSetup(ServiceProvider services, ApplicationDbContext db, ApiKeyService apiKeyService, string apiKey)
        {
            this.services = services;
            this.db = db;
            this.apiKeyService = apiKeyService;
            this.apiKey = apiKey;
        }

        public static async Task<AuthenticationSetup> CreateAsync(string role, ApiKeyScope scope = ApiKeyScope.Developer, DateTime? expiresAt = null,
            ApiKeySource source = ApiKeySource.Manual)
        {
            var provider = CreateServiceProvider();
            var db = provider.GetRequiredService<ApplicationDbContext>();
            var userManager = provider.GetRequiredService<UserManager<ApplicationUser>>();
            var roleManager = provider.GetRequiredService<RoleManager<ApplicationRole>>();
            var user = await CreateUserAsync(userManager, roleManager, role);
            var (apiKeyService, apiKey) = await CreateApiKeyAsync(db, user.Id, scope, expiresAt, source);
            return new AuthenticationSetup(provider, db, apiKeyService, apiKey);
        }

        private static ServiceProvider CreateServiceProvider()
        {
            var services = new ServiceCollection();
            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<ApplicationRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            return services.BuildServiceProvider();
        }

        private static async Task<ApplicationUser> CreateUserAsync(
            UserManager<ApplicationUser> userManager,
            RoleManager<ApplicationRole> roleManager,
            string role)
        {
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "api-key-user",
                Email = "api-key-user@example.test",
                PublicUsername = "api-key-user"
            };
            Assert.That((await userManager.CreateAsync(user)).Succeeded, Is.True);
            Assert.That((await roleManager.CreateAsync(new ApplicationRole { Name = role })).Succeeded, Is.True);
            Assert.That((await userManager.AddToRoleAsync(user, role)).Succeeded, Is.True);
            return user;
        }

        private static async Task<(ApiKeyService Service, string ApiKey)> CreateApiKeyAsync(
            ApplicationDbContext db,
            Guid userId,
            ApiKeyScope scope,
            DateTime? expiresAt,
            ApiKeySource source)
        {
            var apiKeyService = new ApiKeyService(
                db,
                NullLogger<ApiKeyService>.Instance,
                authorizationService: null!,
                new NoOpAuditEventService());
            var created = await apiKeyService.CreateApiKeyAsync(userId, "test", scope, expiresAt: expiresAt, source: source);
            return (apiKeyService, created.apiKey);
        }

        public Task<IActionResult> ValidateAsync() =>
            new ApiKeysController(apiKeyService, null!, db, null!).ValidateApiKey(new ValidateApiKeyRequest { ApiKey = apiKey });

        public async Task LockOwnerAsync(DateTimeOffset? until)
        {
            (await db.Users.SingleAsync()).LockoutEnd = until;
            await db.SaveChangesAsync();
        }

        public async Task<string> AddGatewayAsync()
        {
            var runner = new Runner { Id = Guid.NewGuid(), Name = "machine", ApiKeyId = (await db.ApiKeys.SingleAsync()).Id };
            db.Runners.Add(runner);
            await db.SaveChangesAsync();
            return (await new GatewayTunnelKeyService(db, new RunnerTunnelRegistry()).ReportAsync(runner.Id, "0123456789ab", null, default))!;
        }

        public IHeaderDictionary LastResponseHeaders { get; private set; } = new HeaderDictionary();

        public async Task<AuthenticateResult> AuthenticateAsync(string path = "/api/apps", bool viaQuery = false, bool wrongKey = false,
            Automaton.Api.Security.ApiKeyFailureTracker? tracker = null, string? key = null)
        {
            var context = new DefaultHttpContext();
            if (tracker is not null)
                context.RequestServices = new ServiceCollection().AddSingleton(tracker).BuildServiceProvider();
            LastResponseHeaders = context.Response.Headers;
            var apiKey = key ?? (wrongKey ? "ak_not-a-real-key" : this.apiKey);
            context.Request.Path = path;
            if (viaQuery) context.Request.QueryString = new QueryString($"?api_key={apiKey}");
            else context.Request.Headers["X-API-Key"] = apiKey;
            var handler = new ApiKeyAuthenticationHandler(
                new SingleOptionsMonitor<ApiKeyAuthenticationSchemeOptions>(new()),
                NullLoggerFactory.Instance,
                UrlEncoder.Default,
                apiKeyService,
                db,
                services.GetRequiredService<UserManager<ApplicationUser>>(),
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

            await handler.InitializeAsync(
                new AuthenticationScheme(ApiKeyAuthenticationSchemeOptions.DefaultScheme, null, handler.GetType()),
                context);
            return await handler.AuthenticateAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class SingleOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable OnChange(Action<T, string?> listener) => EmptyDisposable.Instance;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class NoOpAuditEventService : IAuditEventService
    {
        public Task WriteAsync(AuditEventWriteRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task WriteAsync(
            string action,
            string entityType,
            Guid? entityId,
            string message,
            object? metadata = null,
            string outcome = "Success",
            bool failOnError = false,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
