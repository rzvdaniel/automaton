using Automaton.Api.Enums;
using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public class ConnectGitTests
{
    private const string First = "0123456789abcdef0123456789abcdef01234567";
    private const string Second = "89abcdef0123456789abcdef0123456789abcdef";
    private const string Token = "ghp_secret_value_for_tests";
    private const string App = """{"runtime":{"image":"node:22","command":{"executable":"node","arguments":["new.js"]}},"storage":{"dataDirectory":"data"}}""";

    [Test]
    public async Task Connect_KeepsTheApp_SavesItsFiles_DeploysTheRepository_AndLaterUpdatesFollowIt()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Secrets.SetAsync(rig.AppId, rig.Owner, "OTHER_KEY", "other", default);
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);

        var operation = await rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/priv", Branch = "dev", TokenSecret = "GIT_ACCESS_TOKEN", ConfirmReplace = true }, default);

        var app = await rig.AppAsync();
        Assert.That((app.InstalledFromRepo, app.InstalledFromCommit, app.InstalledFromBranch), Is.EqualTo(("acme/priv", First, "dev")));
        Assert.That(File.Exists(Path.Combine(rig.Source, "new.js")) && !File.Exists(Path.Combine(rig.Source, "old.js")), Is.True);
        Assert.That(File.Exists(Path.Combine(rig.Source, ".automatonignore")), Is.False, "the uploaded app's ignore list must not hide the repository's files");
        Assert.That(JsonDocument.Parse(File.ReadAllText(Path.Combine(rig.Source, "automaton.json"))).RootElement.GetProperty("slug").GetString(), Is.EqualTo("my-game"));
        Assert.That((await rig.Db.AppVersions.SingleAsync()).Summary, Does.Contain("before connecting to acme/priv"));
        Assert.That(await rig.Db.DeploymentOperations.AnyAsync(x => x.Id == operation.OperationId && x.WebAppId == rig.AppId), Is.True);
        Assert.That(await rig.Secrets.ReadAppSecretAsync(rig.AppId, "OTHER_KEY", default), Is.EqualTo("other"));
        Assert.That(await rig.Secrets.ReadAppSecretAsync(rig.AppId, "GIT_ACCESS_TOKEN", default), Is.EqualTo(Token));

        rig.Commit = Second;
        var update = await rig.Updater.GetAsync(rig.AppId, default);
        Assert.That((update.Available, update.LatestCommit, update.Edited), Is.EqualTo((true, Second, false)));
    }

    [Test]
    public async Task APublicRepository_NeedsNoToken_AndAsksGitHubOnceForRepeatedChecks()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);
        await rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/pub", TokenSecret = "GIT_ACCESS_TOKEN", ConfirmReplace = true }, default);
        Assert.That(await rig.Secrets.ReadAppSecretAsync(rig.AppId, "GIT_ACCESS_TOKEN", default), Is.Null, "a public repository must not leave the personal token on the app");
        rig.Commit = Second;
        rig.Asked.Clear();

        var update = await rig.Updater.GetAsync(rig.AppId, default);
        await rig.Updater.GetAsync(rig.AppId, default, refresh: true);

        Assert.That((update.Available, update.LatestCommit), Is.EqualTo((true, Second)));
        Assert.That(rig.Asked, Is.EqualTo(new[] { "/repos/acme/pub/commits/HEAD" }));
    }

    [TestCase("""{"storage":{"dataDirectory":"state"}}""", true, "does not keep this app's data", TestName = "AnotherDataFolder_IsRefused")]
    [TestCase("""{"storage":{"dataDirectory":"data"}}""", false, "Confirm to go on", TestName = "WithoutConfirmation_NothingChanges")]
    [TestCase("""{"storage":{"dataDirectory":"data"},"build":{"outputDirectory":"dist"},"runtime":{"image":"node:22","command":{"executable":"node"}}}""", true, "prebuilt", TestName = "ARepositoryTheServerCannotBuild_IsRefused")]
    [TestCase("""{"storage":{"dataDirectory":"data"},"runtime":{"command":{"executable":"node"}}}""", true, "", TestName = "ARepositoryADeployWouldRefuse_IsRefusedFirst")]
    public async Task ARefusal_ChangesNothing(string application, bool confirm, string reason)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Application = application;

        var failure = Assert.CatchAsync(() => rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/pub", ConfirmReplace = confirm }, default));

        Assert.That(failure!.Message, Does.Contain(reason));
        await rig.AssertUnchangedAsync();
    }

    [Test]
    public async Task WhenTheTokenCannotBeSaved_NothingChanges()
    {
        await using var rig = await Rig.CreateAsync();
        for (var i = 0; i < AppSecretService.MaxSecretsPerApp; i++) await rig.Secrets.SetAsync(rig.AppId, rig.Owner, $"KEY_{i}", "x", default);
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);

        Assert.CatchAsync<ArgumentException>(() => rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/priv", TokenSecret = "GIT_ACCESS_TOKEN", ConfirmReplace = true }, default));

        await rig.AssertUnchangedAsync();
    }

    [TestCase("acme/priv", "GIT_ACCESS_TOKEN")]
    [TestCase("acme/pub", null)]
    public async Task TheAppsOwnSecretOfThatName_IsNotOverwritten(string repo, string? tokenSecret)
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Secrets.SetAsync(rig.AppId, rig.Owner, "GIT_ACCESS_TOKEN", "the app's own", default);
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);

        Assert.ThrowsAsync<InvalidOperationException>(() => rig.Updater.ConnectAsync(rig.AppId, new() { Repo = repo, TokenSecret = tokenSecret, ConfirmReplace = true }, default));

        Assert.That(await rig.Secrets.ReadAppSecretAsync(rig.AppId, "GIT_ACCESS_TOKEN", default), Is.EqualTo("the app's own"));
        await rig.AssertUnchangedAsync();
    }

    [Test]
    public async Task AnAppThatAlreadyHasASource_IsRefused_AndAStrangerCannotConnect()
    {
        await using var rig = await Rig.CreateAsync();
        Assert.CatchAsync<Exception>(() => rig.UpdaterFor(Guid.NewGuid()).ConnectAsync(rig.AppId, new() { Repo = "acme/pub", ConfirmReplace = true }, default));
        await rig.AssertUnchangedAsync();

        await rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/pub", ConfirmReplace = true }, default);
        var again = Assert.ThrowsAsync<InvalidOperationException>(() => rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/other", ConfirmReplace = true }, default));

        Assert.That(again!.Message, Does.Contain("already gets its updates from acme/pub"));
        Assert.That((await rig.AppAsync()).InstalledFromRepo, Is.EqualTo("acme/pub"));
    }

    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.BadGateway)]
    public async Task WhenGitHubRefusesToAnswer_TheTokenIsNotTried(HttpStatusCode status)
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);
        rig.WithoutToken = status;

        Assert.CatchAsync<ArgumentException>(() => rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/pub", TokenSecret = "GIT_ACCESS_TOKEN", ConfirmReplace = true }, default));

        Assert.That(await rig.Secrets.ReadAppSecretAsync(rig.AppId, "GIT_ACCESS_TOKEN", default), Is.Null);
        await rig.AssertUnchangedAsync();
    }

    [Test]
    public async Task ReadingANewVersion_UsesTheAppsToken_OnlyForWhoMayUpdateIt_AndItsOwnRepository()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);
        await rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/priv", TokenSecret = "GIT_ACCESS_TOKEN", ConfirmReplace = true }, default);
        async Task<Microsoft.AspNetCore.Mvc.IActionResult?> Read(Guid user, string repo, Guid? app)
        {
            var controller = new Controllers.CatalogController(null!, rig.InstallerFor(user), rig.UpdaterFor(user)) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
            return (await controller.InstallSource(repo, First, null, null, default, app)).Result;
        }

        Assert.That(await Read(rig.Owner, "acme/priv", rig.AppId), Is.InstanceOf<Microsoft.AspNetCore.Mvc.OkObjectResult>());
        Assert.That(await Read(rig.Owner, "acme/priv", null), Is.InstanceOf<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>());
        Assert.That(await Read(Guid.NewGuid(), "acme/priv", rig.AppId), Is.InstanceOf<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>());
        Assert.That(await Read(rig.Owner, "other/priv", rig.AppId), Is.InstanceOf<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>());
        Assert.That(await rig.UpdaterFor(rig.Owner).TokenForOwnRepositoryAsync(rig.AppId, new("other/priv", "", First), default), Is.Null);
        Assert.That(await rig.UpdaterFor(rig.Owner).TokenForOwnRepositoryAsync(rig.AppId, new("acme/priv", "secret-folder", First), default), Is.Null);
        Assert.That(await rig.UpdaterFor(Guid.NewGuid()).TokenForOwnRepositoryAsync(rig.AppId, new("acme/priv", "", First), default), Is.Null);
    }

    [Test]
    public async Task AnAppThatDeclaresTheTokenName_IsRefused()
    {
        await using var rig = await Rig.CreateAsync();
        (await rig.Db.WebApps.SingleAsync(x => x.Id == rig.AppId)).ApplicationContractJson = """{"secrets":[{"name":"GIT_ACCESS_TOKEN"}]}""";
        await rig.Db.SaveChangesAsync();

        Assert.ThrowsAsync<InvalidOperationException>(() => rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/pub", ConfirmReplace = true }, default));
        await rig.AssertUnchangedAsync();
    }

    [TestCase("acme/pub", "dev")]
    [TestCase("acme/pub", null)]
    [TestCase("acme/priv", null)]
    public async Task WhileGitHubDoesNotAnswer_AFailedDeployIsRetried_ButANewerCommitIsRefused(string repo, string? branch)
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Secrets.SetPersonalAsync(rig.Owner, "GIT_ACCESS_TOKEN", Token, null, default);
        await rig.Updater.ConnectAsync(rig.AppId, new() { Repo = repo, Branch = branch, TokenSecret = "GIT_ACCESS_TOKEN", ConfirmReplace = true }, default);
        await rig.FinishDeployAsync(failed: true);
        rig.Down = true;

        foreach (var refresh in new[] { true, false })
        {
            var offer = await rig.Updater.GetAsync(rig.AppId, default, refresh);
            Assert.That((offer.Available, offer.DeployFailed, offer.LatestCommit, offer.Checked), Is.EqualTo((true, true, First, (bool?)false)));
            if (refresh) Assert.That(offer.CheckError, Does.Contain("status 429"));
        }
        Assert.ThrowsAsync<ArgumentException>(() => rig.Updater.UpdateAsync(rig.AppId, new() { Commit = Second }, default));
        Assert.ThrowsAsync<ArgumentException>(() => rig.Updater.UpdateAsync(rig.AppId, new(), default));
        Assert.That(await rig.Db.DeploymentOperations.CountAsync(), Is.EqualTo(1));

        var retried = await rig.Updater.UpdateAsync(rig.AppId, new() { Commit = First }, default);

        Assert.That(await rig.Db.DeploymentOperations.AnyAsync(x => x.Id == retried.OperationId), Is.True);
        Assert.That((await rig.AppAsync()).InstalledFromCommit, Is.EqualTo(First));
    }

    [Test]
    public async Task ARetryDeploysTheInstalledCommit_AndNothingElseIsTakenForIt()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Updater.ConnectAsync(rig.AppId, new() { Repo = "acme/pub", ConfirmReplace = true }, default);
        await rig.FinishDeployAsync(failed: true);

        var gone = Assert.ThrowsAsync<InvalidOperationException>(() => rig.Updater.UpdateAsync(rig.AppId, new() { Commit = Second }, default));
        Assert.That(gone!.Message, Does.Contain("changed since you looked"));

        rig.Commit = Second;
        await rig.Updater.UpdateAsync(rig.AppId, new() { Commit = First }, default);
        Assert.That((await rig.AppAsync()).InstalledFromCommit, Is.EqualTo(First), "a retry must not install the newer commit");

        await rig.FinishDeployAsync(failed: false);
        var finished = Assert.ThrowsAsync<InvalidOperationException>(() => rig.Updater.UpdateAsync(rig.AppId, new() { Commit = First }, default));
        Assert.That(finished!.Message, Does.Contain("nothing to retry"));

        await rig.FinishDeployAsync(failed: true);
        await rig.Updater.SetPausedAsync(rig.AppId, true, default);
        var paused = Assert.ThrowsAsync<InvalidOperationException>(() => rig.Updater.UpdateAsync(rig.AppId, new() { Commit = First }, default));
        Assert.That(paused!.Message, Does.Contain("Updates are stopped"));
    }

    [Test]
    public void SameStorage_ComparesMountsAndVolumes()
    {
        var current = new ApplicationContract { Storage = new() { Mounts = [new() { Name = "saves", RelativePath = "saves" }] } };
        Assert.That(Assert.Throws<InvalidOperationException>(() => AppCatalogUpdateService.RequireSameStorage(current, new()))!.Message, Does.Contain("mount saves"));
        Assert.That(Assert.Throws<InvalidOperationException>(() => AppCatalogUpdateService.RequireSameStorage(new() { Compose = new() { Volumes = ["db"] } }, new() { Compose = new() }))!.Message, Does.Contain("volume db"));
        static ApplicationContract Db(string target) => new() { Compose = new() { Volumes = ["db"], Services = [new() { Name = "db", Mounts = [new() { Name = "db", Target = target }] }] } };
        Assert.That(Assert.Throws<InvalidOperationException>(() => AppCatalogUpdateService.RequireSameStorage(Db("/data"), Db("/elsewhere")))!.Message, Does.Contain("volume db at /data"));
        Assert.DoesNotThrow(() => AppCatalogUpdateService.RequireSameStorage(Db("/data"), Db("/data")));
        Assert.DoesNotThrow(() => AppCatalogUpdateService.RequireSameStorage(new(), current));
    }

    private sealed class Rig(ApplicationDeploymentServiceTests.DeploymentFixture fixture) : IAsyncDisposable
    {
        public Automaton.Api.Data.ApplicationDbContext Db => fixture.Db;
        public Guid AppId => fixture.AppId;
        public Guid Owner => fixture.OwnerId;
        public string Source => Path.Combine(fixture.RootPath, "AppData", "apps", Owner.ToString(), AppId.ToString(), "source");
        public string Commit { get; set; } = First;
        public string Application { get; set; } = App;
        public List<string> Asked { get; } = [];
        public HttpStatusCode? WithoutToken { get; set; }
        public bool Down { get; set; }

        public async Task FinishDeployAsync(bool failed)
        {
            Db.ChangeTracker.Clear();
            var target = await Db.AppDeploymentTargets.SingleAsync(x => x.WebAppId == AppId && x.IsDefault);
            target.Status = failed ? DeploymentTargetStatus.Failed : DeploymentTargetStatus.Running;
            foreach (var operation in await Db.DeploymentOperations.Where(x => x.WebAppId == AppId).ToListAsync())
                operation.Status = failed ? DeploymentOperationStatuses.Failed : DeploymentOperationStatuses.Succeeded;
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }
        public AppSecretService Secrets { get; private set; } = null!;
        public AppCatalogUpdateService Updater { get { ActAs(Owner); return updater; } }
        private AppCatalogUpdateService updater = null!;

        // Every HttpContextAccessor shares one context per call flow, and the storage helper sets an empty one.
        private static DefaultHttpContext ActAs(Guid user)
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "Test")) };
            _ = new HttpContextAccessor { HttpContext = http };
            return http;
        }

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig(await ApplicationDeploymentServiceTests.DeploymentFixture.CreateAsync());
            Directory.CreateDirectory(rig.Source);
            File.WriteAllText(Path.Combine(rig.Source, "automaton.json"), """{"name":"My game","slug":"my-game","application":{}}""");
            File.WriteAllText(Path.Combine(rig.Source, "old.js"), "old");
            File.WriteAllText(Path.Combine(rig.Source, ".automatonignore"), "new.js");
            var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
            var users = AppAuthorizationTestData.CreateUserContextService(rig.Owner);
            rig.Secrets = new AppSecretService(rig.Db, new SecretStore(rig.Db, protector), protector, new ResourceAuthorizationService(rig.Db, users),
                new SecretAuditLog(new AuditEventService(rig.Db, users, new HttpContextAccessor()), rig.Db));
            rig.updater = rig.UpdaterFor(rig.Owner);
            return rig;
        }

        public AppCatalogInstallService InstallerFor(Guid user)
        {
            var users = AppAuthorizationTestData.CreateUserContextService(user);
            var config = new ConfigurationBuilder().Build();
            var catalog = new AppCatalogService(Db, new Factory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(Db, null!));
            return new AppCatalogInstallService(Db, users, DeploymentFixtureServiceFactory.CreateStorage(Db, new TestWebHostEnvironment { ContentRootPath = fixture.RootPath }),
                null!, null!, new AuditEventService(Db, users, new HttpContextAccessor()), new Factory(Answer), config, catalog, Secrets);
        }

        public AppCatalogUpdateService UpdaterFor(Guid user)
        {
            var users = AppAuthorizationTestData.CreateUserContextService(user);
            var authorization = new ResourceAuthorizationService(Db, users);
            var storage = DeploymentFixtureServiceFactory.CreateStorage(Db, new TestWebHostEnvironment { ContentRootPath = fixture.RootPath });
            var config = new ConfigurationBuilder().Build();
            var audit = new AuditEventService(Db, users, new HttpContextAccessor());
            var catalog = new AppCatalogService(Db, new Factory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(Db, null!));
            var installer = InstallerFor(user);
            var cache = new MemoryCache(new MemoryCacheOptions());
            var operations = DeploymentAcceptanceServiceFactory.Create(fixture).Operations;
            return new AppCatalogUpdateService(Db, UserAppsTestServices.CreateAppsService(Db, ActAs(user)), users, authorization, storage, catalog, installer,
                new AppCatalogBackfillService(Db, catalog, installer, storage, cache, NullLogger<AppCatalogBackfillService>.Instance), new AppVersionService(Db, storage),
                new StoredSourceDeploymentService(authorization, storage, operations), null!,
                NullLogger<AppCatalogUpdateService>.Instance, audit, cache, Secrets);
        }

        public Task<WebApp> AppAsync() => Db.WebApps.AsNoTracking().SingleAsync(x => x.Id == AppId);

        public async Task AssertUnchangedAsync()
        {
            var app = await AppAsync();
            Assert.That((app.InstalledFromRepo, app.InstalledFromCommit, app.InstalledFromBranch), Is.EqualTo(((string?)null, (string?)null, (string?)null)));
            Assert.That(File.ReadAllText(Path.Combine(Source, "old.js")), Is.EqualTo("old"));
            Assert.That(await Db.AppVersions.AnyAsync(), Is.False);
            Assert.That(await Db.DeploymentOperations.AnyAsync(), Is.False);
        }

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Down) return new(HttpStatusCode.TooManyRequests);
            if (WithoutToken is { } status && request.Headers.Authorization is null) return new(status);
            if (path.Contains("/priv/") && request.Headers.Authorization?.ToString() != "Bearer " + Token) return new(HttpStatusCode.NotFound);
            if (path.Contains("/commits/")) { Asked.Add(path); return new(HttpStatusCode.OK) { Content = new StringContent(Commit) }; }
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, content) in new[] { ("automaton.json", $$"""{"name":"Repo name","application":{{Application}}}"""), ("new.js", "new") })
                {
                    using var writer = new StreamWriter(archive.CreateEntry("acme-x/" + name).Open());
                    writer.Write(content);
                }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) };
        }

        public ValueTask DisposeAsync() => fixture.DisposeAsync();
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
