using System.Security.Claims;
using Automaton.Api.Authentication;
using Automaton.Api.Home;
using Automaton.Api.Notifications;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Api.Tests;

public sealed class RestoreCheckTests
{
    private static IConfiguration Configuration(string status, string requests) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Installation:StatusDirectory"] = status, ["Installation:BackupRequestsDirectory"] = requests
        }).Build();

    private static string File_(string entry, string extra)
        => "{\"restoreCheck\":" + entry.TrimEnd('}') + "," + extra + "}}";

    private static string Entry(string state, int day, string message = "ok")
        => $$"""{"state":"{{state}}","checkedAt":"2026-11-{{day:00}}T03:00:00Z","message":"{{message}}","backup":"automaton-20261101T031000Z","checks":["tables match"],"tables":14,"apps":2,"restoreSeconds":240,"encryptedFileTested":true}""";

    private static async Task<bool> AllowsAsync(string permission, string policy)
    {
        var services = new ServiceCollection().AddLogging().AddAuthorization(options =>
        {
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options, AppPermissionAuthenticationOptions.BackupsCheckPolicy, "backups:check");
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options, AppPermissionAuthenticationOptions.BackupsReadPolicy, "backups:read");
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options, AppPermissionAuthenticationOptions.BackupsRunPolicy, "backups:run");
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options, AppPermissionAuthenticationOptions.BackupsRestorePolicy, "backups:restore");
        }).BuildServiceProvider();
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("app_permission", permission), new Claim("app_id", Guid.NewGuid().ToString())], "test"));
        return (await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, null, policy)).Succeeded;
    }

    [Test]
    public async Task BackupsCheckReachesTheRestoreCheckAndNothingElse()
    {
        Assert.That(await AllowsAsync("backups:check", AppPermissionAuthenticationOptions.BackupsCheckPolicy), Is.True);
        Assert.That(await AllowsAsync("backups:check", AppPermissionAuthenticationOptions.BackupsReadPolicy), Is.False);
        Assert.That(await AllowsAsync("backups:check", AppPermissionAuthenticationOptions.BackupsRunPolicy), Is.False);
        Assert.That(await AllowsAsync("backups:check", AppPermissionAuthenticationOptions.BackupsRestorePolicy), Is.False);
        Assert.That(await AllowsAsync("backups:read", AppPermissionAuthenticationOptions.BackupsCheckPolicy), Is.False);
        Assert.That(await AllowsAsync("backups:run", AppPermissionAuthenticationOptions.BackupsCheckPolicy), Is.False);
    }

    [Test]
    public void ThePermissionIsKnownToThePlatform()
        => Assert.That(Automaton.Core.Models.ApplicationContractValidator.SupportedPermissions, Does.Contain("backups:check"));

    [Test]
    public async Task IsOnByDefaultAndWeeklyWithoutAStatusFile()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var status = await RestoreCheck.ReadAsync(Configuration(directory.Path, directory.Path), CancellationToken.None);
        Assert.That(status.Enabled, Is.True);
        Assert.That(status.Schedule, Is.EqualTo("weekly"));
        Assert.That(status.NeverRan, Is.True);
        Assert.That(HomeNeedsYouService.RestoreCheckCard(status), Is.Not.Null);
    }

    [Test]
    public async Task ReturnsStatusScheduleAndAtMost90HistoryEntries()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var history = string.Join(",", Enumerable.Repeat(Entry("proven", 1), 120));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "backup.json"),
            File_(Entry("proven", 28), "\"schedule\":\"daily\",\"nextRunAt\":\"2026-11-29T03:00:00Z\",\"history\":[" + history + "]"));
        var status = await RestoreCheck.ReadAsync(Configuration(directory.Path, directory.Path), CancellationToken.None);
        Assert.That(status.Latest!.State, Is.EqualTo("proven"));
        Assert.That(status.Latest.Tables, Is.EqualTo(14));
        Assert.That(status.Latest.RestoreSeconds, Is.EqualTo(240));
        Assert.That(status.Schedule, Is.EqualTo("daily"));
        Assert.That(status.NextRunAt, Is.EqualTo(new DateTimeOffset(2026, 11, 29, 3, 0, 0, TimeSpan.Zero)));
        Assert.That(status.History, Has.Count.EqualTo(90));
        Assert.That(HomeNeedsYouService.RestoreCheckCard(status), Is.Null);
        Assert.That(NotificationService.RestoreCheckFailed(status), Is.Null);
    }

    [Test]
    public async Task AFailureProducesTheCardAndTheNotificationAndASwitchedOffCheckNeither()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var path = Path.Combine(directory.Path, "backup.json");
        await File.WriteAllTextAsync(path, File_(Entry("failed", 28, "row counts differ"), "\"schedule\":\"weekly\",\"history\":[]"));
        var failed = await RestoreCheck.ReadAsync(Configuration(directory.Path, directory.Path), CancellationToken.None);
        Assert.That(HomeNeedsYouService.RestoreCheckCard(failed)!.Detail, Is.EqualTo("row counts differ"));
        Assert.That(NotificationService.RestoreCheckFailed(failed), Is.Not.Null);

        await File.WriteAllTextAsync(path, File_(Entry("off", 29, "off"), "\"schedule\":\"weekly\",\"history\":[]"));
        var off = await RestoreCheck.ReadAsync(Configuration(directory.Path, directory.Path), CancellationToken.None);
        Assert.That(off.Enabled, Is.False);
        Assert.That(HomeNeedsYouService.RestoreCheckCard(off), Is.Null);
        Assert.That(NotificationService.RestoreCheckFailed(off), Is.Null);
    }

    [Test]
    public async Task ChangingTheSettingWritesARequestThatIsReportedBeforeTheHostAppliesIt()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var configuration = Configuration(directory.Path, directory.Path);
        Assert.That(await RestoreCheck.RequestSettingsAsync(configuration, new(false, "monthly"), CancellationToken.None), Is.EqualTo(InstallationBackupRequestResult.Accepted));
        var status = await RestoreCheck.ReadAsync(configuration, CancellationToken.None);
        Assert.That(status.Enabled, Is.False);
        Assert.That(status.Schedule, Is.EqualTo("monthly"));
        Assert.That(RestoreCheck.IsValidSchedule("hourly"), Is.False);
    }

    [Test]
    public async Task CheckNowWritesOneRequestFileAndASecondWhilePendingWritesNone()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var configuration = Configuration(directory.Path, directory.Path);
        Assert.That(await RestoreCheck.RequestRunAsync(configuration, "app x", DateTimeOffset.UtcNow, CancellationToken.None), Is.EqualTo(InstallationBackupRequestResult.Accepted));
        Assert.That(await RestoreCheck.RequestRunAsync(configuration, "app y", DateTimeOffset.UtcNow, CancellationToken.None), Is.EqualTo(InstallationBackupRequestResult.InProgress));
        Assert.That(Directory.GetFiles(directory.Path, "restore-check*.json").Select(Path.GetFileName), Is.EqualTo(new[] { "restore-check.json" }));
        Assert.That(Directory.GetFiles(directory.Path, "*.tmp"), Is.Empty);
        Assert.That((await RestoreCheck.ReadAsync(configuration, CancellationToken.None)).RequestPending, Is.True);
    }

    [Test]
    public async Task AReEnabledCheckWithEarlierHistoryIsNotNeverRunAndAnEmptyHistoryIs()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var path = Path.Combine(directory.Path, "backup.json");
        await File.WriteAllTextAsync(path, File_(Entry("pending", 29, "pending"), "\"schedule\":\"weekly\",\"history\":[" + Entry("proven", 20) + "]"));
        var withHistory = await RestoreCheck.ReadAsync(Configuration(directory.Path, directory.Path), CancellationToken.None);
        Assert.That(withHistory.Latest, Is.Null);
        Assert.That(withHistory.NeverRan, Is.False);
        Assert.That(HomeNeedsYouService.RestoreCheckCard(withHistory), Is.Null);

        await File.WriteAllTextAsync(path, File_(Entry("pending", 29, "pending"), "\"schedule\":\"weekly\",\"history\":[]"));
        var empty = await RestoreCheck.ReadAsync(Configuration(directory.Path, directory.Path), CancellationToken.None);
        Assert.That(empty.NeverRan, Is.True);
    }
}
