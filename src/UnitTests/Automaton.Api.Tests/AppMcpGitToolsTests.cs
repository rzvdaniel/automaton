using System.Reflection;
using Automaton.Api.Mcp;
using Automaton.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using ModelContextProtocol.Server;

namespace Automaton.Api.Tests;

[TestFixture]
public class AppMcpGitToolsTests
{
    private const string Token = "ghp_secret_value_for_tests";

    [TestCase("InstallFromGit")]
    [TestCase("UpdateFromGit")]
    public void TheGitTools_TakeNoTokenOrSecretArgument_AndSayTheTokenIsASecret(string method)
    {
        var tool = typeof(AppMcpManageTools).GetMethod(method)!;

        Assert.That(tool.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)).Select(p => p.Name!.ToLowerInvariant()), Has.None.Contain("token").And.None.Contain("secret").And.None.Contain("password"));
        var description = tool.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;
        Assert.That(description, Does.Contain("GIT_ACCESS_TOKEN"));
        Assert.That(tool.GetCustomAttribute<McpServerToolAttribute>()!.Name, Is.EqualTo(method == "InstallFromGit" ? "install_from_git" : "update_from_git"));
    }

    [Test]
    public async Task TheUserVaultToken_IsReadOnlyForItsOwner_AndNeverAppearsInTheAuditTrail()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var user = Guid.NewGuid();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, user, "app");
        await db.SaveChangesAsync();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var audit = new SecretAuditLog(new AuditEventService(db, users, new Microsoft.AspNetCore.Http.HttpContextAccessor()), db);
        var secrets = new AppSecretService(db, new SecretStore(db, protector), protector, new ResourceAuthorizationService(db, users), audit);

        await secrets.SetAsync(appId, user, AppSecretScopes.User, AppCatalogInstallService.TokenSecretName, Token, null, default);

        Assert.That(await secrets.ReadUserSecretAsync(user, AppCatalogInstallService.TokenSecretName, default), Is.EqualTo(Token));
        Assert.That(await secrets.ReadUserSecretAsync(Guid.NewGuid(), AppCatalogInstallService.TokenSecretName, default), Is.Null);
        Assert.That(System.Text.Json.JsonSerializer.Serialize(db.AuditEvents.ToList()), Does.Not.Contain(Token));
    }

    [Test]
    public async Task UpdateFromGit_AnotherUsersApp_IsNotFound()
    {
        var owner = Guid.NewGuid();
        var appId = Guid.NewGuid();
        await using var db = AppAuthorizationTestData.CreateDbContext();
        AppAuthorizationTestData.SeedApp(db, appId, owner, "owner-app");
        await db.SaveChangesAsync();
        var users = AppAuthorizationTestData.CreateUserContextService(Guid.NewGuid());
        var manager = new AppMcpManager(null!, null!, null!, null!, null!, null!, null!, null!, db,
            new ResourceAuthorizationService(db, users), users, null!, null!, null!, null!);

        var failure = Assert.ThrowsAsync<McpUserException>(() => manager.UpdateFromGitAsync(appId, default));

        Assert.That(failure!.Message, Is.EqualTo(AppMcpReader.NotFound));
    }
}
