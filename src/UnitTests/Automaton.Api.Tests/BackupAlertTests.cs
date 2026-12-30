using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Automaton.Api.ServerBackup;
using Automaton.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class BackupAlertTests
{
    private ApplicationDbContext db = null!;
    private CountingSmtp smtp = null!;
    private EmailConfig config = null!;

    [SetUp]
    public async Task SetUp()
    {
        db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.SystemAdministrator, NormalizedName = "SYSADMIN" };
        db.Roles.Add(role);
        foreach (var email in new[] { "a@example.test", "b@example.test", null })
        {
            var id = Guid.NewGuid();
            db.Users.Add(new ApplicationUser { Id = id, Email = email, UserName = email ?? id.ToString("N"), PublicUsername = id.ToString("N") });
            db.UserRoles.Add(new ApplicationUserRole { UserId = id, RoleId = role.Id });
        }
        var other = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = other, Email = "user@example.test", UserName = "u", PublicUsername = "u" });
        await db.SaveChangesAsync();
        config = new EmailConfig { EmailHost = "smtp.example.test", EmailPort = 587, EmailAccount = "a", EmailPassword = "p" };
        smtp = new CountingSmtp(db, config);
        http = new();
        store = new();
        clock = new();
    }

    [TearDown]
    public async Task TearDown() => await db.DisposeAsync();

    private BackupAlertService Service()
    {
        var server = new ConfigurationService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://runner-01.automaton.monster" }).Build());
        return new(db, smtp, new ConfigurationBuilder().Build(), server, Webhook(), Offsite(), NullLogger<BackupAlertService>.Instance);
    }

    private StubHttp http = null!;
    private FakeStore store = null!;
    private FakeClock clock = null!;
    private readonly EphemeralDataProtectionProvider protection = new();

    private BackupWebhookService Webhook() => new(db, protection, new StubClients(http), NullLogger<BackupWebhookService>.Instance);

    private BackupStorageSettings Storage() => new(db, protection);

    private BackupOffsiteWatch Offsite() => new(db, Storage(), store, clock);

    private async Task UseStorageAndServerCopyAsync(TimeSpan age)
    {
        await Storage().SaveAsync(new("https://s3.example.test", "bucket", "auto", "key", "secret", 14), default);
        var access = (await Storage().GetAccessAsync(default))!.Value.Access;
        await Storage().SaveServerResultAsync(new(clock.GetUtcNow().UtcDateTime - age, BackupOutcomes.Succeeded, "server-1", null, BackupStorageSettings.DestinationOf(access)), default);
        store.Keys = [await Storage().ServerFolderAsync(default) + "/server-1.tar.age"];
    }

    [Test]
    public async Task AFailureAndItsRecoveryEachPostToTheWebhookOnceAndNeverReadTheAddressBack()
    {
        await Webhook().SaveAsync("https://hooks.example.test/secret-token", "https://ping.example.test/abc", default);
        Assert.That((await Webhook().GetSummaryAsync(default)).WebhookSet, Is.True);
        Assert.That(db.Settings.Single(item => item.Key == "BackupAlerts.Webhook").Value, Does.Not.Contain("secret-token"));

        await Service().ApplyAsync([Backup(true)], default);
        await Service().ApplyAsync([Backup(true)], default);
        Assert.That(http.Posts, Has.Count.EqualTo(1));
        Assert.That(http.Posts[0], Does.Contain("Backup failed").And.Contain("disk full"));

        await Service().ApplyAsync([Backup(false)], default);
        Assert.That(http.Posts, Has.Count.EqualTo(2));
        Assert.That(http.Posts[1], Does.Contain("work again"));
    }

    [Test]
    public async Task AFailedWebhookIsRetriedWhenEmailAlsoFailed()
    {
        smtp.Fail = true;
        await Webhook().SaveAsync("https://hooks.example.test/x", null, default);
        http.Fail = true;
        await Service().ApplyAsync([Backup(true)], default);
        http.Fail = false;
        await Service().ApplyAsync([Backup(true)], default);
        Assert.That(http.Posts, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AStaleOffsiteCopyPostsOnceAndAFreshOneRecovers()
    {
        await Webhook().SaveAsync("https://hooks.example.test/x", null, default);
        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(30));
        var observations = await Offsite().ObserveAsync(default);
        Assert.That(observations.Single(item => item.Event == BackupOffsiteWatch.StaleEvent).Failed, Is.True);
        await Service().ApplyAsync(observations, default);
        await Service().ApplyAsync(observations, default);
        Assert.That(http.Posts, Has.Count.EqualTo(1));
        Assert.That(http.Posts[0], Does.Contain("Off-site copy failed").And.Contain("30 hours"));

        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(1));
        await Service().ApplyAsync(await Offsite().ObserveAsync(default), default);
        Assert.That(http.Posts, Has.Count.EqualTo(2));
        Assert.That(http.Posts[1], Does.Contain("current again"));
    }

    private async Task FailEveryCopyAsync()
        => await Storage().SaveServerResultAsync(new(clock.GetUtcNow().UtcDateTime, BackupOutcomes.Failed, "server-2", "The backup storage answered 401."), default);

    private async Task<BackupAlertObservation?> StaleAsync() => (await Offsite().ObserveAsync(default)).SingleOrDefault(item => item.Event == BackupOffsiteWatch.StaleEvent);

    [Test]
    public async Task TheStaleAlertFiresWhenEveryRunAfterTheLastGoodCopyFailed()
    {
        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(20));
        await FailEveryCopyAsync();
        Assert.That((await StaleAsync())!.Failed, Is.False);
        clock.Advance(TimeSpan.FromHours(10));
        var stale = (await StaleAsync())!;
        Assert.That(stale.Failed, Is.True);
        Assert.That(stale.Reason, Does.Contain("30 hours"));
    }

    [Test]
    public async Task AServerThatFailedBeforeTheLastGoodCopyWasRememberedIsWarnedTooAndNewStorageGetsADay()
    {
        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(1));
        db.Settings.RemoveRange(db.Settings.Where(item => item.Key.StartsWith("Backup.LastOffsiteCopy")));
        var storage = db.Settings.Single(item => item.Key == "Backup.Storage");
        storage.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        await FailEveryCopyAsync();
        Assert.That((await StaleAsync())!.Failed, Is.Null, "saving a key is not a copy, so it neither warns nor says that copies are current again");
        clock.Advance(TimeSpan.FromHours(27));
        Assert.That((await StaleAsync())!.Failed, Is.True);
    }

    [Test]
    public async Task ACopyInTheOldBucketSaysNothingAboutANewOne()
    {
        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(30));
        await Storage().SaveAsync(new("https://s3.example.test", "new-bucket", "auto", "key", "secret", 14), default);
        db.Settings.Single(item => item.Key == "Backup.Storage").UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        Assert.That((await StaleAsync())!.Failed, Is.Null);
        clock.Advance(TimeSpan.FromHours(27));
        Assert.That((await StaleAsync())!.Failed, Is.True);
    }

    [Test]
    public async Task ACopyFromARunnerIsRememberedWhenItsNextRunFails()
    {
        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(40));
        await FailEveryCopyAsync();
        var access = (await Storage().GetAccessAsync(default))!.Value.Access;
        var good = new RunnerBackupResult(Guid.NewGuid(), "r", clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime, BackupOutcomes.Succeeded, "", 1, 1, 1, [], BackupStorageSettings.DestinationOf(access));
        await Storage().SaveResultAsync(good, default);
        await Storage().SaveResultAsync(good with { Outcome = BackupOutcomes.Failed, Destination = null }, default);
        Assert.That((await StaleAsync())!.Failed, Is.False);
        clock.Advance(TimeSpan.FromHours(27));
        Assert.That((await StaleAsync())!.Reason, Does.Contain("27 hours"));
    }

    [Test]
    public async Task OffsiteVerificationFailsWhenTheArchiveIsGoneAndRecordsTheTimeWhenItIsThere()
    {
        await UseStorageAndServerCopyAsync(TimeSpan.FromHours(1));
        var good = await Offsite().ObserveAsync(default);
        Assert.That(good.Single(item => item.Event == BackupOffsiteWatch.VerifyEvent).Failed, Is.False);
        Assert.That(await Offsite().VerifiedAtAsync(default), Is.EqualTo(clock.GetUtcNow().UtcDateTime));

        Assert.That((await Offsite().ObserveAsync(default)).Any(item => item.Event == BackupOffsiteWatch.VerifyEvent), Is.False);
        clock.Advance(TimeSpan.FromHours(7));
        store.Keys = [];
        var bad = await Offsite().ObserveAsync(default);
        Assert.That(bad.Single(item => item.Event == BackupOffsiteWatch.VerifyEvent).Failed, Is.True);
    }

    [Test]
    public async Task OnlyHttpAddressesAreAccepted()
    {
        Assert.ThrowsAsync<BackupWebhookUrlException>(async () => await Webhook().SaveAsync("file:///etc/passwd", null, default));
        await Webhook().SaveAsync("https://hooks.example.test/x", "", default);
        await Webhook().SaveAsync("", null, default);
        Assert.That((await Webhook().GetSummaryAsync(default)).WebhookSet, Is.False);
    }

    [Test]
    public async Task TheCheckInAddressIsCalledOncePerGoodBackup()
    {
        await Webhook().SaveAsync(null, "https://ping.example.test/abc", default);
        Assert.That(await Webhook().CheckInAsync(default), Is.True);
        Assert.That(http.Gets, Is.EqualTo(1));
        Assert.That(await new BackupWebhookService(db, protection, new StubClients(http), NullLogger<BackupWebhookService>.Instance).PostAsync("x", "y", default), Is.Null);
    }

    private static BackupAlertObservation Backup(bool failed, string? reason = "disk full")
        => new(BackupAlertService.BackupEvent, "Backup", failed, failed ? reason : null);

    [Test]
    public async Task FailureEmailsEachAdministratorWithAnAddressOnceThenStaysQuietAndRecoveryEmailsOnce()
    {
        var service = Service();
        await service.ApplyAsync([Backup(false)], default);
        Assert.That(smtp.Sent, Is.Empty);

        await service.ApplyAsync([Backup(true)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(1));
        Assert.That(smtp.Sent[0].Recipients, Is.EquivalentTo(new[] { "a@example.test", "b@example.test" }));
        Assert.That(smtp.Sent[0].Subject, Does.Contain("Backup failed on runner-01.automaton.monster: disk full"));
        Assert.That(smtp.Sent[0].Text, Does.Contain("https://runner-01.automaton.monster/admin/backups"));

        await Service().ApplyAsync([Backup(true)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(1));

        await Service().ApplyAsync([Backup(false)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(2));
        Assert.That(smtp.Sent[1].Subject, Does.Contain("work again"));

        await Service().ApplyAsync([Backup(false)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task RestoreCheckFailureIsAlertedSeparatelyFromBackup()
    {
        await Service().ApplyAsync([new(BackupAlertService.RestoreCheckEvent, "Restore check", true, "counts differ"), Backup(false)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(1));
        Assert.That(smtp.Sent[0].Subject, Does.StartWith("Restore check failed"));
    }

    [Test]
    public async Task TheSettingOffSendsNothing()
    {
        var service = Service();
        await service.SetEnabledAsync(false, default);
        Assert.That(await service.IsEnabledAsync(default), Is.False);
        await service.ApplyAsync([Backup(true)], default);
        await service.ApplyAsync([Backup(false)], default);
        Assert.That(smtp.Sent, Is.Empty);
    }

    [Test]
    public async Task MissingSmtpSendsNothingDoesNotThrowAndAlertsOnceSmtpExists()
    {
        config.EmailHost = "";
        await Service().ApplyAsync([Backup(true)], default);
        Assert.That(smtp.Sent, Is.Empty);
        config.EmailHost = "smtp.example.test";
        await Service().ApplyAsync([Backup(true)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ASendFailureIsRetriedNextCheck()
    {
        smtp.Fail = true;
        await Service().ApplyAsync([Backup(true)], default);
        smtp.Fail = false;
        await Service().ApplyAsync([Backup(true)], default);
        Assert.That(smtp.Sent, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheEmailTextCarriesNoKeyOrFileContent()
    {
        var (subject, text) = BackupAlertService.Compose(new(BackupAlertService.BackupEvent, "Backup", true, "upload failed\nline two"),
            true, "host.test", "https://host.test/admin/backups");
        Assert.That(subject + text, Does.Not.Contain("age1").And.Not.Contain("AGE-SECRET-KEY").And.Not.Contain("\nline two"));
        var long_ = BackupAlertService.Compose(new(BackupAlertService.BackupEvent, "Backup", true, new string('x', 5000)), true, "h", "l");
        Assert.That(long_.Text.Length, Is.LessThan(500));
    }

    private sealed class StubHttp : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];
        public int Gets { get; private set; }
        public bool Fail { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Fail) return new(System.Net.HttpStatusCode.InternalServerError);
            if (request.Method == HttpMethod.Post) Posts.Add(await request.Content!.ReadAsStringAsync(token));
            else Gets++;
            return new(System.Net.HttpStatusCode.OK);
        }
    }

    private sealed class StubClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    private sealed class FakeStore : IBackupObjectStore
    {
        public IReadOnlyList<string> Keys { get; set; } = [];
        public Task PutFileAsync(BackupStorageAccess storage, string key, string path, CancellationToken token) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListAsync(BackupStorageAccess storage, string prefix, CancellationToken token) => Task.FromResult(Keys);
        public Task DeleteAsync(BackupStorageAccess storage, string key, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
    }

    private sealed class CountingSmtp(ApplicationDbContext db, EmailConfig config) : SmtpSettingsService(db, Options.Create(config), new EphemeralDataProtectionProvider())
    {
        public List<(IReadOnlyCollection<string> Recipients, string Subject, string Text)> Sent { get; } = [];
        public bool Fail { get; set; }

        public override Task SendPlainAsync(IReadOnlyCollection<string> recipients, string subject, string text, CancellationToken token)
        {
            if (Fail) throw new InvalidOperationException("down");
            Sent.Add((recipients, subject, text));
            return Task.CompletedTask;
        }
    }
}
