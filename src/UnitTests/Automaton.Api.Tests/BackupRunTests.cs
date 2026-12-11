using System.Security.Claims;
using Automaton.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Automaton.Api.Controllers;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class BackupRunTests
{
    private sealed class Audit : IAuditEventService
    {
        public List<AuditEventWriteRequest> Events { get; } = [];
        public Task WriteAsync(AuditEventWriteRequest request, CancellationToken cancellationToken = default) { Events.Add(request); return Task.CompletedTask; }
        public Task WriteAsync(string action, string entityType, Guid? entityId, string message, object? metadata = null, string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Test]
    public async Task Run_NeedsAnAdministratorViewerToken_AuditsFirst_AndDropsOneRequest()
    {
        var appId = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var other = Guid.NewGuid();
        var tokens = new ViewerTokenService(DataProtectionProvider.Create("backup" + Guid.NewGuid().ToString("N")));
        var db = AppAuthorizationTestData.CreateDbContext();
        var roleId = Guid.NewGuid();
        db.Roles.Add(new ApplicationRole { Id = roleId, Name = UserRole.SystemAdministrator, NormalizedName = UserRole.SystemAdministrator.ToUpperInvariant() });
        db.UserRoles.Add(new ApplicationUserRole { UserId = admin, RoleId = roleId });
        await db.SaveChangesAsync();
        var authorization = new ResourceAuthorizationService(db, new UserContextService(new HttpContextAccessor()));
        using var directory = new TempDirectory();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Installation:BackupRequestsDirectory"] = directory.Path }).Build();
        var audit = new Audit();

        async Task<int> Post(string? token)
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("app_id", appId.ToString())], "AppPermission")) };
            if (token is not null) http.Request.Headers[ViewerHeaders.Token] = token;
            var controller = new BackupRunController(configuration, tokens, authorization, audit) { ControllerContext = new ControllerContext { HttpContext = http } };
            return (await controller.Run(default) as IStatusCodeActionResult)?.StatusCode ?? 0;
        }

        Assert.That(await Post(null), Is.EqualTo(403));
        Assert.That(await Post("forged"), Is.EqualTo(403));
        Assert.That(await Post(tokens.Create(appId, other)), Is.EqualTo(403));
        Assert.That(await Post(tokens.Create(Guid.NewGuid(), admin)), Is.EqualTo(403));
        Assert.That(await Post(tokens.Create(appId, admin, TimeSpan.FromSeconds(-1))), Is.EqualTo(403));
        Assert.That(audit.Events, Is.Empty, "refused calls leave no request and no audit event");
        Assert.That(Directory.GetFiles(directory.Path), Is.Empty);

        Assert.That(await Post(tokens.Create(appId, admin)), Is.EqualTo(202));
        Assert.That(File.Exists(Path.Combine(directory.Path, "request.json")), Is.True);
        var logged = audit.Events.Single();
        Assert.That(logged.ActorUserId, Is.EqualTo(admin));
        Assert.That(logged.FailOnError, Is.True);
        Assert.That(await Post(tokens.Create(appId, admin)), Is.EqualTo(409), "a second request while one is waiting");
    }

    [Test]
    public async Task StudioSchedule_IsForASignedInSystemAdministrator_AndLeavesTheAppEndpointAppOnly()
    {
        var services = new ServiceCollection().AddLogging().AddAuthorization(options =>
        {
            options.AddPolicy(InteractiveSessionPolicy.Name, policy => policy.RequireAuthenticatedUser()
                .RequireAssertion(context => InteractiveSessionPolicy.IsAllowed(context.User)));
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options, AppPermissionAuthenticationOptions.BackupsRunPolicy, "backups:run");
        }).BuildServiceProvider();
        var attributes = typeof(InstallController).GetMethod(nameof(InstallController.SetBackupSchedule))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>();
        var policy = (await AuthorizationPolicy.CombineAsync(services.GetRequiredService<IAuthorizationPolicyProvider>(), attributes))!;
        static ClaimsPrincipal Person(string role, params Claim[] more)
            => new(new ClaimsIdentity([new Claim(ClaimTypes.Role, role), .. more], "test"));
        async Task<bool> Allows(ClaimsPrincipal user, AuthorizationPolicy required)
            => (await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, null, required)).Succeeded;
        var appOnly = (await services.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(AppPermissionAuthenticationOptions.BackupsRunPolicy))!;

        Assert.Multiple(async () =>
        {
            Assert.That(await Allows(Person(UserRole.SystemAdministrator), policy), Is.True);
            Assert.That(await Allows(Person(UserRole.Administrator), policy), Is.False);
            Assert.That(await Allows(Person(UserRole.SystemAdministrator, new Claim("api_key_scope", "Developer")), policy), Is.False);
            Assert.That(await Allows(Person(UserRole.SystemAdministrator), appOnly), Is.False);
        });
    }

    [Test]
    public async Task StudioSchedule_AuditsAndDropsTheRequest_AndRefusesBadValues()
    {
        using var directory = new TempDirectory();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Installation:BackupRequestsDirectory"] = directory.Path }).Build();
        var audit = new Audit();
        var controller = new InstallController(null!, configuration, null!, null!, null!, audit)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        async Task<int> Put(int keep, string time)
            => (await controller.SetBackupSchedule(new BackupSettingsBody(keep, time), default) as IStatusCodeActionResult)?.StatusCode ?? 0;

        Assert.That(await Put(1, "03:00"), Is.EqualTo(400));
        Assert.That(audit.Events, Is.Empty);
        Assert.That(await Put(7, "03:30"), Is.EqualTo(202));
        Assert.That(Directory.GetFiles(directory.Path), Is.Not.Empty);
        Assert.That(audit.Events.Single().FailOnError, Is.True);
    }

    [Test]
    public async Task Settings_AreForSystemAdministratorsOnly_AndRefuseTooFewBackupsOrBadTimes()
    {
        var appId = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var other = Guid.NewGuid();
        var tokens = new ViewerTokenService(DataProtectionProvider.Create("backup" + Guid.NewGuid().ToString("N")));
        var db = AppAuthorizationTestData.CreateDbContext();
        var roleId = Guid.NewGuid();
        db.Roles.Add(new ApplicationRole { Id = roleId, Name = UserRole.SystemAdministrator, NormalizedName = UserRole.SystemAdministrator.ToUpperInvariant() });
        db.UserRoles.Add(new ApplicationUserRole { UserId = admin, RoleId = roleId });
        await db.SaveChangesAsync();
        var authorization = new ResourceAuthorizationService(db, new UserContextService(new HttpContextAccessor()));
        using var directory = new TempDirectory();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Installation:BackupRequestsDirectory"] = directory.Path }).Build();
        var audit = new Audit();

        async Task<int> Put(string? token, int keep, string? time)
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("app_id", appId.ToString())], "AppPermission")) };
            if (token is not null) http.Request.Headers[ViewerHeaders.Token] = token;
            var controller = new BackupSettingsController(configuration, tokens, authorization, audit) { ControllerContext = new ControllerContext { HttpContext = http } };
            return (await controller.Set(new BackupSettingsBody(keep, time), default) as IStatusCodeActionResult)?.StatusCode ?? 0;
        }

        Assert.That(await Put(null, 14, "01:00"), Is.EqualTo(403));
        Assert.That(await Put(tokens.Create(appId, other), 14, "01:00"), Is.EqualTo(403));
        Assert.That(await Put(tokens.Create(Guid.NewGuid(), admin), 14, "01:00"), Is.EqualTo(403));
        var adminToken = tokens.Create(appId, admin);
        foreach (var (keep, time) in new[] { (2, "01:00"), (0, "01:00"), (-5, "01:00"), (1000, "01:00"), (7, "24:00"), (7, "1:00"), (7, "03:00:00"), (7, "abc"), (7, null) })
            Assert.That(await Put(adminToken, keep, time), Is.EqualTo(400), $"{keep} {time}");
        Assert.That(audit.Events, Is.Empty);
        Assert.That(Directory.GetFiles(directory.Path), Is.Empty);

        Assert.That(await Put(adminToken, 14, "01:00"), Is.EqualTo(202));
        Assert.That(File.ReadAllText(Path.Combine(directory.Path, "settings.json")), Is.EqualTo("{\"keep\":14,\"time\":\"01:00\"}"));
        Assert.That(audit.Events.Single().ActorUserId, Is.EqualTo(admin));
        Assert.That(await Put(adminToken, 14, "01:00"), Is.EqualTo(409));
    }

    [Test]
    public async Task RestoreApp_IsForSystemAdministratorsOnly_AndRefusesUnknownBackupsAndApps()
    {
        var appId = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var other = Guid.NewGuid();
        var tokens = new ViewerTokenService(DataProtectionProvider.Create("backup" + Guid.NewGuid().ToString("N")));
        var db = AppAuthorizationTestData.CreateDbContext();
        var roleId = Guid.NewGuid();
        db.Roles.Add(new ApplicationRole { Id = roleId, Name = UserRole.SystemAdministrator, NormalizedName = UserRole.SystemAdministrator.ToUpperInvariant() });
        db.UserRoles.Add(new ApplicationUserRole { UserId = admin, RoleId = roleId });
        await db.SaveChangesAsync();
        var authorization = new ResourceAuthorizationService(db, new UserContextService(new HttpContextAccessor()));
        using var directory = new TempDirectory();
        using var status = new TempDirectory();
        File.WriteAllText(Path.Combine(status.Path, "backup.json"),
            "{\"backups\":[{\"name\":\"automaton-20261201T030000Z\",\"apps\":[{\"id\":\"quick-poll\",\"kind\":\"compose\",\"sizeBytes\":10}]},{\"name\":\"automaton-20261202T030000Z\"}]}");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Installation:BackupRequestsDirectory"] = directory.Path, ["Installation:StatusDirectory"] = status.Path
        }).Build();
        var audit = new Audit();

        async Task<int> Post(string? token, string? backup, string? app)
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("app_id", appId.ToString())], "AppPermission")) };
            if (token is not null) http.Request.Headers[ViewerHeaders.Token] = token;
            var controller = new BackupAppRestoreController(configuration, tokens, authorization, audit) { ControllerContext = new ControllerContext { HttpContext = http } };
            return (await controller.Restore(new BackupAppRestoreBody(backup, app), default) as IStatusCodeActionResult)?.StatusCode ?? 0;
        }

        const string backupName = "automaton-20261201T030000Z";
        Assert.That(await Post(null, backupName, "quick-poll"), Is.EqualTo(403));
        Assert.That(await Post(tokens.Create(appId, other), backupName, "quick-poll"), Is.EqualTo(403));
        Assert.That(await Post(tokens.Create(Guid.NewGuid(), admin), backupName, "quick-poll"), Is.EqualTo(403));
        var adminToken = tokens.Create(appId, admin);
        foreach (var (backup, app) in new (string?, string?)[] { ("automaton-20260101T030000Z", "quick-poll"), (backupName, "other-app"), ("automaton-20261202T030000Z", "quick-poll"),
            ("../etc", "quick-poll"), (backupName, "../quick-poll"), (null, "quick-poll"), (backupName, null) })
            Assert.That(await Post(adminToken, backup, app), Is.EqualTo(400), $"{backup} {app}");
        Assert.That(audit.Events, Is.Empty);
        Assert.That(Directory.GetFiles(directory.Path), Is.Empty);

        Assert.That(await Post(adminToken, backupName, "quick-poll"), Is.EqualTo(202));
        Assert.That(File.ReadAllText(Path.Combine(directory.Path, "restore-app.json")), Is.EqualTo("{\"backup\":\"automaton-20261201T030000Z\",\"app\":\"quick-poll\"}"));
        Assert.That(audit.Events.Single().ActorUserId, Is.EqualTo(admin));
        Assert.That(await Post(adminToken, backupName, "quick-poll"), Is.EqualTo(409));
    }

    [Test]
    public async Task StudioRestoreApp_RefusesUnknownBackupsAndApps_AuditsFirst_AndDropsOneRequest()
    {
        var admin = Guid.NewGuid();
        var appId = Guid.NewGuid();
        using var directory = new TempDirectory();
        using var status = new TempDirectory();
        File.WriteAllText(Path.Combine(status.Path, "backup.json"),
            $"{{\"backups\":[{{\"name\":\"automaton-20261201T030000Z\",\"apps\":[{{\"id\":\"{appId}\",\"kind\":\"web\",\"sizeBytes\":10}}]}},{{\"name\":\"automaton-20261202T030000Z\"}}]}}");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Installation:BackupRequestsDirectory"] = directory.Path, ["Installation:StatusDirectory"] = status.Path
        }).Build();
        var audit = new Audit();

        async Task<int> Post(Guid app, string? backup)
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, admin.ToString())], "test")) };
            var controller = new InstallController(null!, configuration, new InstallationTestFixture.SetupEnvironment(), null!, null!, audit)
            { ControllerContext = new ControllerContext { HttpContext = http } };
            return (await controller.RestoreApp(app, new InstallAppRestoreBody(backup), default) as IStatusCodeActionResult)?.StatusCode ?? 0;
        }

        Assert.That(await Post(appId, "automaton-20260101T030000Z"), Is.EqualTo(400));
        Assert.That(await Post(Guid.NewGuid(), "automaton-20261201T030000Z"), Is.EqualTo(400));
        Assert.That(await Post(appId, "automaton-20261202T030000Z"), Is.EqualTo(400));
        Assert.That(await Post(appId, null), Is.EqualTo(400));
        Assert.That(audit.Events, Is.Empty);

        Assert.That(await Post(appId, "automaton-20261201T030000Z"), Is.EqualTo(202));
        Assert.That(File.ReadAllText(Path.Combine(directory.Path, "restore-app.json")), Is.EqualTo($"{{\"backup\":\"automaton-20261201T030000Z\",\"app\":\"{appId}\"}}"));
        Assert.That(audit.Events.Single().ActorUserId, Is.EqualTo(admin));
        Assert.That(await Post(appId, "automaton-20261201T030000Z"), Is.EqualTo(409));
    }

    [Test]
    public void StudioRestoreApp_IsOnlyForSystemAdministrators()
    {
        var authorize = typeof(InstallController).GetMethod(nameof(InstallController.RestoreApp))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single();
        Assert.That(authorize.Roles, Is.EqualTo(UserRole.SystemAdministrator));
    }

    [Test]
    public void BackupsRestore_IsASupportedPermission_WithItsOwnAppOnlyPolicy()
    {
        Assert.That(Automaton.Core.Models.ApplicationContractValidator.SupportedPermissions, Does.Contain("backups:restore"));
        Assert.That(typeof(BackupAppRestoreController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Policy, Is.EqualTo("AppPermission:backups:restore"));
    }

    [Test]
    public void BackupsRun_IsASupportedPermission_AndHasItsOwnAppOnlyPolicy()
    {
        Assert.That(Automaton.Core.Models.ApplicationContractValidator.SupportedPermissions, Does.Contain("backups:run"));
        Assert.That(typeof(BackupRunController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Policy, Is.EqualTo("AppPermission:backups:run"));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "backup-run-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
