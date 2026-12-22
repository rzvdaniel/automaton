using Automaton.Api.Models;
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

        Assert.That(tool.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)).Select(p => p.Name!.ToLowerInvariant()).Where(n => n != "tokensecret"), Has.None.Contain("token").And.None.Contain("secret").And.None.Contain("password"));
        var description = tool.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;
        Assert.That(description, Does.Contain("GIT_ACCESS_TOKEN"));
        Assert.That(tool.GetCustomAttribute<McpServerToolAttribute>()!.Name, Is.EqualTo(method == "InstallFromGit" ? "install_from_git" : "update_from_git"));
    }

    [Test]
    public void TheOnlyTokenRelatedArgument_IsTheNameOfAPersonalSecret_NeverAValue()
    {
        var parameter = typeof(AppMcpManageTools).GetMethod("InstallFromGit")!.GetParameters().Single(p => p.Name == "tokenSecret");
        var description = parameter.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;
        Assert.That(description, Does.StartWith("Name of the secret"));
    }

    [Test]
    public async Task ThePersonalVault_NeedsNoApp_IsPerUser_AndNeverReturnsTheValue()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var user = Guid.NewGuid();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var audit = new SecretAuditLog(new AuditEventService(db, users, new Microsoft.AspNetCore.Http.HttpContextAccessor()), db);
        var secrets = new AppSecretService(db, new SecretStore(db, protector), protector, new ResourceAuthorizationService(db, users), audit);

        await secrets.SetPersonalAsync(user, "REPO_B_TOKEN", Token, "repo b", default);

        var listed = await secrets.ListPersonalAsync(user, default);
        Assert.That(listed.Select(s => s.Name), Is.EqualTo(new[] { "REPO_B_TOKEN" }));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(listed), Does.Not.Contain(Token));
        Assert.That(await secrets.ListPersonalAsync(Guid.NewGuid(), default), Is.Empty);
        Assert.That(await secrets.ReadUserSecretAsync(user, "REPO_B_TOKEN", default), Is.EqualTo(Token));
        Assert.That(await secrets.DeletePersonalAsync(user, "REPO_B_TOKEN", default), Is.True);
        Assert.That(await secrets.DeletePersonalAsync(user, "REPO_B_TOKEN", default), Is.False);
        Assert.That(System.Text.Json.JsonSerializer.Serialize(db.AuditEvents.ToList()), Does.Not.Contain(Token));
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

        var failure = Assert.ThrowsAsync<McpUserException>(() => manager.InstallFromGitAsync("acme/priv", null, null, null, null, default));

        Assert.That(failure!.Message, Does.Contain("GIT_ACCESS_TOKEN").And.Not.Contain(Token));
        Assert.That(seen, Is.Not.Empty.And.All.Null);
    }

    [Test]
    public async Task InstallFromGit_WithTheUserSecret_UsesItAgainstGitHub_AndNeverReturnsIt()
    {
        var seen = new List<string?>();
        var (manager, _, db) = Build(request => { seen.Add(request.Headers.Authorization?.ToString()); return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound); }, withSecret: true);

        var failure = Assert.ThrowsAsync<McpUserException>(() => manager.InstallFromGitAsync("acme/priv", null, null, null, null, default));

        Assert.That(seen, Is.Not.Empty.And.All.EqualTo("Bearer " + Token));
        Assert.That(failure!.Message, Does.Not.Contain(Token));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(db.AuditEvents.ToList()), Does.Not.Contain(Token));
    }


    [Test]
    public async Task InstallFromGit_Succeeds_ListsTheMissingSecretByName_AuditsTheCall_AndNeverReturnsTheToken()
    {
        var f = BuildWithFakes(declareToken: true);

        var result = await f.Manager.InstallFromGitAsync("acme/priv", "apps/x", "main", null, null, default);

        var json = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.That(f.Installer.Requests.Single(), Has.Property("Repo").EqualTo("acme/priv").And.Property("Branch").EqualTo("main").And.Property("Token").EqualTo(Token));
        Assert.That(json, Does.Contain("OPENAI_API_KEY").And.Contain("\"deployed\":false").And.Not.Contain(Token));
        AssertAudited(f.Db, "install_from_git", f.AppId);
    }

    [Test]
    public async Task UpdateFromGit_OnAnOwnedApp_RedeploysWithTheStoredSecret_AuditsTheCall_AndNeverReturnsTheToken()
    {
        var f = BuildWithFakes(declareToken: false);

        var result = await f.Manager.UpdateFromGitAsync(f.AppId, default);

        Assert.That(f.Updater.Updated, Is.EqualTo(new[] { f.AppId }));
        Assert.That(f.Manager.Waited, Is.EqualTo(f.Updater.OperationId));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(result), Does.Contain("\"deployed\":true").And.Not.Contain(Token));
        AssertAudited(f.Db, "update_from_git", f.AppId);
    }

    private static void AssertAudited(ApplicationDbContext db, string tool, Guid appId)
    {
        var events = db.AuditEvents.Where(e => e.EntityId == appId).ToList();
        var serialized = System.Text.Json.JsonSerializer.Serialize(events);
        Assert.That(serialized, Does.Contain(tool).And.Contain("mcp").And.Not.Contain(Token));
    }

    private static (RecordingManager Manager, FakeInstaller Installer, FakeUpdater Updater, ApplicationDbContext Db, Guid AppId) BuildWithFakes(bool declareToken)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var user = Guid.NewGuid();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, user, "app");
        db.WebApps.Single(a => a.Id == appId).ApplicationContractJson = Automaton.Core.Models.ApplicationContractSerialization.Serialize(new Automaton.Core.Models.ApplicationContract
        {
            Secrets = declareToken ? [new Automaton.Core.Models.ApplicationSecretDeclaration { Name = "OPENAI_API_KEY" }] : [],
        });
        db.SaveChanges();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var audit = new AuditEventService(db, users, new Microsoft.AspNetCore.Http.HttpContextAccessor());
        var secrets = new AppSecretService(db, new SecretStore(db, protector), protector, new ResourceAuthorizationService(db, users), new SecretAuditLog(audit, db));
        secrets.SetAsync(appId, user, AppSecretScopes.User, AppCatalogInstallService.TokenSecretName, Token, null, default).GetAwaiter().GetResult();
        var installer = new FakeInstaller(appId);
        var updater = new FakeUpdater();
        var manager = new RecordingManager(secrets, installer, db, new ResourceAuthorizationService(db, users), users, updater, audit);
        return (manager, installer, updater, db, appId);
    }

    private sealed class RecordingManager(AppSecretService secrets, IGitAppInstaller installer, ApplicationDbContext db, ResourceAuthorizationService authorization, UserContextService users, IGitAppUpdater updater, Automaton.Api.Services.Interfaces.IAuditEventService audit)
        : AppMcpManager(null!, null!, null!, null!, secrets, null!, installer, null!, db, authorization, users, new ConfirmedGuard(), null!, null!, new ConfigurationService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://studio.example.com" }).Build()), null, null, updater, audit)
    {
        public Guid Waited { get; private set; }

        internal override Task<object> WaitForOperationAsync(Guid appId, Guid userId, Guid operationId, CancellationToken token)
        {
            Waited = operationId;
            return Task.FromResult<object>(new { appId, deployed = true });
        }
    }

    private sealed class FakeInstaller(Guid appId) : IGitAppInstaller
    {
        public List<CatalogInstallRequest> Requests { get; } = [];

        public Task<Automaton.Api.Models.AppModel> InstallAsync(CatalogInstallRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new Automaton.Api.Models.AppModel { Id = appId, Name = "app" });
        }
    }

    private sealed class FakeUpdater : IGitAppUpdater
    {
        public Guid OperationId { get; } = Guid.NewGuid();
        public List<Guid> Updated { get; } = [];

        public Task<Automaton.Api.Models.DeploymentOperationResponse> UpdateAsync(Guid appId, AppCatalogUpdateRequest request, CancellationToken cancellationToken)
        {
            Updated.Add(appId);
            return Task.FromResult(new Automaton.Api.Models.DeploymentOperationResponse { OperationId = OperationId });
        }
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
