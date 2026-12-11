using System.Text.Json;
using Automaton.Api.Entities;
using Automaton.Api.ServerBackup;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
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

    private (ServerBackupRunner Runner, BackupStorageSettings Settings, FakeRunner Fake, FakeStore Store, Automaton.Api.Data.ApplicationDbContext Db) SetUp(bool configured = true)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        db.Runners.Add(new Runner
        {
            Id = Guid.NewGuid(), Name = "runner-01", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
            InstallationId = $"sh_{Guid.NewGuid():N}", ConnectionId = "c", LastHeartbeatAtUtc = DateTime.UtcNow
        });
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

    private void WriteArchives(params string[] names)
    {
        var backups = names.Select(name => new { name, createdAt = DateTimeOffset.UtcNow, sizeBytes = 1, apps = Array.Empty<object>() });
        File.WriteAllText(Path.Combine(directory, "backup.json"), JsonSerializer.Serialize(new { lastAttemptAt = DateTimeOffset.UtcNow, keep = 7, backups }));
        foreach (var name in names) File.WriteAllText(Path.Combine(directory, name + ".tar.age"), "encrypted");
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
        store.Keys.AddRange(["server/automaton-20261209T010000Z.tar.age", "server/automaton-20261210T010000Z.tar.age"]);
        WriteArchives("automaton-20261211T010000Z");
        await runner.RunAsync(DateTime.UtcNow, default);
        var server = (await settings.GetResultsAsync(default)).Server!;
        Assert.Multiple(() =>
        {
            Assert.That(server.Outcome, Is.EqualTo(BackupOutcomes.Succeeded));
            Assert.That(store.Keys, Is.EqualTo(new[] { "server/automaton-20261210T010000Z.tar.age", "server/automaton-20261211T010000Z.tar.age" }));
        });
    }

    [Test]
    public async Task NoArchiveYetIsSkippedNotFailed()
    {
        var (runner, settings, _, _, _) = SetUp();
        await runner.RunAsync(DateTime.UtcNow, default);
        Assert.That((await settings.GetResultsAsync(default)).Server!.Outcome, Is.EqualTo(BackupOutcomes.Skipped));
    }

    private sealed class FakeStore : IBackupObjectStore
    {
        public List<string> Keys { get; } = [];
        public Task PutFileAsync(BackupStorageAccess storage, string key, string path, CancellationToken token) { Keys.Add(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> ListAsync(BackupStorageAccess storage, string prefix, CancellationToken token)
            => Task.FromResult<IReadOnlyList<string>>(Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList());
        public Task DeleteAsync(BackupStorageAccess storage, string key, CancellationToken token) { Keys.Remove(key); return Task.CompletedTask; }
    }
}
