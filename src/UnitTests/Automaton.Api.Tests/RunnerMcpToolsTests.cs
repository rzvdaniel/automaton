using Automaton.Api.Authentication;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Mcp;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using NUnit.Framework;
using System.Security.Claims;
using System.Text.Json;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class RunnerMcpToolsTests
{
    private const string Image = "ghcr.io/rzvdaniel/automaton-runner@sha256:9c03fb8f4b85f227ed741fd7e5e51e0fddc64a9a700725900ce8ca4ffd226338";
    private const string Old = "ghcr.io/rzvdaniel/automaton-runner@sha256:1111111111111111111111111111111111111111111111111111111111111111";

    private static (RunnerMcpTools Tools, FakeRunner Fake, Guid Runner, Guid User, ApplicationDbContext Db) SetUp(
        bool administrator = true, bool owner = true, string digest = Old, ApiKeySource source = ApiKeySource.Manual)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        Guid runner = Guid.NewGuid(), user = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = user, UserName = "admin", PublicUsername = "admin", Email = "admin@example.com" });
        if (administrator)
        {
            var role = Guid.NewGuid();
            db.Roles.Add(new ApplicationRole { Id = role, Name = UserRole.SystemAdministrator });
            db.UserRoles.Add(new ApplicationUserRole { UserId = user, RoleId = role });
        }
        db.Runners.Add(new Runner
        {
            Id = runner, Name = "Machine", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement, InstallationId = $"sh_{Guid.NewGuid():N}",
            ConnectionId = "c", LastHeartbeatAtUtc = DateTime.UtcNow, ImageDigest = digest
        });
        db.RunnerUsers.Add(new RunnerUser { RunnerId = runner, UserId = owner ? user : Guid.NewGuid() });
        db.SaveChanges();
        var users = AppAuthorizationTestData.CreateUserContextService(user);
        var authorization = new ResourceAuthorizationService(db, users);
        var fake = new FakeRunner();
        var upgrades = new RunnerUpgradeService(db, authorization, fake, Options.Create(new HostedRunnerOptions { DockerImage = Image }));
        var sessions = new RunnerConnectionSessionService(db, null!, users);
        var runners = new RunnerService(db, users, authorization, null!, sessions, new RunnerQueryService(db, authorization, users, sessions), null!);
        var history = new ServerMaintenanceHistory(db, new ConfigurationBuilder().Build(), upgrades);
        var audit = new AuditEventService(db, users, new HttpContextAccessor());
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext
            { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ApiKeyAuthenticationHandler.KeySourceClaim, source.ToString()), new Claim(ClaimTypes.NameIdentifier, user.ToString())], "Test")) } };
        return (new RunnerMcpTools(new RunnerMcpManager(runners, upgrades, history, authorization, users, db, http, audit)), fake, runner, user, db);
    }

    [Test]
    public async Task AnAdministratorListsUpgradesAndReadsTheStatus()
    {
        var (tools, fake, runner, _, _) = SetUp();

        var listed = JsonSerializer.SerializeToElement(await tools.ListRunners(default));
        Assert.That(listed.GetArrayLength(), Is.EqualTo(1));
        Assert.That(listed[0].GetProperty("Id").GetGuid(), Is.EqualTo(runner));
        Assert.That(listed[0].GetProperty("upgradeAvailable").GetBoolean(), Is.True);

        Assert.That(((RunnerUpgradeStatus)await tools.UpgradeRunner(runner, default)).State, Is.EqualTo(RunnerUpgradeStates.InProgress));
        Assert.That(fake.Kind, Is.EqualTo("upgrade-runner"));

        fake.Response = new RunnerUpgradeHelperStatus("failed", "log line");
        Assert.That(((RunnerUpgradeStatus)await tools.RunnerUpgradeStatus(runner, default)).State, Is.EqualTo(RunnerUpgradeStates.RolledBack));
    }

    [Test]
    public async Task TheAuditLogAndTheHistoryNameWhoAsked()
    {
        var (tools, _, runner, user, db) = SetUp();

        await tools.UpgradeRunner(runner, default);

        var audited = db.AuditEvents.Single();
        Assert.That(audited.UserId, Is.EqualTo(user));
        Assert.That(audited.EntityId, Is.EqualTo(runner));
        var run = db.ServerMaintenanceRuns.Single();
        Assert.That(run.RunnerId, Is.EqualTo(runner));
        Assert.That(run.RequestedBy, Is.EqualTo("admin@example.com"));
    }

    [Test]
    public async Task ARunnerOnTheCurrentImageStartsAndRecordsNothing()
    {
        var (tools, fake, runner, _, db) = SetUp(digest: Image);

        Assert.That(((RunnerUpgradeStatus)await tools.UpgradeRunner(runner, default)).State, Is.EqualTo(RunnerUpgradeStates.Reconnected));
        Assert.That(fake.Kind, Is.Null);
        Assert.That(db.AuditEvents.Count() + db.ServerMaintenanceRuns.Count(), Is.Zero);
    }

    [TestCase(false, true, RunnerMcpManager.AdministratorsOnly)]
    [TestCase(false, false, RunnerMcpManager.AdministratorsOnly)]
    [TestCase(true, false, RunnerMcpManager.NotFound)]
    public void AnyoneElseIsRefusedAndTheRunnerHearsNothing(bool administrator, bool owner, string message)
    {
        var (tools, fake, runner, _, db) = SetUp(administrator, owner);

        Assert.That(Assert.ThrowsAsync<McpException>(() => tools.UpgradeRunner(runner, default))!.Message, Is.EqualTo(message));
        Assert.That(Assert.ThrowsAsync<McpException>(() => tools.RunnerUpgradeStatus(runner, default))!.Message, Is.EqualTo(message));
        Assert.That(fake.Kind, Is.Null);
        Assert.That(db.AuditEvents.Count() + db.ServerMaintenanceRuns.Count(), Is.Zero);
    }

    [Test]
    public void TheClaudeConnectorOfAnAdministratorIsRefused()
    {
        var (tools, fake, runner, _, db) = SetUp(source: ApiKeySource.McpConnector);

        foreach (var call in new Func<Task<object>>[] { () => tools.ListRunners(default), () => tools.UpgradeRunner(runner, default), () => tools.RunnerUpgradeStatus(runner, default) })
            Assert.That(Assert.ThrowsAsync<McpException>(() => call())!.Message, Is.EqualTo(RunnerMcpManager.NoConnectors));
        Assert.That(fake.Kind, Is.Null);
        Assert.That(db.AuditEvents.Count() + db.ServerMaintenanceRuns.Count(), Is.Zero);
    }

    [Test]
    public async Task TheListRefusesNonAdministratorsAndHidesOtherPeoplesRunners()
    {
        var stranger = SetUp(administrator: false).Tools;
        Assert.That(Assert.ThrowsAsync<McpException>(() => stranger.ListRunners(default))!.Message, Is.EqualTo(RunnerMcpManager.AdministratorsOnly));

        var other = SetUp(owner: false).Tools;
        Assert.That(JsonSerializer.SerializeToElement(await other.ListRunners(default)).GetArrayLength(), Is.Zero);
    }
}
