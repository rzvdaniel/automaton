using Automaton.Api.Config;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Automaton.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

        first.Service.HandOver();
        await Until(() => second.Job.Running);
        Assert.That((first.Job.Running, first.Messages.Sending, second.Messages.Sending), Is.EqualTo((false, true, false)));
        Assert.That(second.Job.StartedAt - first.Job.StoppedAt, Is.GreaterThanOrEqualTo(Fast.TakeOver - TimeSpan.FromMilliseconds(50)));

        await second.DisposeAsync();
        await Until(() => first.Job.Running);
        Assert.That(first.Job.Starts, Is.EqualTo(2));
    }

    [Test]
    public async Task AnApiThatLosesItsDatabaseSessionStopsBeforeTheOtherStarts()
    {
        await using var first = new Api(database.ConnectionString);
        await first.StartAsync();
        await Until(() => first.Job.Running);
        await using var second = new Api(database.ConnectionString);
        await second.StartAsync();
        await Until(() => second.Messages.Sending);

        await ExecuteAsync("SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND granted AND pid <> pg_backend_pid() AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
        await Until(() => first.Job.Stops == 1 && (first.Job.Running || second.Job.Running));
        Assert.That(first.Job.Running && second.Job.Running, Is.False);
        if (second.Job.Running) Assert.That(second.Job.StartedAt, Is.GreaterThan(first.Job.StoppedAt));
    }

    [Test]
    public async Task AFailedJobStopsTheApi()
    {
        await using var api = new Api(database.ConnectionString, new FailingJob());
        await api.StartAsync();
        await Until(() => api.Lifetime.ApplicationStopping.IsCancellationRequested);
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
            activeLock = new ActiveApiLock(connectionString);
            var dispatcher = new DeploymentOperationDispatcher(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                NullLogger<DeploymentOperationDispatcher>.Instance, Options.Create(new DeploymentDispatchOptions()));
            Service = new ActiveApiService([new(Job), new(dispatcher), .. more.Select(job => new ActiveApiJob(job))], activeLock, Messages,
                dispatcher, Lifetime, Fast, NullLogger<ActiveApiService>.Instance);
        }

        public Job Job { get; } = new();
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
        public bool Sending { get; private set; }
        public override Task StartSendingAsync(CancellationToken token) { Sending = true; return Task.CompletedTask; }
        public override void StopSending() => Sending = false;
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

    private sealed class FailingJob : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("broken");
        }
    }
}
