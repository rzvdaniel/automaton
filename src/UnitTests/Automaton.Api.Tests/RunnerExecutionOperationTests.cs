using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Automaton.Messaging.Abstractions;
using Automaton.Messaging.Events;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Tests;

public sealed class RunnerExecutionOperationTests
{
    private static IDataProtectionProvider Protection() => new EphemeralDataProtectionProvider();

    [TestCase("cleanup-app-resources")]
    [TestCase("cleanup-target-resources")]
    [TestCase("cleanup-app")]
    [TestCase("cleanup-target")]
    public async Task CleanupLeavesManagementConsumerFreeForNestedDockerOperations(string kind)
    {
        await using var db = Db();
        var publisher = new Publisher();
        var service = RunnerExecutionTestServices.Operations(db, publisher);
        await service.QueueAsync(Guid.NewGuid(), Guid.NewGuid(), new(
            AppActionCommand.Create(kind, new { })), CancellationToken.None);
        Assert.That(publisher.Command!.Management, Is.False);
    }

    [Test]
    public async Task ActionManagementAndCancellationUseSeparateQueueFromExecution()
    {
        await using var db = Db(); var publisher = new Publisher();
        var service = RunnerExecutionTestServices.Operations(db, publisher); var runner = Guid.NewGuid();
        var execution = await service.QueueAsync(runner, Guid.NewGuid(), new(
            AppActionCommand.Create("execute", new { })), CancellationToken.None);
        Assert.That(publisher.Command!.Management, Is.False);
        await service.QueueAsync(runner, Guid.NewGuid(), new(
            AppActionCommand.Create("read-logs", new { })), CancellationToken.None);
        Assert.That(publisher.Command.Management, Is.True);
        await service.CancelAsync(execution, CancellationToken.None);
        Assert.That(publisher.Command.Management, Is.True);
        Assert.That(publisher.Command.OperationId, Is.EqualTo(execution));
    }

    [Test]
    public async Task SweepEmptiesLeftoverHostExecRequestsAndEndsUnfinishedOnes()
    {
        await using var db = Db();
        var service = RunnerExecutionTestServices.Operations(db, new Publisher());
        var runner = Guid.NewGuid();
        var leftover = await service.QueueAsync(runner, Guid.NewGuid(), new(
            AppActionCommand.Create("host-exec", new HostExecRequest("echo private-script", "private-input", 60))), CancellationToken.None);
        var other = await service.QueueAsync(runner, Guid.NewGuid(), new(AppActionCommand.Create("read-logs", new { })), CancellationToken.None);
        var before = (await db.RunnerExecutionOperations.AsNoTracking().SingleAsync(o => o.Id == other)).ProtectedRequest;

        Assert.That(await service.SweepHostExecAsync(CancellationToken.None, DateTime.UtcNow.AddMinutes(-1)), Is.EqualTo(0), "a request of this run stays");
        Assert.That(await service.SweepHostExecAsync(CancellationToken.None), Is.EqualTo(1));
        var swept = await db.RunnerExecutionOperations.AsNoTracking().SingleAsync(o => o.Id == leftover);
        Assert.That(swept.CompletedAtUtc, Is.Not.Null);
        Assert.That((await db.RunnerExecutionOperations.AsNoTracking().SingleAsync(o => o.Id == other)).ProtectedRequest, Is.EqualTo(before));
        Assert.That(await service.SweepHostExecAsync(CancellationToken.None), Is.EqualTo(0), "a swept request is not swept again");
    }

    [Test]
    public async Task AHandOverWaitsForARunningHostCommand()
    {
        await using var db = Db();
        var service = RunnerExecutionTestServices.Operations(db, new Publisher());
        var command = service.QueueAndWaitScrubbedAsync(Guid.NewGuid(), Guid.NewGuid(), new(
            AppActionCommand.Create("host-exec", new HostExecRequest("true", null, 60))), TimeSpan.FromSeconds(1), CancellationToken.None);
        var finish = RunnerExecutionOperationService.FinishHostCommandsAsync(CancellationToken.None);
        await Task.Delay(300);
        Assert.That((command.IsCompleted, finish.IsCompleted), Is.EqualTo((false, false)));

        Assert.CatchAsync(() => command);
        await finish.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task AHandOverWaitsForARunningBackupRestoreOrDrill()
    {
        await ServerBackup.ServerBackupRunner.OneAtATime.WaitAsync();
        Task finish;
        try
        {
            finish = RunnerExecutionOperationService.FinishHostCommandsAsync(CancellationToken.None);
            await Task.Delay(300);
            Assert.That(finish.IsCompleted, Is.False);
        }
        finally { ServerBackup.ServerBackupRunner.OneAtATime.Release(); }
        await finish.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ScrubEmptiesAHostBackupRequestWithItsPasswordAndStorageKey()
    {
        await using var db = Db();
        var service = RunnerExecutionTestServices.Operations(db, new Publisher());
        var request = new HostBackupRequest(Guid.NewGuid(), "repo-password-1", new BackupStorageAccess("https://e.example", "b", "auto", "ACCESS-1", "SECRET-1"), 7);
        var id = await service.QueueAsync(Guid.NewGuid(), Guid.NewGuid(), new(AppActionCommand.Create("host-backup", request)), CancellationToken.None);
        Assert.That(await service.SweepHostExecAsync(CancellationToken.None), Is.EqualTo(1), "a leftover backup request is swept at startup");
        await service.ScrubAsync(id, CancellationToken.None);
        var stored = await db.RunnerExecutionOperations.AsNoTracking().SingleAsync(o => o.Id == id);
        Assert.That(await service.SweepHostExecAsync(CancellationToken.None), Is.EqualTo(0), "nothing left to empty");
        Assert.That(stored.ProtectedRequest, Does.Not.Contain("repo-password-1"));
    }

    [Test]
    public async Task PayloadIsProtectedAndCommandContainsOnlyStableIdentities()
    {
        var queued = await QueueWorkflowOperationAsync();
        Assert.That(queued.ProtectedRequest, Does.Not.Contain("private-secret"));
        Assert.That(queued.Command, Is.EqualTo(new RunnerExecutionRequestedEvent(queued.OperationId, queued.RunnerId)));
    }

    private static async Task<QueuedWorkflowOperation> QueueWorkflowOperationAsync()
    {
        await using var db = Db();
        var publisher = new Publisher();
        var service = RunnerExecutionTestServices.Operations(db, publisher);
        var runnerId = Guid.NewGuid();
        var id = await service.QueueAsync(runnerId, Guid.NewGuid(), new(
            AppActionCommand.Create("execute", new { Code = "private-secret" })), CancellationToken.None);
        var protectedRequest = (await db.RunnerExecutionOperations.SingleAsync()).ProtectedRequest;
        return new QueuedWorkflowOperation(id, runnerId, protectedRequest, publisher.Command);
    }

    private sealed record QueuedWorkflowOperation(
        Guid OperationId, Guid RunnerId, string ProtectedRequest, RunnerExecutionRequestedEvent? Command);


    [Test]
    public async Task AnotherApiInstanceCanApplyResultAndCompletedReplayDoesNotRewriteIt()
    {
        await using var db = Db();
        var runner = Runner(); db.Runners.Add(runner); await db.SaveChangesAsync();
        var protection = Protection();
        var initiating = RunnerExecutionTestServices.Operations(db, protection: protection);
        var id = await initiating.QueueAsync(runner.Id, Guid.NewGuid(), new(AppActionCommand.Create("cleanup-app", new { })), CancellationToken.None);
        var callback = RunnerExecutionTestServices.Operations(db, protection: protection);
        Assert.That((await callback.AssignmentAsync(runner.ApiKeyId!.Value, id, CancellationToken.None)).Disposition, Is.EqualTo("execute"));
        var before = await ApplyWorkflowResultAsync(db, callback, runner.ApiKeyId.Value, id);
        await AssertCompletedReplayAsync(db, callback, runner.ApiKeyId.Value, id, before);
        await AssertWorkflowOutputAsync(initiating, id);
    }

    [Test]
    public async Task WrongRunnerCannotReadPayloadOrSubmitEvenAfterCompletion()
    {
        await using var db = Db(); var runner = Runner(); db.Runners.Add(runner); await db.SaveChangesAsync();
        var service = RunnerExecutionTestServices.Operations(db);
        var id = await service.QueueAsync(runner.Id, Guid.NewGuid(), new(AppActionCommand.Create("execute", new { })), CancellationToken.None);
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AssignmentAsync(Guid.NewGuid(), id, CancellationToken.None));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApplyAsync(Guid.NewGuid(), id, new(), CancellationToken.None));
        await service.ApplyAsync(runner.ApiKeyId!.Value, id, new(), CancellationToken.None);
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AssignmentAsync(Guid.NewGuid(), id, CancellationToken.None));
    }

    [Test]
    public async Task CancellationIsPersistedAndDoesNotPretendThatWorkHasStopped()
    {
        await using var db = Db(); var runner = Runner(); db.Runners.Add(runner); await db.SaveChangesAsync();
        var service = RunnerExecutionTestServices.Operations(db);
        var id = await service.QueueAsync(runner.Id, Guid.NewGuid(), new(AppActionCommand.Create("execute", new { })), CancellationToken.None);
        await service.CancelAsync(id, CancellationToken.None);
        await AssertCancellationAssignmentAsync(service, runner, id);
        await AssertNotCompletedAsync(db);
        var key = runner.ApiKeyId!.Value;
        await service.ApplyAsync(key, id, new() { Outcome = "Cancelled" }, CancellationToken.None);
        Assert.That((await service.AssignmentAsync(key, id, CancellationToken.None)).Disposition, Is.EqualTo("already-applied"));
    }

    [Test]
    public async Task OwnerKeyCannotExecuteUnboundRunner()
    {
        await using var db = Db();
        var actor = Guid.NewGuid(); var key = Guid.NewGuid(); var runner = Runner();
        runner.ApiKeyId = null;
        runner.RunnerUsers = [new() { RunnerId = runner.Id, UserId = actor }];
        db.Runners.Add(runner); await db.SaveChangesAsync();
        var service = RunnerExecutionTestServices.Operations(db);
        var id = await service.QueueAsync(runner.Id, actor, new(AppActionCommand.Create("execute", new { })), CancellationToken.None);
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AssignmentAsync(key, id, CancellationToken.None,
            authenticatedUserId: actor, runnerId: runner.Id));
    }

    [Test]
    public async Task ADisconnectingCallerDoesNotCancelTheRunnerOperation()
    {
        await using var db = Db(); var runner = Runner(); db.Runners.Add(runner); await db.SaveChangesAsync();
        var service = RunnerExecutionTestServices.Operations(db);
        using var disconnected = new CancellationTokenSource();
        var waiting = service.QueueAndWaitAsync(runner.Id, Guid.NewGuid(),
            new(AppActionCommand.Create("execute", new { })), TimeSpan.FromSeconds(30), disconnected.Token);
        while (!await db.RunnerExecutionOperations.AsNoTracking().AnyAsync()) await Task.Delay(50);
        disconnected.Cancel();
        await Task.Delay(500);
        Assert.That(await db.RunnerExecutionOperations.AsNoTracking().AnyAsync(o => o.CancellationRequested), Is.False);
        await service.TerminateRunnerAsync(runner.Id, CancellationToken.None);
        Assert.ThrowsAsync<RuntimeCommandFailedException>(() => waiting);
    }

    [Test]
    public async Task RevocationTerminatesUnfinishedWork()
    {
        await using var db = Db(); var service = RunnerExecutionTestServices.Operations(db);
        var runnerId = Guid.NewGuid();
        var id = await service.QueueAsync(runnerId, Guid.NewGuid(), new(AppActionCommand.Create("execute", new { })), CancellationToken.None);
        await service.TerminateRunnerAsync(runnerId, CancellationToken.None);
        Assert.That((await service.WaitAsync(id, CancellationToken.None)).Outcome, Is.EqualTo("Lost"));
    }

    [Test]
    public async Task QueueingDeletesOldFinishedOperationsOnceAnHour_AndKeepsRecentUnfinishedAndRunHistory()
    {
        await using var db = Db();
        var runner = Guid.NewGuid();
        var old = Operation(runner, DateTime.UtcNow.AddHours(-3), DateTime.UtcNow.AddHours(-2));
        var recent = Operation(runner, DateTime.UtcNow.AddMinutes(-30), DateTime.UtcNow.AddMinutes(-20));
        var unfinished = Operation(runner, DateTime.UtcNow.AddDays(-5), null);
        var history = new AppModuleExecution { Id = Guid.NewGuid(), AppId = Guid.NewGuid(), ModuleType = "action", ModuleKey = "k", Status = "Succeeded", CreatedAtUtc = DateTime.UtcNow.AddDays(-2) };
        db.RunnerExecutionOperations.AddRange(old, recent, unfinished);
        db.AppModuleExecutions.Add(history);
        await db.SaveChangesAsync();
        var service = RunnerExecutionTestServices.Operations(db, new Publisher());

        await service.QueueAsync(runner, Guid.NewGuid(), new(AppActionCommand.Create("read-logs", new { })), CancellationToken.None);
        var stale = Operation(runner, DateTime.UtcNow.AddHours(-3), DateTime.UtcNow.AddHours(-2));
        db.RunnerExecutionOperations.Add(stale);
        await db.SaveChangesAsync();
        await service.QueueAsync(runner, Guid.NewGuid(), new(AppActionCommand.Create("read-logs", new { })), CancellationToken.None);

        var ids = await db.RunnerExecutionOperations.Select(o => o.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Not.Contain(old.Id));
            Assert.That(ids, Does.Contain(recent.Id));
            Assert.That(ids, Does.Contain(unfinished.Id));
            Assert.That(ids, Does.Contain(stale.Id), "cleanup runs at most once an hour");
            Assert.That(db.AppModuleExecutions.Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task FailedCleanupIsLoggedAndDoesNotThrow()
    {
        var logger = new ListLogger<RunnerExecutionOperationService>();
        await new RunnerOperationRetention().CleanupAsync(null!, logger, CancellationToken.None);
        Assert.That(logger.Lines, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task FailedOperationLogsOneLineWithoutRequestOrResultContents()
    {
        await using var db = Db(); var runner = Runner(); db.Runners.Add(runner); await db.SaveChangesAsync();
        var logger = new ListLogger<RunnerExecutionOperationService>();
        var service = RunnerExecutionTestServices.Operations(db, new Publisher(), logger: logger);
        var id = await service.QueueAsync(runner.Id, Guid.NewGuid(),
            new(AppActionCommand.Create("host-exec", new HostExecRequest("echo secret-script", "secret-input", 60))), CancellationToken.None);

        await service.ApplyAsync(runner.ApiKeyId!.Value, id,
            new() { Outcome = "Failed", Error = "container exited", Output = "secret-output" }, CancellationToken.None);

        Assert.That(logger.Lines, Has.Count.EqualTo(1));
        var line = logger.Lines.Single();
        Assert.Multiple(() =>
        {
            Assert.That(line, Does.Contain("action").And.Contain(runner.Id.ToString()).And.Contain("container exited"));
            Assert.That(line, Does.Not.Contain("secret"));
        });
    }

    private static RunnerExecutionOperation Operation(Guid runner, DateTime created, DateTime? completed) => new()
    {
        Id = Guid.NewGuid(), RunnerId = runner, RequestedByUserId = Guid.NewGuid(), ProtectedRequest = "x",
        CreatedAtUtc = created, CompletedAtUtc = completed
    };

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private static async Task<string?> ApplyWorkflowResultAsync(ApplicationDbContext db, RunnerExecutionOperationService service, Guid keyId, Guid id)
    {
        Assert.That((await service.ApplyAsync(keyId, id, CompletedWorkflowResult(), CancellationToken.None)).Outcome, Is.EqualTo("accepted"));
        return (await db.RunnerExecutionOperations.AsNoTracking().SingleAsync()).ResultJson;
    }
    private static async Task AssertCompletedReplayAsync(ApplicationDbContext db, RunnerExecutionOperationService service,
        Guid keyId, Guid id, string? before)
    {
        Assert.That((await service.ApplyAsync(keyId, id, new(), CancellationToken.None)).Outcome, Is.EqualTo("already-applied"));
        Assert.That((await db.RunnerExecutionOperations.AsNoTracking().SingleAsync()).ResultJson, Is.EqualTo(before));
    }
    private static async Task AssertWorkflowOutputAsync(RunnerExecutionOperationService service, Guid id)
        => Assert.That((await service.WaitAsync(id, CancellationToken.None)).OutputVariables["output"], Is.EqualTo("value"));
    private static RunnerExecutionResult CompletedWorkflowResult() => new()
    { Outcome = "Succeeded", Output = "marker", Logs = ["log"], OutputVariables = new() { ["output"] = "value" } };
    private static async Task AssertCancellationAssignmentAsync(RunnerExecutionOperationService service, Runner runner, Guid id)
        => Assert.That((await service.AssignmentAsync(runner.ApiKeyId!.Value, id, CancellationToken.None)).Disposition,
            Is.EqualTo("cancel"));
    private static async Task AssertNotCompletedAsync(ApplicationDbContext db)
        => Assert.That((await db.RunnerExecutionOperations.AsNoTracking().SingleAsync()).CompletedAtUtc, Is.Null);
    private static Runner Runner() => new() { Id = Guid.NewGuid(), ApiKeyId = Guid.NewGuid(), Name = "test", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement, LastHeartbeatAtUtc = DateTime.UtcNow, RunnerUsers = [] };
    private sealed class Publisher : IEventPublisher
    {
        public RunnerExecutionRequestedEvent? Command { get; private set; }
        public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default) where T : class
        { Command = (RunnerExecutionRequestedEvent)(object)message; return Task.CompletedTask; }
    }
}
