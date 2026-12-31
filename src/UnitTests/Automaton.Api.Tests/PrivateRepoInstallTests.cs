using Automaton.Api.Models;
using System.IO.Compression;
using Automaton.Api.Config;
using Automaton.Core.Enums;
using System.Net;
using System.Text.Json;
using Automaton.Api.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Automaton.Api.Data;
using Automaton.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public class PrivateRepoInstallTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Token = "ghp_secret_value_for_tests";

    [Test]
    public async Task APrivateRepo_ResolvesAndDownloadsOnlyWithTheToken_AndAPublicRepoNeedsNone()
    {
        var calls = new List<(string Host, string? Auth)>();
        var handler = new Stub(request =>
        {
            var auth = request.Headers.Authorization?.ToString();
            calls.Add((request.RequestUri!.Host, auth));
            var isPrivate = request.RequestUri.AbsolutePath.Contains("/priv/");
            if (isPrivate && auth != "Bearer " + Token) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.RequestUri.AbsolutePath.Contains("/commits/")) return Text(Commit);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
        });
        var installer = Installer(handler);

        var source = await installer.ResolveUrlAsync("https://github.com/acme/priv", default, Token);
        using var privatePackage = await installer.DownloadAsync(source, default, Token);
        var publicSource = await installer.ResolveUrlAsync("https://github.com/acme/pub", default);
        using var publicPackage = await installer.DownloadAsync(publicSource, default);

        Assert.That(source.Commit, Is.EqualTo(Commit));
        Assert.That(calls.Where(call => call.Auth is not null).Select(call => call.Host).Distinct(), Is.EquivalentTo(new[] { "api.github.com" }));
        Assert.That(calls.Skip(2).All(call => call.Auth is null), Is.True);
    }

    [Test]
    public void AMissingTokenOrUnreadableRepo_SaysNotFoundOrNoReadAccess_WithoutTheToken()
    {
        var installer = Installer(new Stub(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        var withoutToken = Assert.CatchAsync<ArgumentException>(() => installer.ResolveUrlAsync("https://github.com/acme/priv", default));
        var withToken = Assert.CatchAsync<ArgumentException>(() => installer.DownloadAsync(new("acme/priv", "", Commit), default, Token));

        Assert.That(withoutToken!.Message, Does.Contain("not found, or the token has no read access"));
        Assert.That(withToken!.Message, Does.Contain("not found, or the token has no read access").And.Not.Contain(Token));
    }

    [TestCase(HttpStatusCode.NotFound, 404)]
    [TestCase(HttpStatusCode.Forbidden, 400)]
    public async Task Resolve_TellsNotFoundFromNoAnswer_AndReadsTheCallersTokenByName(HttpStatusCode withoutToken, int expected)
    {
        var (db, secrets, user, _) = Seeded();
        await secrets.SetPersonalAsync(user, AppCatalogInstallService.TokenSecretName, Token, null, default);
        var handler = new Stub(request => request.Headers.Authorization?.Parameter == Token ? Text(Commit) : new HttpResponseMessage(withoutToken));
        var controller = new Controllers.CatalogController(null!, Installer(handler, db, secrets, user), null!) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

        var anonymous = (await controller.Resolve("https://github.com/acme/priv", null, default)).Result;
        var named = (await controller.Resolve("https://github.com/acme/priv", AppCatalogInstallService.TokenSecretName, default)).Result;
        var missing = (await controller.Resolve("https://github.com/acme/priv", "NOT_SAVED", default)).Result;

        Assert.That(((Microsoft.AspNetCore.Mvc.ObjectResult)anonymous!).StatusCode, Is.EqualTo(expected));
        Assert.That(((Microsoft.AspNetCore.Mvc.ObjectResult)named!).Value, Is.EqualTo(new GitAppSource("acme/priv", "", Commit, "HEAD")));
        Assert.That(((Microsoft.AspNetCore.Mvc.ObjectResult)missing!).StatusCode, Is.EqualTo(400));
    }

    [Test]
    public async Task ARedirectToAnotherHost_IsFollowedWithoutTheToken()
    {
        var seen = new List<(string Host, string? Auth)>();
        var handler = new Stub(request =>
        {
            seen.Add((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            if (request.RequestUri.Host == "api.github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example.com/archive.zip");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
        });

        using var package = await Installer(handler).DownloadAsync(new("acme/priv", "", Commit), default, Token);

        Assert.That(seen, Is.EqualTo(new (string, string?)[] { ("api.github.com", "Bearer " + Token), ("evil.example.com", null) }));
    }

    [Test]
    public async Task ARedirectToTheArchiveHost_KeepsTheToken()
    {
        var seen = new List<(string Host, string? Auth)>();
        var handler = new Stub(request =>
        {
            seen.Add((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            if (request.RequestUri.Host == "api.github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://codeload.github.com/acme/priv/legacy.zip/" + Commit);
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
        });

        using var package = await Installer(handler).DownloadAsync(new("acme/priv", "", Commit), default, Token);

        Assert.That(seen[1], Is.EqualTo(("codeload.github.com", "Bearer " + Token)));
    }

    [Test]
    public async Task Update_ReadsTheStoredSecret_AndRedeploysTheNewestCommitOfANonCatalogApp()
    {
        var (db, secrets, user, appId) = Seeded();
        await secrets.SetAsync(appId, user, AppCatalogInstallService.TokenSecretName, Token, default);
        var resolved = new List<string?>();
        var handler = new Stub(request =>
        {
            resolved.Add(request.Headers.Authorization?.ToString());
            return Text(Commit);
        });
        var installer = Installer(handler, db);
        var update = Updater(db, installer, secrets);
        var installed = new GitAppSource("acme/priv", "", new string('a', 40));

        var stored = await update.StoredTokenAsync(appId, default);
        var target = await update.CurrentTargetAsync(installed, Commit, stored, default);
        var withoutSecret = await update.StoredTokenAsync(Guid.NewGuid(), default);

        Assert.That(stored, Is.EqualTo(Token));
        Assert.That(withoutSecret, Is.Null);
        Assert.That(target, Is.EqualTo(new GitAppSource("acme/priv", "", Commit)));
        Assert.That(resolved, Is.EqualTo(new[] { "Bearer " + Token }));
        Assert.ThrowsAsync<InvalidOperationException>(() => update.CurrentTargetAsync(installed, Commit, null, default));
    }

    [TestCase("dev", "/commits/dev")]
    [TestCase(null, "/commits/HEAD")]
    public async Task Update_FollowsTheInstalledBranch(string? branch, string expected)
    {
        var paths = new List<string>();
        var installer = Installer(new Stub(request => { paths.Add(request.RequestUri!.AbsolutePath); return Text(Commit); }));
        var (db, secrets, _, _) = Seeded();

        await Updater(db, installer, secrets).CurrentTargetAsync(new("acme/priv", "", new string('a', 40), branch), Commit, Token, default);

        Assert.That(paths.Single(), Does.EndWith(expected));
    }

    [TestCase("dev", "dev", "/commits/dev")]
    [TestCase("HEAD", "HEAD", "/commits/HEAD")]
    public async Task AnInstallKeepsItsBranch_AndTheUpdateCheckAsksForIt(string branch, string? stored, string expected)
    {
        var root = Directory.CreateTempSubdirectory("automaton-branch-").FullName;
        try
        {
            var (db, secrets, user, _) = Seeded();
            var asked = new List<string>();
            var factory = new Factory(new Stub(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("/priv/") && request.Headers.Authorization is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (!path.Contains("/commits/")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
                asked.Add(path);
                return Text(Commit);
            }));
            var (installer, updater) = InstallAndUpdate(db, secrets, user, root, factory);

            var app = await installer.InstallAsync(new CatalogInstallRequest { Repo = "acme/priv", Branch = branch, Token = Token }, default);
            var update = await updater.GetAsync(app.Id, default);

            Assert.That((await db.WebApps.SingleAsync(x => x.InstalledFromRepo == "acme/priv")).InstalledFromBranch, Is.EqualTo(stored));
            Assert.That(update.Available, Is.False);
            Assert.That(asked, Has.Count.EqualTo(2).And.All.EndsWith(expected));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestCase("https://github.com/acme/pub", true)]
    [TestCase("https://github.com/acme/priv", true)]
    [TestCase("https://github.com/acme/pub/tree/" + Commit, false)]
    [TestCase("https://github.com/acme/priv/tree/" + Commit, false)]
    [TestCase("https://github.com/acme/pub/tree/0123456", false)]
    public async Task ADefaultBranchInstallIsOfferedANewerCommit_AndAnExactCommitInstallStaysOnIts(string url, bool offered)
    {
        var root = Directory.CreateTempSubdirectory("automaton-follow-").FullName;
        try
        {
            var (db, secrets, user, _) = Seeded();
            var newest = Commit;
            var newer = new string('b', 40);
            var factory = new Factory(new Stub(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("/priv/") && request.Headers.Authorization is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return path.Contains("/commits/") ? Text(path.EndsWith("/HEAD") ? newest : Commit)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
            }));
            var (installer, updater) = InstallAndUpdate(db, secrets, user, root, factory, """{"schemaVersion":1,"repo":"owner/apps","apps":[]}""");
            var token = url.Contains("/priv") ? Token : null;
            var source = await installer.ResolveUrlAsync(url, default, token);
            var app = await installer.InstallAsync(new CatalogInstallRequest { Repo = source.Repo, Commit = source.Commit, Branch = source.Branch, Token = token }, default);

            newest = newer;
            var update = await updater.GetAsync(app.Id, default, refresh: true);

            Assert.That((update.Available, update.LatestCommit), Is.EqualTo((offered, offered ? newer : null)));
            Assert.That(update.Checked, Is.EqualTo(offered ? true : (bool?)null));
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task AnUpdateCheckThatCannotReachGitHubSaysSo_AndTryingAgainAsksGitHubAgain()
    {
        var root = Directory.CreateTempSubdirectory("automaton-check-").FullName;
        try
        {
            var (db, secrets, user, _) = Seeded();
            var down = false;
            var factory = new Factory(new Stub(request => down ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : request.RequestUri!.AbsolutePath.Contains("/commits/") ? Text(Commit)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) }));
            var (installer, updater) = InstallAndUpdate(db, secrets, user, root, factory);
            var app = await installer.InstallAsync(new CatalogInstallRequest { Repo = "acme/pub", Branch = "dev" }, default);

            down = true;
            var failed = await updater.GetAsync(app.Id, default);
            down = false;
            var kept = await updater.GetAsync(app.Id, default);
            var again = await updater.GetAsync(app.Id, default, refresh: true);

            Assert.That((failed.Checked, kept.Checked, again.Checked), Is.EqualTo(((bool?)false, (bool?)false, (bool?)true)));
            Assert.That(again.Available, Is.False);

            await db.WebApps.Where(x => x.Id == app.Id).ForEachAsync(x => x.CatalogUpdatesPaused = true);
            await db.SaveChangesAsync();
            Assert.That((await updater.GetAsync(app.Id, default)).Checked, Is.Null);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestCase("""{"schemaVersion":1,"repo":"owner/apps","apps":[]}""", null)]
    [TestCase(null, false)]
    public async Task AnAppThatFollowsNothingHasNothingToCheck_UnlessACatalogCouldNotBeRead(string? catalogJson, bool? expected)
    {
        var root = Directory.CreateTempSubdirectory("automaton-check-").FullName;
        try
        {
            var (db, secrets, user, _) = Seeded();
            var factory = new Factory(new Stub(request => request.RequestUri!.AbsolutePath.Contains("/commits/") ? Text(Commit)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) }));
            var (installer, updater) = InstallAndUpdate(db, secrets, user, root, factory, catalogJson);
            var app = await installer.InstallAsync(new CatalogInstallRequest { Repo = "acme/pub", Commit = Commit }, default);

            Assert.That((await updater.GetAsync(app.Id, default, refresh: true)).Checked, Is.EqualTo(expected));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestCase("acme/pub", HttpStatusCode.OK, false, true)]
    [TestCase("acme/priv", HttpStatusCode.NotFound, true, true)]
    [TestCase("acme/pub", HttpStatusCode.TooManyRequests, false, false)]
    [TestCase("acme/pub", HttpStatusCode.BadGateway, false, false)]
    public async Task AnInstall_UsesAndSavesTheNamedToken_OnlyWhenGitHubDoesNotFindTheRepositoryWithoutIt(string repo, HttpStatusCode withoutToken, bool saved, bool installs)
    {
        var root = Directory.CreateTempSubdirectory("automaton-token-").FullName;
        try
        {
            var (db, secrets, user, _) = Seeded();
            await secrets.SetPersonalAsync(user, AppCatalogInstallService.TokenSecretName, Token, null, default);
            var runner = new Runner
            {
                Id = Guid.NewGuid(), Name = "main", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
                CapabilitiesJson = RunnerCapabilities.Serialize(RunnerCapabilities.DefaultsForPurpose(RunnerPurposes.Managed), RunnerPurposes.Managed), Status = "Online"
            };
            db.Runners.Add(runner);
            db.RunnerUsers.Add(new RunnerUser { RunnerId = runner.Id, UserId = user });
            await db.SaveChangesAsync();
            var tokens = new List<string?>();
            var factory = new Factory(new Stub(request =>
            {
                tokens.Add(request.Headers.Authorization?.Parameter);
                return request.Headers.Authorization is null && withoutToken != HttpStatusCode.OK
                    ? new HttpResponseMessage(withoutToken) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
            }));
            var config = new ConfigurationBuilder().Build();
            var users = AppAuthorizationTestData.CreateUserContextService(user);
            var storage = new AppFileStorageService(new TestWebHostEnvironment { ContentRootPath = root, WebRootPath = root }, Microsoft.Extensions.Options.Options.Create(new AppFileRuleBaselineOptions()));
            var catalog = new AppCatalogService(db, new Factory(new Stub(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
            var installer = new AppCatalogInstallService(db, users, storage, new AppRunnerAssignmentPolicy(db, new AppRunnerAuthorizationPolicy(db, new ResourceAuthorizationService(db, users)), null!),
                new RecentActivityService(db, users), new AuditEventService(db, users, new HttpContextAccessor()), factory, config, catalog, secrets);
            var request = new CatalogInstallRequest { Repo = repo, Commit = Commit, TokenSecret = AppCatalogInstallService.TokenSecretName };

            if (!installs) Assert.ThrowsAsync<ArgumentException>(() => installer.InstallAsync(request, default));
            else Assert.That(await secrets.ReadAppSecretAsync((await installer.InstallAsync(request, default)).Id, AppCatalogInstallService.TokenSecretName, default), Is.EqualTo(saved ? Token : null));

            Assert.That(tokens, Is.EqualTo(saved ? new[] { null, Token } : new string?[] { null }));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestCase(true, false, false, TestName = "TheRepositoryToken_TheAppDoesNotGet_RestartsNothing")]
    [TestCase(true, true, true, TestName = "TheRepositoryToken_TheAppAsksFor_RestartsIt")]
    [TestCase(false, false, true, TestName = "TheSameName_OnAnUploadedApp_RestartsIt")]
    public async Task TokenRestart(bool fromGit, bool declared, bool expected)
    {
        var (db, _, user, appId) = Seeded();
        var app = await db.WebApps.SingleAsync(x => x.Id == appId);
        if (fromGit) app.InstalledFromRepo = "acme/priv";
        app.ApplicationContractJson = JsonSerializer.Serialize(new { secrets = declared ? new[] { new { name = AppCatalogInstallService.TokenSecretName } } : [] });
        await db.SaveChangesAsync();
        var restarts = new Restarts();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var secrets = new AppSecretService(db, new SecretStore(db, protector), protector, new ResourceAuthorizationService(db, AppAuthorizationTestData.CreateUserContextService(user)), restarts: restarts);

        await secrets.SetAsync(appId, user, AppCatalogInstallService.TokenSecretName, Token, default);
        await secrets.SetAsync(appId, user, "OTHER_KEY", "other", default);

        Assert.That(restarts.Names, Is.EqualTo(expected ? new[] { AppCatalogInstallService.TokenSecretName, "OTHER_KEY" } : ["OTHER_KEY"]));
    }

    private sealed class Restarts : IAppSecretRestartScheduler
    {
        public List<string> Names { get; } = [];
        public void SecretChanged(Guid appId, Guid userId, string name) => Names.Add(name);
    }

    [Test]
    public void AnUpdateFromADeletedBranch_NamesTheBranch()
    {
        var (db, secrets, _, _) = Seeded();
        var update = Updater(db, Installer(new Stub(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), secrets);

        var failure = Assert.ThrowsAsync<ArgumentException>(() => update.CurrentTargetAsync(new("acme/priv", "", Commit, "gone"), Commit, Token, default));

        Assert.That(failure!.Message, Does.Contain("'gone'").And.Not.Contain(Token));
    }

    [TestCase("https://github.com/acme/pub/tree/dev", "dev")]
    [TestCase("https://github.com/acme/pub/tree/0123456", Commit)]
    [TestCase("https://github.com/acme/pub", "HEAD")]
    [TestCase("https://github.com/acme/pub/tree/" + Commit, Commit)]
    public async Task APastedAddress_KeepsItsBranch(string url, string? branch)
    {
        var source = await Installer(new Stub(_ => Text(Commit))).ResolveUrlAsync(url, default);

        Assert.That(source, Is.EqualTo(new GitAppSource("acme/pub", "", Commit, branch)));
    }

    [TestCase(true, false, false, TestName = "TheRepositoryToken_OfAGitInstall_IsNotGivenToTheRunningApp")]
    [TestCase(true, true, true, TestName = "TheRepositoryToken_IsGiven_WhenTheAppDeclaresIt")]
    [TestCase(false, false, true, TestName = "TheSameName_OnAnUploadedApp_IsAnOrdinarySecret")]
    public async Task TokenDelivery(bool fromGit, bool declared, bool expected)
    {
        var (db, secrets, user, appId) = Seeded();
        var app = await db.WebApps.SingleAsync(x => x.Id == appId);
        if (fromGit) app.InstalledFromRepo = "acme/priv";
        app.ApplicationContractJson = JsonSerializer.Serialize(new { secrets = declared ? new[] { new { name = AppCatalogInstallService.TokenSecretName } } : [] });
        await db.SaveChangesAsync();
        await secrets.SetAsync(appId, user, AppCatalogInstallService.TokenSecretName, Token, default);
        await secrets.SetAsync(appId, user, "OTHER_KEY", "other", default);

        var resolved = await secrets.ResolveForDispatchAsync(appId, default);

        Assert.That(resolved.Values.ContainsKey(AppCatalogInstallService.TokenSecretName), Is.EqualTo(expected));
        Assert.That(resolved.Delivered.Any(entry => entry.Name == AppCatalogInstallService.TokenSecretName), Is.EqualTo(expected));
        Assert.That(resolved.Values["OTHER_KEY"], Is.EqualTo("other"));
        Assert.That(await secrets.ReadAppSecretAsync(appId, AppCatalogInstallService.TokenSecretName, default), Is.EqualTo(Token));
    }

    [Test]
    public async Task ARepositoryDeclaringTheTokenAsASetting_GetsNeitherTheValueNorTheToken()
    {
        var (db, secrets, user, appId) = Seeded();
        var app = await db.WebApps.SingleAsync(x => x.Id == appId);
        app.InstalledFromRepo = "acme/priv";
        app.ApplicationContractJson = JsonSerializer.Serialize(new { settings = new[] { new { name = AppCatalogInstallService.TokenSecretName }, new { name = "THEME" } } });
        await db.SaveChangesAsync();
        await secrets.SetAsync(appId, user, AppCatalogInstallService.TokenSecretName, Token, default);
        await secrets.SetAsync(appId, user, "THEME", "dark", default);
        var settings = new AppSettingValueService(db, secrets, new ResourceAuthorizationService(db, AppAuthorizationTestData.CreateUserContextService(user)));

        var listed = await settings.ListAsync(appId, user, default);
        var resolved = await secrets.ResolveForDispatchAsync(appId, default);

        Assert.That(listed.Select(setting => (setting.Name, setting.Value)), Is.EqualTo(new[] { ("THEME", "dark") }));
        Assert.That(await db.AppSettingValues.AnyAsync(setting => setting.Name == AppCatalogInstallService.TokenSecretName), Is.False);
        Assert.That(resolved.Values.Values, Has.None.EqualTo(Token));
        Assert.That(await secrets.ReadAppSecretAsync(appId, AppCatalogInstallService.TokenSecretName, default), Is.EqualTo(Token));
        Assert.ThrowsAsync<ArgumentException>(() => settings.SetAsync(appId, user, AppCatalogInstallService.TokenSecretName, "x", default));
    }

    [Test]
    public async Task ARepositoryOver50MiB_Downloads_AndOneOver100MiB_SaysTheLimit_AndLeavesNoTempFile()
    {
        static int TempFiles() => Directory.GetFiles(Path.GetTempPath(), "automaton-git-*.zip").Length;
        var before = TempFiles();
        var bytes = Zip(60);
        var installer = Installer(new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));

        using (var package = await installer.DownloadAsync(new("acme/pub", "", Commit), default))
            Assert.That(package.Entries, Has.Count.EqualTo(2));
        bytes = Zip(101);
        var failure = Assert.ThrowsAsync<ArgumentException>(() => installer.DownloadAsync(new("acme/pub", "", Commit), default));

        Assert.That(failure!.Message, Does.Contain("100 MiB").And.Contain("export-ignore"));
        Assert.That(TempFiles(), Is.EqualTo(before));
    }

    [Test]
    public async Task AStoredSourcePackageOver50MiB_IsKeptForTheRunner_AndOneOver100MiB_IsRefused()
    {
        var root = Directory.CreateTempSubdirectory("automaton-package-store-");
        try
        {
            var store = new DeploymentPackageStore(new TestWebHostEnvironment { ContentRootPath = root.FullName },
                Microsoft.Extensions.Options.Options.Create(new Automaton.Api.Config.DeploymentPackageStorageOptions()));
            static FormFile File(int mebibytes) => new(new MemoryStream(new byte[mebibytes * 1024 * 1024]), 0, mebibytes * 1024L * 1024, "file", "deploy-package.zip");

            var path = await store.StoreAsync(Guid.NewGuid(), File(60), default);
            var failure = Assert.ThrowsAsync<InvalidDataException>(() => store.StoreAsync(Guid.NewGuid(), File(101), default));

            Assert.That(new FileInfo(path).Length, Is.EqualTo(60L * 1024 * 1024));
            Assert.That(failure!.Message, Does.Contain("100 MiB"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task TheToken_IsStoredAsASecretByNameOnly_NeverInListingsOrTheAuditTrail()
    {
        var (db, secrets, user, appId) = Seeded();

        await secrets.SetAsync(appId, user, AppCatalogInstallService.TokenSecretName, Token, default);

        var listing = JsonSerializer.Serialize(await secrets.ListAsync(appId, user, default));
        var audit = JsonSerializer.Serialize(await db.AuditEvents.ToListAsync());
        Assert.That(listing, Does.Contain(AppCatalogInstallService.TokenSecretName).And.Not.Contain(Token));
        Assert.That(audit, Does.Not.Contain(Token));
    }

    private static (ApplicationDbContext Db, AppSecretService Secrets, Guid User, Guid AppId) Seeded()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var user = Guid.NewGuid();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, user, "private-app");
        db.SaveChanges();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var audit = new SecretAuditLog(new AuditEventService(db, users, new HttpContextAccessor()), db);
        return (db, new AppSecretService(db, new SecretStore(db, protector), protector, new ResourceAuthorizationService(db, users), audit), user, appId);
    }

    // Not async: the signed-in user is kept per async call and would be lost on return.
    private static (AppCatalogInstallService Installer, AppCatalogUpdateService Updater) InstallAndUpdate(ApplicationDbContext db, AppSecretService secrets, Guid user, string root, IHttpClientFactory factory, string? catalogJson = null)
    {
        var runner = new Runner
        {
            Id = Guid.NewGuid(), Name = "main", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
            CapabilitiesJson = RunnerCapabilities.Serialize(RunnerCapabilities.DefaultsForPurpose(RunnerPurposes.Managed), RunnerPurposes.Managed), Status = "Online"
        };
        db.Runners.Add(runner);
        db.RunnerUsers.Add(new RunnerUser { RunnerId = runner.Id, UserId = user });
        db.SaveChanges();
        var config = new ConfigurationBuilder().Build();
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var authorization = new ResourceAuthorizationService(db, users);
        var storage = new AppFileStorageService(new TestWebHostEnvironment { ContentRootPath = root, WebRootPath = root }, Microsoft.Extensions.Options.Options.Create(new AppFileRuleBaselineOptions()));
        var catalogs = new Factory(new Stub(_ => catalogJson is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Text(catalogJson)));
        var catalog = new AppCatalogService(db, catalogs, config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
        var installer = new AppCatalogInstallService(db, users, storage, new AppRunnerAssignmentPolicy(db, new AppRunnerAuthorizationPolicy(db, authorization), null!),
            new RecentActivityService(db, users), new AuditEventService(db, users, new HttpContextAccessor()), factory, config, catalog, secrets);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var http = new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.NameIdentifier, user.ToString())], "Test")) };
        var updater = new AppCatalogUpdateService(db, UserAppsTestServices.CreateAppsService(db, http), users, authorization, storage, catalog, installer,
            new AppCatalogBackfillService(db, catalog, installer, storage, cache, NullLogger<AppCatalogBackfillService>.Instance), null!, null!, null!,
            NullLogger<AppCatalogUpdateService>.Instance, null!, cache, secrets);
        return (installer, updater);
    }

    private static AppCatalogUpdateService Updater(ApplicationDbContext db, AppCatalogInstallService installer, AppSecretService secrets)
    {
        var catalog = new AppCatalogService(db, new Factory(new Stub(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), new ConfigurationBuilder().Build(), NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
        return new AppCatalogUpdateService(db, null!, null!, null!, null!, catalog, installer, null!, null!, null!, null!,
            NullLogger<AppCatalogUpdateService>.Instance, null!, new MemoryCache(new MemoryCacheOptions()), secrets);
    }

    private static AppCatalogInstallService Installer(HttpMessageHandler handler, ApplicationDbContext db, AppSecretService? secrets = null, Guid user = default)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Catalog:MinimumRefreshSeconds"] = "0" }).Build();
        var factory = new Factory(handler);
        var catalog = new AppCatalogService(db, factory, config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
        return new AppCatalogInstallService(db, secrets is null ? null! : AppAuthorizationTestData.CreateUserContextService(user), null!, null!, null!, null!, factory, config, catalog, secrets);
    }

    private static AppCatalogInstallService Installer(HttpMessageHandler handler)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Catalog:MinimumRefreshSeconds"] = "0" }).Build();
        var factory = new Factory(handler);
        var catalog = new AppCatalogService(db, factory, config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
        return new AppCatalogInstallService(db, null!, null!, null!, null!, null!, factory, config, catalog);
    }

    private static HttpResponseMessage Text(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private static byte[] Zip(int paddingMiB = 0)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("acme-" + Commit + "/automaton.json").Open()))
                writer.Write("{\"name\":\"App\"}");
            if (paddingMiB > 0)
            {
                using var padding = archive.CreateEntry("acme-" + Commit + "/models.bin", CompressionLevel.NoCompression).Open();
                var block = new byte[1024 * 1024];
                for (var i = 0; i < paddingMiB; i++) padding.Write(block);
            }
        }
        return stream.ToArray();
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
