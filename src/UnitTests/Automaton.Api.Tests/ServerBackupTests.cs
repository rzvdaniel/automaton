using System.Text.Json;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Automaton.Api.ServerBackup;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ServerBackupTests
{
    private const string Secret = "secret-key-value-1234";
    private const string AccessKey = "access-key-id-5678";
    private static readonly BackupStorageInput Input = new("https://acct.r2.example.test", "bucket", "auto", AccessKey, Secret, 2);
    private string directory = "";

    [SetUp]
    public void CreateDirectory() => directory = Directory.CreateTempSubdirectory("server-backup-").FullName;

    [TearDown]
    public void DeleteDirectory() => Directory.Delete(directory, true);

    private (ServerBackupRunner Runner, BackupStorageSettings Settings, FakeRunner Fake, FakeStore Store, Automaton.Api.Data.ApplicationDbContext Db) SetUp(bool configured = true, bool administratorOwned = true)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        db.Runners.Add(new Runner
        {
            Id = Guid.NewGuid(), Name = "runner-01", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
            InstallationId = $"sh_{Guid.NewGuid():N}", ConnectionId = "c", LastHeartbeatAtUtc = DateTime.UtcNow
        });
        var runnerId = db.Runners.Local.Single().Id;
        var owner = Guid.NewGuid();
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = administratorOwned ? UserRole.SystemAdministrator : UserRole.Administrator };
        db.Roles.Add(role);
        db.UserRoles.Add(new ApplicationUserRole { UserId = owner, RoleId = role.Id });
        db.RunnerUsers.Add(new RunnerUser { RunnerId = runnerId, UserId = owner });
        db.SaveChanges();
        var settings = new BackupStorageSettings(db, new EphemeralDataProtectionProvider());
        if (configured) settings.SaveAsync(Input, default).GetAwaiter().GetResult();
        var fake = new FakeRunner { Response = new HostBackupResult(3, 4096, 7, []) };
        var store = new FakeStore();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Installation:StatusDirectory"] = directory, ["Installation:BackupDirectory"] = directory
        }).Build();
        return (new ServerBackupRunner(db, settings, fake, store, configuration, NullLogger<ServerBackupRunner>.Instance), settings, fake, store, db);
    }

    private static IServiceScopeFactory Scopes(Automaton.Api.Data.ApplicationDbContext db)
        => new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private static IServiceScopeFactory OwnContexts(Automaton.Api.Data.ApplicationDbContext db, int failedReads = 0)
    {
        var options = (DbContextOptions<Automaton.Api.Data.ApplicationDbContext>)db.GetService<IDbContextOptions>();
        return new ServiceCollection().AddScoped(_ =>
        {
            var context = new Automaton.Api.Data.ApplicationDbContext(options);
            if (failedReads-- > 0) context.Dispose();
            return context;
        }).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static AppRestoreRunner Restorer(Automaton.Api.Data.ApplicationDbContext db, BackupStorageSettings settings, FakeRunner fake)
        => new(db, settings, fake, Scopes(db), NullLogger<AppRestoreRunner>.Instance);

    private static Guid AddApp(Automaton.Api.Data.ApplicationDbContext db)
    {
        var appId = Guid.NewGuid();
        db.AppDeploymentTargets.Add(new AppDeploymentTarget { Id = Guid.NewGuid(), WebAppId = appId, Name = "t", Slug = "t", ExecutionRunnerId = db.Runners.Single().Id, IsDefault = true });
        db.SaveChanges();
        return appId;
    }

    [Test]
    public async Task AnApiThatWaitsForAnotherOneStartsNoBackupOrRestore()
    {
        using var waiting = new ActiveApiService([], null!, null!, null!, null!, ActiveApiTimings.Default, null!);
        Assert.That(await ServerBackupRunner.StartOneAsync(waiting, default), Does.Contain("being updated"));
        Assert.That(await ServerBackupRunner.StartOneAsync(null, default), Is.Null);
        Assert.That(await ServerBackupRunner.StartOneAsync(null, default), Does.Contain("already running"));
        ServerBackupRunner.OneAtATime.Release();
    }

    [Test]
    public async Task RestoreSendsTheAppsRunnerItsOwnPasswordsAndStorageOnlyForAStorageRestore()
    {
        var (_, settings, fake, _, db) = SetUp();
        fake.Response = new HostRestoreResult("safe", "snap", 2);
        var appId = AddApp(db);
        var local = await Restorer(db, settings, fake).RestoreAsync(appId, null, AppRestoreSource.Local, null, default);
        var localRequest = (HostRestoreRequest)fake.Payload!;
        var storage = await Restorer(db, settings, fake).RestoreAsync(appId, null, AppRestoreSource.Storage, Guid.NewGuid(), default);
        var storageRequest = (HostRestoreRequest)fake.Payload!;
        Assert.Multiple(() =>
        {
            Assert.That(local.Accepted && storage.Accepted, Is.True);
            Assert.That(fake.Kind, Is.EqualTo("host-restore"));
            Assert.That(localRequest.Storage, Is.Null);
            Assert.That(localRequest.AppId, Is.EqualTo(appId));
            Assert.That(storageRequest.Storage, Is.Not.Null);
            Assert.That(storageRequest.SourceRunnerId, Is.Not.EqualTo(storageRequest.RunnerId));
            Assert.That(storageRequest.SourcePassword, Is.Not.EqualTo(storageRequest.RepositoryPassword));
        });
    }

    [Test]
    public async Task ARestoreForAnOfflineRunnerAnswersAtOnceNamesTheRunnerAndSendsNothing()
    {
        var (_, settings, fake, _, db) = SetUp();
        var appId = AddApp(db);
        db.Runners.Single().LastHeartbeatAtUtc = DateTime.UtcNow.AddHours(-1);
        db.SaveChanges();
        var outcome = await Restorer(db, settings, fake).RestoreAsync(appId, null, AppRestoreSource.Storage, null, default);
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Accepted, Is.False);
            Assert.That(outcome.Error, Does.Contain("runner-01").And.Contain("offline"));
            Assert.That(fake.Kind, Is.Null);
            Assert.That(ServerBackupRunner.OneAtATime.CurrentCount, Is.EqualTo(1));
        });
    }

    [TestCase(0)]
    [TestCase(1)]
    public async Task ARunnerThatGoesOfflineMidRestoreEndsTheRequestAndReleasesTheLock(int failedReads)
    {
        var (_, settings, _, _, db) = SetUp();
        var appId = AddApp(db);
        var restorer = new AppRestoreRunner(db, settings, new HangingRunner(() =>
        {
            db.Runners.Single().LastHeartbeatAtUtc = DateTime.UtcNow.AddHours(-1);
            db.SaveChanges();
        }), OwnContexts(db, failedReads), NullLogger<AppRestoreRunner>.Instance, TimeSpan.FromMilliseconds(20));
        var outcome = await restorer.RestoreAsync(appId, null, AppRestoreSource.Local, null, default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Accepted, Is.False);
            Assert.That(outcome.Error, Does.Contain("runner-01").And.Contain("offline"));
            Assert.That(ServerBackupRunner.OneAtATime.CurrentCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnOfflineRunnerIsNamedWhenTheCancelledRequestEndsBeforeTheWatcher()
    {
        var (_, settings, _, _, db) = SetUp();
        var appId = AddApp(db);
        var restorer = new AppRestoreRunner(db, settings, new RunnerThatEndsFirst(() =>
        {
            db.Runners.Single().LastHeartbeatAtUtc = DateTime.UtcNow.AddHours(-1);
            db.SaveChanges();
        }), OwnContexts(db), NullLogger<AppRestoreRunner>.Instance, TimeSpan.FromMilliseconds(20));
        var outcome = await restorer.RestoreAsync(appId, null, AppRestoreSource.Local, null, default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That(outcome.Error, Does.Contain("runner-01").And.Contain("offline"));
    }

    private sealed class RunnerThatEndsFirst(Action onSend) : IRunnerActionCommands
    {
        public async Task<T> SendAsync<T>(Guid runnerId, string kind, object payload, CancellationToken token)
        {
            onSend();
            var ended = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Keeps the watcher inside its cancel call while the request has already ended.
            token.UnsafeRegister(_ => { ended.SetCanceled(token); Thread.Sleep(500); }, null);
            return await ended.Task;
        }
    }

    private sealed class HangingRunner(Action onSend) : IRunnerActionCommands
    {
        public async Task<T> SendAsync<T>(Guid runnerId, string kind, object payload, CancellationToken token)
        {
            onSend();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }

    [Test]
    public async Task ADrillReportsProvenThenFailedAndRunsAgainOnlyOnceItIsDue()
    {
        var (_, settings, fake, _, db) = SetUp();
        var drills = new RestoreDrillRunner(settings, fake, NullLogger<RestoreDrillRunner>.Instance);
        fake.Response = new HostDrillResult(3, Guid.NewGuid(), 12, 4);
        await drills.RunAsync(DateTime.UtcNow, RestoreDrillRunner.Interval, default);
        var proven = (await settings.GetDrillsAsync(default)).Single();
        fake.Error = new InvalidOperationException("must not be sent");
        await drills.RunAsync(DateTime.UtcNow, RestoreDrillRunner.Interval, default);
        fake.Error = null;
        var againOutcome = (await settings.GetDrillsAsync(default)).Single().Outcome;
        Assert.Multiple(() =>
        {
            Assert.That(proven.Outcome, Is.EqualTo(BackupOutcomes.Succeeded));
            Assert.That((proven.AppsInRepository, proven.AppsRestored, proven.FilesRestored), Is.EqualTo((3, 1, 12)));
            Assert.That(againOutcome, Is.EqualTo(BackupOutcomes.Succeeded), "a drill younger than a week is not repeated");
        });
        fake.Error = new InvalidOperationException("The backup repository check failed: " + Secret);
        await drills.RunAsync(DateTime.UtcNow, TimeSpan.Zero, default);
        var failed = (await settings.GetDrillsAsync(default)).Single();
        Assert.That(failed.Outcome, Is.EqualTo(BackupOutcomes.Failed));
        Assert.That(failed.Error, Does.Contain("check failed"));
    }

    [Test]
    public async Task ARemovedRunnersRepositoryIsListedAndRestoresIntoTheReplacementsApps()
    {
        var (_, settings, fake, _, db) = SetUp();
        fake.Response = new HostRestoreResult("safe", "snap", 2);
        var oldId = Guid.NewGuid();
        await settings.SaveResultAsync(new RunnerBackupResult(oldId, "old-machine", DateTime.UtcNow, DateTime.UtcNow, "ok", "here", 2, 1, 1, []), default);
        var appId = AddApp(db);
        var removed = await settings.GetRemovedRepositoriesAsync(default);
        var results = await Restorer(db, settings, fake).RestoreReplacementAsync(db.Runners.Single().Id, oldId, default);
        var request = (HostRestoreRequest)fake.Payload!;
        Assert.That(removed.Select(item => item.RunnerName), Is.EqualTo(new[] { "old-machine" }));
        Assert.That(results.Single(), Is.EqualTo(new ReplacementAppRestore(appId, true, null)));
        Assert.That(request.SourceRunnerId, Is.EqualTo(oldId));
    }

    [Test]
    public async Task RestoreRefusesAnAppWithoutARunnerAndStorageForARunnerNotAllowedToHoldIt()
    {
        var (_, settings, fake, _, db) = SetUp(administratorOwned: false);
        var appId = AddApp(db);
        var unknown = await Restorer(db, settings, fake).RestoreAsync(Guid.NewGuid(), null, AppRestoreSource.Local, null, default);
        var untrusted = await Restorer(db, settings, fake).RestoreAsync(appId, null, AppRestoreSource.Storage, null, default);
        Assert.Multiple(() =>
        {
            Assert.That(unknown.Accepted, Is.False);
            Assert.That(untrusted.Accepted, Is.False);
            Assert.That(untrusted.Error, Does.Contain("owns or allowed"));
            Assert.That(fake.Payload, Is.Null);
        });
    }

    private void WriteArchives(params string[] names)
    {
        var backups = names.Select(name => new { name, createdAt = DateTimeOffset.UtcNow, sizeBytes = 1, apps = Array.Empty<object>() });
        File.WriteAllText(Path.Combine(directory, "backup.json"), JsonSerializer.Serialize(new { lastAttemptAt = DateTimeOffset.UtcNow, keep = 7, backups }));
        foreach (var name in names) File.WriteAllText(Path.Combine(directory, name + ".tar.age"), "encrypted");
    }

    [Test]
    public async Task ARunnerOfANonAdministratorGetsNoStorageAccessAndSaysWhy()
    {
        var (runner, settings, fake, _, _) = SetUp(administratorOwned: false);
        await runner.RunAsync(DateTime.UtcNow, default);
        var result = (await settings.GetResultsAsync(default)).Runners.Single();
        Assert.Multiple(() =>
        {
            Assert.That(((HostBackupRequest)fake.Payload!).Storage, Is.Null);
            Assert.That(result.Outcome, Is.EqualTo(BackupOutcomes.Succeeded));
            Assert.That(result.Where, Does.StartWith("this machine only").And.Contain("owns or allowed"));
        });
    }

    [Test]
    public async Task AnAdministratorCanAllowARunnerOfSomeoneElse()
    {
        var (runner, settings, fake, _, db) = SetUp(administratorOwned: false);
        await settings.SetRunnerAllowedAsync(db.Runners.Single().Id, true, default);
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.That(((HostBackupRequest)fake.Payload!).Storage, Is.Not.Null);
    }

    [Test]
    public async Task WithoutStorageAnOlderRunnerIsNotRecordedAsFailed()
    {
        var (runner, settings, fake, _, _) = SetUp(configured: false);
        fake.Error = new InvalidDataException("Unknown App Action command.");
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.That((await settings.GetResultsAsync(default)).Runners, Is.Empty);
    }

    [Test]
    public async Task WithoutStorageAFailingRunnerIsStillRecordedAsFailed()
    {
        var (runner, settings, fake, _, _) = SetUp(configured: false);
        fake.Error = new InvalidOperationException("offline");
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.That((await settings.GetResultsAsync(default)).Runners.Single().Outcome, Is.EqualTo(BackupOutcomes.Failed));
    }

    [Test]
    public async Task ServerArchivesLiveUnderAFolderOfThisServerAndOtherFoldersAreNeverPruned()
    {
        var (runner, settings, _, store, _) = SetUp();
        var folder = await settings.ServerFolderAsync(default);
        store.Keys.AddRange(["server-other/automaton-20200101T010000Z.tar.age", $"{folder}/automaton-20200102T010000Z.tar.age", $"{folder}/automaton-20200103T010000Z.tar.age"]);
        WriteArchives("automaton-20261211T010000Z");
        await runner.RunAsync(DateTime.UtcNow, default);
        var again = await settings.ServerFolderAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(again, Is.EqualTo(folder));
            Assert.That(store.Keys, Does.Contain("server-other/automaton-20200101T010000Z.tar.age"));
            Assert.That(store.Keys, Does.Contain($"{folder}/automaton-20261211T010000Z.tar.age"));
            Assert.That(store.Keys, Does.Not.Contain($"{folder}/automaton-20200102T010000Z.tar.age"));
        });
    }

    [Test]
    public void AnAddressWithAUserNameOrPasswordIsRefused()
    {
        var (_, settings, _, _, _) = SetUp(configured: false);
        Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(Input with { Endpoint = "https://user:pass@acct.example.test" }, default));
        Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(Input with { Endpoint = "https://user@acct.example.test" }, default));
    }

    [Test]
    public void TheStorageClientDoesNotFollowRedirects()
    {
        using var provider = new ServiceCollection().AddBackupStorageClient().BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(S3ObjectStore.ClientName);
        while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
        Assert.That(((SocketsHttpHandler)handler).AllowAutoRedirect, Is.False);
    }

    [Test]
    public async Task ChangingStorageAndStartingARunByHandAreAudited()
    {
        var (runner, settings, fake, _, db) = SetUp();
        var audit = new RecordingAudit();
        var controller = new Automaton.Api.Controllers.Admin.AdminBackupStorageController(settings, runner, Restorer(db, settings, fake), new RestoreDrillRunner(settings, fake, NullLogger<RestoreDrillRunner>.Instance), audit);
        await controller.Put(Input, default);
        await controller.Run(default);
        Assert.That(audit.Types, Is.EqualTo(new[] { "BackupStorageChanged", "BackupRunStarted" }));
        Assert.That(JsonSerializer.Serialize(audit.Requests), Does.Not.Contain(Secret).And.Not.Contain(AccessKey));
    }

    private sealed class RecordingAudit : Automaton.Api.Services.Interfaces.IAuditEventService
    {
        public List<Automaton.Api.Models.AuditEventWriteRequest> Requests { get; } = [];
        public IEnumerable<string?> Types => Requests.Select(item => item.EventType);
        public Task WriteAsync(Automaton.Api.Models.AuditEventWriteRequest request, CancellationToken cancellationToken = default) { Requests.Add(request); return Task.CompletedTask; }
        public Task WriteAsync(string action, string entityType, Guid? entityId, string message, object? metadata = null, string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Test]
    public async Task StorageIsEncryptedAndTheSummaryNeverReturnsAKey()
    {
        var (_, settings, _, _, db) = SetUp();
        var stored = string.Concat(await db.Settings.Select(item => item.Value).ToListAsync());
        var summary = JsonSerializer.Serialize(await settings.GetSummaryAsync(default));
        Assert.Multiple(() =>
        {
            Assert.That(stored, Does.Not.Contain(Secret).And.Not.Contain(AccessKey));
            Assert.That(summary, Does.Not.Contain(Secret).And.Not.Contain(AccessKey));
            Assert.That(summary, Does.Contain("\"SecretKeySet\":true"));
        });
        await settings.SaveAsync(Input with { SecretKey = null }, default);
        Assert.That((await settings.GetAccessAsync(default))!.Value.Access.SecretKey, Is.EqualTo(Secret));
    }

    [Test]
    public void AFirstSaveNeedsASecretAndAnHttpsEndpoint()
    {
        var (_, settings, _, _, _) = SetUp(configured: false);
        Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(Input with { SecretKey = null }, default));
        Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(Input with { Endpoint = "http://acct.example.test" }, default));
    }

    [Test]
    public async Task SavingWithoutAnAccessKeyKeepsTheStoredOne()
    {
        var (_, settings, _, _, _) = SetUp();
        await settings.SaveAsync(Input with { AccessKey = "", SecretKey = null, Bucket = "other" }, default);
        var access = (await settings.GetAccessAsync(default))!.Value.Access;
        Assert.Multiple(() =>
        {
            Assert.That(access.AccessKey, Is.EqualTo(AccessKey));
            Assert.That(access.Bucket, Is.EqualTo("other"));
        });
    }

    [Test]
    public void AFirstSaveNeedsAnAccessKey()
    {
        var (_, settings, _, _, _) = SetUp(configured: false);
        Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(Input with { AccessKey = "" }, default));
    }

    [Test]
    public async Task EachRunnerGetsItsOwnStableEncryptedPassword()
    {
        var (_, settings, _, _, db) = SetUp();
        var first = await settings.PasswordForAsync(Guid.NewGuid(), default);
        var other = Guid.NewGuid();
        var one = await settings.PasswordForAsync(other, default);
        Assert.Multiple(async () =>
        {
            Assert.That(await settings.PasswordForAsync(other, default), Is.EqualTo(one));
            Assert.That(one, Is.Not.EqualTo(first));
            Assert.That(string.Concat(await db.Settings.Select(item => item.Value).ToListAsync()), Does.Not.Contain(one));
        });
    }

    [Test]
    public async Task ARunSendsStorageAndPasswordToTheRunnerAndRecordsTheResult()
    {
        var (runner, settings, fake, _, _) = SetUp();
        Assert.That(await runner.RunAsync(DateTime.UtcNow, default), Is.True);
        var results = await settings.GetResultsAsync(default);
        var request = (HostBackupRequest)fake.Payload!;
        Assert.Multiple(() =>
        {
            Assert.That(fake.Kind, Is.EqualTo("host-backup"));
            Assert.That(request.Storage!.Bucket, Is.EqualTo("bucket"));
            Assert.That(request.RepositoryPassword, Is.Not.Empty);
            Assert.That(results.Runners.Single().Outcome, Is.EqualTo(BackupOutcomes.Succeeded));
            Assert.That(results.Runners.Single().Apps, Is.EqualTo(3));
            Assert.That(JsonSerializer.Serialize(results), Does.Not.Contain(request.RepositoryPassword).And.Not.Contain(Secret));
        });
    }

    [Test]
    public async Task AFailureIsRecordedWithoutTheKeysItMentioned()
    {
        var (runner, settings, fake, _, _) = SetUp();
        fake.Error = new InvalidOperationException($"restic failed with {Secret} and {AccessKey}");
        await runner.RunAsync(DateTime.UtcNow, default);
        var result = (await settings.GetResultsAsync(default)).Runners.Single();
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(BackupOutcomes.Failed));
            Assert.That(string.Concat(result.Errors), Does.Not.Contain(Secret).And.Not.Contain(AccessKey).And.Contain("***"));
        });
    }

    [Test]
    public async Task ARefusedKeyIsNeverSentToTheRunnerWhichStillBacksUpLocally()
    {
        var (runner, settings, fake, store, _) = SetUp();
        store.ListError = new BackupStorageRefusedException("The backup storage answered 401.");
        await runner.RunAsync(DateTime.UtcNow, default);
        var request = (HostBackupRequest)fake.Payload!;
        var result = (await settings.GetResultsAsync(default)).Runners.Single();
        Assert.Multiple(() =>
        {
            Assert.That(request.Storage, Is.Null);
            Assert.That(request.Keep, Is.EqualTo(Input.Keep));
            Assert.That(result.Outcome, Is.EqualTo(BackupOutcomes.Failed));
            Assert.That(result.OffSite, Is.False);
            Assert.That(result.Apps, Is.EqualTo(3));
            Assert.That(result.Errors.Single(), Does.Contain("this machine only").And.Contain("401"));
        });
    }

    [Test]
    public async Task AStorageThatFailsForAnotherReasonIsStillTriedByTheRunner()
    {
        var (runner, _, fake, store, _) = SetUp();
        store.ListError = new HttpRequestException("reset");
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.That(((HostBackupRequest)fake.Payload!).Storage, Is.Not.Null);
    }

    [TestCase(401, true)]
    [TestCase(403, true)]
    [TestCase(503, false)]
    public void OnlyARefusedKeyCountsAsARefusal(int status, bool refused)
    {
        var store = new S3ObjectStore(new OneAnswer(status));
        var error = Assert.CatchAsync<InvalidOperationException>(() => store.ListAsync(new("https://e.example", "b", "auto", "a", "s"), "p/", default));
        Assert.That(error is BackupStorageRefusedException, Is.EqualTo(refused));
        Assert.That(error!.Message, Does.Contain(status.ToString()));
    }

    private sealed class OneAnswer(int status) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status));
    }

    [Test]
    public async Task WithoutStorageTheRunnerBacksUpLocallyAndNothingIsUploaded()
    {
        var (runner, settings, fake, store, _) = SetUp(configured: false);
        WriteArchives("automaton-20261211T010000Z");
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.Multiple(async () =>
        {
            Assert.That(((HostBackupRequest)fake.Payload!).Storage, Is.Null);
            Assert.That(store.Keys, Is.Empty);
            Assert.That((await settings.GetResultsAsync(default)).Server, Is.Null);
        });
    }

    [Test]
    public async Task TheServerArchiveReachesTheStorageAndOldOnesAreRemoved()
    {
        var (runner, settings, _, store, _) = SetUp();
        var folder = await settings.ServerFolderAsync(default);
        store.Keys.AddRange([$"{folder}/automaton-20261209T010000Z.tar.age", $"{folder}/automaton-20261210T010000Z.tar.age"]);
        WriteArchives("automaton-20261211T010000Z");
        await runner.RunAsync(DateTime.UtcNow, default);
        var server = (await settings.GetResultsAsync(default)).Server!;
        Assert.Multiple(() =>
        {
            Assert.That(server.Outcome, Is.EqualTo(BackupOutcomes.Succeeded));
            Assert.That(store.Keys, Is.EqualTo(new[] { $"{folder}/automaton-20261210T010000Z.tar.age", $"{folder}/automaton-20261211T010000Z.tar.age" }));
        });
    }

    [Test]
    public async Task NoArchiveYetIsSkippedNotFailed()
    {
        var (runner, settings, _, _, _) = SetUp();
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.That((await settings.GetResultsAsync(default)).Server!.Outcome, Is.EqualTo(BackupOutcomes.Skipped));
    }

    [Test]
    public async Task OnlyACopyInTheCurrentStorageCountsAsOffSite()
    {
        var (runner, settings, _, _, _) = SetUp();
        WriteArchives("automaton-20261211T010000Z");
        await runner.RunAsync(DateTime.UtcNow, default);
        var before = await settings.GetResultsAsync(default);
        await settings.SaveAsync(Input with { Bucket = "another" }, default);
        var after = await settings.GetResultsAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(before.Runners.Single().OffSite && before.Server!.OffSite, Is.True);
            Assert.That(after.Runners.Single().OffSite || after.Server!.OffSite, Is.False);
        });
    }

    [Test]
    public async Task ARunnerNotAllowedTheStorageOrReportingErrorsHasNoOffSiteCopy()
    {
        var (denied, deniedSettings, _, _, _) = SetUp(administratorOwned: false);
        await denied.RunAsync(DateTime.UtcNow, default);
        var (failing, failingSettings, fake, _, _) = SetUp();
        fake.Response = new HostBackupResult(1, 0, 1, ["Sending the backup to storage failed: denied"]);
        await failing.RunAsync(DateTime.UtcNow, default);
        Assert.Multiple(async () =>
        {
            Assert.That((await deniedSettings.GetResultsAsync(default)).Runners.Single().OffSite, Is.False);
            Assert.That((await failingSettings.GetResultsAsync(default)).Runners.Single().OffSite, Is.False);
        });
    }

    [Test]
    public async Task ResultsFollowTheMachinesThatExist()
    {
        var (runner, settings, _, _, db) = SetUp();
        var before = await settings.GetResultsAsync(default);
        await runner.RunAsync(DateTime.UtcNow, default);
        var reported = await settings.GetResultsAsync(default);
        db.Runners.Remove(db.Runners.Single());
        await db.SaveChangesAsync();
        var removed = await settings.GetResultsAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(before.Unreported.Single().RunnerName, Is.EqualTo("runner-01"));
            Assert.That(before.Runners, Is.Empty);
            Assert.That(reported.Runners, Has.Count.EqualTo(1));
            Assert.That(reported.Unreported, Is.Empty);
            Assert.That(removed.Runners, Is.Empty);
            Assert.That(removed.Unreported, Is.Empty);
        });
    }

    private sealed class FakeStore : IBackupObjectStore
    {
        public List<string> Keys { get; } = [];
        public Exception? ListError { get; set; }
        public Task PutFileAsync(BackupStorageAccess storage, string key, string path, CancellationToken token) { Keys.Add(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> ListAsync(BackupStorageAccess storage, string prefix, CancellationToken token)
            => ListError is not null ? Task.FromException<IReadOnlyList<string>>(ListError) : Task.FromResult<IReadOnlyList<string>>(Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList());
        public Task DeleteAsync(BackupStorageAccess storage, string key, CancellationToken token) { Keys.Remove(key); return Task.CompletedTask; }
    }
}
