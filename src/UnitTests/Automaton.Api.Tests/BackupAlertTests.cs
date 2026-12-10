using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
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
    }

    [TearDown]
    public async Task TearDown() => await db.DisposeAsync();

    private BackupAlertService Service()
    {
        var server = new ConfigurationService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://runner-01.automaton.monster" }).Build());
        return new(db, smtp, new ConfigurationBuilder().Build(), server, NullLogger<BackupAlertService>.Instance);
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
