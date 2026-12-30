using System.Security.Claims;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.Config;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

using static Automaton.Api.Tests.BackendRouteConfigTestFixture;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class AppConnectionServiceTests
{
    private readonly Guid _stats = Guid.NewGuid(), _logs = Guid.NewGuid(), _asker = Guid.NewGuid(), _keeper = Guid.NewGuid(), _admin = Guid.NewGuid(), _runner = Guid.NewGuid();
    private readonly ISecretProtector _protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
    private readonly Restarts _restarts = new();
    private ApplicationDbContext _db = null!;

    [SetUp]
    public async Task SetUp()
    {
        _db = CreateDbContext();
        AddMachineRunner(_db, _runner);
        AddApp(_db, _stats, AppDeploymentTarget.CreateDefault(_stats, _runner), Json(Asks()));
        AddApp(_db, _logs, AppDeploymentTarget.CreateDefault(_logs, _runner), Json(Offers(Rule("GET", "/search/*"))));
        _db.WebApps.Local.Single(app => app.Id == _stats).Name = "Log Stats";
        var logs = _db.WebApps.Local.Single(app => app.Id == _logs);
        (logs.Name, logs.SharedWithServer) = ("Logs", true);
        _db.WebAppUsers.AddRange(new WebAppUser { WebAppId = _stats, UserId = _asker }, new WebAppUser { WebAppId = _logs, UserId = _keeper });
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.SystemAdministrator };
        _db.Roles.Add(role);
        _db.UserRoles.Add(new ApplicationUserRole { RoleId = role.Id, UserId = _admin });
        await _db.SaveChangesAsync();
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    [Test]
    public async Task AnAppMayUseAnotherOnlyBetweenApprovalAndRemoval()
    {
        var waiting = await ViewAsync();
        Assert.That(waiting.Status, Is.EqualTo(AppConnectionStatuses.ChooseApp));
        Assert.That(waiting.Choices.Single(), Is.EqualTo(new AppConnectionChoice(_logs, "Logs", true)));

        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        Assert.That((await ViewAsync()).Allowed, Is.Empty);
        await ApproveAsync(_keeper);
        Assert.That((await ViewAsync()).Allowed, Is.EqualTo(new[] { "GET /search/*" }));
        Assert.That((await As(_keeper).GetAsync(_logs, default)).UsedBy.Single().App.Name, Is.EqualTo("Log Stats"));

        await As(_keeper).RemoveAsync(_stats, "LOGS", default);
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.ChooseApp));
    }

    [Test]
    public async Task OnlyThePeopleOfTheUsedAppDecide()
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);

        Assert.ThrowsAsync<UnauthorizedAccessException>(() => ApproveAsync(_asker));
        Assert.ThrowsAsync<KeyNotFoundException>(() => As(Guid.NewGuid()).DecideAsync(_stats, "LOGS", true, "x", default));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => As(_keeper).ChooseAsync(_stats, "LOGS", _logs, default));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => As(_keeper).GetAsync(_stats, default));
        Assert.That((await ViewAsync()).Allowed, Is.Empty);
    }

    [Test]
    public async Task AnAppThePersonCannotOpenIsNeitherShownNorChosen()
    {
        (await _db.WebApps.FindAsync(_logs))!.SharedWithServer = false;
        await _db.SaveChangesAsync();

        Assert.That((await ViewAsync()).Choices, Is.Empty);
        Assert.ThrowsAsync<KeyNotFoundException>(() => As(_asker).ChooseAsync(_stats, "LOGS", _logs, default));
        Assert.ThrowsAsync<InvalidOperationException>(() => As(_asker).ChooseAsync(_stats, "LOGS", _stats, default));
    }

    [Test]
    public async Task AnApprovalCoversOnlyWhatWasShown()
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        var shown = (await ViewAsync()).Fingerprint;
        await DeployAsync(_logs, Offers(Rule("GET", "/search/*"), Rule("DELETE", "/data/*")));

        Assert.ThrowsAsync<AppConnectionChangedException>(() => As(_keeper).DecideAsync(_stats, "LOGS", true, shown, default));
    }

    [Test]
    public async Task AGrownOfferWaitsAndAWithdrawnOneStops()
    {
        await ConnectAsync();
        await DeployAsync(_logs, Offers(Rule("GET", "/search/*"), Rule("GET", "/live")));
        var grown = await ViewAsync();
        Assert.That((grown.Allowed, grown.Waiting), Is.EqualTo((new[] { "GET /search/*" }, new[] { "GET /live" })).Using<IReadOnlyList<string>>((a, b) => a.SequenceEqual(b)));

        await As(_keeper).DecideAsync(_stats, "LOGS", false, grown.Fingerprint, default);
        var declined = await ViewAsync();
        Assert.That((declined.Status, declined.Allowed.Count, declined.Waiting.Count), Is.EqualTo((AppConnectionStatuses.Approved, 1, 0)));

        await DeployAsync(_logs, Offers(Rule("GET", "/live")));
        Assert.That((await ViewAsync()).Allowed, Is.Empty);
        await DeployAsync(_logs, new ApplicationContract());
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.OfferMissing));
    }

    [Test]
    public async Task ApprovingSomethingNewDoesNotBringBackWhatWasRejected()
    {
        await ConnectAsync();
        await DeployAsync(_logs, Offers(Rule("GET", "/search/*"), Rule("DELETE", "/data/*")));
        var shown = (await ViewAsync()).Fingerprint;
        await As(_keeper).DecideAsync(_stats, "LOGS", false, shown, default);
        await DeployAsync(_logs, Offers(Rule("GET", "/search/*"), Rule("DELETE", "/data/*"), Rule("GET", "/live")));

        var view = await ViewAsync();
        Assert.That(view.Declined, Is.EqualTo(new[] { "DELETE /data/*" }));
        Assert.That(view.ApprovalAllows, Is.EqualTo(new[] { "GET /live", "GET /search/*" }));
        await ApproveAsync(_keeper);
        Assert.That((await ViewAsync()).Allowed, Is.EqualTo(view.ApprovalAllows));
    }

    [Test]
    public async Task ASensitiveOfferNeedsAnAdministratorAlsoUnderAnotherName()
    {
        var sensitive = Offers(Rule("GET", "/search/*"));
        sensitive.Offers[0].Sensitive = true;
        await DeployAsync(_logs, sensitive);
        await DeployAsync(_logs, Offers(Rule("POST", "/Search/all")));
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);

        Assert.ThrowsAsync<UnauthorizedAccessException>(() => ApproveAsync(_keeper));
        await ApproveAsync(_admin);
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.Approved));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnApprovalWaitsForAnAdministratorOnceTheUsedAppGetsAPermission(bool approvedByAdministrator)
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        await ApproveAsync(approvedByAdministrator ? _admin : _keeper);
        _db.AppPermissionApprovals.Add(new AppPermissionApproval { Id = Guid.NewGuid(), AppId = _logs, Permission = "server:read", ProtectedKey = "x", TokenHash = "x" });
        await _db.SaveChangesAsync();

        var view = await ViewAsync();
        Assert.That((view.Status, view.NeedsAdministrator), Is.EqualTo((AppConnectionStatuses.Waiting, true)));
        Assert.That((await As(_admin).WaitingAsync(default)).Select(item => item.Name), Is.EqualTo(new[] { "LOGS" }));
        Assert.That(await As(_keeper).WaitingAsync(default), Is.Empty);
    }

    [Test]
    public async Task AnAppThatMayUseSomethingSensitiveCannotPassItOnWithoutAnAdministrator()
    {
        var vault = Guid.NewGuid();
        var contract = Offers(Rule("GET", "/keys"));
        contract.Offers[0].Sensitive = true;
        AddApp(_db, vault, AppDeploymentTarget.CreateDefault(vault, _runner), Json(contract));
        _db.AppConnections.Add(new AppConnection { Id = Guid.NewGuid(), AppId = _logs, Name = "VAULT", ProviderAppId = vault, Offer = "search", ApprovedRules = ["GET /keys"] });
        await _db.SaveChangesAsync();

        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        Assert.That((await ViewAsync()).NeedsAdministrator, Is.True);
    }

    [Test]
    public async Task ANewOwnerOrAWiderAudienceNeedsANewApproval()
    {
        await ConnectAsync();
        var app = (await _db.WebApps.FindAsync(_stats))!;
        app.SharedWithServer = true;
        await _db.SaveChangesAsync();
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.Approved), "an ordinary offer goes on");

        app.SharedWithServer = false;
        (await _db.WebApps.FindAsync(_logs))!.SensitiveOfferPaths = ["/search/*"];
        await _db.SaveChangesAsync();
        await ApproveAsync(_admin);
        app.SharedWithServer = true;
        await _db.SaveChangesAsync();
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.Waiting), "a sensitive one waits");
        await ApproveAsync(_admin);
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.Approved));

        app.ProjectId = Guid.NewGuid();
        await _db.SaveChangesAsync();
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.Waiting), "moved to a project");
    }

    [Test]
    public async Task ARequestThatIsNoLongerDeclaredLosesItsApproval()
    {
        await ConnectAsync();
        await DeployAsync(_stats, new ApplicationContract());
        await DeployAsync(_stats, Asks());

        Assert.That(await _db.AppConnections.CountAsync(), Is.Zero);
        Assert.That((await _db.AuditEvents.SingleAsync()).EventType, Is.EqualTo("AppConnectionRemoved"));
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.ChooseApp));
    }

    [Test]
    public async Task TheAskingAppGetsAnAddressAndATokenThatWorksOnlyWhileApproved()
    {
        Assert.That(await EnvironmentAsync(), Does.Not.ContainKey("LOGS_TOKEN"));
        _restarts.Apps.Clear();
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        var (before, id) = (await EnvironmentAsync(), (await _db.AppConnections.SingleAsync()).Id);
        Assert.That(before["LOGS_URL"], Is.EqualTo($"https://api.test/app-connections/{id:D}"));
        Assert.That((await FindAsync(id, before["LOGS_TOKEN"]))!.Allowed, Is.Empty);

        await ApproveAsync(_keeper);
        Assert.That((await FindAsync(id, before["LOGS_TOKEN"]))!.Allowed, Is.EqualTo(new[] { "GET /search/*" }));
        Assert.That(_restarts.Apps, Is.EqualTo(new[] { _stats }), "approving needs no restart");

        Assert.ThrowsAsync<UnauthorizedAccessException>(() => As(_keeper).RenewTokenAsync(_stats, "LOGS", default));
        await As(_asker).RenewTokenAsync(_stats, "LOGS", default);
        Assert.That(await FindAsync(id, before["LOGS_TOKEN"]), Is.Null);
        Assert.That((await FindAsync(id, (await EnvironmentAsync())["LOGS_TOKEN"]))!.Allowed, Has.Count.EqualTo(1));
        Assert.That(_restarts.Apps, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ChoosingTheSameAppAgainOnlyGivesAMissingToken()
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        var row = await _db.AppConnections.SingleAsync();
        var (id, hash) = (row.Id, row.TokenHash);
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        Assert.That((await _db.AppConnections.SingleAsync()).TokenHash, Is.EqualTo(hash));

        (row.TokenHash, row.ProtectedToken) = (null, null);
        await _db.SaveChangesAsync();
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        row = await _db.AppConnections.SingleAsync();
        Assert.That((row.Id, row.TokenHash is null), Is.EqualTo((id, false)));
    }

    private Task<AppConnectionGrant?> FindAsync(Guid id, string token) => new AppConnectionEvaluator(_db).FindAsync(id, AppConnectionToken.Hash(token), default);

    [Test]
    public async Task AnAppWithOpenPathsCountsAsOpenToTheInternet()
    {
        (await _db.WebApps.FindAsync(_logs))!.SensitiveOfferPaths = ["/search/*"];
        await _db.SaveChangesAsync();
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        await ApproveAsync(_admin);
        var contract = Asks();
        contract.OpenPaths = ["/hooks/*"];
        (await _db.WebApps.FindAsync(_stats))!.ApplicationContractJson = Json(contract);
        await _db.SaveChangesAsync();

        var view = await ViewAsync();
        Assert.That((view.Status, view.App.Audience), Is.EqualTo((AppConnectionStatuses.Waiting, AppSharingAudiences.Internet)));
    }

    [Test]
    public async Task AnAppThatReadsTheDataOfAnotherCannotPassItOnWithoutAnAdministrator()
    {
        await ConnectAsync();
        _db.AppDataGrants.Add(new AppDataGrant { Id = Guid.NewGuid(), SourceAppId = Guid.NewGuid(), GranteeAppId = _logs, Volume = "data" });
        await _db.SaveChangesAsync();
        Assert.That((await ViewAsync()).Status, Is.EqualTo(AppConnectionStatuses.Waiting));
    }

    [Test]
    public async Task ChoosingAnotherAppEndsTheApproval()
    {
        await ConnectAsync();
        var other = Guid.NewGuid();
        AddApp(_db, other, AppDeploymentTarget.CreateDefault(other, _runner), Json(Offers(Rule("GET", "/search/*"))));
        _db.WebAppUsers.Add(new WebAppUser { WebAppId = other, UserId = _asker });
        await _db.SaveChangesAsync();

        await As(_asker).ChooseAsync(_stats, "LOGS", other, default);
        var view = await ViewAsync();
        Assert.That((view.Provider!.Id, view.Allowed.Count), Is.EqualTo((other, 0)));
    }

    private async Task ConnectAsync()
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        await ApproveAsync(_keeper);
    }

    private async Task ApproveAsync(Guid person)
    {
        var shown = (await ViewAsync()).Fingerprint;
        await As(person).DecideAsync(_stats, "LOGS", true, shown, default);
    }

    private async Task<AppConnectionView> ViewAsync() => (await As(_asker).GetAsync(_stats, default)).CanUse.Single();

    private Task DeployAsync(Guid appId, ApplicationContract contract)
        => new DeploymentPackageFinalizationService(_db, null!, null!, null!).PersistSecretDeclarationsAsync(appId, contract, default);

    private AppConnectionService As(Guid person)
    {
        var user = new UserContextService(new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, person.ToString())], "Test")) }
        });
        return new(_db, new ResourceAuthorizationService(_db, user), user, new AppAuthorizationNoOpAuditEventService(), _protector, _restarts);
    }

    private async Task<Dictionary<string, string>> EnvironmentAsync()
        => await new AppSecretService(_db, new SecretStore(_db, _protector), _protector, null!,
            publishedApps: Options.Create(new PublishedAppsConfig { ApiBaseUrl = "https://api.test/" })).ResolveForExecutionAsync(_stats, default);

    private sealed class Restarts : IAppRuntimeRestarter
    {
        public List<Guid> Apps { get; } = [];

        public Task<int> RestartRunningAsync(Guid appId, CancellationToken token, bool wait = false)
        {
            Apps.Add(appId);
            return Task.FromResult(1);
        }
    }

    private static string Json(ApplicationContract contract) => ApplicationContractSerialization.Serialize(contract);
    private static ApplicationOfferRule Rule(string method, string path) => new() { Methods = [method], Path = path };
    private static ApplicationContract Asks() => new() { Connections = [new() { Name = "LOGS", App = "logs", Offer = "search" }] };
    private static ApplicationContract Offers(params ApplicationOfferRule[] rules)
        => new() { Offers = [new() { Name = "search", Summary = "Search", Allow = [.. rules] }] };
}
