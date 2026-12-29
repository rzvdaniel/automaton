using System.Collections.Concurrent;
using Automaton.Api.Config;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Extensions;
using Automaton.Api.Services;
using Automaton.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using static Automaton.Api.Tests.BackendRouteConfigTestFixture;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ActiveApiPostgresTests
{
    private static readonly ActiveApiTimings Fast = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(600),
        TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
    private PostgresTestDatabase database = null!;

    [OneTimeSetUp]
    public async Task CreateDatabase() => database = await PostgresTestDatabase.CreateAsync();

    [OneTimeTearDown]
    public async Task DropDatabase()
    {
        if (database is not null) await database.DisposeAsync();
    }

    [Test]
    public async Task OnlyOneApiWorksAndTheOtherTakesOverAfterAHandOver()
    {
        await using var first = new Api(database.ConnectionString);
        await first.StartAsync();
        await Until(() => first.Job.Running);
        await using var second = new Api(database.ConnectionString);
        await second.StartAsync();
        await Task.Delay(1500);
        Assert.That((first.Job.Running, second.Job.Running), Is.EqualTo((true, false)));
        Assert.That((first.Messages.Sending, second.Messages.Sending), Is.EqualTo((false, true)));

        await Until(() => first.Service.MayKeepAnswers);
        first.Service.HandOver();
        Assert.That(first.Service.MayKeepAnswers, Is.False);
        await Until(() => second.Job.Running);
        Assert.That((first.Job.Running, first.Messages.Sending, second.Messages.Sending), Is.EqualTo((false, true, false)));
        Assert.That(second.Job.StartedAt, Is.GreaterThanOrEqualTo(first.Job.StoppedAt));

        Assert.That(second.Service.MayKeepAnswers, Is.False);
        await Until(() => second.Service.MayKeepAnswers);
        Assert.That(first.Service.MayKeepAnswers, Is.False);

        await second.DisposeAsync();
        await Until(() => first.Job.Running);
        Assert.That(first.Job.Starts, Is.EqualTo(2));
        first.Deployments.Finish.SetResult();
        first.Deployments.Waiting.Enqueue(Guid.NewGuid());
        await Until(() => first.Deployments.Completed == 1);
    }

    [Test]
    public async Task AMigrationGivesUpEarlyOnlyNextToAnotherApi()
    {
        await using var blocker = new NpgsqlConnection(database.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var block = new NpgsqlCommand("LOCK TABLE \"__EFMigrationsHistory\" IN ACCESS EXCLUSIVE MODE", blocker, transaction))
            await block.ExecuteNonQueryAsync();
        await using (var other = new ActiveApiLock(database.ConnectionString, NullLogger<ActiveApiLock>.Instance))
        {
            for (var attempt = 0; attempt < 50 && !await other.TryAcquireAsync(CancellationToken.None); attempt++) await Task.Delay(100);
            await using var limited = database.Open();
            var error = Assert.CatchAsync(() => DataExtensions.MigrateAsync(limited, CancellationToken.None));
            Assert.That(error!.GetBaseException(), Is.InstanceOf<PostgresException>().With.Property("SqlState").EqualTo("55P03"));
        }
        await Task.Delay(300);
        await using var alone = database.Open();
        var migration = DataExtensions.MigrateAsync(alone, CancellationToken.None);
        await Task.Delay(6500);
        Assert.That(migration.IsCompleted, Is.False);
        await transaction.RollbackAsync();
        await migration;
    }

    [Test]
    public async Task AnApiThatLosesItsDatabaseSessionStopsBeforeTheOtherStarts()
    {
        await using var first = new Api(database.ConnectionString);
        await first.StartAsync();
        await Until(() => first.Job.Running);
        await using var second = new Api(database.ConnectionString);
        await second.StartAsync();
        var killedAt = DateTime.UtcNow;
        await ExecuteAsync("SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND granted AND pid <> pg_backend_pid() AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
        await Until(() => first.Job.Stops == 1 && (first.Job.Running || second.Job.Running));
        Assert.That(first.Job.Running && second.Job.Running, Is.False);
        var startedAt = second.Job.Running ? second.Job.StartedAt : first.Job.StartedAt;
        Assert.That(startedAt, Is.GreaterThan(first.Job.StoppedAt));
        Assert.That(startedAt - killedAt, Is.GreaterThanOrEqualTo(Fast.TakeOver - TimeSpan.FromMilliseconds(100)));
    }

    [Test]
    public async Task OnlyACleanStopLetsTheNextApiStartAtOnce()
    {
        await using (var api = new Api(database.ConnectionString))
        {
            await api.StartAsync();
            await Until(() => api.Job.Running);
        }
        Assert.That(await PreviousStoppedCleanlyAsync(), Is.True);

        await using (var waiting = new Api(database.ConnectionString))
        {
            await waiting.StartAsync();
            await Task.Delay(300);
            Assert.That(waiting.Job.Starts, Is.Zero);
        }
        Assert.That(await PreviousStoppedCleanlyAsync(), Is.False);
    }

    private async Task<bool> PreviousStoppedCleanlyAsync()
    {
        await using var next = new ActiveApiLock(database.ConnectionString, NullLogger<ActiveApiLock>.Instance);
        for (var attempt = 0; attempt < 50 && !await next.TryAcquireAsync(CancellationToken.None); attempt++) await Task.Delay(100);
        return next.PreviousStoppedCleanly;
    }

    [Test]
    public async Task AFailedJobDoesNotStopTheOthers()
    {
        await using var api = new Api(database.ConnectionString, new FailingJob());
        await api.StartAsync();
        await Until(() => api.Job.Running);
        await Task.Delay(500);
        Assert.That((api.Job.Running, api.Lifetime.ApplicationStopping.IsCancellationRequested), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task AnErrorInTheActiveApiItselfStopsTheApi()
    {
        await using var api = new Api(database.ConnectionString) { Messages = { Broken = true } };
        await api.StartAsync();
        await Until(() => api.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Test]
    public async Task WorkThatDoesNotStopKeepsTheLockAndStopsTheApi()
    {
        var stubborn = new StubbornJob();
        var first = new Api(database.ConnectionString, stubborn);
        await first.StartAsync();
        await Until(() => first.Job.Running);
        first.Service.HandOver();
        await Until(() => first.Lifetime.ApplicationStopping.IsCancellationRequested);
        await using (var other = new ActiveApiLock(database.ConnectionString, NullLogger<ActiveApiLock>.Instance))
            Assert.That(await other.TryAcquireAsync(CancellationToken.None), Is.False);
        stubborn.Release.SetResult();
        await first.DisposeAsync();
    }

    [Test]
    public async Task AHandOverLetsTheRunningDeploymentFinishAndStartsNoOther()
    {
        await using var first = new Api(database.ConnectionString);
        await using var second = new Api(database.ConnectionString);
        first.Deployments.Waiting.Enqueue(Guid.NewGuid());
        await first.StartAsync();
        await Until(() => first.Deployments.Started == 1);
        await second.StartAsync();

        first.Service.HandOver();
        first.Deployments.Waiting.Enqueue(Guid.NewGuid());
        await Task.Delay(1500);
        Assert.That((first.Job.Running, second.Job.Running, first.Deployments.Started), Is.EqualTo((true, false, 1)));

        first.Deployments.Finish.SetResult();
        await Until(() => second.Job.Running);
        Assert.That((first.Deployments.Started, first.Deployments.Completed), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task AHandOverWaitsForARunningBackupOrHostCommand()
    {
        await using var first = new Api(database.ConnectionString);
        await using var second = new Api(database.ConnectionString);
        await first.StartAsync();
        await Until(() => first.Job.Running);
        await second.StartAsync();
        await ServerBackup.ServerBackupRunner.OneAtATime.WaitAsync();
        try
        {
            first.Service.HandOver();
            await Task.Delay(1500);
            Assert.That((first.Job.Running, second.Job.Running), Is.EqualTo((true, false)));
        }
        finally { ServerBackup.ServerBackupRunner.OneAtATime.Release(); }
        await Until(() => second.Job.Running);
        Assert.That(first.Job.Running, Is.False);
    }

    [Test]
    public async Task ARouteWriteWaitsForTheOtherApiAndThenReadsTheDatabase()
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, Guid.NewGuid().ToString("N"));
        var (runnerId, appId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = database.Open();
        AddMachineRunner(db, runnerId);
        var target = AppDeploymentTarget.CreateDefault(appId, runnerId);
        target.GenericRuntimeDeployed = true;
        AddApp(db, appId, target, GenericRuntimeContractJson());
        var app = db.WebApps.Local.Single();
        (app.IsPublished, app.PublicUrl, app.RuntimeVisibility) = (true, "was-public", AppRuntimeVisibilities.Public);
        await db.SaveChangesAsync();
        await CreateService(db, root).RefreshAsync();
        var file = Path.Combine(root, "managed-runtime-routes.yml");
        Assert.That(await File.ReadAllTextAsync(file), Does.Contain("was-public"));

        await using var other = new NpgsqlConnection(database.ConnectionString);
        await other.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", other, transaction))
        {
            hold.Parameters.AddWithValue("key", BackendRouteConfigService.RouteFilesLockKey);
            await hold.ExecuteNonQueryAsync();
        }
        var write = CreateService(db, root).RefreshAsync();
        await Task.Delay(500);
        Assert.That(write.IsCompleted, Is.False);
        await ExecuteAsync($"UPDATE \"WebApps\" SET \"RuntimeVisibility\" = '{AppRuntimeVisibilities.Private}'");
        await transaction.RollbackAsync();
        await write;

        Assert.That(await File.ReadAllTextAsync(file), Does.Not.Contain("was-public"));
        Directory.Delete(root, true);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(50);
        Assert.That(condition(), Is.True);
    }

    private sealed class Api : IAsyncDisposable
    {
        private readonly ActiveApiLock activeLock;

        public Api(string connectionString, params IHostedService[] more)
        {
            activeLock = new ActiveApiLock(connectionString, NullLogger<ActiveApiLock>.Instance);
            Service = new ActiveApiService([new(Job), new(Deployments), .. more.Select(job => new ActiveApiJob(job))], activeLock, Messages,
                Deployments, Lifetime, Fast, NullLogger<ActiveApiService>.Instance);
        }

        public Job Job { get; } = new();
        public StubDeployments Deployments { get; } = new();
        public StubMessages Messages { get; } = new();
        public ApplicationLifetime Lifetime { get; } = new(NullLogger<ApplicationLifetime>.Instance);
        public ActiveApiService Service { get; }

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            await activeLock.DisposeAsync();
        }
    }

    private sealed class StubMessages() : ActiveApiMessages(null!, null!)
    {
        public bool Broken { get; set; }
        public bool Sending { get; private set; }
        public override void StopReceiving() { }
        public override Task StartSendingAsync(CancellationToken token) { Sending = true; return Task.CompletedTask; }
        public override void StopSending() => Sending = Broken ? throw new InvalidOperationException("broken") : false;
    }

    private sealed class Job : BackgroundService
    {
        public volatile bool Running;
        public int Starts, Stops;
        public DateTime StartedAt, StoppedAt;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            (Starts, StartedAt, Running) = (Starts + 1, DateTime.UtcNow, true);
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            finally { (Stops, StoppedAt, Running) = (Stops + 1, DateTime.UtcNow, false); }
        }
    }

    private sealed class StubDeployments() : DeploymentOperationDispatcher(null!, NullLogger<DeploymentOperationDispatcher>.Instance,
        Options.Create(new DeploymentDispatchOptions()))
    {
        public readonly ConcurrentQueue<Guid> Waiting = new();
        public readonly TaskCompletionSource Finish = new();
        public int Started, Completed;

        protected override Task<IReadOnlyList<Guid>> FindOperationsAsync(int available, IReadOnlyCollection<Guid> running, CancellationToken stoppingToken)
            => Task.FromResult<IReadOnlyList<Guid>>(Waiting.TryDequeue(out var id) ? [id] : []);

        protected override async Task RunOperationAsync(Guid operationId, CancellationToken stoppingToken)
        {
            Started++;
            await Finish.Task.WaitAsync(stoppingToken);
            Completed++;
        }
    }

    private sealed class StubbornJob : BackgroundService
    {
        public readonly TaskCompletionSource Release = new();
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Release.Task;
    }

    private sealed class FailingJob : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("broken");
        }
    }
}
