using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Home;
using Automaton.Api.Mcp;
using Automaton.Api.Notifications;
using Automaton.Api.ServerHealth;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.Config;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Server;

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
    public async Task TheInstallPageShowsWhatMayBeUsedAndWhoCanApprove()
    {
        var option = (await As(_asker).OptionsAsync("logs", "search", default)).Single();
        Assert.That((option.Id, option.Suggested, option.CanApprove, option.NeedsAdministrator), Is.EqualTo((_logs, true, false, false)));
        Assert.That(option.Rules, Is.EqualTo(new[] { "GET /search/*" }));
        Assert.That((await As(_keeper).OptionsAsync("other", "search", default)).Select(item => (item.Suggested, item.CanApprove)), Is.EqualTo(new[] { (false, true) }));
        Assert.That(await As(_asker).OptionsAsync("logs", "write", default), Is.Empty);
        foreach (var (person, yours) in new[] { (_asker, false), (_keeper, true), (_admin, false) })
            Assert.That((await As(person).OptionsAsync("logs", "search", default)).Single().Yours, Is.EqualTo(yours), "an administrator does not own every app");

        (await _db.WebApps.FindAsync(_logs))!.SensitiveOfferPaths = ["/search/*"];
        (await _db.WebApps.FindAsync(_logs))!.SharedWithServer = false;
        await _db.SaveChangesAsync();
        Assert.That(await As(_asker).OptionsAsync("logs", "search", default), Is.Empty, "an app the person cannot open is not shown");
        Assert.That((await As(_keeper).OptionsAsync("logs", "search", default)).Select(item => (item.NeedsAdministrator, item.CanApprove)), Is.EqualTo(new[] { (true, false) }));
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

    [Test]
    public async Task EachPersonIsToldOnlyWhatTheyCanDecide()
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        Assert.That(await CanDecideAsync(_asker, _stats), Is.EqualTo((false, false)), "the asking side only waits");
        Assert.That(await CanDecideAsync(_keeper, _logs), Is.EqualTo((true, true)));

        (await _db.WebApps.FindAsync(_logs))!.SensitiveOfferPaths = ["/search/*"];
        await _db.SaveChangesAsync();
        Assert.That(await CanDecideAsync(_keeper, _logs), Is.EqualTo((false, true)), "a sensitive offer can be rejected, not approved");
        Assert.That(await CanDecideAsync(_admin, _logs), Is.EqualTo((true, true)));
    }

    private async Task<(bool Approve, bool Reject)> CanDecideAsync(Guid person, Guid app)
    {
        var state = await As(person).GetAsync(app, default);
        var view = state.CanUse.Concat(state.UsedBy).Single();
        return (view.CanApprove, view.CanReject);
    }

    [Test]
    public async Task HomeAndTheFeedShowARequestToThePersonWhoCanActOnIt()
    {
        Assert.That((await HomeAsync(_asker)).Single().ActionPath, Is.EqualTo($"/apps/{_stats}?view=connections"), "choose the app first");
        Assert.That(await HomeAsync(_keeper), Is.Empty);

        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);
        Assert.That(await HomeAsync(_asker), Is.Empty);
        var card = (await HomeAsync(_keeper)).Single();
        Assert.That((card.Title, card.ActionPath), Is.EqualTo(("Log Stats asks to use Logs", $"/apps/{_logs}?view=connections")));
        Assert.That((await FeedAsync(_keeper)).Single().Title, Is.EqualTo(card.Title));
        Assert.That(await FeedAsync(_asker), Is.Empty);

        var shown = (await ViewAsync()).Fingerprint;
        await As(_keeper).DecideAsync(_stats, "LOGS", false, shown, default);
        Assert.That(await HomeAsync(_keeper), Is.Empty, "a rejected request does not ask again");

        await DeployAsync(_logs, Offers(Rule("GET", "/search/*"), Rule("GET", "/live")));
        Assert.That(await HomeAsync(_keeper), Has.Count.EqualTo(1), "until the app asks for something else");
        await ApproveAsync(_keeper);
        await DeployAsync(_logs, Offers(Rule("GET", "/search/*"), Rule("GET", "/live"), Rule("GET", "/more")));
        Assert.That((await HomeAsync(_keeper)).Single().Title, Is.EqualTo("Log Stats asks for more from Logs"));
    }

    [Test]
    public async Task AnApprovalFromTheCliIsShownToAdministrators()
    {
        _db.AuditEvents.AddRange(
            Approval("Approved: 'Log Stats' uses 'Logs': search (via CLI key 1)", DateTime.UtcNow),
            Approval("Approved: 'Log Stats' uses 'Logs': search", DateTime.UtcNow),
            Approval("Approved: 'Log Stats' uses 'Logs': old (via CLI key 1)", DateTime.UtcNow.AddDays(-30)));
        await _db.SaveChangesAsync();

        var shown = (await FeedAsync(_admin)).Single(item => item.Kind == NotificationKinds.AppConnectionsFromCli);
        Assert.That((shown.Detail, shown.Acknowledgeable), Is.EqualTo(("Approved: 'Log Stats' uses 'Logs': search", true)));
        Assert.That((await FeedAsync(_keeper)).Select(item => item.Kind), Has.No.Member(NotificationKinds.AppConnectionsFromCli));
    }

    [Test]
    public async Task AnAcknowledgedCliApprovalStaysAwayWhenAnOlderOneAgesOut()
    {
        var older = Approval("Approved: a (via CLI key 1)", DateTime.UtcNow.AddDays(-13));
        _db.AuditEvents.AddRange(older, Approval("Approved: b (via CLI key 1)", DateTime.UtcNow.AddDays(-9)));
        await _db.SaveChangesAsync();
        Assert.That(await CliNoticeAsync(), Is.EqualTo("Approved: a; Approved: b").Or.EqualTo("Approved: b; Approved: a"));
        var feed = new Feed(_db, new ResourceAuthorizationService(_db, UserOf(_admin)), As(_admin));
        await feed.AcknowledgeAsync(_admin, NotificationKinds.AppConnectionsFromCli, default);

        older.CreatedAtUtc = DateTime.UtcNow.AddDays(-15);
        await _db.SaveChangesAsync();
        Assert.That(await CliNoticeAsync(), Is.Null);

        _db.AuditEvents.Add(Approval("Approved: c (via CLI key 1)", DateTime.UtcNow.AddMinutes(1)));
        await _db.SaveChangesAsync();
        Assert.That(await CliNoticeAsync(), Is.EqualTo("Approved: c"));
    }

    private async Task<string?> CliNoticeAsync()
        => (await FeedAsync(_admin)).SingleOrDefault(item => item.Kind == NotificationKinds.AppConnectionsFromCli)?.Detail;

    [Test]
    public async Task ANameFromAnotherPersonCannotForgeOrHideText()
    {
        (await _db.WebApps.FindAsync(_stats))!.Name = "Stats\n[critical] x\u001b[2J\u202e" + new string('y', 3000);
        _db.AuditEvents.Add(Approval("Approved: 'X (via CLI key 1' uses 'Logs': search", DateTime.UtcNow));
        await _db.SaveChangesAsync();
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);

        var title = (await HomeAsync(_keeper)).Single().Title;
        Assert.That(title, Is.EqualTo("Stats[critical] x[2J" + new string('y', 60) + "… asks to use Logs"));
        Assert.That(await CliNoticeAsync(), Is.Null, "a name does not make a Studio approval look like one from the CLI");
    }

    [Test]
    public async Task HomeStaysQuietWhenNoAppCanBeChosen()
    {
        await DeployAsync(_logs, new ApplicationContract());
        Assert.That(await HomeAsync(_asker), Is.Empty);
        Assert.That(await FeedAsync(_asker), Is.Empty);
    }

    [Test]
    public async Task ARestoreListsTheApprovalsThatCameBack()
    {
        await ConnectAsync();
        var status = Directory.CreateTempSubdirectory();
        try
        {
            Assert.That(await RestoredAsync(status.FullName, null), Is.Empty);
            Assert.That(await RestoredAsync(status.FullName, DateTimeOffset.UtcNow.AddHours(-1)), Is.Empty, "approved after the restore");

            var at = DateTimeOffset.UtcNow.AddMinutes(1);
            var card = (await RestoredAsync(status.FullName, at)).Single();
            Assert.That((card.Title, card.ActionPath, card.Dismissible), Is.EqualTo(("Restored: Log Stats can use Logs", $"/apps/{_logs}?view=connections", true)));
            Assert.That(HomeCardKeys.CanDismiss(card.Key), Is.True);
            Assert.That((await RestoredAsync(status.FullName, at.AddMinutes(5))).Single().Key, Is.Not.EqualTo(card.Key), "a dismissal covers one restore");

            _db.AppConnections.Single().DecidedAtUtc = at.UtcDateTime.AddHours(-2);
            await _db.SaveChangesAsync();
            await RestoredAsync(status.FullName, at.AddHours(-1));
            var shown = (await ViewAsync()).Fingerprint;
            await As(_keeper).DecideAsync(_stats, "LOGS", false, shown, default);
            Assert.That(await RestoredAsync(status.FullName, at.AddHours(-1)), Has.Count.EqualTo(1), "a rejection that keeps the approval does not hide it");

            await As(_keeper).RemoveAsync(_stats, "LOGS", default);
            Assert.That(await RestoredAsync(status.FullName, at), Is.Empty);
        }
        finally { status.Delete(true); }
    }

    private async Task<List<HomeCard>> RestoredAsync(string directory, DateTimeOffset? at)
    {
        if (at is { } time) await File.WriteAllTextAsync(Path.Combine(directory, "restored.json"), $$"""{"backup": "automaton-20261230T211419Z", "restoredAt": "{{time.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}}"}""");
        return await RestoredConnections.CardsAsync(_db, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Installation:StatusDirectory"] = directory }).Build(), default);
    }

    [Test]
    public async Task TheMcpServerShowsConnectionsToThePeopleWhoManageTheApp()
    {
        await As(_asker).ChooseAsync(_stats, "LOGS", _logs, default);

        var asked = await McpAsync(_asker, _stats);
        Assert.That(asked, Does.Contain("GET /search/*").And.Contain("\"Status\":\"waiting\"")
            .And.Contain($"https://studio.example.com/apps/{_logs}?view=connections"));
        Assert.That(asked, Does.Not.Contain(_db.AppConnections.Single().TokenHash!));
        Assert.That(await McpAsync(_keeper, _logs), Does.Contain("Log Stats"));
        Assert.ThrowsAsync<KeyNotFoundException>(() => McpAsync(_keeper, _stats));
        Assert.ThrowsAsync<KeyNotFoundException>(() => McpAsync(Guid.NewGuid(), _logs));
    }

    [Test]
    public void TheMcpServerHasNoToolThatChangesAConnection()
    {
        var tools = typeof(AppMcpTools).Assembly.GetTypes().SelectMany(type => type.GetMethods())
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>();

        Assert.That(tools, Is.EquivalentTo(new[]
        {
            "app_activity", "app_connections", "app_docs", "app_guidance", "app_logs", "app_status",
            "create_app", "deploy_app", "install_from_catalog", "install_from_git", "list_apps", "list_catalog", "list_runners",
            "missing_secrets", "pause_app", "resume_app", "runner_upgrade_status", "share_app", "update_from_git", "upgrade_runner",
        }), "a new tool must not approve, reject, choose or remove a connection; then add it here");
    }

    private async Task<string> McpAsync(Guid person, Guid appId)
        => JsonSerializer.Serialize(await new AppMcpReader(null!, null!, null!, _db, null!, null!, null!, As(person),
            new ConfigurationService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://studio.example.com" }).Build())).ConnectionsAsync(appId, default),
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private AuditEvent Approval(string message, DateTime at)
        => new() { Id = Guid.NewGuid(), EntityId = _stats, EventType = "AppConnectionApproved", Message = message, CreatedAtUtc = at };

    private async Task<List<HomeCard>> HomeAsync(Guid person)
        => (await new HomeService(_db, new ResourceAuthorizationService(_db, UserOf(person)), new NoServerCards(), As(person)).GetAsync(person, default))
            .NeedsYou.Where(card => card.Kind == HomeCardKeys.AppConnection).ToList();

    private async Task<IReadOnlyList<NotificationItem>> FeedAsync(Guid person)
        => (await new Feed(_db, new ResourceAuthorizationService(_db, UserOf(person)), As(person)).ListAsync(person, default))
            .Where(item => item.Kind.StartsWith(NotificationKinds.AppConnections, StringComparison.Ordinal)).ToList();

    private sealed class NoServerCards() : HomeNeedsYouService(null!, null!, null!, null!, null!, null!, null!)
    {
        public override Task<List<HomeCard>> ServerCardsAsync(Guid userId, CancellationToken token) => Task.FromResult(new List<HomeCard>());
        public override Task<List<HomeCard>> ReadinessCardsAsync(CancellationToken token) => Task.FromResult(new List<HomeCard>());
    }

    private sealed class Feed(ApplicationDbContext db, ResourceAuthorizationService authorization, AppConnectionService connections)
        : NotificationService(db, authorization, new NoServerCards(), null!, new ConfigurationBuilder().Build(), connections)
    {
        protected override Task<IReadOnlyList<CertificateInfo>> ReadCertificatesAsync(CancellationToken token)
            => Task.FromResult<IReadOnlyList<CertificateInfo>>([]);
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
        var user = UserOf(person);
        return new(_db, new ResourceAuthorizationService(_db, user), user, new AppAuthorizationNoOpAuditEventService(), _protector, _restarts);
    }

    private static UserContextService UserOf(Guid person) => new(new HttpContextAccessor
    {
        HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, person.ToString())], "Test")) }
    });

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
