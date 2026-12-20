using System.Reflection;
using Automaton.Api.Mcp;
using Automaton.Api.Data;
using Microsoft.Extensions.Configuration;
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

    [Test]
    public async Task InstallFromGit_APrivateRepoWithoutTheUserSecret_NamesGitAccessToken_AndSendsNoAuthorization()
    {
        var seen = new List<string?>();
        var (manager, _, _) = Build(request => { seen.Add(request.Headers.Authorization?.ToString()); return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound); }, withSecret: false);

        var failure = Assert.ThrowsAsync<McpUserException>(() => manager.InstallFromGitAsync("acme/priv", null, null, null, default));

        Assert.That(failure!.Message, Does.Contain("GIT_ACCESS_TOKEN").And.Not.Contain(Token));
        Assert.That(seen, Is.Not.Empty.And.All.Null);
    }

    [Test]
    public async Task InstallFromGit_WithTheUserSecret_UsesItAgainstGitHub_AndNeverReturnsIt()
    {
        var seen = new List<string?>();
        var (manager, _, db) = Build(request => { seen.Add(request.Headers.Authorization?.ToString()); return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound); }, withSecret: true);

        var failure = Assert.ThrowsAsync<McpUserException>(() => manager.InstallFromGitAsync("acme/priv", null, null, null, default));

        Assert.That(seen, Is.Not.Empty.And.All.EqualTo("Bearer " + Token));
        Assert.That(failure!.Message, Does.Not.Contain(Token));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(db.AuditEvents.ToList()), Does.Not.Contain(Token));
    }

    private static (AppMcpManager Manager, Guid User, ApplicationDbContext Db) Build(Func<HttpRequestMessage, HttpResponseMessage> respond, bool withSecret)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var user = Guid.NewGuid();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, user, "app");
        db.SaveChanges();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var audit = new SecretAuditLog(new AuditEventService(db, users, new Microsoft.AspNetCore.Http.HttpContextAccessor()), db);
        var secrets = new AppSecretService(db, new SecretStore(db, protector), protector, new ResourceAuthorizationService(db, users), audit);
        if (withSecret) secrets.SetAsync(appId, user, AppSecretScopes.User, AppCatalogInstallService.TokenSecretName, Token, null, default).GetAwaiter().GetResult();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Catalog:MinimumRefreshSeconds"] = "0" }).Build();
        var factory = new Factory(new Stub(respond));
        var catalog = new AppCatalogService(db, factory, config, Microsoft.Extensions.Logging.Abstractions.NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
        var installer = new AppCatalogInstallService(db, users, null!, null!, null!, null!, factory, config, catalog, secrets);
        var manager = new AppMcpManager(null!, null!, null!, null!, secrets, catalog, installer, null!, db,
            new ResourceAuthorizationService(db, users), users, new ConfirmedGuard(), null!, null!, null!);
        return (manager, user, db);
    }

    private sealed class ConfirmedGuard : ConfirmedEmailGuardService
    {
        public ConfirmedGuard() : base(null!) { }
        public override Task<bool> IsConfirmedAsync(Guid userId) => Task.FromResult(true);
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
