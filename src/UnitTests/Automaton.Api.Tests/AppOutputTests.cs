using System.Text.Json;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Enums;
using Automaton.Api.ServerCleanup;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class AppOutputTests
{
    private static readonly Guid AppId = Guid.NewGuid();
    private static readonly Guid ProjectOwnerId = Guid.NewGuid();
    private static readonly Guid MemberId = Guid.NewGuid();

    private sealed class Runner(Func<ReadAppLogsResult> answer) : IRunnerMaintenanceCommands
    {
        public int Asked { get; private set; }
        public Guid AskedRunner { get; private set; }

        public Task<JsonElement> SendAsync(Guid runnerId, Guid actor, AppActionCommand command, TimeSpan timeout, CancellationToken token)
        {
            Asked++;
            AskedRunner = runnerId;
            return Task.FromResult(JsonSerializer.SerializeToElement(answer()));
        }
    }

    private static ApplicationDbContext CreateDb(ProjectRole role)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        AppAuthorizationTestData.SeedProjectScopedApp(db, AppId, Guid.NewGuid(), ProjectOwnerId, MemberId);
        db.WebAppUsers.RemoveRange(db.WebAppUsers);
        db.ProjectMembers.Single(member => member.UserId == MemberId).Role = role;
        var runnerId = Guid.NewGuid();
        db.Runners.Add(new() { Id = runnerId, Name = "runner", RunnerUsers = [] });
        db.AppDeploymentTargets.Add(new() { Id = Guid.NewGuid(), WebAppId = AppId, Name = "second", Slug = "second", ExecutionRunnerId = runnerId, GenericRuntimeDeployed = true });
        db.SaveChanges();
        return db;
    }

    private static Task<IActionResult> GetAsync(ApplicationDbContext db, Guid userId, Runner runner)
    {
        var user = AppAuthorizationTestData.CreateUserContextService(userId);
        return new AppOutputController(new AppOutputReader(db, new ResourceAuthorizationService(db, user), user, runner)).Get(AppId, default);
    }

    private static ReadAppLogsResult Printed(string text, bool running = true) => new(AppId, Guid.NewGuid(), running, text);

    [Test]
    public async Task SomeoneWhoManagesTheApp_GetsItsLastLines()
    {
        await using var db = CreateDb(ProjectRole.Developer);

        var output = (AppOutput)((OkObjectResult)await GetAsync(db, MemberId, new(() => Printed("started\nready\n")))).Value!;

        Assert.That(output.Available, Is.True);
        Assert.That(output.Lines, Is.EqualTo(new[] { "started", "ready" }));
    }

    [Test]
    public async Task AnAppWithTwoEnvironments_ShowsTheDefaultOne()
    {
        await using var db = CreateDb(ProjectRole.Developer);
        var stagingRunner = Guid.NewGuid();
        db.Runners.Add(new() { Id = stagingRunner, Name = "staging runner", RunnerUsers = [] });
        var staging = db.AppDeploymentTargets.Single(target => target.IsDefault);
        var live = db.AppDeploymentTargets.Single(target => !target.IsDefault);
        (staging.IsDefault, staging.ExecutionRunnerId, staging.GenericRuntimeDeployed) = (false, stagingRunner, true);
        live.IsDefault = true;
        await db.SaveChangesAsync();
        var runner = new Runner(() => Printed("live"));

        await GetAsync(db, MemberId, runner);

        Assert.That(runner.AskedRunner, Is.EqualTo(live.ExecutionRunnerId));
    }

    [Test]
    public async Task OnlyPeopleWhoManageTheApp_ReachItsRunner()
    {
        await using var db = CreateDb(ProjectRole.Viewer);
        var runner = new Runner(() => Printed("private"));

        Assert.That(((ObjectResult)await GetAsync(db, MemberId, runner)).StatusCode, Is.EqualTo(403));
        Assert.That(await GetAsync(db, Guid.NewGuid(), runner), Is.TypeOf<NotFoundObjectResult>());
        Assert.That(runner.Asked, Is.Zero);
    }

    [Test]
    public async Task AStoppedAppOrASilentRunner_AnswersWithAReason()
    {
        await using var db = CreateDb(ProjectRole.Developer);

        var stopped = (AppOutput)((OkObjectResult)await GetAsync(db, MemberId, new(() => Printed("", running: false)))).Value!;
        var silent = (AppOutput)((OkObjectResult)await GetAsync(db, MemberId, new(() => throw new InvalidDataException("internal detail")))).Value!;

        Assert.That((stopped.Available, stopped.Message), Is.EqualTo((false, "The app is not running, so it has no output to read.")));
        Assert.That((silent.Available, silent.Message), Is.EqualTo((false, "The app's output could not be read from its Runner right now.")));
    }
}
