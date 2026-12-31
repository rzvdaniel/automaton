using Automaton.Api.Config;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class AppActionRunnerGatewayTests
{
    [Test]
    public async Task ACommandToARunnerThatNeverAnswers_FailsWithATimeoutInsteadOfWaitingForever()
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var runnerId = Guid.NewGuid();
        db.Runners.Add(new Runner { Id = runnerId, ApiKeyId = Guid.NewGuid(), Name = "offline", RunnerUsers = [] });
        await db.SaveChangesAsync();
        var gateway = new AppActionRunnerGateway(RunnerExecutionTestServices.Operations(db),
            AppAuthorizationTestData.CreateUserContextService(Guid.NewGuid()),
            Options.Create(new HostedRunnerOptions { ActionCommandTimeoutSeconds = 1 }));

        var send = gateway.ListModulesAsync(runnerId, Guid.NewGuid(), Guid.NewGuid(), "work", CancellationToken.None);
        var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(8)));

        Assert.That(finished, Is.SameAs(send), "the call is still waiting for the Runner after 8 seconds");
        Assert.ThrowsAsync<RunnerNotRespondingException>(async () => await send);
        // The queued command is withdrawn, so the Runner does not run it later.
        Assert.That((await db.RunnerExecutionOperations.SingleAsync()).CancellationRequested, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ATimeoutTellsWhetherTheRunnerHadBegun(bool begun)
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var runner = new Runner { Id = Guid.NewGuid(), ApiKeyId = Guid.NewGuid(), Name = "slow", Purpose = Automaton.Core.Enums.RunnerPurposes.Managed, ApplicationProfile = Automaton.Core.Enums.RunnerApplicationProfiles.MachineManagement, RunnerUsers = [] };
        db.Runners.Add(runner);
        await db.SaveChangesAsync();
        var operations = RunnerExecutionTestServices.Operations(db);
        IRunnerActionCommands gateway = new AppActionRunnerGateway(operations,
            AppAuthorizationTestData.CreateUserContextService(Guid.NewGuid()),
            Options.Create(new HostedRunnerOptions { ActionCommandTimeoutSeconds = 1 }));

        var send = gateway.SendBoundedAsync<object>(runner.Id, "cleanup-target-resources", new { }, CancellationToken.None);
        var id = (await db.RunnerExecutionOperations.AsNoTracking().SingleAsync()).Id;
        if (begun) await operations.AssignmentAsync(runner.ApiKeyId.Value, id, CancellationToken.None);

        var error = Assert.ThrowsAsync<RunnerNotRespondingException>(() => send);
        Assert.That(error!.HasStarted, Is.EqualTo(begun));
        Assert.That((await operations.AssignmentAsync(runner.ApiKeyId.Value, id, CancellationToken.None)).Disposition, Is.EqualTo("cancel"));
        Assert.That(await operations.HasStartedAsync(id, CancellationToken.None), Is.EqualTo(begun));
    }

    [Test]
    public async Task ACommandCancelledJustBeforeIsNotBegun_AndAStartedOneStaysStarted()
    {
        var path = Path.Combine(Path.GetTempPath(), "runner-start-" + Guid.NewGuid() + ".db");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()).Options;
        try
        {
            await using var db = new ApplicationDbContext(options);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE RunnerExecutionOperations (Id TEXT PRIMARY KEY, RunnerId TEXT, RequestedByUserId TEXT, ProtectedRequest TEXT,
                    ResultJson TEXT NULL, CancellationRequested INTEGER, CreatedAtUtc TEXT, StartedAtUtc TEXT NULL, CompletedAtUtc TEXT NULL)
                """);
            var cancelled = new RunnerExecutionOperation { Id = Guid.NewGuid(), CancellationRequested = true };
            var ended = new RunnerExecutionOperation { Id = Guid.NewGuid(), CompletedAtUtc = DateTime.UtcNow };
            var open = new RunnerExecutionOperation { Id = Guid.NewGuid() };
            db.AddRange(cancelled, ended, open);
            await db.SaveChangesAsync();
            var operations = RunnerExecutionTestServices.Operations(db);
            Task<DateTime?> Started() => db.RunnerExecutionOperations.Where(o => o.Id == open.Id).Select(o => o.StartedAtUtc).SingleAsync();

            Assert.That(await operations.MarkStartedAsync(cancelled.Id, CancellationToken.None), Is.False);
            Assert.That(await operations.MarkStartedAsync(ended.Id, CancellationToken.None), Is.False);
            Assert.That(await operations.MarkStartedAsync(open.Id, CancellationToken.None), Is.True);
            var first = await Started();
            Assert.That(await operations.MarkStartedAsync(open.Id, CancellationToken.None), Is.True);

            Assert.That(await Started(), Is.Not.Null.And.EqualTo(first));
            Assert.That(await operations.HasStartedAsync(cancelled.Id, CancellationToken.None), Is.False);
            Assert.That(await operations.HasStartedAsync(open.Id, CancellationToken.None), Is.True);
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void ATimeoutIsReportedAsServiceUnavailable()
    {
        var context = new ExceptionContext(
            new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = new RunnerNotRespondingException("The Runner assigned to this app did not answer.")
        };

        new AppActionExceptionFilter().OnException(context);

        Assert.That((context.Result as ObjectResult)?.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
        Assert.That(context.ExceptionHandled, Is.True);
    }
}
